using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.Core;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Models;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.LocalRuntime;

namespace Pim.Client.App;

public partial class StatusWindow : Window
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private const int NotificationHistoryPageSize = 100;
    private readonly ApiClient _apiClient;
    private readonly AuthService _authService;
    private readonly NativeTrackerService? _tracker;
    private readonly BrowserBridgeService? _bridge;
    private readonly KeyStatsCollectorService _keyStatsCollector;
    private readonly KeyStatsProcessManager _processManager;
    private readonly KeyStatsOneClickFixService _fixService;
    private readonly EndpointHeartbeatReporter? _endpointHeartbeat;
    private readonly ModelInstallStore _modelInstallStore;
    private readonly RuntimeInstallStore _runtimeInstallStore;
    private readonly INotificationInboxApi _notificationApi;
    private readonly NotificationInboxConsumer _notificationInboxConsumer;
    private readonly INotificationToastHost _notificationToastHost;
    private readonly NotificationDetailTargetRouter _notificationDetailTargetRouter;
    private readonly Action<Uri> _openNotificationDetail;
    private readonly ObservableCollection<NotificationHistoryEntry> _notificationHistoryEntries = [];
    private readonly HashSet<string> _notificationHistoryIds = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _notificationHistoryGate = new(1, 1);
    private string? _notificationHistoryScopeId;
    private long? _notificationHistoryBefore;
    private bool _notificationHistoryHasMore;
    private bool _notificationHistoryIsLoading;
    private bool _notificationHistoryLoadMoreFailed;
    private bool _notificationHistoryClosed;

    private string _lastDiagnosticsReport = string.Empty;
    private string _trackerState = "Unknown";
    private string _ksState = "Unknown";
    private string? _ksSkipReason;
    private bool _apiOk;
    private bool _suppressAutoStartToggle;
    private bool _suppressAppearanceChange;
    private bool _suppressNotificationPreferenceChanges;
    private readonly AppearanceThemeService? _appearanceTheme;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public StatusWindow() : this(null)
    {
    }

    internal StatusWindow(Action<Uri>? openNotificationDetail)
    {
        InitializeComponent();
        ShowSettingsPage(null);
        _openNotificationDetail = openNotificationDetail ?? OpenNotificationDetailInShell;
        NotificationHistoryItems.ItemsSource = _notificationHistoryEntries;

        _apiClient = App.Services.GetRequiredService<ApiClient>();
        _authService = App.Services.GetRequiredService<AuthService>();
        _tracker = App.Services.GetService<NativeTrackerService>();
        _bridge = App.Services.GetService<BrowserBridgeService>();
        _keyStatsCollector = App.Services.GetRequiredService<KeyStatsCollectorService>();
        _processManager = App.Services.GetRequiredService<KeyStatsProcessManager>();
        _fixService = new KeyStatsOneClickFixService(_processManager, new KeyStatsLocalStatsClient());
        _endpointHeartbeat = App.Services.GetService<EndpointHeartbeatReporter>();
        _modelInstallStore = App.Services.GetRequiredService<ModelInstallStore>();
        _runtimeInstallStore = App.Services.GetRequiredService<RuntimeInstallStore>();
        _notificationApi = App.Services.GetRequiredService<INotificationInboxApi>();
        _notificationInboxConsumer = App.Services.GetRequiredService<NotificationInboxConsumer>();
        _notificationToastHost = App.Services.GetRequiredService<INotificationToastHost>();
        _notificationDetailTargetRouter = App.Services.GetRequiredService<NotificationDetailTargetRouter>();
        InitializeLocalAsrBacklog();
        _authService.SessionChanged += OnAuthSessionChanged;
        Closed += (_, _) =>
        {
            _notificationHistoryClosed = true;
            _authService.SessionChanged -= OnAuthSessionChanged;
        };

        var configLoaded = DaemonConfig.TryLoad(out var config, out var configLoadError);
        if (!configLoaded)
        {
            SettingsLoadStatusText.Text =
                $"读取本机设置失败（{configLoadError}），当前显示安全默认值。请修复配置后重新打开设置。";
            SettingsLoadStatusText.Visibility = Visibility.Visible;
            Pim.Client.App.Services.Logger.Warn(
                $"Daemon settings load failed ({configLoadError})");
        }

        ServerUrlBox.Text = ServerUrlPolicy.TryNormalize(config.ServerUrl, out var normalized, out _)
            ? normalized
            : string.IsNullOrWhiteSpace(config.ServerUrl)
                ? ClientDefaults.DefaultServerUrl
                : config.ServerUrl;
        _suppressAutoStartToggle = true;
        try
        {
            AutoStartCheckBox.IsChecked = config.AutoStart;
        }
        finally
        {
            _suppressAutoStartToggle = false;
        }
        _appearanceTheme = App.AppearanceTheme;
        InitializeAppearanceControls();
        OnLocalModelsRefresh(this, new RoutedEventArgs());
        _ = RefreshNotificationPreferencesAsync();
        _ = RefreshNotificationHistoryAsync(reset: true);
        RefreshAll();
    }

    private void InitializeAppearanceControls()
    {
        _suppressAppearanceChange = true;
        try
        {
            AppearanceComboBox.SelectedValue = AppearancePreferenceValues.ToStorageValue(
                _appearanceTheme?.Preference ?? AppearancePreference.System);
        }
        finally
        {
            _suppressAppearanceChange = false;
        }

        if (_appearanceTheme is null)
        {
            AppearanceEffectiveText.Text = "当前生效：浅色";
            AppearanceStatusText.Text = "外观服务尚未初始化，请重新打开状态中心。";
            return;
        }

        _appearanceTheme.Changed += OnAppearanceThemeChanged;
        UpdateAppearanceLabels();
    }

    private void OnAppearanceThemeChanged(
        object? sender,
        AppearanceThemeChangedEventArgs args)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnAppearanceThemeChanged(sender, args));
            return;
        }

        UpdateAppearanceLabels();
    }

    private void UpdateAppearanceLabels()
    {
        if (_appearanceTheme is null)
        {
            return;
        }

        AppearanceEffectiveText.Text =
            $"当前生效：{AppearancePreferenceValues.ToDisplayName(_appearanceTheme.EffectiveMode)}";
    }

    private void OnAppearanceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressAppearanceChange)
        {
            return;
        }

        SaveAppearanceSelection();
    }

    private void OnRetryAppearanceSave(object sender, RoutedEventArgs e)
        => SaveAppearanceSelection();

    private void SaveAppearanceSelection()
    {
        if (_appearanceTheme is null
            || AppearanceComboBox.SelectedValue is not string storageValue)
        {
            return;
        }

        var preference = AppearancePreferenceValues.Parse(storageValue);
        var result = _appearanceTheme.TrySetPreference(preference);
        AppearanceRetryButton.Visibility = result.Saved
            ? Visibility.Collapsed
            : Visibility.Visible;
        var displayName = AppearancePreferenceValues.ToDisplayName(preference);
        AppearanceStatusText.Text = result.Saved
            ? $"外观已设为{displayName}。"
            : $"外观已设为{displayName}，但偏好保存失败：{result.Error}。请重试保存。";
        UpdateAppearanceLabels();
    }

    private void OnAuthSessionChanged()
    {
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (!IsLoaded)
            {
                return;
            }

            try
            {
                await SyncLocalAsrBacklogScopeAsync();
                await RefreshNotificationPreferencesAsync();
                await RefreshNotificationHistoryAsync(reset: true);
                RefreshAll();
            }
            catch (Exception ex)
            {
                Pim.Client.App.Services.Logger.Warn(
                    $"Status window session refresh failed: {ex.GetType().Name}");
            }
        }));
    }

    private void OnSettingsNavigationChanged(object sender, SelectionChangedEventArgs e)
        => ShowSettingsPage(SettingsNavigationList.SelectedValue as string);

    private void OnOpenSettingsSection(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string section })
        {
            SettingsNavigationList.SelectedValue = section;
            ShowSettingsPage(section);
        }
    }

    private void OnSettingsBack(object sender, RoutedEventArgs e)
    {
        SettingsNavigationList.SelectedIndex = -1;
        ShowSettingsPage(null);
    }

    private void ShowSettingsPage(string? section)
    {
        var isHome = string.IsNullOrWhiteSpace(section);
        SettingsHomePanel.Visibility = isHome ? Visibility.Visible : Visibility.Collapsed;
        SettingsAccountPanel.Visibility = section == "Account" ? Visibility.Visible : Visibility.Collapsed;
        SettingsAppearancePanel.Visibility = section == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
        SettingsMaintenancePanel.Visibility = section == "Maintenance" ? Visibility.Visible : Visibility.Collapsed;
        SettingsBackButton.Visibility = isHome ? Visibility.Collapsed : Visibility.Visible;
        SettingsPageTitle.Text = section switch
        {
            "Account" => "服务器与账号",
            "Appearance" => "外观",
            "Maintenance" => "启动与维护",
            _ => "设置",
        };
    }

    private void RefreshAll()
    {
        RefreshAuth();
        QueueRefreshStatus();
    }

    private void QueueRefreshStatus()
    {
        _ = RefreshStatusAsync().ContinueWith(
            task => Debug.WriteLine(task.Exception),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    private void RefreshAuth()
    {
        SettingsAccountRoleText.Text = _authService.IsAuthenticated
            ? _authService.IsAdministrator ? "账户角色：管理员" : "账户角色：普通用户"
            : "账户角色：未登录";

        if (_authService.IsAuthenticated)
        {
            var summary = $"{_authService.CurrentUsername} 已登录 · {_authService.ServerUrl}";
            AccountSummaryText.Text = summary;
            SettingsAccountSummaryText.Text = summary;
            LoginButton.Visibility = Visibility.Collapsed;
            LogoutButton.Visibility = Visibility.Visible;
        }
        else if (_authService.HasSavedToken)
        {
            var summary =
                $"暂时离线：保留上次登录 · {_authService.ServerUrl}（网络恢复后自动续期）";
            AccountSummaryText.Text = summary;
            SettingsAccountSummaryText.Text = summary;
            LoginButton.Visibility = Visibility.Visible;
            LogoutButton.Visibility = Visibility.Visible;
        }
        else
        {
            AccountSummaryText.Text = "未登录 · 上传到 PIM API 需要账户";
            SettingsAccountSummaryText.Text = AccountSummaryText.Text;
            LoginButton.Visibility = Visibility.Visible;
            LogoutButton.Visibility = Visibility.Collapsed;
        }
    }

    private async Task RefreshNotificationPreferencesAsync()
    {
        if (!_authService.IsAuthenticated || string.IsNullOrWhiteSpace(_authService.CurrentUserId))
        {
            NotificationAccountGateText.Text = "账号通知偏好：请先登录。";
            NotificationSystemPermissionText.Text = _notificationToastHost.IsPermissionGranted
                ? "Windows 系统通知权限：允许。"
                : "Windows 系统通知权限：当前不可用。";
            NotificationPreferenceStatusText.Text = "设备偏好会在登录后读取。";
            return;
        }

        try
        {
            using var operationScope = _notificationApi.BeginScope();
            var account = await _notificationApi.GetPreferencesAsync(null, CancellationToken.None);
            var device = await _notificationApi.GetPreferencesAsync(
                Environment.MachineName, CancellationToken.None);
            if (account is null || device is null)
            {
                NotificationPreferenceStatusText.Text = "通知偏好暂不可用，请稍后刷新。";
                return;
            }

            _suppressNotificationPreferenceChanges = true;
            try
            {
                NotificationAccountGateText.Text =
                    $"账号总开关：推送{EnabledLabel(account.PushEnabled)}，站内通知{EnabledLabel(account.InAppEnabled)}。";
                NotificationSystemPermissionText.Text = _notificationToastHost.IsPermissionGranted
                    ? "Windows 系统通知权限：允许。"
                    : "Windows 系统通知权限：已关闭或不可用。";
                NotificationPushEnabledCheckBox.IsChecked = device.PushEnabled;
                SetNotificationCategoryValue(NotificationSummaryReadyCheckBox, device, "notes.summary_ready");
                SetNotificationCategoryValue(
                    NotificationTranscriptionAttentionCheckBox, device, "notes.transcription_attention");
                SetNotificationCategoryValue(
                    NotificationOrganizingReviewCheckBox, device, "notes.organizing_review");
                SetNotificationCategoryValue(NotificationUploadAttentionCheckBox, device, "uploads.attention_digest");
                SetNotificationCategoryValue(NotificationCalendarReminderCheckBox, device, "calendar.reminder_due");
                NotificationPreferenceStatusText.Text = "设备偏好已同步。";
            }
            finally
            {
                _suppressNotificationPreferenceChanges = false;
            }
        }
        catch (Exception exception)
        {
            NotificationPreferenceStatusText.Text =
                $"读取通知偏好失败（{exception.GetType().Name}），请稍后刷新。";
        }
    }

    private async void OnNotificationPreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressNotificationPreferenceChanges || sender is not CheckBox checkBox)
        {
            return;
        }

        var accountId = _authService.CurrentUserId;
        if (!_authService.IsAuthenticated || string.IsNullOrWhiteSpace(accountId))
        {
            NotificationPreferenceStatusText.Text = "请先登录，再修改本设备通知偏好。";
            await RefreshNotificationPreferencesAsync();
            return;
        }

        var request = new UpdateNotificationPreferencesRequest();
        if (ReferenceEquals(checkBox, NotificationPushEnabledCheckBox))
        {
            request.PushEnabled = checkBox.IsChecked == true;
        }
        else if (checkBox.Tag is string categoryKey)
        {
            request.Categories = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [categoryKey] = checkBox.IsChecked == true,
            };
        }
        else
        {
            return;
        }

        NotificationPreferenceStatusText.Text = "正在保存本设备通知偏好…";
        try
        {
            await _notificationInboxConsumer.UpdateDevicePreferencesAsync(
                _authService.ServerUrl,
                accountId,
                Environment.MachineName,
                request);
            await RefreshNotificationPreferencesAsync();
            await SynchronizeNotificationInboxAsync();
        }
        catch (Exception exception)
        {
            NotificationPreferenceStatusText.Text =
                $"保存失败（{exception.GetType().Name}），请重试。";
            await RefreshNotificationPreferencesAsync();
        }
    }

    private static string EnabledLabel(bool enabled) => enabled ? "已开启" : "已关闭";

    private async void OnRefreshNotificationHistory(object sender, RoutedEventArgs e)
        => await RefreshNotificationHistoryAsync(reset: true);

    private async void OnLoadMoreNotificationHistory(object sender, RoutedEventArgs e)
        => await RefreshNotificationHistoryAsync(reset: false);

    private async Task RefreshNotificationHistoryAsync(bool reset)
    {
        var scopeId = CurrentNotificationHistoryScopeId();
        EnsureNotificationHistoryScope(scopeId);
        if (scopeId is null)
        {
            SetNotificationHistoryStatus("请先登录后查看通知历史。");
            UpdateNotificationHistoryButtons();
            return;
        }

        await _notificationHistoryGate.WaitAsync();
        try
        {
            if (_notificationHistoryClosed
                || !string.Equals(scopeId, CurrentNotificationHistoryScopeId(), StringComparison.Ordinal))
            {
                return;
            }

            _notificationHistoryIsLoading = true;
            SetNotificationHistoryStatus(reset ? "正在刷新通知历史…" : "正在加载更多通知…");
            UpdateNotificationHistoryButtons();

            var before = reset ? null : _notificationHistoryBefore;
            using var operationScope = _notificationApi.BeginScope();
            var response = await _notificationApi.GetInboxAsync(
                null,
                NotificationHistoryPageSize,
                before,
                CancellationToken.None);

            if (_notificationHistoryClosed
                || !string.Equals(scopeId, CurrentNotificationHistoryScopeId(), StringComparison.Ordinal))
            {
                return;
            }

            if (response is null)
            {
                throw new InvalidOperationException("通知历史响应缺少数据。");
            }

            var pageItems = response.Items ?? throw new InvalidOperationException("通知历史列表缺少数据。");
            if (reset)
            {
                _notificationHistoryEntries.Clear();
                _notificationHistoryIds.Clear();
            }

            foreach (var notification in pageItems.OrderByDescending(item => item.Cursor))
            {
                if (_notificationHistoryIds.Add(notification.Id))
                {
                    _notificationHistoryEntries.Add(CreateNotificationHistoryEntry(notification));
                }
            }

            if (pageItems.Count == 0)
            {
                _notificationHistoryHasMore = false;
            }
            else
            {
                var oldestCursor = pageItems.Min(item => item.Cursor);
                var cursorAdvanced = before is null || oldestCursor < before.Value;
                _notificationHistoryBefore = oldestCursor;
                _notificationHistoryHasMore = pageItems.Count == NotificationHistoryPageSize && cursorAdvanced;
            }

            _notificationHistoryLoadMoreFailed = false;
            SetNotificationHistoryStatus(
                _notificationHistoryEntries.Count == 0 ? "暂无通知历史。" : string.Empty);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _notificationHistoryLoadMoreFailed = !reset;
            SetNotificationHistoryStatus(reset
                ? "通知历史读取失败，请重试。"
                : "更多通知读取失败，请重试加载。");
        }
        finally
        {
            _notificationHistoryIsLoading = false;
            UpdateNotificationHistoryButtons();
            _notificationHistoryGate.Release();
        }
    }

    private NotificationHistoryEntry CreateNotificationHistoryEntry(NotificationDto notification)
    {
        var canOpenDetail = Guid.TryParse(notification.Id, out _)
            && _notificationDetailTargetRouter.TryResolve(
                _authService.ServerUrl, notification.DetailUrl, out _);
        return new NotificationHistoryEntry(notification, canOpenDetail);
    }

    private async void OnOpenNotificationHistoryItem(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: NotificationHistoryEntry entry }
            || !entry.CanOpenDetail
            || !Guid.TryParse(entry.Notification.Id, out var notificationId))
        {
            return;
        }

        var scopeId = CurrentNotificationHistoryScopeId();
        if (scopeId is null
            || !string.Equals(scopeId, _notificationHistoryScopeId, StringComparison.Ordinal)
            || !_notificationDetailTargetRouter.TryResolve(
                _authService.ServerUrl, entry.Notification.DetailUrl, out var target)
            || target is null)
        {
            SetNotificationHistoryStatus("通知详情地址无效，请刷新通知历史后重试。");
            return;
        }

        try
        {
            await _notificationInboxConsumer.RecordActionAsync(
                scopeId, notificationId, NotificationReceiptKind.Clicked);
            _openNotificationDetail(target);
            SetNotificationHistoryStatus("已打开通知详情。");
            _ = SynchronizeNotificationInboxAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SetNotificationHistoryStatus(
                $"打开通知详情失败（{exception.GetType().Name}），请重试。");
        }
    }

    private string? CurrentNotificationHistoryScopeId()
    {
        var accountId = _authService.CurrentUserId;
        return _authService.IsAuthenticated && !string.IsNullOrWhiteSpace(accountId)
            ? NotificationInboxConsumer.CreateScopeId(
                _authService.ServerUrl, accountId, Environment.MachineName)
            : null;
    }

    private void EnsureNotificationHistoryScope(string? scopeId)
    {
        if (string.Equals(scopeId, _notificationHistoryScopeId, StringComparison.Ordinal))
        {
            return;
        }

        _notificationHistoryScopeId = scopeId;
        _notificationHistoryEntries.Clear();
        _notificationHistoryIds.Clear();
        _notificationHistoryBefore = null;
        _notificationHistoryHasMore = false;
        _notificationHistoryLoadMoreFailed = false;
        SetNotificationHistoryStatus(scopeId is null
            ? "请先登录后查看通知历史。"
            : "正在读取通知历史…");
        UpdateNotificationHistoryButtons();
    }

    private void SetNotificationHistoryStatus(string message)
    {
        NotificationHistoryStatusText.Text = message;
        NotificationHistoryStatusText.Visibility = string.IsNullOrWhiteSpace(message)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void UpdateNotificationHistoryButtons()
    {
        NotificationHistoryRefreshButton.IsEnabled = !_notificationHistoryIsLoading;
        NotificationHistoryLoadMoreButton.Visibility = _notificationHistoryHasMore
            ? Visibility.Visible
            : Visibility.Collapsed;
        NotificationHistoryLoadMoreButton.IsEnabled =
            _notificationHistoryHasMore && !_notificationHistoryIsLoading;
        NotificationHistoryLoadMoreButton.Content = _notificationHistoryLoadMoreFailed
            ? "重试加载更多"
            : "加载更多";
    }

    private static void OpenNotificationDetailInShell(Uri target)
        => Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true });

    private static void SetNotificationCategoryValue(
        CheckBox checkBox,
        NotificationPreferenceDto preferences,
        string categoryKey)
    {
        checkBox.IsChecked = preferences.Categories?.TryGetValue(categoryKey, out var enabled) == true
            ? enabled
            : categoryKey switch
            {
                "notes.summary_ready" or "notes.organizing_review" => preferences.NoteDerivedCompleted,
                "notes.transcription_attention" => preferences.NoteTranscriptionCompleted,
                "calendar.reminder_due" => preferences.CalendarReminder,
                _ => false,
            };
    }

    internal sealed class NotificationHistoryEntry(NotificationDto notification, bool canOpenDetail)
    {
        public NotificationDto Notification { get; } = notification;
        public bool CanOpenDetail { get; } = canOpenDetail;
        public string Title => Notification.Title;
        public string Body => Notification.Body;
        public string ReadStatus => Notification.IsRead ? "已读" : "未读";
        public string CreatedAtLabel => Notification.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        public string AccessibleName => $"{Title}，{ReadStatus}，{CreatedAtLabel}，打开通知详情";
    }

    private async Task RefreshStatusAsync()
    {
        // Skip overlapping refreshes instead of queuing them.
        if (!await _refreshGate.WaitAsync(0)) return;
        try
        {
        var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var sessionId = Process.GetCurrentProcess().SessionId;

        var apiDiag = await BuildApiProbeAsync();
        var trackerUrl = $"http://localhost:{(_tracker is null ? 15601 : DaemonConfig.Load().Tracker.BrowserBridgePort)}/browser/ping";
        var trackerProbe = await ProbeEndpointAsync(trackerUrl);
        var processes = _processManager.ListProcesses(sessionId);
        var health = _keyStatsCollector.LastHealth;
        var lastUploadTime = _keyStatsCollector.LastUploadTime;
        var lastUploadError = _keyStatsCollector.LastUploadError;
        var lastSkipReason = _keyStatsCollector.LastSkipReason;

        // Compute state on background thread
        var bridgeConnected = _bridge?.IsConnected ?? _tracker?.BrowserConnected ?? false;
        var trackerState = trackerProbe.Ok || bridgeConnected ? "Available" : "Unavailable";
        var ksSkipReasonLocal = lastSkipReason ?? health?.SkipReason;
        var ksStateLocal = health?.DaemonSourceState ?? (processes.Count > 0 ? "Unknown" : "Unavailable");
        if (health is null && processes.Count == 0)
        {
            ksStateLocal = "Unavailable";
            ksSkipReasonLocal ??= "missing-process";
        }
        var queueCount = 0;
        var overall = StatusCenterEvaluator.Rate(
            _authService.IsAuthenticated,
            trackerState,
            ksStateLocal,
            ksSkipReasonLocal,
            queueCount);
        var suggestion = KeyStatsFixAdvisor.BuildSuggestion(health);
        var report = BuildDiagnosticsReport(
            timestamp,
            apiDiag,
            trackerProbe,
            processes,
            queueCount,
            overall);

        // Dispatch UI updates to main thread
        await Dispatcher.InvokeAsync(() =>
        {
            _apiOk = apiDiag.Ok;
            ApiConnectivityText.Text = apiDiag.Summary;
            _trackerState = trackerState;
            AwSummaryText.Text = bridgeConnected ? "Tracker 浏览器已连接" : trackerProbe.Ok ? "Tracker 桥接正常" : "Tracker 浏览器未连接";
            // 工单 06 / AC-5：站点通道拆成两条**独立事实**，不再把"入站新鲜度"与"上传结果"压进一句
            // 「站点通道」（已连接/未连接）那一句（根因见 SiteChannelStatusFormatter 的类注释）。
            var siteChannel = BuildSiteChannelStatus();
            AwDetailText.Text =
                $"URL: {trackerUrl}\n" +
                $"Status: {trackerProbe.StatusLine}\n" +
                $"Message: {trackerProbe.Message}\n" +
                $"Bridge: {(bridgeConnected ? "已连接" : "未连接")}\n" +
                $"{siteChannel.Inbound.Text}\n" +
                $"{siteChannel.Upload.Text}\n" +
                $"Polls: {_tracker?.PollCount ?? 0} Sessions: {_tracker?.SessionsCreated ?? 0} Hook: {_tracker?.HookActive}\n" +
                $"Time: {timestamp}";
            _ksSkipReason = ksSkipReasonLocal;
            _ksState = ksStateLocal;
            if (health is not null)
            {
                KeyStatsSummaryText.Text = health.SummaryZh;
                KeyStatsDetailText.Text =
                    $"DaemonSourceState: {health.DaemonSourceState}\n" +
                    $"DetailState: {health.DetailState}\n" +
                    $"ProcessCount: {health.ProcessCount}\n" +
                    $"HasForeignSession: {health.HasForeignSessionProcess}\n" +
                    $"SkipReason: {health.SkipReason ?? "none"}\n" +
                    $"CanUpload: {health.CanUpload}\n" +
                    $"Processes: {FormatProcesses(processes)}\n" +
                    $"Time: {timestamp}";
            }
            else
            {
                var liveCount = processes.Count;
                KeyStatsSummaryText.Text = liveCount == 0
                    ? "KeyStats 进程未运行（尚无健康探测结果）"
                    : $"检测到 {liveCount} 个 KeyStats 进程（尚无健康探测结果）";
                KeyStatsDetailText.Text =
                    $"DaemonSourceState: {_ksState}\n" +
                    $"ProcessCount: {liveCount}\n" +
                    $"Processes: {FormatProcesses(processes)}\n" +
                    $"SkipReason: {_ksSkipReason ?? "none"}\n" +
                    $"Time: {timestamp}";
            }
            AwQueueText.Text = _tracker is null
                ? "Tracker 未启动"
                : $"Tracker 队列: 已上传 {_tracker.EventsUploaded} 失败 {_tracker.UploadFailures} 会话 {_tracker.SessionsCreated}";
            EndpointHeartbeatText.Text = DescribeEndpointHeartbeat();
            KeyStatsUploadText.Text = FormatUploadLine("KeyStats", lastUploadTime, lastUploadError);
            KeyStatsSkipText.Text = string.IsNullOrWhiteSpace(_ksSkipReason) ? "无" : _ksSkipReason;
            var errors = new List<string>();
            if (!string.IsNullOrWhiteSpace(_tracker?.LastError))
                errors.Add($"Tracker: {_tracker.LastError}");
            if (!string.IsNullOrWhiteSpace(lastUploadError))
                errors.Add($"KeyStats: {lastUploadError}");
            LastErrorsText.Text = errors.Count == 0 ? "无" : string.Join("\n", errors);
            OverviewHealthText.Text = overall;
            OverallHealthText.Text = $"整体状态：{overall}";
            KeyStatsFixSuggestionText.Text = suggestion.MessageZh;
            RefreshBrowserConnections();
            _lastDiagnosticsReport = report;
        });
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<(bool Ok, string Summary, string StatusLine, string Message)> BuildApiProbeAsync()
    {
        try
        {
            var apiRoot = _apiClient.CurrentBaseUrl.TrimEnd('/');
            if (apiRoot.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
            {
                apiRoot = apiRoot[..^"/api/v1".Length];
            }

            var apiUrl = string.IsNullOrWhiteSpace(apiRoot)
                ? DaemonConfig.Load().ServerUrl.TrimEnd('/') + "/health"
                : apiRoot + "/health";

            var probe = await ProbeEndpointAsync(apiUrl);
            var summary = probe.Ok
                ? $"PIM API 已连接 · {apiUrl}"
                : $"PIM API 异常 · {probe.StatusLine}";
            return (probe.Ok, summary, probe.StatusLine, probe.Message);
        }
        catch (Exception ex)
        {
            return (false, "检查失败，无法生成健康检查地址", "Exception", ex.Message);
        }
    }

    private static async Task<(bool Ok, string StatusLine, string Message)> ProbeEndpointAsync(string url)
    {
        try
        {
            using var resp = await Http.GetAsync(url);
            var ok = resp.IsSuccessStatusCode;
            var statusLine = $"{(int)resp.StatusCode} {resp.StatusCode}";
            var message = resp.ReasonPhrase ?? (ok ? "ok" : "HTTP error");
            return (ok, statusLine, message);
        }
        catch (Exception ex)
        {
            return (false, "Exception", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string FormatProcesses(IReadOnlyList<Pim.Client.Core.Models.KeyStatsProcessInfo> processes)
    {
        if (processes.Count == 0) return "none";
        return string.Join(", ", processes.Select(p =>
            $"pid={p.ProcessId}/session={p.SessionId}/current={p.IsCurrentUserSession}"));
    }

    private static string FormatUploadLine(string name, DateTime? lastUploadTime, string? lastUploadError)
    {
        var lastUpload = lastUploadTime is DateTime last
            ? $"{last:yyyy-MM-dd HH:mm:ss} ({FormatAgo(last)})"
            : "暂无记录";
        var error = string.IsNullOrWhiteSpace(lastUploadError) ? "无" : lastUploadError;
        return $"{name} 最近上传：{lastUpload}\n错误：{error}";
    }

    private static string FormatAgo(DateTime last)
    {
        var ago = DateTime.Now - last;
        if (ago.TotalMinutes < 1) return "刚刚";
        if (ago.TotalHours < 1) return $"{(int)ago.TotalMinutes} 分钟前";
        if (ago.TotalDays < 1) return $"{(int)ago.TotalHours} 小时前";
        return $"{(int)ago.TotalDays} 天前";
    }

    private void RefreshBrowserConnections()
    {
        try
        {
            var conns = _bridge?.GetConnectionsSnapshot() ?? _tracker?.GetBrowserConnections() ?? new List<Pim.Client.Core.Models.BrowserConnection>();
            var ordered = conns.OrderByDescending(c => c.IsConnected).ThenBy(c => c.BrowserType).ThenBy(c => c.InstanceId).ToList();

            if (ordered.Count == 0)
            {
                BrowserConnectionsList.ItemsSource = null;
                BrowserEmptyText.Visibility = Visibility.Visible;
                BrowserSummaryText.Text = _bridge?.IsConnected == true || _tracker?.BrowserConnected == true
                    ? "浏览器已连接但暂无实例详情"
                    : "暂无浏览器连接";
                return;
            }

            BrowserEmptyText.Visibility = Visibility.Collapsed;
            var vms = ordered.Select(c =>
            {
                var status = c.IsConnected ? "✅ 已连接" : "❌ 未连接";
                var ago = c.IsConnected
                    ? $"{(int)(DateTimeOffset.UtcNow - c.LastHeartbeat).TotalSeconds}秒前"
                    : "—";
                var heartbeatAgo = c.IsConnected ? $"心跳: {ago}" : "心跳: —";
                var url = string.IsNullOrWhiteSpace(c.LastUrl) ? "—" : c.LastUrl!;
                var audibleText = c.LastAudible == true ? "是 🔊" : "否";
                var meta = $"标签页: {c.LastTabCount?.ToString() ?? "—"} | 音频: {audibleText}";
                var countText = $"心跳累计: {c.HeartbeatCount} 次";
                if (!string.IsNullOrWhiteSpace(c.LastTitle))
                    countText += $" | 标题: {c.LastTitle}";
                return new
                {
                    DisplayName = c.DisplayName,
                    StatusText = status,
                    HeartbeatAgo = heartbeatAgo,
                    Url = url,
                    Meta = meta,
                    HeartbeatCountText = countText
                };
            }).ToList();

            BrowserConnectionsList.ItemsSource = vms;
            var connectedCount = ordered.Count(c => c.IsConnected);
            BrowserSummaryText.Text = $"共 {ordered.Count} 个实例，{connectedCount} 个已连接";
        }
        catch (Exception ex)
        {
            BrowserSummaryText.Text = $"浏览器连接加载失败: {ex.Message}";
        }
    }

    private async void OnTestBrowserConnection(object sender, RoutedEventArgs e)
    {
        try
        {
            var port = DaemonConfig.Load().Tracker.BrowserBridgePort;
            var url = $"http://localhost:{port}/browser/ping";
            var (ok, statusLine, message) = await ProbeEndpointAsync(url);
            var detail = ok ? $"连接正常\n{statusLine}\n{message}" : $"连接失败\n{statusLine}\n{message}";
            if (ok && (_bridge?.IsConnected ?? _tracker?.BrowserConnected ?? false))
                detail += "\n浏览器已连接";
            else if (ok)
                detail += "\n桥接正常但浏览器未发送心跳（请检查扩展是否已安装并刷新页面）";
            MessageBox.Show(detail, "PIM", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            await RefreshStatusAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"测试连接失败: {ex.Message}", "PIM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 站点通道的两条独立事实（工单 06 / AC-5）：入站新鲜度 + 出站账目。
    /// 状态窗口与诊断报告都走这一个来源，避免两处各写一份口径。
    /// </summary>
    private (SiteChannelInboundStatus Inbound, SiteChannelUploadStatus Upload) BuildSiteChannelStatus()
    {
        var tracker = _tracker;
        if (tracker is null)
        {
            return (
                new SiteChannelInboundStatus(false, null, "站点接收: 守护程序未运行（没有站点通道数据）"),
                SiteChannelStatusFormatter.DescribeUpload(0, 0, 0, null));
        }

        return (
            SiteChannelStatusFormatter.DescribeInbound(
                tracker.SiteLastEventAgeSeconds,
                tracker.BrowserConnected,
                tracker.BrowserHeartbeatAgeSeconds),
            SiteChannelStatusFormatter.DescribeUpload(
                tracker.SiteEventsReceived,
                tracker.SiteEventsUploaded,
                tracker.SiteEventsDropped,
                tracker.SiteLastError));
    }

    /// <summary>
    /// 端点心跳的可见状态（工单 06 / G1.3）：端点页为空时，这里是"客户端到底有没有在报、
    /// 报失败了几次、为什么失败"的第一现场。失败不被静默吞掉。
    /// </summary>
    private string DescribeEndpointHeartbeat()
    {
        var reporter = _endpointHeartbeat;
        if (reporter is null)
        {
            return "端点心跳未装配";
        }

        var attempt = reporter.LastAttemptAt;
        if (attempt is null)
        {
            return "尚未上报（登录后每 2 分钟随守护程序心跳上报一次）";
        }

        var line =
            $"最近尝试 {attempt.Value.ToLocalTime():HH:mm:ss} · 最近成功 {FormatTimestamp(reporter.LastSuccessAt)}" +
            $" · 上传状态 {reporter.LastReportedUploadStatus ?? "（尚未成功上报过）"}" +
            $" · 连续失败 {reporter.ConsecutiveFailures}";
        return reporter.LastError is { Length: > 0 } error
            ? line + $"\n最近错误: {error}"
            : line;
    }

    private static string FormatTimestamp(DateTimeOffset? value)
        => value is { } t ? t.ToLocalTime().ToString("HH:mm:ss") : "无";

    /// <summary>诊断报告里的时刻用 UTC ISO-8601：跨时区核对日志时不会歧义。</summary>
    private static string FormatFullTimestamp(DateTimeOffset? value)
        => value is { } t ? t.ToUniversalTime().ToString("O") : "none";

    private string BuildDiagnosticsReport(
        string timestamp,
        (bool Ok, string Summary, string StatusLine, string Message) api,
        (bool Ok, string StatusLine, string Message) aw,
        IReadOnlyList<Pim.Client.Core.Models.KeyStatsProcessInfo> processes,
        int queueCount,
        string overall)
    {
        var sb = new StringBuilder();
        sb.AppendLine("PIM Status Center Diagnostics");
        sb.AppendLine($"Time: {timestamp}");
        sb.AppendLine($"Overall: {overall}");
        sb.AppendLine($"Authenticated: {_authService.IsAuthenticated}");
        sb.AppendLine($"Username: {_authService.CurrentUsername ?? "(none)"}");
        sb.AppendLine($"Server: {_authService.ServerUrl}");
        sb.AppendLine($"API: {api.Summary} ({api.StatusLine})");
        sb.AppendLine($"Tracker: {_trackerState} / {aw.StatusLine} / {aw.Message} polls={_tracker?.PollCount} hook={_tracker?.HookActive} browser={_tracker?.BrowserConnected}");
        sb.AppendLine($"KeyStats: {_ksState} skip={_ksSkipReason ?? "none"}");
        sb.AppendLine($"KeyStats processes: {FormatProcesses(processes)}");
        sb.AppendLine($"Tracker Queue: 已上传={_tracker?.EventsUploaded} 失败={_tracker?.UploadFailures}");
        sb.AppendLine($"Tracker LastError: {_tracker?.LastError ?? "none"}");
        sb.AppendLine($"KS LastUpload: {_keyStatsCollector.LastUploadTime?.ToString("O") ?? "none"}");
        sb.AppendLine($"KS LastError: {_keyStatsCollector.LastUploadError ?? "none"}");
        sb.AppendLine($"KS LastSkip: {_keyStatsCollector.LastSkipReason ?? "none"}");
        var siteChannel = BuildSiteChannelStatus();
        sb.AppendLine($"SiteChannelInbound: {siteChannel.Inbound.Text}");
        sb.AppendLine($"SiteChannelUpload: {siteChannel.Upload.Text}");
        sb.AppendLine(
            $"SiteChannelWindow: {SiteChannelStatusFormatter.InboundActivityWindowSeconds:F0}s "
            + "(依据：真机实测 fork 扩展刷批节拍 10–30 秒的 4–12 倍余量；超过窗口=浏览器侧当前无活动，不是故障)");
        sb.AppendLine($"EndpointHeartbeat: attempt={FormatFullTimestamp(_endpointHeartbeat?.LastAttemptAt)} success={FormatFullTimestamp(_endpointHeartbeat?.LastSuccessAt)} status={_endpointHeartbeat?.LastReportedUploadStatus ?? "none"} consecutiveFailures={_endpointHeartbeat?.ConsecutiveFailures} error={_endpointHeartbeat?.LastError ?? "none"}");
        sb.AppendLine($"InstallDir: {AppDomain.CurrentDomain.BaseDirectory}");
        return sb.ToString();
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => RefreshAll();

    private void OnOpenStorageCache(object sender, RoutedEventArgs e)
        => WindowSummoner.ShowOrActivate(
            Application.Current.Windows.OfType<StorageCacheWindow>(),
            () => new StorageCacheWindow { Owner = this });

    private void OnOpenRecycleBin(object sender, RoutedEventArgs e)
        => App.ShowRecycleBinWindow(this);

    private async void OnSaveServerUrl(object sender, RoutedEventArgs e)
    {
        var url = ServerUrlBox.Text.Trim();
        var validation = ServerUrlPolicy.Validate(url);
        if (!validation.IsValid)
        {
            MessageBox.Show(
                validation.MessageZh + "\n例如 http://localhost:5858 或 https://example.com。",
                "PIM",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }
        var normalizedUrl = validation.NormalizedUrl;

        // 状态窗口保存与登录窗口的探测提交共用同一配置边界：目标、验证记录
        // 和探测票据一次落盘；任何在途探测的迟到结果都不得覆盖这次保存。
        var preferences = new DaemonAccountPreferencesStore();
        if (!preferences.TrySaveServerTarget(
                normalizedUrl,
                out var targetChanged,
                out var saveError))
        {
            // 保存失败必须保留已提交目标与旧会话，且不再继续登录。
            MessageBox.Show(
                $"服务器地址未保存：{saveError}",
                "PIM",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        var subscriptionRevoked = true;
        try
        {
            if (targetChanged)
            {
                subscriptionRevoked = await ChangeServerUrlWithNotificationRevokeAsync(normalizedUrl);
            }

            ServerUrlBox.Text = normalizedUrl;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"服务器地址未保存：{ex.Message}", "PIM", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (targetChanged)
        {
            await SyncLocalAsrBacklogScopeAsync();
            RefreshAll();
            var message = $"服务器地址已更新为：\n{normalizedUrl}\n旧会话已清除，请先连接并验证新服务器，再登录。";
            if (!subscriptionRevoked)
            {
                message += "\n旧服务器的 Windows 推送订阅撤销尚未确认。";
            }
            MessageBox.Show(
                message,
                "PIM",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            // 地址已保存不等于 API 可用；这里只打开连接/重试入口，
            // 只有“连接并继续”的匿名版本探测成功后才允许进入登录页。
            var loginWindow = new LoginWindow(startAtServerPage: true);
            if (loginWindow.ShowDialog() == true)
            {
                await SyncLocalAsrBacklogScopeAsync();
                RefreshAll();
            }
        }
        else
        {
            MessageBox.Show($"服务器地址已更新为：\n{normalizedUrl}", "PIM", MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshAll();
        }
    }

    private async void OnLogin(object sender, RoutedEventArgs e)
    {
        var loginWindow = new LoginWindow();
        var result = loginWindow.ShowDialog();
        if (result == true)
        {
            await SyncLocalAsrBacklogScopeAsync();
            RefreshAll();
        }
    }

    private async void OnLogout(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "退出登录会清除本机保存的令牌，但保留服务器地址与未上传的本地内容。继续？",
            "PIM",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        var subscriptionRevoked = await LogoutWithNotificationRevokeAsync();
        await SyncLocalAsrBacklogScopeAsync();
        RefreshAll();
        if (!subscriptionRevoked)
        {
            MessageBox.Show(
                "已退出登录。本机通知订阅尚未确认撤销，重新登录原服务器后请关闭本设备通知。",
                "PIM",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private Task SynchronizeNotificationInboxAsync()
    {
        return Application.Current is App app
            ? app.SynchronizeNotificationInboxAsync(null, CancellationToken.None)
            : Task.CompletedTask;
    }

    private async Task<bool> ChangeServerUrlWithNotificationRevokeAsync(string serverUrl)
    {
        if (Application.Current is App app)
        {
            return await app.ChangeServerUrlWithNotificationRevokeAsync(serverUrl);
        }

        var subscriptionRevoked = await TryRevokeNotificationSubscriptionAsync();
        _authService.ServerUrl = serverUrl;
        return subscriptionRevoked;
    }

    private async Task<bool> LogoutWithNotificationRevokeAsync()
    {
        if (Application.Current is App app)
        {
            return await app.LogoutWithNotificationRevokeAsync();
        }

        var subscriptionRevoked = await TryRevokeNotificationSubscriptionAsync();
        _authService.Logout();
        return subscriptionRevoked;
    }

    private async Task<bool> TryRevokeNotificationSubscriptionAsync()
    {
        var accountId = _authService.CurrentUserId;
        if (!_authService.IsAuthenticated || string.IsNullOrWhiteSpace(accountId))
        {
            return true;
        }

        try
        {
            await _notificationInboxConsumer.RevokeDeviceSubscriptionAsync(
                _authService.ServerUrl,
                accountId,
                Environment.MachineName);
            return true;
        }
        catch (Exception exception)
        {
            Pim.Client.App.Services.Logger.Warn(
                $"Windows notification subscription revoke failed: {exception.GetType().Name}");
            return false;
        }
    }

    private async void OnManualSync(object sender, RoutedEventArgs e)
    {
        ManualSyncButton.IsEnabled = false;
        ManualSyncButton.Content = "同步中...";
        try
        {
            await _keyStatsCollector.SyncNowAsync();
            await RefreshStatusAsync();

            var uploadErrors = BuildUploadErrorMessage(_tracker?.LastError, _keyStatsCollector.LastUploadError);
            if (uploadErrors is not null)
            {
                MessageBox.Show($"同步已执行，但上传仍有错误：\n{uploadErrors}", "PIM", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                MessageBox.Show("同步完成", "PIM", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            await RefreshStatusAsync();
            MessageBox.Show($"同步失败：{ex.Message}", "PIM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ManualSyncButton.IsEnabled = true;
            ManualSyncButton.Content = "手动同步";
        }
    }

    private async void OnOneClickFixKeyStats(object sender, RoutedEventArgs e)
    {
        KeyStatsOneClickFixButton.IsEnabled = false;
        KeyStatsRestartButton.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        KeyStatsOneClickFixButton.Content = "修复中...";
        KeyStatsFixResultText.Text = "修复中...";
        try
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var exe = Path.Combine(baseDir, KeyStatsProcessManager.ExeFileName);
            var script = Path.Combine(baseDir, KeyStatsOneClickFixService.FixScriptFileName); // fix-keystats-session.ps1
            var result = await _fixService.RunAsync(
                exe,
                script,
                Process.GetCurrentProcess().SessionId,
                confirmElevation: msg =>
                    MessageBox.Show(msg, "PIM", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes);

            KeyStatsFixResultText.Text =
                $"阶段1：{result.Phase1MessageZh}\n阶段2：{result.Phase2MessageZh}";
            try { await _keyStatsCollector.SyncNowAsync(); } catch { }
            await RefreshStatusAsync();

            if (result.Outcome == KeyStatsFixOutcome.Failed)
                MessageBox.Show($"KeyStats 修复失败：\n{result.Phase1MessageZh}\n{result.Phase2MessageZh}", "PIM", MessageBoxButton.OK, MessageBoxImage.Error);
            else if (result.Outcome == KeyStatsFixOutcome.Cancelled)
                MessageBox.Show("已取消管理员授权，未完成跨会话清理。", "PIM", MessageBoxButton.OK, MessageBoxImage.Information);
            else if (result.Outcome == KeyStatsFixOutcome.Partial)
                MessageBox.Show("进程与 API 已处理，但计数仍为 0。请敲几下键盘后点「刷新」。", "PIM", MessageBoxButton.OK, MessageBoxImage.Warning);
            else
                MessageBox.Show("KeyStats 修复已完成。", "PIM", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            KeyStatsFixResultText.Text = $"失败：{ex.Message}";
            await RefreshStatusAsync();
            MessageBox.Show($"KeyStats 修复失败：{ex.Message}", "PIM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            KeyStatsOneClickFixButton.IsEnabled = true;
            KeyStatsRestartButton.IsEnabled = true;
            RefreshButton.IsEnabled = true;
            KeyStatsOneClickFixButton.Content = "一键修复";
        }
    }

    private void OnRestartKeyStats(object sender, RoutedEventArgs e)
    {
        try
        {
            var exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, KeyStatsProcessManager.ExeFileName);
            if (!File.Exists(exe))
            {
                MessageBox.Show($"未找到 KeyStats.exe：\n{exe}", "PIM", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var sessionId = Process.GetCurrentProcess().SessionId;
            // 先停止当前会话实例
            foreach (var p in _processManager.ListProcesses(sessionId))
            {
                _processManager.TryStop(p.ProcessId);
            }

            // 优先通过计划任务拉起（免 UAC），失败回退到直接启动
            bool viaTask = false;
            try
            {
                viaTask = TaskSchedulerAutoStartManager.TryRunKeyStatsTask();
            }
            catch { }

            if (viaTask)
            {
                MessageBox.Show("已通过计划任务重启 KeyStats（无 UAC 弹窗）。", "PIM", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                try
                {
                    _processManager.StartInCurrentSession(exe);
                    MessageBox.Show("已请求重启 KeyStats（任务不可用，已回退到直接启动，可能弹 UAC）。", "PIM", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex2)
                {
                    MessageBox.Show($"重启 KeyStats 失败：{ex2.Message}", "PIM", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
            }
            RefreshAll();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"重启 KeyStats 失败：{ex.Message}", "PIM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnOpenInstallDir(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打开安装目录失败：{ex.Message}", "PIM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnCopyDiagnostics(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = string.IsNullOrWhiteSpace(_lastDiagnosticsReport)
                ? "诊断信息尚未生成，请先刷新。"
                : _lastDiagnosticsReport;
            Clipboard.SetText(text);
            MessageBox.Show("诊断信息已复制到剪贴板。", "PIM", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"复制诊断失败：{ex.Message}", "PIM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnOpenWebBrowser(object sender, RoutedEventArgs e)
    {
        try
        {
            var config = DaemonConfig.Load();
            var requested = string.IsNullOrWhiteSpace(config.ServerUrl)
                ? ClientDefaults.DefaultServerUrl
                : config.ServerUrl;
            var root = ServerUrlPolicy.TryNormalize(requested, out var normalized, out _)
                ? normalized
                : ServerUrlPolicy.LocalDevelopmentUrl;
            root = root.TrimEnd('/');
            if (root.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
            {
                root = root[..^"/api/v1".Length].TrimEnd('/');
            }

            if (string.IsNullOrWhiteSpace(root))
            {
                root = ClientDefaults.DefaultServerUrl;
            }

            var url = $"{root}/today";
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打开 Web 工作台失败：{ex.Message}", "PIM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnViewLogs(object sender, RoutedEventArgs e)
    {
        var logPath = Services.Logger.LogFilePath;
        try
        {
            Process.Start("notepad.exe", logPath);
        }
        catch
        {
            MessageBox.Show($"日志文件：\n{logPath}", "PIM");
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        if (_appearanceTheme is not null)
        {
            _appearanceTheme.Changed -= OnAppearanceThemeChanged;
        }
        DisposeLocalAsrBacklog();
        _refreshGate.Dispose();
        base.OnClosed(e);
    }

    private static string? BuildUploadErrorMessage(string? trackerError, string? keyStatsError)
    {
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(trackerError))
            errors.Add($"Tracker: {trackerError}");
        if (!string.IsNullOrWhiteSpace(keyStatsError))
            errors.Add($"KeyStats: {keyStatsError}");
        return errors.Count == 0 ? null : string.Join("\n", errors);
    }

    private void OnAutoStartToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressAutoStartToggle)
        {
            return;
        }

        var enabled = AutoStartCheckBox.IsChecked == true;
        var previousState = AutoStartManager.GetState();
        var previousRegistered = previousState == ScheduledTaskState.Enabled;

        // 状态未知时无法可靠回滚系统侧修改：失败后既无法证明原来启用，也无法
        // 证明原来禁用。先把选择写入配置，只有配置已持久化才修改系统。
        if (previousState == ScheduledTaskState.Unknown)
        {
            if (enabled)
            {
                HandleUnknownEnableAutoStart();
            }
            else
            {
                HandleUnknownDisableAutoStart();
            }
            return;
        }

        // Capture the exact task before either direction mutates it. Disabling
        // an enabled legacy task deletes the registration, and a later
        // Set(true) would rebuild a default --background task. Enable from a
        // disabled task has the same problem in reverse.
        var snapshotRequired = AutoStartManager.TestSetter is null
            && previousState is ScheduledTaskState.Enabled or ScheduledTaskState.Disabled;
        var taskSnapshot = snapshotRequired
            ? TaskSchedulerAutoStartManager.TryCaptureDaemonTaskSnapshot()
            : null;
        var registrySnapshot = snapshotRequired && taskSnapshot is null
            ? TaskSchedulerAutoStartManager.TryCaptureRegistryAutoStartSnapshot()
            : null;

        var ok = AutoStartManager.Set(enabled);
        if (!ok)
        {
            var setFailureState = AutoStartManager.GetState();
            SetAutoStartCheckBox(
                setFailureState == ScheduledTaskState.Unknown
                    ? DaemonConfig.Load().AutoStart
                    : setFailureState == ScheduledTaskState.Enabled);

            if (OperatingSystem.IsWindows())
            {
                if (setFailureState == ScheduledTaskState.Unknown)
                {
                    Pim.Client.App.Services.Logger.Warn(
                        $"Unable to confirm the system auto-start change to {enabled}; configuration remains unchanged.");
                    MessageBox.Show(
                        "无法确认系统自启的当前状态，本次修改不会被当作已生效。请先在任务计划程序中检查 \\PIM\\PIM Daemon，再重试。",
                        "PIM",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                var res = MessageBox.Show(
                    "修改自启需要管理员权限，是否以管理员身份重试？\n\n提示：请右键 PIM 守护程序 - 以管理员身份运行 后再修改，或在任务计划程序中手动启用/禁用 \\PIM\\PIM Daemon。",
                    "PIM",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (res == MessageBoxResult.Yes)
                {
                    try
                    {
                        var exe = Environment.ProcessPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Pim.Client.App.exe");
                        var psi = new ProcessStartInfo
                        {
                            FileName = exe,
                            UseShellExecute = true,
                            Verb = "runas",
                        };
                        Process.Start(psi);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show($"提权启动失败：{ex.Message}", "PIM", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }
            }
            return;
        }

        // 自启开关与服务器目标/验证清除/探测票据共用同一配置提交边界：
        // 在途探测的旧整文件快照不得覆盖用户刚保存的自启值。
        var preferences = new DaemonAccountPreferencesStore();
        if (preferences.TrySaveAutoStart(enabled, out var saveError))
        {
            return;
        }

        Pim.Client.App.Services.Logger.Warn(
            $"Failed to persist auto-start={enabled}: {saveError}");
        var rollbackOk = snapshotRequired
            ? taskSnapshot is not null
                ? TaskSchedulerAutoStartManager.TryRestoreDaemonTaskSnapshot(taskSnapshot)
                : registrySnapshot is { } registry
                    && TaskSchedulerAutoStartManager
                        .TryRestoreRegistryAutoStartSnapshot(registry)
            : AutoStartManager.Set(previousRegistered);
        var actualState = rollbackOk
            ? previousRegistered
                ? ScheduledTaskState.Enabled
                : ScheduledTaskState.Disabled
            : AutoStartManager.GetState();
        if (!rollbackOk)
        {
            Pim.Client.App.Services.Logger.Warn(
                $"Failed to roll back auto-start to {previousRegistered} after a config write failure; "
                + $"actual={actualState}");
        }

        SetAutoStartCheckBox(
            actualState == ScheduledTaskState.Unknown
                ? enabled
                : actualState == ScheduledTaskState.Enabled);

        var message = $"开机自启设置未保存：{saveError}";
        if (!rollbackOk)
        {
            var reason = snapshotRequired && taskSnapshot is null
                && registrySnapshot is null
                ? "\n\n无法读取原系统任务或注册表快照；未重建默认登记。"
                : string.Empty;
            var actualText = actualState switch
            {
                ScheduledTaskState.Enabled => "已启用",
                ScheduledTaskState.Unknown => "未知",
                _ => "已禁用",
            };
            message += $"\n\n系统自启回滚失败，当前系统状态：{actualText}。{reason}";
        }

        MessageBox.Show(
            message,
            "PIM",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    private void HandleUnknownDisableAutoStart()
    {
        var preferences = new DaemonAccountPreferencesStore();
        var persistedAutoStart = DaemonConfig.Load().AutoStart;
        if (!preferences.TrySaveAutoStart(false, out var saveError))
        {
            Pim.Client.App.Services.Logger.Warn(
                $"Failed to persist auto-start=false: {saveError}");
            SetAutoStartCheckBox(DaemonConfig.Load().AutoStart);
            MessageBox.Show(
                "无法确认修改前的系统自启状态；为避免先修改系统却无法回滚，本次未执行系统修改。\n\n"
                + $"开机自启设置未保存：{saveError}",
                "PIM",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (AutoStartManager.Set(false))
        {
            return;
        }

        var restoreOk = preferences.TrySaveAutoStart(persistedAutoStart, out var restoreError);
        var actualState = AutoStartManager.GetState();
        var persistedAfterRestore = DaemonConfig.Load().AutoStart;
        SetAutoStartCheckBox(
            actualState == ScheduledTaskState.Enabled
            || (actualState == ScheduledTaskState.Unknown && persistedAfterRestore));

        Pim.Client.App.Services.Logger.Warn(
            $"Failed to disable auto-start after persisting the setting: "
            + $"restoreOk={restoreOk}; actual={actualState}; restoreError={restoreError}");

        var message = "无法确认系统自启是否已关闭，本次修改不会被当作已生效。";
        if (restoreOk)
        {
            message += $"\n\n开机自启设置未保存，配置已恢复为{(persistedAutoStart ? "开启" : "关闭")}。";
        }
        else
        {
            message += $"\n\n开机自启设置恢复失败，配置当前为"
                + $"{(persistedAfterRestore ? "开启" : "关闭")}：{restoreError}";
        }

        MessageBox.Show(
            message,
            "PIM",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private void HandleUnknownEnableAutoStart()
    {
        var preferences = new DaemonAccountPreferencesStore();
        var persistedAutoStart = DaemonConfig.Load().AutoStart;
        if (!preferences.TrySaveAutoStart(true, out var saveError))
        {
            Pim.Client.App.Services.Logger.Warn(
                $"Failed to persist auto-start=true: {saveError}");
            SetAutoStartCheckBox(DaemonConfig.Load().AutoStart);
            MessageBox.Show(
                "无法确认修改前的系统自启状态；为避免先修改系统却无法回滚，本次未执行系统修改。\n\n"
                + $"开机自启设置未保存：{saveError}",
                "PIM",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (AutoStartManager.Set(true))
        {
            return;
        }

        var restoreOk = preferences.TrySaveAutoStart(persistedAutoStart, out var restoreError);
        var actualState = AutoStartManager.GetState();
        var persistedAfterRestore = DaemonConfig.Load().AutoStart;
        SetAutoStartCheckBox(
            actualState == ScheduledTaskState.Enabled
            || (actualState == ScheduledTaskState.Unknown && persistedAfterRestore));

        Pim.Client.App.Services.Logger.Warn(
            $"Failed to enable auto-start after persisting the setting: "
            + $"restoreOk={restoreOk}; actual={actualState}; restoreError={restoreError}");

        var message = "无法确认系统自启是否已开启，本次修改不会被当作已生效。";
        if (restoreOk)
        {
            message += $"\n\n开机自启设置未保存，配置已恢复为{(persistedAutoStart ? "开启" : "关闭")}。";
        }
        else
        {
            message += "\n\n开机自启设置恢复失败，配置当前为"
                + $"{(persistedAfterRestore ? "开启" : "关闭")}：{restoreError}";
        }

        MessageBox.Show(
            message,
            "PIM",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private void SetAutoStartCheckBox(bool value)
    {
        _suppressAutoStartToggle = true;
        try
        {
            AutoStartCheckBox.IsChecked = value;
        }
        finally
        {
            _suppressAutoStartToggle = false;
        }
    }
}
