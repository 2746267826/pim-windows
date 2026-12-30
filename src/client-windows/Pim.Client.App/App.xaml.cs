using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Pim.Client.App.Services;
using Pim.Client.Core;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Models;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.LocalRuntime;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;
    internal static AppearanceThemeService? AppearanceTheme
        => (Current as App)?._appearanceTheme;

    private readonly AppLaunchAction _launchAction;
    private readonly Dictionary<Window, string> _workspaceScopes = new();
    private readonly Dictionary<string, string> _lastPages = new(StringComparer.Ordinal);
    private AppLaunchAction? _pendingActivation;
    private bool _startupComplete;
    private bool _exitPreparing;
    private bool _exitPrepared;
    private bool _trackerStopped;
    private bool _collectorStopped;
    private Guid? _exitRecordingSealedRecordingId;
    private (Guid Note, Guid Recording)? _exitRecording;
    private TrayIcon? _trayIcon;
    private GlobalHotKeyHost? _globalHotKeyHost;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly PeriodicTimer _heartbeatTimer = new(TimeSpan.FromMinutes(2));
    private Task? _heartbeatTask;
    private int _plannedOfflineSent;
    private Task? _plannedOfflineTask;
    private readonly object _plannedOfflineLock = new();
    private readonly SemaphoreSlim _reportSemaphore = new(1, 1);
    private readonly SemaphoreSlim _notificationLifecycleGate = new(1, 1);
    private AppearanceThemeService? _appearanceTheme;
    private readonly Queue<NotificationToastAction> _pendingNotificationActions = new();
    private readonly HashSet<(Guid NoteId, Guid VersionId)> _pendingUploadAttention = [];
    private DispatcherTimer? _uploadAttentionTimer;
    private CloudNoteAccountScope? _pendingUploadAttentionScope;

    /// <summary>最近一次「计划内下线」请求是否真的被服务端接受（1 = 已送达）。</summary>
    private int _plannedOfflineDelivered;

    public App()
        : this(AppLaunchAction.None)
    {
    }

    public App(AppLaunchAction launchAction)
    {
        _launchAction = launchAction;
    }

    /// <summary>最近一次「计划内下线」声明的时刻（= 休眠起点），用于唤醒后按原时刻补发。</summary>
    private DateTimeOffset? _plannedOfflineOccurredAt;

    /// <summary>最近一次声明的 reason，只有 suspend 才值得在唤醒后补发。</summary>
    private string? _plannedOfflineReason;

    /// <summary>
    /// 安装全局崩溃钩子（在 Program.Main 中、App.Run 之前调用一次，避免重复注册）：
    /// AppDomain 未处理异常 / TaskScheduler 未观察异常 / Dispatcher 未处理异常（决策 D2-1：吞掉继续运行）。
    /// 每个钩子都同时写 Serilog (daemon jsonl) 与 bootstrap.log（含完整异常堆栈）。
    /// </summary>
    internal static void InstallExceptionHooks(App app)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            var detail = Describe(ex);
            // 守住不变量：Serilog 挂了至少写 bootstrap
            BootstrapLog.Write($"UnhandledException: {detail}");
            try { Logger.Error("UnhandledException", ex); } catch { }
            // 进程即将终止：尽力把 ≤1s 缓冲落盘，避免 daemon jsonl 丢失这条崩溃记录（Shutdown 幂等且不抛异常）
            try { Logger.Shutdown(); } catch { }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            var detail = Describe(args.Exception);
            BootstrapLog.Write($"UnobservedTaskException: {detail}");
            try { Logger.Error("UnobservedTaskException", args.Exception); } catch { }
            args.SetObserved();
        };

        app.DispatcherUnhandledException += (_, args) =>
        {
            var detail = Describe(args.Exception);
            BootstrapLog.Write($"DispatcherUnhandledException (swallowed, continuing): {detail}");
            try { Logger.Error("DispatcherUnhandledException (swallowed, continuing)", args.Exception); } catch { }
            if (args.Exception is not OutOfMemoryException)
            {
                args.Handled = true;
            }
        };
    }

    private static string Describe(Exception? ex) => ex is null ? "unknown exception" : ex.ToString();

    private void ApplyThemeToLoadedWindow(object sender, RoutedEventArgs args)
    {
        if (args.OriginalSource is Window window)
        {
            _appearanceTheme?.ApplyWindowChrome(window);
        }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        try
        {
            BootstrapLog.Write("OnStartup entered");
            Logger.Initialize();
            BootstrapLog.Write("Logger initialized");

            _appearanceTheme = new AppearanceThemeService(this);
            _appearanceTheme.Initialize();

            Logger.Info("Daemon starting");
            Services = Pim.Client.App.Startup.ConfigureServices();
            AttachNotificationHosts();
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler(ObserveWorkspaceWindow));
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler(ApplyThemeToLoadedWindow));
            Logger.Info("DI configured");
            BootstrapLog.Write("DI configured");
            try
            {
                await Services.GetRequiredService<WindowsRecordingService>()
                    .RecoverInterruptedRecordingsAsync();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Interrupted recording recovery failed at startup: {ex.Message}");
                BootstrapLog.Write($"Interrupted recording recovery failed at startup: {ex}");
            }

            SingleInstanceCommandChannel.StartServer(
                () => Dispatcher.Invoke(() => ActivateFromShell(AppLaunchAction.OpenNotes)),
                () => Dispatcher.Invoke(() => ActivateFromShell(AppLaunchAction.None)));

            // Fire-once best-effort report of planned offline before shutdown/suspend/logoff.
            SystemEvents.SessionEnding += (_, e) =>
            {
                // 停心跳并等待在途心跳结束，避免在途心跳在 planned 请求之后到达服务端把标记清掉；Cancel 幂等。
                StopHeartbeatLoopAndWait();
                try { Services.GetService<NativeTrackerService>()?.Stop(); } catch { }
                TryReportPlannedOffline(e.Reason == SessionEndReasons.SystemShutdown ? "shutdown" : "logoff", wait: true);
            };
            SystemEvents.PowerModeChanged += (_, e) =>
            {
                if (e.Mode == PowerModes.Suspend)
                {
                    // WO-ISSUES-396-400-20261007 REQ-4 ①：计划内下线声明必须**在这个钩子的执行窗口内**
                    // 送达并被服务端接受 —— 本窗口内进程随时可能被系统冻结，交给挂起之后才跑的后台任务
                    // 等于把声明交给"可能永远不执行"的时机（issue #398：休眠前那次声明就是这样丢的）。
                    // 因此这里改为同步等待（wait: true），且**先发声明再关会话/刷队列**，
                    // 尽量把声明挤进冻结前的那几百毫秒。
                    // OccurredAt 取钩子入口时刻：它就是"休眠起点"（最后一条事件的时间戳就在此刻附近）。
                    var suspendAt = DateTimeOffset.UtcNow;
                    TryReportPlannedOffline("suspend", wait: true, occurredAt: suspendAt);
                    try { Services.GetService<WindowsRecordingService>()?.Suspend(); } catch { }
                    try { Services.GetService<NativeTrackerService>()?.HandleSuspend(); } catch { }
                }
                else if (e.Mode == PowerModes.Resume)
                {
                    try { Services.GetService<WindowsRecordingService>()?.Resume(); } catch { }
                    try { Services.GetService<NativeTrackerService>()?.HandleResume(); } catch { }

                    // 等待在途 suspend 上报 ≤3s 结束或超时，再重置防重。
                    DateTimeOffset? undeliveredSuspendAt = null;
                    lock (_plannedOfflineLock)
                    {
                        if (_plannedOfflineTask is { } t)
                        {
                            try
                            {
                                t.Wait(TimeSpan.FromSeconds(3));
                            }
                            catch (AggregateException)
                            {
                            }
                        }

                        // 休眠前那次声明若**没送达**（网络未就绪、被 2 秒 CTS 取消、与在途心跳抢信号量失败），
                        // 就在这里用**同一个休眠起点**补发一次：这是 REQ-4 ① 的另一半 ——
                        // 钩子窗口内送达失败不得等于这次休眠没有声明（否则整段休眠会被判成无声明空档）。
                        if (Volatile.Read(ref _plannedOfflineDelivered) == 0
                            && string.Equals(_plannedOfflineReason, "suspend", StringComparison.Ordinal)
                            && _plannedOfflineOccurredAt is { } pendingAt)
                        {
                            undeliveredSuspendAt = pendingAt;
                        }

                        Interlocked.Exchange(ref _plannedOfflineSent, 0);
                        _plannedOfflineTask = null;
                    }

                    // 补发必须**早于**唤醒后的第一跳心跳：心跳会把 received_at 推到唤醒时刻，
                    // 声明随后到达就会显得"比心跳还旧"（服务端不再改写声明时刻，但顺序仍然应当是声明在前）。
                    if (undeliveredSuspendAt is { } retryAt)
                    {
                        TryReportPlannedOffline("suspend", wait: true, occurredAt: retryAt);
                    }

                    // 立即心跳宣告"我回来了"。注意：这条心跳不再清服务端的 planned 标记
                    // （REQ-4 ②：声明必须在唤醒后仍能被读到，由 DaemonHeartbeatService 保证）。
                    Task.Run(async () =>
                    {
                        try
                        {
                            await ReportHeartbeatOnceAsync(CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"Resume heartbeat failed: {ex.Message}");
                        }
                    });
                }
            };

            var config = DaemonConfig.Load();
            // Apply auto-start setting (synchronizes registry with config at every boot)
            if (!AutoStartManager.Set(config.AutoStart))
            {
                Logger.Warn(
                    $"Failed to apply auto-start={config.AutoStart} at startup; system state is not confirmed.");
            }
            var apiClient = Services.GetRequiredService<ApiClient>();
            var authService = Services.GetRequiredService<AuthService>();
            var localRuntimeGuard = Services.GetRequiredService<LocalRuntimeAccountGuard>();
            // L09：登录/退出/更换服务器后，本机运行作用域必须立刻跟随会话，
            // 旧账号已开始的本地运行会被取消并撤回能力，不能继续服务新目标。
            authService.SessionChanged += () =>
            {
                try
                {
                    var scope = Pim.Client.App.Startup.CurrentLocalAsrScope(authService);
                    _ = ObserveLocalRuntimeScopeSwitchAsync(
                        localRuntimeGuard.SwitchScopeAsync(scope));
                    if (_startupComplete)
                    {
                        _ = ResumeUploadsAsync();
                        _ = SynchronizeNotificationInboxAsync(null, _shutdown.Token);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Local runtime session scope switch failed: {ex.Message}");
                }
            };
            string? startupServerUrlWarning = null;
            // 后台续期/迁移的持久化失败也必须可见（不只启动时检查一次）。
            authService.TokenSaveFailed += status =>
            {
                var text = TokenSaveUserMessage(status);
                Logger.Warn(text);
                BootstrapLog.Write(text);
                try
                {
                    _trayIcon?.NotifyWarning(text);
                }
                catch
                {
                    // 通知失败不影响主流程；日志已落。
                }
            };
            var serverConfigured = !string.IsNullOrWhiteSpace(config.ServerUrl);
            if (serverConfigured)
            {
                if (ServerUrlPolicy.TryNormalize(
                        config.ServerUrl,
                        out var serverUrl,
                        out var serverUrlError))
                {
                    if (!string.Equals(config.ServerUrl, serverUrl, StringComparison.Ordinal))
                    {
                        config.ServerUrl = serverUrl;
                        if (!config.TrySave(out var saveError))
                        {
                            Logger.Warn($"Server URL normalization was not persisted: {saveError}");
                        }
                    }

                    apiClient.SetBaseUrl(serverUrl);
                    Logger.Info($"Server URL: {serverUrl}");
                }
                else
                {
                    // 旧版本可能持久化了远程明文 HTTP。启动不能崩溃，也不能继续用它；
                    // 回退到本机 API，并保留原配置让用户在状态页修正。
                    apiClient.SetBaseUrl(ServerUrlPolicy.LocalDevelopmentUrl);
                    startupServerUrlWarning =
                        $"{serverUrlError} 已回退到本机 API {ServerUrlPolicy.LocalDevelopmentUrl}。";
                    Logger.Warn("Stored server URL was rejected at startup: " + serverUrlError);
                    BootstrapLog.Write(startupServerUrlWarning);
                }
            }

            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            apiClient.RequestTiming += (desc, ms) =>
                Logger.Info($"[ApiTiming] {desc} took {ms}ms");

            _trayIcon = Services.GetRequiredService<TrayIcon>();
            _trayIcon.Show();
            Services.GetRequiredService<CloudNoteMaterialService>()
                .AutomaticUploadNeedsAttention += QueueAutomaticUploadAttention;
            if (startupServerUrlWarning is not null)
            {
                _trayIcon.NotifyWarning(startupServerUrlWarning);
            }
            Logger.Info("Tray icon shown");
            BootstrapLog.Write("Tray icon shown");
            StartGlobalHotKey();

            TokenRestoreResult? restoreResult = serverConfigured
                ? await authService.TryRestoreTokenDetailedAsync()
                : null;
            if (restoreResult == TokenRestoreResult.Success)
            {
                Logger.Info($"Authenticated as {authService.CurrentUsername} (token restored)");
                BootstrapLog.Write("Token restored; already authenticated");
                WarnIfTokenSaveFailed(authService, "token restore");
            }
            else if (restoreResult == TokenRestoreResult.PendingNetwork)
            {
                Logger.Info($"Saved token found for {authService.CurrentUsername}, but network unreachable at startup; daemon will refresh in background");
                BootstrapLog.Write("Token saved but network unreachable; will refresh in background");
                WarnIfTokenSaveFailed(authService, "token restore");
            }
            else if (_launchAction != AppLaunchAction.Background)
            {
                // 保存过地址不等于首启完成：只有同一目标通过过匿名版本探测，
                // 才允许直接进入登录页；否则仍从连接/重试入口开始。
                var firstRun = !serverConfigured
                    || !ServerUrlPolicy.AreSameTarget(
                        config.VerifiedServerUrl,
                        config.ServerUrl);
                Logger.Info(firstRun
                    ? "No server configured; showing first-run server setup"
                    : "No valid saved session; showing login window");
                BootstrapLog.Write(firstRun
                    ? "No server configured; showing first-run server setup"
                    : "No valid saved session; showing login window");
                var loginWindow = new LoginWindow(startAtServerPage: firstRun);
                var result = loginWindow.ShowDialog();
                if (result == true)
                {
                    Logger.Info($"Authenticated as {authService.CurrentUsername}");
                    BootstrapLog.Write("Authenticated after login");
                    WarnIfTokenSaveFailed(authService, "login");
                }
                else
                {
                    Logger.Warn("Login skipped; daemon running without API access, uploads will fail");
                    BootstrapLog.Write("Login skipped; daemon running without API access");
                }
            }

            var tracker = Services.GetRequiredService<NativeTrackerService>();
            tracker.UseExitOutbox(Path.Combine(LocalStateDirectory(), "collection-outbox"),
                () => authService.CurrentUserId);
            tracker.Log = msg => Logger.Info(msg);
            tracker.Start();
            Logger.Info("NativeTrackerService started");
            BootstrapLog.Write("NativeTrackerService started");

            var bridge = Services.GetRequiredService<BrowserBridgeService>();
            // Bridge already started inside tracker, but ensure standalone start if needed
            try { bridge.Start(); } catch { }

            EnsureKeyStatsRunning();
            BootstrapLog.Write("KeyStats ensure done");

            var keyStatsCollector = Services.GetRequiredService<KeyStatsCollectorService>();
            keyStatsCollector.Log = msg => Logger.Info(msg);
            keyStatsCollector.Start();
            Logger.Info("KeyStats collector started");

            _heartbeatTask = Task.Run(() => RunHeartbeatLoopAsync(_shutdown.Token));
            Logger.Info("Daemon heartbeat loop started");
            BootstrapLog.Write("Heartbeat loop started");
            _startupComplete = true;
            ActivateFromShell(_pendingActivation ?? _launchAction);
            _pendingActivation = null;
            DrainPendingNotificationActions();
            _ = SynchronizeNotificationInboxAsync(null, _shutdown.Token);
            _ = ResumeUploadsAsync();
        }
        catch (Exception ex)
        {
            Logger.Error("Fatal daemon startup error", ex);
            BootstrapLog.Write($"Fatal daemon startup error: {ex}");
            Shutdown();
        }
    }

    private static async Task ObserveLocalRuntimeScopeSwitchAsync(
        Task<AccountSwitchResult> switchTask)
    {
        try
        {
            await switchTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Local runtime session scope switch failed: {ex.GetType().Name}");
        }
    }

    internal static void ShowNotesWindow()
    {
        if (Current is not App { _exitPreparing: true }) ShowOrActivateNotesWindow();
    }

    internal static Task OpenUploadHistoryFromNotificationAsync()
    {
        if (Current is not App app) return Task.CompletedTask;
        return app.Dispatcher.InvokeAsync(() =>
        {
            if (app._exitPreparing) return Task.CompletedTask;
            return ShowOrActivateNotesWindow().OpenUploadHistoryFromNotificationAsync();
        }).Task.Unwrap();
    }

    private void QueueAutomaticUploadAttention(LocalNoteCloudBinding binding)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => QueueAutomaticUploadAttention(binding)));
            return;
        }

        if (_exitPreparing) return;
        var account = Services.GetRequiredService<CloudNoteMaterialService>().CurrentAccountScope;
        if (account is null
            || !string.Equals(account.ServerUrl, binding.ServerUrl, StringComparison.Ordinal)
            || !string.Equals(account.AccountId, binding.AccountId, StringComparison.Ordinal))
        {
            return;
        }
        if (_pendingUploadAttentionScope is not null
            && _pendingUploadAttentionScope != account)
        {
            _pendingUploadAttention.Clear();
        }
        _pendingUploadAttentionScope = account;
        _pendingUploadAttention.Add((binding.NoteId, binding.LastVersionId));
        _uploadAttentionTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _uploadAttentionTimer.Stop();
        _uploadAttentionTimer.Tick -= FlushAutomaticUploadAttention;
        _uploadAttentionTimer.Tick += FlushAutomaticUploadAttention;
        _uploadAttentionTimer.Start();
    }

    private void FlushAutomaticUploadAttention(object? sender, EventArgs args)
    {
        if (_uploadAttentionTimer is null) return;
        _uploadAttentionTimer.Stop();
        _uploadAttentionTimer.Tick -= FlushAutomaticUploadAttention;
        var count = _pendingUploadAttention.Count;
        _pendingUploadAttention.Clear();
        var attentionScope = _pendingUploadAttentionScope;
        _pendingUploadAttentionScope = null;
        var currentAccount = Services.GetRequiredService<CloudNoteMaterialService>().CurrentAccountScope;
        if (count == 0 || _exitPreparing || _trayIcon is null
            || currentAccount is null || currentAccount != attentionScope
            || Windows.Cast<Window>().Any(window => window.IsVisible
                && window.WindowState != WindowState.Minimized
                && window.IsActive))
        {
            return;
        }

        var text = count == 1
            ? "有 1 项笔记自动上传需要处理。点击查看上传记录。"
            : $"有 {count} 项笔记自动上传需要处理。点击查看上传记录。";
        _trayIcon.NotifyUploadAttention(text, OpenUploadHistoryFromNotificationAsync);
    }

    internal static Task CreateNoteAsync()
        => ShowOrActivateNotesWindow().CreateNewNoteAsync();

    internal static Task OpenNoteAsync(Guid noteId)
        => ShowOrActivateNotesWindow().OpenNoteAsync(noteId);

    internal static async Task AddRecordingMarkerAsync(
        Guid noteId,
        Guid recordingId,
        long offsetSamples)
    {
        var window = ShowOrActivateNotesWindow();
        if (await window.OpenNoteAsync(noteId))
        {
            await window.BeginRecordingMarkerAsync(recordingId, offsetSamples);
        }
    }

    private static NativeNotesWindow ShowOrActivateNotesWindow()
        => WindowSummoner.ShowOrActivate(
            Current.Windows.OfType<NativeNotesWindow>(),
            () => new NativeNotesWindow());

    internal static void ShowWorkbenchWindow()
    {
        if (Current is App app)
            app.ActivateFromShell(AppLaunchAction.None);
        else
            WindowSummoner.ShowOrActivate(Current.Windows.OfType<NativeWorkbenchWindow>(), () => new NativeWorkbenchWindow());
    }

    private void ActivateFromShell(AppLaunchAction action)
    {
        if (_exitPreparing) throw new InvalidOperationException("正在保全并退出，暂不打开其他窗口。");
        if (action == AppLaunchAction.Background) return;
        if (!_startupComplete)
        {
            _pendingActivation = action;
            Windows.OfType<LoginWindow>().FirstOrDefault()?.Activate();
            return;
        }
        if (action == AppLaunchAction.OpenNotes)
        {
            ShowNotesWindow();
            return;
        }

        var scope = WorkspaceScope();
        var page = ReadWorkspacePage(scope);
        var workbench = WindowSummoner.ShowOrActivate(Windows.OfType<NativeWorkbenchWindow>(),
            () => new NativeWorkbenchWindow());
        switch (page)
        {
            case "Notes": ShowNotesWindow(); break;
            case "Calendar":
            case "Tasks":
                ShowPlannerWindow(workbench);
                Windows.OfType<NativePlannerWindow>().First(InCurrentWorkspace).PlannerTabs.SelectedIndex =
                    page == "Tasks" ? 1 : 0;
                break;
            case "Files":
                Recall(() => new NativeFilesWindow(
                    Services.GetRequiredService<AuthService>(),
                    Services.GetRequiredService<ApiClient>(),
                    Services.GetRequiredService<FileTransferQueueStore>()));
                break;
            case "RecycleBin":
                ShowRecycleBinWindow(workbench);
                break;
            case "History": Recall(() => new ComputerHistoryWindow()); break;
            case "LocationHistory":
                Recall(() => new NativeLocationHistoryWindow(
                    Services.GetRequiredService<AuthService>(), Services.GetRequiredService<ApiClient>()));
                break;
            case "Knowledge": Recall(() => new AppKnowledgeWindow()); break;
            case "Devices": Recall(() => new DeviceCenterWindow()); break;
            default: ShowTodayWindow(workbench); break;
        }

        void Recall<TWindow>(Func<TWindow> create) where TWindow : Window
            => WindowSummoner.ShowOrActivate(Windows.OfType<TWindow>(), () =>
            {
                var window = create();
                window.Owner = workbench;
                return window;
            });
    }

    private string WorkspaceScope()
    {
        var auth = Services.GetRequiredService<AuthService>();
        var scope = Pim.Client.App.Startup.CurrentLocalAsrScope(auth);
        var identity = scope is null ? "anonymous\n" + auth.ServerUrl
            : scope.ServerBaseAddress + "\n" + scope.OwnerIdentity;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    internal static bool InCurrentWorkspace(Window window)
        => Current is not App app || !app._workspaceScopes.TryGetValue(window, out var scope)
            || string.Equals(scope, app.WorkspaceScope(), StringComparison.Ordinal);

    private static string? BusinessPage(Window window) => window switch
    {
        NativeTodayWindow => "Today",
        NativePlannerWindow planner => planner.PlannerTabs.SelectedIndex == 1 ? "Tasks" : "Calendar",
        NativeNotesWindow => "Notes",
        NativeFilesWindow => "Files",
        NativeRecycleBinWindow => "RecycleBin",
        ComputerHistoryWindow => "History",
        NativeLocationHistoryWindow => "LocationHistory",
        AppKnowledgeWindow => "Knowledge",
        DeviceCenterWindow => "Devices",
        _ => null,
    };

    internal IEnumerable<Window> WorkspacePages(NativeWorkbenchWindow workbench)
        => Windows.Cast<Window>().Where(window => (window.Owner == workbench
            || (window.Owner is null && BusinessPage(window) is not null
                && InCurrentWorkspace(window))) && window.IsVisible);

    private void ObserveWorkspaceWindow(object sender, RoutedEventArgs args)
    {
        if (sender is not Window window || !ReferenceEquals(window, args.OriginalSource)
            || (window is not NativeWorkbenchWindow && BusinessPage(window) is null)
            || !_workspaceScopes.TryAdd(window, WorkspaceScope()))
            return;
        window.Closed += (_, _) => _workspaceScopes.Remove(window);
        window.Activated += (_, _) => Remember();
        if (window is NativePlannerWindow planner)
            planner.PlannerTabs.SelectionChanged += (_, change) =>
            {
                if (ReferenceEquals(change.OriginalSource, planner.PlannerTabs)) Remember();
            };
        Remember();

        void Remember()
        {
            if (!_startupComplete || !window.IsActive || !_workspaceScopes.TryGetValue(window, out var scope)
                || !string.Equals(scope, WorkspaceScope(), StringComparison.Ordinal)
                || BusinessPage(window) is not { } page) return;
            if (_lastPages.TryGetValue(scope, out var previous) && previous == page) return;
            _lastPages[scope] = page;
            if (!Services.GetRequiredService<AuthService>().IsAuthenticated) return;
            var path = WorkspacePagePath(scope);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".tmp", page);
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warn($"Workspace page could not be saved: {ex.GetType().Name}");
            }
        }
    }

    private string ReadWorkspacePage(string scope)
    {
        if (_lastPages.TryGetValue(scope, out var page)) return page;
        if (Services.GetRequiredService<AuthService>().IsAuthenticated)
        {
            var path = WorkspacePagePath(scope);
            try { if (File.Exists(path)) return File.ReadAllText(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warn($"Workspace page could not be read: {ex.GetType().Name}");
            }
        }
        return "Today";
    }

    private static string LocalStateDirectory()
    {
        var root = Environment.GetEnvironmentVariable("PIM_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PIM");
        return root;
    }

    private static string WorkspacePagePath(string scope) => Path.Combine(LocalStateDirectory(), "workspace", scope + ".page");

    private async Task ResumeUploadsAsync()
    {
        try { await Services.GetRequiredService<CloudNoteMaterialService>().ResumePausedUploadsAsync(_shutdown.Token); }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception error) { Logger.Warn($"Paused uploads remain pending: {error.GetBaseException().GetType().Name}"); }
    }

    private void StartGlobalHotKey()
    {
        try
        {
            _globalHotKeyHost = new GlobalHotKeyHost(
                new Win32GlobalHotKeyRegistry(),
                GlobalHotKeyGesture.NativeNotes,
                ShowNotesWindow,
                message => _trayIcon?.NotifyWarning(message),
                message => Logger.Warn(message));
            _globalHotKeyHost.Start();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Global hotkey startup failed: {ex.Message}");
            BootstrapLog.Write($"Global hotkey startup failed: {ex}");
        }
    }

    internal static void ShowTodayWindow(Window? owner = null)
    {
        var existing = Current.Windows.OfType<NativeTodayWindow>().FirstOrDefault(InCurrentWorkspace);
        if (existing is not null)
        {
            if (owner is not null && existing.Owner is null) existing.Owner = owner;
            WindowSummoner.BringToFront(existing);
            return;
        }

        new NativeTodayWindow { Owner = owner }.Show();
    }

    internal static void ShowRecycleBinWindow(Window? owner = null)
    {
        var existing = Current.Windows.OfType<NativeRecycleBinWindow>()
            .FirstOrDefault(InCurrentWorkspace);
        var workspaceOwner = owner is NativeWorkbenchWindow
            ? owner
            : owner?.Owner as NativeWorkbenchWindow
                ?? Current.Windows.OfType<NativeWorkbenchWindow>().FirstOrDefault(InCurrentWorkspace)
                ?? owner;
        if (existing is not null)
        {
            if (workspaceOwner is not null && existing.Owner is null)
                existing.Owner = workspaceOwner;
            WindowSummoner.BringToFront(existing);
            return;
        }

        new NativeRecycleBinWindow(
            Services.GetRequiredService<AuthService>(),
            Services.GetRequiredService<ApiClient>())
        { Owner = workspaceOwner }.Show();
    }

    internal static void ShowPlannerWindow(Window? owner = null)
    {
        var existing = Current.Windows.OfType<NativePlannerWindow>().FirstOrDefault(InCurrentWorkspace);
        if (existing is not null)
        {
            if (owner is not null && existing.Owner is null) existing.Owner = owner;
            WindowSummoner.BringToFront(existing);
            return;
        }

        new NativePlannerWindow { Owner = owner }.Show();
    }

    private async Task RunHeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            await ReportHeartbeatOnceAsync(ct);
            await SynchronizeNotificationInboxAsync(null, ct);

            while (await _heartbeatTimer.WaitForNextTickAsync(ct))
            {
                await ReportHeartbeatOnceAsync(ct);
                await SynchronizeNotificationInboxAsync(null, ct);
                if (_startupComplete) _ = ResumeUploadsAsync();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void AttachNotificationHosts()
    {
        var toastHost = Services.GetRequiredService<INotificationToastHost>();
        toastHost.Activated += QueueNotificationAction;
        toastHost.UserDismissed += QueueNotificationAction;
        Services.GetRequiredService<WindowsWnsChannelHost>().PushReceived += OnNotificationPushReceived;
    }

    private void QueueNotificationAction(NotificationToastAction action)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => QueueNotificationAction(action)));
            return;
        }

        if (!_startupComplete)
        {
            _pendingNotificationActions.Enqueue(action);
            return;
        }

        _ = ProcessNotificationActionAsync(action);
    }

    private void DrainPendingNotificationActions()
    {
        while (_pendingNotificationActions.TryDequeue(out var action))
        {
            _ = ProcessNotificationActionAsync(action);
        }
    }

    private void OnNotificationPushReceived(NotificationPushWake wake)
    {
        if (!string.Equals(wake.DeviceId, Environment.MachineName, StringComparison.Ordinal))
        {
            return;
        }

        _ = SynchronizeNotificationInboxAsync(wake, _shutdown.Token);
    }

    internal async Task SynchronizeNotificationInboxAsync(
        NotificationPushWake? wake,
        CancellationToken ct)
    {
        try
        {
            await _notificationLifecycleGate.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }

        try
        {
            var auth = Services.GetRequiredService<AuthService>();
            var accountId = auth.CurrentUserId;
            if (!auth.IsAuthenticated || string.IsNullOrWhiteSpace(accountId))
            {
                return;
            }

            var consumer = Services.GetRequiredService<NotificationInboxConsumer>();
            var wnsHost = Services.GetRequiredService<WindowsWnsChannelHost>();
            var result = await consumer.SynchronizeAsync(
                auth.ServerUrl,
                accountId,
                Environment.MachineName,
                wnsHost.GetChannelAsync,
                wake,
                ct);
            if (wake is not null && result.ToastHandoffsAccepted > 0)
            {
                Logger.Info("WNS wake reconciled with the authenticated notification inbox");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Logger.Warn($"Notification inbox synchronization failed: {exception.GetType().Name}");
        }
        finally
        {
            _notificationLifecycleGate.Release();
        }
    }

    internal async Task<bool> ChangeServerUrlWithNotificationRevokeAsync(string serverUrl)
    {
        await _notificationLifecycleGate.WaitAsync();
        try
        {
            var subscriptionRevoked = await TryRevokeNotificationSubscriptionAsync();
            Services.GetRequiredService<AuthService>().ServerUrl = serverUrl;
            return subscriptionRevoked;
        }
        finally
        {
            _notificationLifecycleGate.Release();
        }
    }

    internal async Task<bool> LogoutWithNotificationRevokeAsync()
    {
        await _notificationLifecycleGate.WaitAsync();
        try
        {
            var subscriptionRevoked = await TryRevokeNotificationSubscriptionAsync();
            Services.GetRequiredService<AuthService>().Logout();
            return subscriptionRevoked;
        }
        finally
        {
            _notificationLifecycleGate.Release();
        }
    }

    private async Task<bool> TryRevokeNotificationSubscriptionAsync()
    {
        var auth = Services.GetRequiredService<AuthService>();
        var accountId = auth.CurrentUserId;
        if (!auth.IsAuthenticated || string.IsNullOrWhiteSpace(accountId))
        {
            return true;
        }

        try
        {
            await Services.GetRequiredService<NotificationInboxConsumer>()
                .RevokeDeviceSubscriptionAsync(
                    auth.ServerUrl,
                    accountId,
                    Environment.MachineName);
            return true;
        }
        catch (Exception exception)
        {
            Logger.Warn($"Windows notification subscription revoke failed: {exception.GetType().Name}");
            return false;
        }
    }

    private async Task ProcessNotificationActionAsync(NotificationToastAction action)
    {
        var lifecycleGateEntered = false;
        try
        {
            await _notificationLifecycleGate.WaitAsync(_shutdown.Token);
            lifecycleGateEntered = true;
            var auth = Services.GetRequiredService<AuthService>();
            var accountId = auth.CurrentUserId;
            if (!auth.IsAuthenticated || string.IsNullOrWhiteSpace(accountId))
            {
                return;
            }

            var currentScope = NotificationInboxConsumer.CreateScopeId(
                auth.ServerUrl, accountId, Environment.MachineName);
            if (!string.Equals(action.ScopeId, currentScope, StringComparison.Ordinal))
            {
                return;
            }

            var consumer = Services.GetRequiredService<NotificationInboxConsumer>();
            await consumer.RecordActionAsync(
                action.ScopeId, action.NotificationId, action.Kind, _shutdown.Token);

            if (action.Kind == NotificationReceiptKind.Clicked
                && Services.GetRequiredService<NotificationDetailTargetRouter>()
                    .TryResolve(auth.ServerUrl, action.DetailUrl, out var target)
                && target is not null)
            {
                Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true });
            }

            _ = SynchronizeNotificationInboxAsync(null, _shutdown.Token);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Logger.Warn($"Notification action could not be completed: {exception.GetType().Name}");
        }
        finally
        {
            if (lifecycleGateEntered)
            {
                _notificationLifecycleGate.Release();
            }
        }
    }

    /// <summary>
    /// 本机 keystats 健康探测给出的状态串（内部模型，取值由 <c>KeyStatsHealthProbe</c> 产出）→ 契约枚举。
    /// 契约枚举（<see cref="DaemonSourceState"/>）里没有的取值一律按 Unknown 处理：
    /// 上报链路上**不允许**凭空造一个契约里没有的状态串。
    /// </summary>
    private static DaemonSourceState ToDaemonSourceState(string? state) => state switch
    {
        "Available" => DaemonSourceState.Available,
        "Unavailable" => DaemonSourceState.Unavailable,
        "Paused" => DaemonSourceState.Paused,
        _ => DaemonSourceState.Unknown,
    };

    private static async Task ReportHeartbeatOnceAsync(CancellationToken ct)
    {
        var app = (App)Current;
        await app._reportSemaphore.WaitAsync(ct);
        try
        {
            var reporter = Services.GetRequiredService<DaemonHeartbeatReporter>();
            var config = DaemonConfig.Load();
            var tracker = Services.GetService<NativeTrackerService>();
            var ks = Services.GetRequiredService<KeyStatsCollectorService>();

            var trackerState = tracker is null ? DaemonSourceState.Unknown
                : tracker.LastError is null && tracker.EventsUploaded > 0 ? DaemonSourceState.Available
                : tracker.LastError is null ? DaemonSourceState.Unknown : DaemonSourceState.Unavailable;
            var ksHealth = ks.LastHealth;
            var ksState = ToDaemonSourceState(ksHealth?.DaemonSourceState);

            var authService = Services.GetRequiredService<AuthService>();
            if (!authService.IsAuthenticated && authService.HasSavedToken)
            {
                try
                {
                    if (await authService.RefreshAsync())
                    {
                        Logger.Info($"Authenticated as {authService.CurrentUsername} (token refreshed in heartbeat loop)");
                    }
                }
                catch
                {
                }
            }

            var lastSuccess = MaxTime(tracker?.EventsUploaded > 0 ? DateTime.UtcNow : null, ks.LastUploadTime?.ToUniversalTime());
            var lastSuccessUtc = lastSuccess is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc), TimeSpan.Zero) : (DateTimeOffset?)null;
            var lastError = tracker?.LastError ?? ks.LastUploadError;
            var version = typeof(App).Assembly
                .GetCustomAttributes(false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion ?? "0.0.0(unknown)";

            var heartbeat = DaemonHeartbeatReporter.BuildHeartbeat(
                Environment.MachineName,
                version,
                config.ServerUrl,
                lastSuccessUtc,
                DateTimeOffset.UtcNow,
                lastError,
                tracker is null ? 0 : 0,
                trackerState,
                ksState,
                new
                {
                    keyStatsDetailState = ksHealth?.DetailState.ToString(),
                    keyStatsProcessCount = ksHealth?.ProcessCount,
                    keyStatsSkipReason = ks.LastSkipReason,
                    trackerPollCount = tracker?.PollCount ?? 0,
                    trackerSessionsCreated = tracker?.SessionsCreated ?? 0,
                    trackerEventsUploaded = tracker?.EventsUploaded ?? 0,
                    trackerHookActive = tracker?.HookActive ?? false,
                    trackerBrowserConnected = tracker?.BrowserConnected ?? false
                });
            // 端点心跳（工单 06 / G1）：端点页此前恒为空，是因为没有任何客户端调过这个接口。
            // 复用本循环（2 分钟一拍）、同一 ApiClient/令牌、同一 deviceId（Environment.MachineName）。
            var endpointReporter = Services.GetRequiredService<EndpointHeartbeatReporter>();
            var uploadSignals = new EndpointUploadSignals(
                // 窗口轨迹与站点事件是**两条独立**的上传链路，任一条失败都必须体现出来；
                // KeyStats 在"本轮按策略跳过"时也会往 LastUploadError 写说明文案（例如 stale-zero），
                // 那是正常节流 —— 用采集器自己记账的 LastUploadOutcome 区分，而不是用可能过期的 health 反推。
                TrackerLastError: tracker?.LastError,
                TrackerEventsUploaded: tracker?.EventsUploaded ?? 0,
                SiteLastError: tracker?.SiteLastError,
                SiteEventsUploaded: tracker?.SiteEventsUploaded ?? 0,
                KeyStatsLastUploadError: ks.LastUploadError,
                KeyStatsLastUploadTime: ks.LastUploadTime,
                KeyStatsLastUploadOutcome: ks.LastUploadOutcome);
            var endpointSnapshot = EndpointHeartbeatReporter.ForLocalMachine(
                version,
                uploadSignals,
                tracker?.PendingUploadCount);

            // 两条通道**互相隔离**：守护进程心跳 401/500 抛出的异常绝不能把端点心跳一起跳过
            // （本工单的原始故障形态就是"接口早就存在，但生产路径走不到"）。
            var tick = await HeartbeatTickRunner.RunAsync(
                tickCt => reporter.ReportAsync(heartbeat, tickCt),
                tickCt => endpointReporter.ReportAsync(endpointSnapshot, tickCt),
                ct);

            if (tick.DaemonHeartbeatSucceeded)
            {
                Logger.Info("Daemon heartbeat reported");
            }
            else
            {
                Logger.Warn($"Daemon heartbeat failed: {tick.DaemonHeartbeatError}");
            }

            if (tick.EndpointHeartbeatError is not null)
            {
                Logger.Warn($"Endpoint heartbeat unexpected error: {tick.EndpointHeartbeatError}");
            }
            else if (!tick.EndpointHeartbeatSucceeded)
            {
                Logger.Warn(
                    $"Endpoint heartbeat failed (consecutive {endpointReporter.ConsecutiveFailures}): {endpointReporter.LastError}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Daemon heartbeat failed: {ex.Message}");
        }
        finally
        {
            app._reportSemaphore.Release();
        }
    }

    private static DateTime? MaxTime(DateTime? a, DateTime? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        return a > b ? a : b;
    }

    private void TryReportPlannedOffline(string reason, bool wait = false, DateTimeOffset? occurredAt = null)
    {
        // 置位、创建 task、保存 _plannedOfflineTask、等待逻辑全部在锁内，保证防重语义严格。
        // 调用点都在 UI 线程串行，锁内等待可接受；CTS 在 Task.Run 之前创建，生命周期从创建起 2 秒有界。
        lock (_plannedOfflineLock)
        {
            // 上一次声明若已经结束（成功或失败），本次休眠可以重新上报：
            // 防重只用于"同一次休眠里重复触发 Suspend"（在途任务仍在跑）这种情形。
            // 否则一次"被系统取消的休眠"会把标志永久留在 1，下一次休眠就再也不会声明。
            if (_plannedOfflineTask is { IsCompleted: true })
            {
                Interlocked.Exchange(ref _plannedOfflineSent, 0);
                _plannedOfflineTask = null;
            }

            if (Interlocked.Exchange(ref _plannedOfflineSent, 1) == 1)
            {
                // 已在途：等待既有上报，不重发。
                if (wait && _plannedOfflineTask is not null)
                {
                    try
                    {
                        _plannedOfflineTask.Wait(TimeSpan.FromSeconds(3));
                    }
                    catch (AggregateException)
                    {
                        // 任务内部已 catch，等待超时/异常不抛出。
                    }
                }

                return;
            }

            var reporter = Services?.GetService<PlannedOfflineReporter>();
            if (reporter is null)
            {
                return;
            }

            var declaredAt = occurredAt ?? DateTimeOffset.UtcNow;
            var request = PlannedOfflineReporter.BuildRequest(Environment.MachineName, reason, declaredAt);
            // 记下本次声明的时刻与原因：唤醒后若发现它没送达，用**同一个时刻**补发（见 Resume 分支）。
            _plannedOfflineReason = reason;
            _plannedOfflineOccurredAt = declaredAt;
            Volatile.Write(ref _plannedOfflineDelivered, 0);

            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var task = Task.Run(async () =>
            {
                try
                {
                    await _reportSemaphore.WaitAsync(cts.Token);
                    try
                    {
                        await reporter.ReportAsync(request, cts.Token);
                        Volatile.Write(ref _plannedOfflineDelivered, 1);
                        Logger.Info($"Planned offline reported ({reason})");
                    }
                    finally
                    {
                        _reportSemaphore.Release();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Planned offline report failed ({reason}): {ex.Message}");
                }
                finally
                {
                    cts.Dispose();
                }
            });

            _plannedOfflineTask = task;

            if (wait)
            {
                try
                {
                    task.Wait(TimeSpan.FromSeconds(3));
                }
                catch (AggregateException)
                {
                    // 任务内部已 catch，等待超时/异常不抛出。
                }
            }
        }
    }

    /// <summary>
    /// 令牌持久化失败必须可见：登录/恢复的成功状态只代表认证成功，
    /// 「token 未加密/未落盘」不得被静默吞掉。消息不含 token/JSON 内容。
    /// </summary>
    private void WarnIfTokenSaveFailed(AuthService authService, string phase)
    {
        // NotAttempted = 本次没有写文件诉求（如正常加载已加密的 token），不是失败。
        if (authService.LastSaveStatus is TokenSaveStatus.SavedEncrypted
            or TokenSaveStatus.SavedPlaintext
            or TokenSaveStatus.NotAttempted)
        {
            return;
        }

        var text = $"登录凭据保存失败（{phase}）：{TokenSaveUserMessage(authService.LastSaveStatus)}";
        Logger.Warn(text);
        BootstrapLog.Write(text);
        try
        {
            _trayIcon?.NotifyWarning(text);
        }
        catch
        {
            // 通知失败不影响主流程；日志已落。
        }
    }

    private static string TokenSaveUserMessage(TokenSaveStatus status) => status switch
    {
        TokenSaveStatus.EncryptionFailed => "Windows 加密失败，已拒绝写入明文凭据；本次登录可能无法在重启后恢复",
        TokenSaveStatus.Failed => "凭据文件写入失败，已保留现有文件；本次登录可能无法在重启后恢复",
        _ => "凭据持久化失败",
    };

    internal Task PrepareExplicitExitAsync()
        => PrepareExplicitExitCoreAsync(null);

    internal Task PrepareExplicitExitAsync(ExitRecordingConfirmation confirmation)
        => PrepareExplicitExitCoreAsync(confirmation);

    private async Task PrepareExplicitExitCoreAsync(
        ExitRecordingConfirmation? confirmation)
    {
        Dispatcher.VerifyAccess();
        if (!_startupComplete || _exitPreparing)
            throw new InvalidOperationException("启动或退出仍在进行，请稍后重试。");
        var recording = Services.GetRequiredService<WindowsRecordingService>();
        var original = recording.CurrentState;
        if (original is { IsRecording: true, NoteId: { } note, RecordingId: { } session })
            _exitRecording ??= (note, session);

        var windows = Windows.Cast<Window>().ToArray();
        var enabled = windows.Where(window => window.IsEnabled).ToArray();
        _exitPreparing = true;
        var uploads = Services.GetRequiredService<CloudNoteMaterialService>();
        uploads.PreventNewUploadsForExit();
        var step = "本机输入";
        Window? pendingWindow = null;
        try
        {
            foreach (var window in enabled)
                window.SetCurrentValue(UIElement.IsEnabledProperty, false);
            foreach (var window in windows)
            {
                pendingWindow = window;
                switch (window)
                {
                    case NativeNotesWindow notes:
                        using (var draftTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                            await notes.PrepareDraftForExitAsync(draftTimeout.Token);
                        break;
                    case NativePlannerWindow planner when planner.TaskTitleBox.Text.Length != 0
                        || planner.EventTitleBox.Text.Length != 0 || planner.EventLocationBox.Text.Length != 0
                        || planner.EventDescriptionBox.Text.Length != 0:
                    case NativeTodayWindow today when today.TaskTitleBox.Text.Length != 0:
                        throw new InvalidOperationException("本页有未提交的任务或日程，请先在原页保存或清除。");
                }
            }
            pendingWindow = null;
            step = "录音封口";
            await SealRecordingForExitAsync(recording, confirmation);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            step = "固定版本上传";
            foreach (var notes in windows.OfType<NativeNotesWindow>())
            {
                pendingWindow = notes;
                await notes.PrepareUploadsForExitAsync(timeout.Token);
            }
            await uploads.PrepareUploadsForExitAsync(timeout.Token);
            pendingWindow = null;
            step = "窗口采集与浏览器监听";
            if (!_trackerStopped)
            {
                await Services.GetRequiredService<NativeTrackerService>().StopForExitAsync(timeout.Token);
                _trackerStopped = true;
            }
            step = "键鼠统计采集";
            if (!_collectorStopped)
            {
                await Services.GetRequiredService<KeyStatsCollectorService>().StopForExitAsync(timeout.Token);
                _collectorStopped = true;
            }
            step = "本实例辅助进程";
            await Services.GetRequiredService<KeyStatsProcessManager>().StopOwnedForExitAsync(timeout.Token);
            step = "守护程序心跳";
            _shutdown.Cancel();
            if (_heartbeatTask is not null) await _heartbeatTask.WaitAsync(timeout.Token);
            RequireConfirmedRecordingUnchanged(recording, confirmation);
            _exitPrepared = true;
        }
        catch (Exception error)
        {
            foreach (var window in enabled)
                window.SetCurrentValue(UIElement.IsEnabledProperty, true);
            _exitPreparing = false;
            uploads.AllowUploadsAfterExitFailure();
            if (pendingWindow is not null && Windows.Cast<Window>().Contains(pendingWindow)
                && InCurrentWorkspace(pendingWindow))
                WindowSummoner.BringToFront(pendingWindow);
            if (error is ExitRecordingConfirmationRequiredException required)
                throw required;
            var detail = error is OperationCanceledException ? "等待实际回执超时" : error.Message;
            throw new InvalidOperationException($"{step}：{detail}", error);
        }
    }

    private async Task SealRecordingForExitAsync(
        WindowsRecordingService recording,
        ExitRecordingConfirmation? confirmation)
    {
        var state = recording.CurrentState;
        RequireConfirmedRecordingUnchanged(recording, confirmation);
        if (state.IsRecording && state.NoteId is { } noteId && state.RecordingId is { } recordingId)
        {
            if (_exitRecording is not { } current
                || current.Note != noteId
                || current.Recording != recordingId)
            {
                _exitRecording = (noteId, recordingId);
                _exitRecordingSealedRecordingId = null;
            }
        }

        if (_exitRecording is not { } identity)
            return;

        if (_exitRecordingSealedRecordingId == identity.Recording)
            return;

        if (!recording.IsRecording)
        {
            var note = await Services.GetRequiredService<LocalNoteStore>().LoadAsync(
                identity.Note,
                CancellationToken.None);
            var hasRecording = note.Materials.Any(
                material => material.RecordingId == identity.Recording && material.Length > 0);
            if (!hasRecording && state.Phase != WindowsRecordingPhase.Completed)
            {
                throw new IOException(
                    "原录音尚无可核验的 Ogg/Opus 封口回执；已保留原会话，未强制停止。");
            }

            _exitRecordingSealedRecordingId = identity.Recording;
            return;
        }

        var result = await recording.StopAsync();
        state = recording.CurrentState;
        if (result is { } stopped)
        {
            if (stopped.NoteId != identity.Note || stopped.RecordingId != identity.Recording)
            {
                throw new IOException(
                    "原录音封口回执身份不符；已保留原会话，未强制停止。");
            }
        }
        else
        {
            var note = await Services.GetRequiredService<LocalNoteStore>().LoadAsync(
                identity.Note,
                CancellationToken.None);
            var hasRecording = note.Materials.Any(
                material => material.RecordingId == identity.Recording && material.Length > 0);
            if (!hasRecording && state.Phase != WindowsRecordingPhase.Completed)
            {
                throw new IOException(
                    "原录音封口尚未取得可核验回执；已保留原会话，未强制停止。");
            }
        }

        _exitRecordingSealedRecordingId = identity.Recording;
    }

    private static void RequireConfirmedRecordingUnchanged(
        WindowsRecordingService recording,
        ExitRecordingConfirmation? confirmation)
    {
        if (confirmation is not { } confirmed)
            return;

        var state = recording.CurrentState;
        if (state is { IsRecording: true, RecordingId: { } current }
            && current != confirmed.RecordingId)
        {
            throw new ExitRecordingConfirmationRequiredException(current);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            // 先停心跳并等待在途心跳结束（避免在途心跳清掉 planned 标记），再上报；Cancel 幂等，多次调用安全。
            StopHeartbeatLoopAndWait();
            TryReportPlannedOffline("exit", wait: true);
            if (!_exitPrepared)
            {
                try { Services.GetService<NativeTrackerService>()?.Stop(); } catch { }
                try { Services.GetService<BrowserBridgeService>()?.Stop(); } catch { }
            }
            try
            {
                Task.Run(async () => await Services.GetRequiredService<WindowsRecordingService>().DisposeAsync())
                    .Wait(TimeSpan.FromSeconds(10));
            }
            catch
            {
            }
            _heartbeatTimer.Dispose();
            try { Services.GetRequiredService<WindowsWnsChannelHost>().Dispose(); } catch { }
            _heartbeatTask?.ContinueWith(
                task => Logger.Warn($"Daemon heartbeat loop faulted: {task.Exception?.GetBaseException().Message ?? "unknown error"}"),
                TaskContinuationOptions.OnlyOnFaulted);
            _shutdown.Dispose();
            try
            {
                _globalHotKeyHost?.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Global hotkey disposal failed: {ex.Message}");
            }
            _appearanceTheme?.Dispose();
            _trayIcon?.Dispose();
        }
        finally
        {
            // 即便上面清理抛错，也必须保证退出埋点与 base.OnExit 必然执行
            Logger.Info("Daemon exiting");
            BootstrapLog.Write($"Daemon exiting (ExitCode={e.ApplicationExitCode})");
            Logger.Shutdown();
            base.OnExit(e);
        }
    }

    private void StopHeartbeatLoopAndWait()
    {
        _shutdown.Cancel();
        if (_heartbeatTask is { } hb)
        {
            try
            {
                hb.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // 心跳循环内部已处理。
            }
        }
    }

    /// <summary>
    /// 确保 KeyStats 作为子进程运行（继承守护程序 HIGHEST 权限），替代旧的独立计划任务模式。
    /// </summary>
    private static void EnsureKeyStatsRunning()
    {
        try
        {
            var manager = Services.GetRequiredService<KeyStatsProcessManager>();
            var exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, KeyStatsProcessManager.ExeFileName);
            if (!File.Exists(exe))
            {
                Logger.Warn($"KeyStats.exe not found at {exe}");
                return;
            }

            var sessionId = Process.GetCurrentProcess().SessionId;
            var processes = manager.ListProcesses(sessionId);
            var plan = KeyStatsProcessManager.BuildConvergencePlan(processes, sessionId);
            var stopResults = manager.StopProcesses(plan.ProcessIdsToStop);
            if (plan.ProcessIdsToStop.Count > 0)
            {
                Logger.Info($"KeyStats ensure-running stopped {plan.ProcessIdsToStop.Count} extra process(es)");
            }

            if (plan.ShouldStart)
            {
                try
                {
                    // 直接作为子进程拉起，继承父进程 HIGHEST 权限，无需独立计划任务
                    manager.StartInCurrentSession(exe);
                    Logger.Info("KeyStats ensure-running started as child process (inherited HIGHEST)");
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Failed to start KeyStats as child process: {ex.Message}");
                    throw;
                }
            }
            else if (plan.KeepProcessId is int keepPid)
            {
                Logger.Info($"KeyStats ensure-running kept process {keepPid}");
            }
            else
            {
                Logger.Info("KeyStats ensure-running completed with no keep process");
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to ensure KeyStats is running", ex);
        }
    }
}
