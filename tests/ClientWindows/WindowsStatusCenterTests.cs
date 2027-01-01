using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.App.Services;
using Pim.Client.Core;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Models;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.LocalRuntime;
using Xunit;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using RegistryAutoStartSnapshot =
    Pim.Client.App.TaskSchedulerAutoStartManager.RegistryAutoStartSnapshot;
using TabControl = System.Windows.Controls.TabControl;

namespace Pim.UnitTests.ClientWindows;

public class WindowsStatusCenterTests
{
    [Fact]
    public void StatusWindow_LocalRuntimeAsyncUpdates_AreGuardedAfterClose()
    {
        var backlog = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "StatusWindow.LocalAsrBacklog.cs"));
        var models = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "StatusWindow.LocalModels.cs"));

        Assert.Contains("_localAsrBacklogViewClosed = true;", backlog);
        Assert.Contains(
            "await _localAsrBacklog.InitializeAsync();",
            backlog);
        Assert.Contains(
            "if (_localAsrBacklogViewClosed)",
            backlog);
        Assert.Contains(
            "if (_localAsrBacklog is not null && !_localAsrBacklogViewClosed)",
            models);
        Assert.Contains(
            "await selection.SelectAsync(scope, runtime.RuntimeId, model.ModelId);",
            models);
    }

    [Fact]
    public void StatusWindow_DeclaresFourSectionsAndKeyStatsActions()
    {
        var xaml = File.ReadAllText(RepoPath("src", "client-windows", "Pim.Client.App", "StatusWindow.xaml"));
        var code = File.ReadAllText(RepoPath("src", "client-windows", "Pim.Client.App", "StatusWindow.xaml.cs"));

        Assert.Contains("概览", xaml);
        Assert.Contains("数据源", xaml);
        Assert.Contains("上传", xaml);
        Assert.Contains("设置", xaml);
        Assert.Contains("服务器与账号", xaml);
        Assert.Contains("SettingsNavigationList", xaml);
        Assert.Contains("SettingsBackButton", xaml);
        Assert.Contains("SettingsLoadStatusText", xaml);
        Assert.Contains("重启 KeyStats", xaml);
        Assert.Contains("复制诊断", xaml);
        Assert.Contains("在浏览器打开 Web", xaml);
        Assert.Contains("KeyStatsProcessManager", code);
        Assert.Contains("一键修复", xaml);
        Assert.Contains("修复建议", xaml);
        Assert.Contains("修复结果", xaml);
        Assert.Contains("退出登录", xaml);
        Assert.Contains("LogoutButton", xaml);
        Assert.Contains("ServerUrlPolicy.Validate", code);
        Assert.DoesNotContain("ServerTargetUrl", code);
        Assert.Contains("SyncLocalAsrBacklogScopeAsync", code);
        Assert.Contains("SessionChanged", code);
        Assert.Contains("KeyStatsOneClickFixButton", xaml);
        Assert.Contains("KeyStatsRestartButton", xaml);
        Assert.Contains("KeyStatsFixSuggestionText", xaml);
        Assert.Contains("KeyStatsFixResultText", xaml);
        Assert.Contains("OnOneClickFixKeyStats", code);
        Assert.Contains("KeyStatsRestartButton.IsEnabled", code);
        Assert.Contains("SyncNowAsync", code);
        Assert.Contains("fix-keystats-session.ps1", code);

        // 工单 06 / G1.3：端点心跳必须在状态窗口里可见 —— 上报失败不许静默。
        Assert.Contains("端点心跳", xaml);
        Assert.Contains("EndpointHeartbeatText", xaml);
        Assert.Contains("EndpointHeartbeatReporter", code);
    }

    [Theory]
    [InlineData(true, "Available", "Available", null, 0, "正常")]
    [InlineData(true, "Available", "Unavailable", "stale-zero", 0, "部分异常")]
    [InlineData(false, "Unavailable", "Unavailable", "missing-process", 0, "不可用")]
    public void RateOverall_MatchesExpected(
        bool authenticated,
        string awState,
        string ksState,
        string? ksSkip,
        int queue,
        string expected)
    {
        var rating = StatusCenterEvaluator.Rate(authenticated, awState, ksState, ksSkip, queue);
        Assert.Equal(expected, rating);
    }

    private static string RepoPath(params string[] parts)
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var candidate = Path.Combine(new[] { current }.Concat(parts).ToArray());
            if (File.Exists(candidate)) return candidate;
            current = Directory.GetParent(current)?.FullName;
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }
}

[Collection(Pim.Client.App.Tests.WpfApplicationCollection.Name)]
public sealed class WindowsStatusWindowServerTargetTests : IDisposable
{
    private const string ProcessStartFailureText =
        "An error occurred trying to start process 'schtasks' with working directory 'C:\\PIM'. "
        + "The system cannot find the file specified.";

    private const string OldUrl = "https://pim.example.test/Tenant-A";
    private const string NewUrl = "https://pim.example.test/tenant-a";

    private readonly Pim.Client.App.Tests.WpfApplicationFixture _wpf;
    private readonly string _dir;
    private readonly string _tokenPath;
    private readonly string _configDir;
    private readonly string _configPath;
    private readonly string _defaultConfigPath;
    private readonly byte[]? _defaultConfigBytes;
    private readonly string? _previousConfigDir;

    public WindowsStatusWindowServerTargetTests(Pim.Client.App.Tests.WpfApplicationFixture wpf)
    {
        _wpf = wpf;
        _dir = Path.Combine(
            Path.GetTempPath(),
            "pim-wpf-status-target-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _tokenPath = Path.Combine(_dir, "token.json");
        _configDir = Path.Combine(_dir, "config");
        Directory.CreateDirectory(_configDir);
        _configPath = Path.Combine(_configDir, "config.json");
        File.WriteAllText(
            _configPath,
            """{"ServerUrl":"","VerifiedServerUrl":"","AutoStart":false,"LastUsername":"","LastUsernameServerUrl":""}""");
        _defaultConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PIM",
            "config.json");
        _defaultConfigBytes = File.Exists(_defaultConfigPath)
            ? File.ReadAllBytes(_defaultConfigPath)
            : null;
        _previousConfigDir = Environment.GetEnvironmentVariable("PIM_CONFIG_DIR");
        Environment.SetEnvironmentVariable("PIM_CONFIG_DIR", _configDir);
    }

    [Fact]
    public async Task NotificationHistory_ShowsEmptyAndRefreshFailureStates()
    {
        var api = new ApiClient(() => new StatusHandler());
        api.SetBaseUrl("https://pim.example.test");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("notify@example.test", "synthetic-passphrase"));

        var inboxApi = new ScriptedNotificationInboxApi
        {
            InboxHandler = (_, _, _, call) => call == 1
                ? Task.FromResult<NotificationListResponse?>(new NotificationListResponse
                {
                    Items = [],
                    UnreadCount = 0,
                })
                : Task.FromException<NotificationListResponse?>(new HttpRequestException("offline")),
        };
        using var services = BuildServices(api, auth, inboxApi);
        var previousServices = SwapServices(services);
        try
        {
            await _wpf.RunAsync(() =>
            {
                var window = new StatusWindow();
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    Assert.Empty(window.NotificationHistoryItems.Items);
                    Assert.Equal("暂无通知历史。", window.NotificationHistoryStatusText.Text);

                    window.NotificationHistoryRefreshButton.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));

                    Assert.Empty(window.NotificationHistoryItems.Items);
                    Assert.Contains("读取失败", window.NotificationHistoryStatusText.Text);
                    Assert.Equal(2, inboxApi.Requests.Count);
                }
                finally
                {
                    window.Close();
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task NotificationHistory_PaginatesWithCursorAndPreservesItemsAfterFailure()
    {
        var api = new ApiClient(() => new StatusHandler());
        api.SetBaseUrl("https://pim.example.test");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("notify@example.test", "synthetic-passphrase"));

        var callsAfterFirstPage = 0;
        var inboxApi = new ScriptedNotificationInboxApi
        {
            InboxHandler = (_, _, before, call) =>
            {
                if (before is null)
                {
                    return Task.FromResult<NotificationListResponse?>(NotificationPage(
                        Enumerable.Range(0, 100)
                            .Select(index => HistoryNotification(1_000 - index, isRead: index % 2 == 0))
                            .ToList()));
                }

                if (Interlocked.Increment(ref callsAfterFirstPage) == 1)
                {
                    return Task.FromException<NotificationListResponse?>(
                        new HttpRequestException("offline"));
                }

                return Task.FromResult<NotificationListResponse?>(NotificationPage(
                    [HistoryNotification(900, isRead: false, detailUrl: "/calendar")]));
            },
        };
        using var services = BuildServices(api, auth, inboxApi);
        var previousServices = SwapServices(services);
        try
        {
            await _wpf.RunAsync(() =>
            {
                var window = new StatusWindow();
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    Assert.Equal(100, window.NotificationHistoryItems.Items.Count);
                    Assert.Equal("未读", Assert.IsType<StatusWindow.NotificationHistoryEntry>(
                        window.NotificationHistoryItems.Items[1]).ReadStatus);
                    Assert.Equal(Visibility.Visible, window.NotificationHistoryLoadMoreButton.Visibility);

                    window.NotificationHistoryLoadMoreButton.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));

                    Assert.Equal(100, window.NotificationHistoryItems.Items.Count);
                    Assert.Contains("读取失败", window.NotificationHistoryStatusText.Text);
                    Assert.Equal("重试加载更多", window.NotificationHistoryLoadMoreButton.Content);

                    window.NotificationHistoryLoadMoreButton.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));

                    Assert.Equal(101, window.NotificationHistoryItems.Items.Count);
                    Assert.Equal(Visibility.Collapsed, window.NotificationHistoryLoadMoreButton.Visibility);
                    Assert.Equal(new long?[] { null, 901, 901 }, inboxApi.BeforeCursors);
                }
                finally
                {
                    window.Close();
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task NotificationHistory_OpensValidatedDetailAndRecordsClickForCurrentDevice()
    {
        var api = new ApiClient(() => new StatusHandler());
        api.SetBaseUrl("https://pim.example.test");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("notify@example.test", "synthetic-passphrase"));

        var notification = HistoryNotification(42, isRead: false, detailUrl: "/calendar");
        var inboxApi = new ScriptedNotificationInboxApi
        {
            InboxHandler = (_, _, _, _) => Task.FromResult<NotificationListResponse?>(
                NotificationPage([notification])),
        };
        var checkpointStore = new MemoryNotificationCheckpointStore();
        using var services = BuildServices(api, auth, inboxApi, checkpointStore);
        var previousServices = SwapServices(services);
        var openedTargets = new List<Uri>();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var window = new StatusWindow(openedTargets.Add);
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    SelectTab(window, "通知");
                    window.UpdateLayout();

                    var entry = Assert.IsType<StatusWindow.NotificationHistoryEntry>(
                        Assert.Single(window.NotificationHistoryItems.Items));
                    Assert.True(entry.CanOpenDetail);
                    Assert.Equal("通知标题 42", entry.Title);
                    Assert.Equal("通知正文 42", entry.Body);
                    Assert.Equal("未读", entry.ReadStatus);
                    Assert.NotEmpty(entry.CreatedAtLabel);

                    var button = Assert.Single(FindVisualChildren<Button>(window.NotificationHistoryItems));
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                    var target = Assert.Single(openedTargets);
                    Assert.Equal("pim.example.test", target.Host);
                    var scopeId = NotificationInboxConsumer.CreateScopeId(
                        auth.ServerUrl, auth.CurrentUserId!, Environment.MachineName);
                    var receipt = Assert.Single(checkpointStore.Load(scopeId).PendingReceipts);
                    Assert.Equal(Guid.Parse(notification.Id), receipt.NotificationId);
                    Assert.Equal(NotificationReceiptKind.Clicked, receipt.Kind);
                }
                finally
                {
                    window.Close();
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PIM_CONFIG_DIR", _previousConfigDir);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task SettingsWorkspace_NavigationReturnsHomeAndKeepsUncommittedServerDraft()
    {
        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        try
        {
            await _wpf.RunAsync(() =>
            {
                var window = new StatusWindow();
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    SelectSettingsTab(window);
                    Assert.Equal(Visibility.Visible, window.SettingsAccountPanel.Visibility);
                    window.ServerUrlBox.Text = "https://draft.example.test";

                    window.SettingsNavigationList.SelectedValue = "Appearance";
                    Assert.Equal(Visibility.Visible, window.SettingsAppearancePanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.SettingsAccountPanel.Visibility);

                    window.SettingsBackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                    Assert.Equal(Visibility.Visible, window.SettingsHomePanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.SettingsBackButton.Visibility);
                    Assert.Equal("https://draft.example.test", window.ServerUrlBox.Text);
                    window.SettingsNavigationList.SelectedValue = "Account";
                    Assert.Equal(Visibility.Visible, window.SettingsAccountPanel.Visibility);
                    Assert.Equal("https://draft.example.test", window.ServerUrlBox.Text);
                }
                finally
                {
                    window.Close();
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Theory]
    [InlineData("user", "账户角色：普通用户")]
    [InlineData("admin", "账户角色：管理员")]
    public async Task SettingsWorkspace_AccountPageShowsRoleAndKeepsCredentialsOutOfTheView(
        string role,
        string expectedRoleLabel)
    {
        var handler = new StatusHandler(role);
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://pim.example.test");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("role-user@example.test", "settings-secret-value"));
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        try
        {
            await _wpf.RunAsync(() =>
            {
                var window = new StatusWindow();
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    SelectSettingsTab(window);
                    window.UpdateLayout();

                    Assert.Equal(Visibility.Visible, window.SettingsAccountPanel.Visibility);
                    Assert.Equal(expectedRoleLabel, window.SettingsAccountRoleText.Text);
                    Assert.True(window.ServerUrlBox.IsVisible);
                    Assert.True(window.LogoutButton.IsVisible);
                    var viewText = string.Join("\n",
                        FindVisualChildren<TextBlock>(window).Select(textBlock => textBlock.Text)
                            .Concat(FindVisualChildren<TextBox>(window).Select(textBox => textBox.Text)));
                    Assert.DoesNotContain("old-access-token", viewText, StringComparison.Ordinal);
                    Assert.DoesNotContain("old-refresh-token", viewText, StringComparison.Ordinal);
                    Assert.DoesNotContain("settings-secret-value", viewText, StringComparison.Ordinal);
                }
                finally
                {
                    window.Close();
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task SettingsWorkspace_AccountSwitchRefreshesVisibleIdentityAndRole()
    {
        var handler = new StatusHandler("user", "first@example.test");
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://pim.example.test");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("first@example.test", "first-settings-secret"));
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        try
        {
            await _wpf.RunAsync(async () =>
            {
                var window = new StatusWindow();
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    SelectSettingsTab(window);
                    window.UpdateLayout();
                    Assert.Contains("first@example.test", window.SettingsAccountSummaryText.Text);
                    Assert.Equal("账户角色：普通用户", window.SettingsAccountRoleText.Text);

                    handler.Username = "second@example.test";
                    handler.Role = "admin";
                    auth.Logout();
                    Assert.True(await auth.LoginAsync("second@example.test", "second-settings-secret"));

                    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                    while (DateTime.UtcNow < deadline
                        && (!window.SettingsAccountSummaryText.Text.Contains(
                                "second@example.test", StringComparison.Ordinal)
                            || window.SettingsAccountSummaryText.Text.Contains(
                                "first@example.test", StringComparison.Ordinal)
                            || window.SettingsAccountRoleText.Text != "账户角色：管理员"
                            || !window.LogoutButton.IsVisible))
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(20));
                        window.UpdateLayout();
                    }

                    Assert.Contains("second@example.test", window.SettingsAccountSummaryText.Text);
                    Assert.DoesNotContain("first@example.test", window.SettingsAccountSummaryText.Text);
                    Assert.Equal("账户角色：管理员", window.SettingsAccountRoleText.Text);
                    Assert.True(window.LogoutButton.IsVisible);
                }
                finally
                {
                    window.Close();
                }

                return;
            });
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task SettingsWorkspace_ConfigLoadFailureShowsSafeFallbackWithoutEchoingContents()
    {
        const string privateValue = "settings-private-marker";
        File.WriteAllText(_configPath, $"{{\"ServerUrl\":\"{privateValue}\",");
        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        try
        {
            await _wpf.RunAsync(() =>
            {
                var window = new StatusWindow();
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    SelectSettingsTab(window);

                    Assert.Equal(Visibility.Visible, window.SettingsLoadStatusText.Visibility);
                    Assert.Contains("读取本机设置失败", window.SettingsLoadStatusText.Text);
                    Assert.DoesNotContain(privateValue, window.SettingsLoadStatusText.Text, StringComparison.Ordinal);
                    Assert.Equal(ClientDefaults.DefaultServerUrl, window.ServerUrlBox.Text);
                }
                finally
                {
                    window.Close();
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task TrayStatusCommandReadsCurrentSessionAndStillOpensTheStatusWindow()
    {
        var handler = new StatusHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl(ServerUrlPolicy.LocalDevelopmentUrl);
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("old@example.test", "synthetic-passphrase"));
        using var services = BuildServices(api, auth);
        using var collector = services.GetRequiredService<KeyStatsCollectorService>();
        // Feed the collector an in-memory probe result without starting KeyStats or the tracker.
        var health = KeyStatsHealthProbe.Evaluate(
            [new KeyStatsProcessInfo(100, 1, true)], 1,
            new KeyStatsCounterSnapshot(1, 0, 0, 0, 0, 0, 0, 0), null, null);
        typeof(KeyStatsCollectorService).GetField("_lastHealth", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(collector, health);
        var previous = SwapServices(services);
        try
        {
            _wpf.Run(() =>
            {
                using var tray = new TrayIcon();
                using var menu = new System.Windows.Forms.ContextMenuStrip();
                tray.BuildContextMenu(menu);
                menu.Show(System.Drawing.Point.Empty);
                var status = Assert.Single(menu.Items.OfType<System.Windows.Forms.ToolStripMenuItem>(),
                    item => item.Text == "打开状态中心（需注意）");
                menu.Close();

                auth.Logout();
                menu.Show(System.Drawing.Point.Empty);
                Assert.Equal("打开状态中心（异常）", status.Text);
                Assert.Single(handler.Requests); // Login only.
                status.PerformClick();
                var window = Assert.Single(Application.Current.Windows.OfType<StatusWindow>());
                try
                {
                    Assert.True(window.IsVisible);
                    status.PerformClick();
                    Assert.Same(window, Assert.Single(Application.Current.Windows.OfType<StatusWindow>()));
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            SwapServices(previous);
        }
    }

    [Fact]
    public async Task SavingPathCaseVariant_SwitchesTargetAndClearsSession()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = OldUrl;
        Assert.True(config.TrySave(out var saveError), saveError);

        var handler = new StatusHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl(OldUrl);
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync(
            "old@example.test",
            "synthetic-password"));
        Assert.True(auth.IsAuthenticated);
        Assert.True(File.Exists(_tokenPath));
        var requestsAtSave = handler.Requests.Count;
        var normalizedApiTarget = NewUrl + "/api/v1";

        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        TaskCompletionSource<(bool ServerPage, bool LoginPage)>? loginSeen = null;
        LoginWindowObserver? observer = null;
        try
        {
            await _wpf.RunAsync(async () =>
            {
                var window = new StatusWindow();
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    SelectSettingsTab(window);
                    window.UpdateLayout();

                    var saveButton = FindButtonByContent(window, "保存");
                    window.ServerUrlBox.Text = NewUrl;

                    loginSeen = new TaskCompletionSource<(bool ServerPage, bool LoginPage)>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    observer = new LoginWindowObserver(window.Dispatcher, loginSeen);
                    using var closer = new MessageBoxCloser();
                    if (saveButton is not null)
                    {
                        saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    else
                    {
                        typeof(StatusWindow)
                            .GetMethod(
                                "OnSaveServerUrl",
                                BindingFlags.Instance | BindingFlags.NonPublic)!
                            .Invoke(window, new object[] { window, new RoutedEventArgs() });
                    }

                    // 修复后目标切换在第一个 await 之前同步完成；旧行为未切换时不等待登录窗。
                    if (string.Equals(auth.ServerUrl, normalizedApiTarget, StringComparison.Ordinal))
                    {
                        await loginSeen.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    }
                }
                finally
                {
                    window.Close();
                    observer?.Dispose();
                    CloseLoginWindows();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }
            });

            AssertDefaultConfigUnchanged();
            var persisted = DaemonConfig.Load();
            Assert.Equal(NewUrl, persisted.ServerUrl);
            Assert.False(persisted.AutoStart);
            using var tempConfig = JsonDocument.Parse(File.ReadAllText(_configPath));
            Assert.Equal(
                NewUrl,
                tempConfig.RootElement.GetProperty("ServerUrl").GetString());
            Assert.Equal(normalizedApiTarget, auth.ServerUrl);
            Assert.False(auth.IsAuthenticated);
            Assert.Null(auth.CurrentUserId);
            Assert.Null(auth.CurrentUsername);
            Assert.False(File.Exists(_tokenPath));
            Assert.Equal(requestsAtSave, handler.Requests.Count);
            Assert.NotNull(loginSeen);
            var observed = await loginSeen!.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(observed.ServerPage);
            Assert.False(observed.LoginPage);
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task SavingDifferentTargetAfterProbeCompleted_ClearsVerifiedStateAndKeepsNewTarget()
    {
        const string oldTarget = "https://a.example.test";
        const string newTarget = "https://b.example.test";

        var config = DaemonConfig.Load();
        config.ServerUrl = oldTarget;
        config.VerifiedServerUrl = oldTarget;
        config.ProbeTicket = string.Empty;
        config.ProbeTicketServerUrl = string.Empty;
        config.AutoStart = false;
        Assert.True(config.TrySave(out var saveError), saveError);

        var handler = new StatusHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl(oldTarget);
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync(
            "old@example.test",
            "synthetic-password"));
        Assert.True(auth.IsAuthenticated);
        Assert.True(File.Exists(_tokenPath));
        var requestsAtSave = handler.Requests.Count;
        var normalizedNewTarget = newTarget + "/api/v1";

        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        TaskCompletionSource<(bool ServerPage, bool LoginPage)>? loginSeen = null;
        LoginWindowObserver? observer = null;
        try
        {
            await _wpf.RunAsync(async () =>
            {
                var window = new StatusWindow();
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    SelectSettingsTab(window);
                    window.UpdateLayout();

                    var saveButton = FindButtonByContent(window, "保存");
                    Assert.NotNull(saveButton);
                    window.ServerUrlBox.Text = newTarget;

                    loginSeen = new TaskCompletionSource<(bool ServerPage, bool LoginPage)>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    observer = new LoginWindowObserver(window.Dispatcher, loginSeen);
                    using var closer = new MessageBoxCloser();
                    saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await loginSeen.Task.WaitAsync(TimeSpan.FromSeconds(20));
                }
                finally
                {
                    window.Close();
                    observer?.Dispose();
                    CloseLoginWindows();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }
            });

            AssertDefaultConfigUnchanged();
            var persisted = DaemonConfig.Load();
            Assert.Equal(newTarget, persisted.ServerUrl);
            Assert.Equal(string.Empty, persisted.VerifiedServerUrl);
            Assert.False(persisted.AutoStart);
            Assert.Equal(normalizedNewTarget, auth.ServerUrl);
            Assert.False(auth.IsAuthenticated);
            Assert.False(File.Exists(_tokenPath));
            Assert.Equal(requestsAtSave, handler.Requests.Count);
            Assert.NotNull(loginSeen);
            var observed = await loginSeen!.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(observed.ServerPage);
            Assert.False(observed.LoginPage);
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task SavingDifferentTargetWhileOldProbeCommitPaused_DoesNotRestoreOldSnapshot()
    {
        const string probeTarget = "https://a.example.test";
        const string savedTarget = "https://b.example.test";

        var config = DaemonConfig.Load();
        config.ServerUrl = probeTarget;
        config.VerifiedServerUrl = probeTarget;
        config.AutoStart = false;
        Assert.True(config.TrySave(out var saveError), saveError);

        var handler = new StatusHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl(probeTarget);
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync(
            "old@example.test",
            "synthetic-password"));
        using var probeStore = new GatedProductionPreferencesStore();
        var probeHandler = new VersionOnlyHandler();
        var probeCoordinator = new ServerConnectionCoordinator(
            auth,
            probeStore,
            () => new ApiClient(() => probeHandler));

        // 旧探测通过票据检查后停在写盘前；状态窗口随后保存 B。
        var oldProbe = probeCoordinator.ConnectAndContinueAsync(probeTarget);
        await probeStore.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));

        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        TaskCompletionSource<(bool ServerPage, bool LoginPage)>? loginSeen = null;
        LoginWindowObserver? observer = null;
        using var autoRelease = new CancellationTokenSource();
        var saveStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var autoReleaseTask = Task.Run(async () =>
        {
            // 旧实现绕过配置提交边界，会先把 B 写盘；修复后的保存入口会阻塞在
            // 同一 ConfigGate 上。观察到 B 立即释放旧探测以复现旧行为；修复后
            // 没有 B 可观察，则在有界等待后释放，验证旧快照不会覆盖新保存。
            await saveStarted.Task.WaitAsync(autoRelease.Token);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                if (string.Equals(
                        DaemonConfig.Load().ServerUrl,
                        savedTarget,
                        StringComparison.Ordinal))
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25), autoRelease.Token);
            }

            probeStore.Release.TrySetResult();
        });
        try
        {
            await _wpf.RunAsync(async () =>
            {
                var window = new StatusWindow();
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    SelectSettingsTab(window);
                    window.UpdateLayout();

                    var saveButton = FindButtonByContent(window, "保存");
                    Assert.NotNull(saveButton);
                    window.ServerUrlBox.Text = savedTarget;

                    loginSeen = new TaskCompletionSource<(bool ServerPage, bool LoginPage)>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    observer = new LoginWindowObserver(window.Dispatcher, loginSeen);
                    using var closer = new MessageBoxCloser();
                    saveStarted.TrySetResult();
                    saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await loginSeen.Task.WaitAsync(TimeSpan.FromSeconds(30));
                }
                finally
                {
                    window.Close();
                    observer?.Dispose();
                    CloseLoginWindows();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }
            });

            probeStore.Release.TrySetResult();
            await oldProbe.WaitAsync(TimeSpan.FromSeconds(15));

            AssertDefaultConfigUnchanged();
            var persisted = DaemonConfig.Load();
            Assert.Equal(savedTarget, persisted.ServerUrl);
            Assert.Equal(string.Empty, persisted.VerifiedServerUrl);
            using var tempConfig = JsonDocument.Parse(File.ReadAllText(_configPath));
            Assert.Equal(
                savedTarget,
                tempConfig.RootElement.GetProperty("ServerUrl").GetString());
            Assert.Equal(savedTarget + "/api/v1", auth.ServerUrl);
            Assert.False(auth.IsAuthenticated);
            Assert.False(File.Exists(_tokenPath));
            Assert.Single(probeHandler.Requests);
            var reopenedStore = new DaemonAccountPreferencesStore();
            Assert.Equal(savedTarget, reopenedStore.ReadServerUrl());
            Assert.True(string.IsNullOrEmpty(reopenedStore.ReadVerifiedServerUrl()));
            Assert.NotNull(loginSeen);
            var observed = await loginSeen!.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(observed.ServerPage);
            Assert.False(observed.LoginPage);
        }
        finally
        {
            autoRelease.Cancel();
            try
            {
                await autoReleaseTask;
            }
            catch (OperationCanceledException)
            {
            }

            SwapServices(previousServices);
        }
    }

    [HostedWindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void M04SettingsRegistersAndRemovesRealWindowsLogonTask(bool upgradeLegacy)
    {
        var scheduler = new ScheduledTaskService();
        var daemon = ScheduledTaskService.DaemonTaskPath;
        foreach (var path in new[] { daemon, ScheduledTaskService.KeyStatsTaskPath, ScheduledTaskService.LegacyTaskFull })
            Assert.Equal(ScheduledTaskState.Missing, scheduler.GetTaskState(path));
        foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            using var run = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            Assert.Null(run?.GetValue("PIM"));
            Assert.Null(run?.GetValue("KeyStats"));
        }
        var api = new ApiClient(() => new StatusHandler());
        using var services = BuildServices(api, new AuthService(api, _tokenPath));
        var previous = SwapServices(services);
        using var closer = new MessageBoxCloser();
        try
        {
            if (upgradeLegacy)
            {
                var legacy = new DefaultSchtasksRunner().Exec("/create", "/tn", daemon, "/tr",
                    $"\"{Environment.ProcessPath}\"", "/sc", "onlogon", "/rl", "highest");
                Assert.True(legacy.ExitCode == 0, legacy.Output);
                Assert.Equal(ScheduledTaskState.Enabled, scheduler.GetTaskState(daemon));
            }
            _wpf.Run(() =>
            {
                var window = new StatusWindow();
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    SelectSettingsTab(window, "Maintenance");
                    window.UpdateLayout();
                    Assert.True(window.AutoStartCheckBox.IsVisible);
                    Assert.False(window.AutoStartCheckBox.IsChecked);
                    window.AutoStartCheckBox.IsChecked = true;
                    Assert.True(DaemonConfig.Load().AutoStart, string.Join("; ", closer.Texts));
                    Assert.Equal(ScheduledTaskState.Enabled, AutoStartManager.GetState());
                    var result = new DefaultSchtasksRunner().Exec("/query", "/tn", daemon, "/xml");
                    Assert.Equal(0, result.ExitCode);
                    var xmlText = result.Output.Replace("\0", "");
                    var start = xmlText.IndexOf('<');
                    Assert.True(start >= 0, "Task Scheduler did not return a task XML document.");
                    var xml = System.Xml.Linq.XDocument.Parse(xmlText[start..]);
                    var task = xml.Root!;
                    var ns = task.Name.Namespace;
                    Assert.NotNull(task.Element(ns + "Triggers")?.Element(ns + "LogonTrigger"));
                    var action = Assert.Single(task.Element(ns + "Actions")!.Elements(ns + "Exec"));
                    var executable = action.Element(ns + "Command")!.Value.Trim('"');
                    Assert.Equal(Environment.ProcessPath, executable, ignoreCase: true);
                    Assert.Equal("--background", action.Element(ns + "Arguments")?.Value);
                    Console.WriteLine($"[M04] registration=enabled trigger=Logon exe={Path.GetFileName(executable)} "
                        + $"args={action.Element(ns + "Arguments")?.Value ?? "(none)"} pid={Environment.ProcessId}");
                    window.AutoStartCheckBox.IsChecked = false;
                    var after = new DefaultSchtasksRunner().Exec("/query", "/tn", daemon);
                    Assert.False(DaemonConfig.Load().AutoStart, $"checkbox={window.AutoStartCheckBox.IsChecked}; "
                        + $"actual task query={after.ExitCode}:{after.Output}; dialogs={string.Join("; ", closer.Texts)}");
                    Assert.Equal(ScheduledTaskState.Missing, scheduler.GetTaskState(daemon));
                    Assert.True(window.IsVisible);
                    Assert.Equal(0, closer.SeenCount);
                    Console.WriteLine($"[M04] registration=missing persisted=false settings=visible pid={Environment.ProcessId}");
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            SwapServices(previous);
            if (scheduler.TaskExists(daemon))
                Assert.True(scheduler.TryDeleteTask(daemon));
        }
    }

    [Fact]
    public async Task AutoStartOffWhileProbeSnapshotPaused_IsNotRestoredByLateProbeCommit()
    {
        const string target = "https://pim.example.test";

        var config = DaemonConfig.Load();
        config.ServerUrl = target;
        config.VerifiedServerUrl = target;
        config.ProbeTicket = string.Empty;
        config.ProbeTicketServerUrl = string.Empty;
        config.AutoStart = false;
        Assert.True(config.TrySave(out var saveError), saveError);

        var statusHandler = new StatusHandler();
        var api = new ApiClient(() => statusHandler);
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var autoStart = new AutoStartTestScope();
        using var probeStore = new GatedProductionPreferencesStore();
        var probeHandler = new VersionOnlyHandler();
        try
        {
            await _wpf.RunAsync(async () =>
            {
                var statusWindow = new StatusWindow();
                LoginWindow? probeWindow = null;
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();
                    Assert.False(statusWindow.AutoStartCheckBox.IsChecked == true);

                    // 先把旧快照变成 AutoStart=true；探测提交随后会读取并暂停。
                    statusWindow.AutoStartCheckBox.IsChecked = true;
                    Assert.True(DaemonConfig.Load().AutoStart);

                    probeWindow = new LoginWindow(
                        auth,
                        probeStore,
                        () => new ApiClient(() => probeHandler),
                        startAtServerPage: true,
                        dialogMode: false);
                    probeWindow.Show();
                    probeWindow.UpdateLayout();
                    Assert.Equal(target, probeWindow.ServerUrlBox.Text);
                    probeWindow.ConnectButton.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    await probeStore.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    Assert.Single(probeHandler.Requests);

                    var probeOperation = probeWindow.ActiveOperation;
                    probeWindow.Close();

                    var releaseTask = Task.Run(async () =>
                    {
                        await autoStart.FalseCalled.Task.WaitAsync(
                            TimeSpan.FromSeconds(10));
                        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
                        while (DateTime.UtcNow < deadline)
                        {
                            if (!DaemonConfig.Load().AutoStart)
                            {
                                break;
                            }

                            await Task.Delay(TimeSpan.FromMilliseconds(25));
                        }

                        probeStore.Release.TrySetResult();
                    });

                    // 旧实现绕过 ConfigGate，会立刻把 false 写盘；修复后的保存入口
                    // 会阻塞到旧探测提交释放，再由它读到最新配置。
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    await releaseTask.WaitAsync(TimeSpan.FromSeconds(15));
                    await probeOperation.WaitAsync(TimeSpan.FromSeconds(15));

                    var autoStartAfterRelease = DaemonConfig.Load().AutoStart;
                    Assert.False(
                        autoStartAfterRelease,
                        $"AutoStart expected=false actual={autoStartAfterRelease}; "
                        + $"setters={autoStart.DescribeCalls()}; "
                        + $"probe requests={probeHandler.Requests.Count}");
                }
                finally
                {
                    statusWindow.Close();
                    probeWindow?.Close();
                    CloseLoginWindows();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }
            });

            AssertDefaultConfigUnchanged();
            var persisted = DaemonConfig.Load();
            Assert.False(
                persisted.AutoStart,
                $"AutoStart expected=false actual={persisted.AutoStart}; "
                + $"setters={autoStart.DescribeCalls()}");
            Assert.Equal(target, persisted.ServerUrl);
            Assert.Equal(target, persisted.VerifiedServerUrl);
            Assert.Equal(string.Empty, persisted.ProbeTicket);
            Assert.Equal(string.Empty, persisted.ProbeTicketServerUrl);
            var reopenedStore = new DaemonAccountPreferencesStore();
            Assert.Equal(target, reopenedStore.ReadServerUrl());
            Assert.Equal(target, reopenedStore.ReadVerifiedServerUrl());
            Assert.Equal(new[] { true, false }, autoStart.Calls);
        }
        finally
        {
            probeStore.Release.TrySetResult();
            SwapServices(previousServices);
        }
    }

    [HostedWindowsTheory]
    [InlineData(true)]
    public void M04LegacyTaskUpgrade_RestoresTheOriginalActionWhenConfigWriteFails(bool spacedPath)
    {
        Assert.True(spacedPath);
        var scheduler = new ScheduledTaskService();
        var daemon = ScheduledTaskService.DaemonTaskPath;
        Assert.Equal(ScheduledTaskState.Missing, scheduler.GetTaskState(daemon));
        var root = Directory.CreateTempSubdirectory("PIM M04 rollback ");
        var executable = Path.Combine(root.FullName, "Windows client", "Pim.Client.App.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        File.Copy(Environment.ProcessPath!, executable);
        var executableSha = System.Security.Cryptography.SHA256.HashData(
            File.ReadAllBytes(executable));
        var previousExecutable = TaskSchedulerAutoStartManager.TestExecutablePath;
        TaskSchedulerAutoStartManager.TestExecutablePath = executable;
        var api = new ApiClient(() => new StatusHandler());
        using var services = BuildServices(api, new AuthService(api, _tokenPath));
        var previousServices = SwapServices(services);
        using var closer = new MessageBoxCloser();
        try
        {
            var config = DaemonConfig.Load();
            config.ServerUrl = "https://pim.example.test";
            config.AutoStart = false;
            Assert.True(config.TrySave(out var saveError), saveError);

            var create = new DefaultSchtasksRunner().Exec(
                "/create",
                "/tn", daemon,
                "/tr", $"\"{executable}\"",
                "/sc", "onlogon",
                "/rl", "highest");
            Assert.True(create.ExitCode == 0, create.Output);
            Assert.Equal(ScheduledTaskState.Enabled, scheduler.GetTaskState(daemon));
            var before = ReadTaskDefinition(daemon);
            var beforeAction = Assert.Single(
                before.Element(before.Name.Namespace + "Actions")!
                    .Elements(before.Name.Namespace + "Exec"));
            Assert.Equal(
                executable,
                beforeAction.Element(before.Name.Namespace + "Command")!.Value.Trim('"'),
                ignoreCase: true);
            Assert.True(
                string.IsNullOrWhiteSpace(
                    beforeAction.Element(before.Name.Namespace + "Arguments")?.Value),
                "the fixture must be an enabled legacy task without --background");
            Assert.NotNull(
                before.Element(before.Name.Namespace + "Triggers")?
                    .Element(before.Name.Namespace + "LogonTrigger"));
            var beforeRunLevel = before.Element(before.Name.Namespace + "Principals")?
                .Element(before.Name.Namespace + "Principal")?
                .Element(before.Name.Namespace + "RunLevel")?.Value;

            _wpf.Run(() =>
            {
                var window = new StatusWindow();
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    SelectSettingsTab(window, "Maintenance");
                    window.UpdateLayout();
                    Assert.False(window.AutoStartCheckBox.IsChecked == true);
                    var configBeforeToggle = File.ReadAllBytes(_configPath);
                    BlockConfigWrites();

                    window.AutoStartCheckBox.IsChecked = true;
                    window.UpdateLayout();

                    Assert.False(DaemonConfig.Load().AutoStart);
                    Assert.Equal(ScheduledTaskState.Enabled, scheduler.GetTaskState(daemon));
                    var after = ReadTaskDefinition(daemon);
                    var afterAction = Assert.Single(
                        after.Element(after.Name.Namespace + "Actions")!
                            .Elements(after.Name.Namespace + "Exec"));
                    Assert.Equal(
                        executable,
                        afterAction.Element(after.Name.Namespace + "Command")!.Value.Trim('"'),
                        ignoreCase: true);
                    var afterArguments = afterAction
                        .Element(after.Name.Namespace + "Arguments")?.Value;
                    Assert.True(
                        string.IsNullOrWhiteSpace(afterArguments),
                        "配置写失败后必须恢复旧无参动作，不能把已升级的 --background 当作回滚成功："
                        + $"arguments={afterArguments ?? "(none)"}; xml={after}");
                    Assert.NotNull(
                        after.Element(after.Name.Namespace + "Triggers")?
                            .Element(after.Name.Namespace + "LogonTrigger"));
                    Assert.Equal(
                        beforeRunLevel,
                        after.Element(after.Name.Namespace + "Principals")?
                            .Element(after.Name.Namespace + "Principal")?
                            .Element(after.Name.Namespace + "RunLevel")?.Value);
                    // The exact task was restored and is enabled again; the
                    // checkbox follows the live system task, while the
                    // persisted config below must stay at the pre-toggle
                    // value because the write failed.
                    Assert.True(window.AutoStartCheckBox.IsChecked == true);
                    Assert.Equal(configBeforeToggle, File.ReadAllBytes(_configPath));
                    Assert.Equal(
                        executableSha,
                        System.Security.Cryptography.SHA256.HashData(
                            File.ReadAllBytes(executable)));
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                    Assert.DoesNotContain(
                        closer.Texts,
                        text => text.Contains("回滚失败", StringComparison.Ordinal));
                    Console.WriteLine(
                        $"[M04] rollback restored legacy action: exe={Path.GetFileName(executable)} "
                        + $"arguments={afterArguments ?? "(none)"} state=Enabled");
                }
                finally
                {
                    window.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }
            });
        }
        finally
        {
            TaskSchedulerAutoStartManager.TestExecutablePath = previousExecutable;
            SwapServices(previousServices);
            UnblockConfigWrites();
            if (scheduler.TaskExists(daemon))
            {
                Assert.True(scheduler.TryDeleteTask(daemon));
            }

            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task M04DisableLegacyTask_ConfigWriteFailureRestoresTheExactTaskDefinition()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        using var services = BuildServices(api, new AuthService(api, _tokenPath));
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(FakeScheduledTaskState.Enabled);
        using var closer = new MessageBoxCloser();
        const string executable = @"C:\Program Files\PIM\Pim.Client.App.exe";
        tasks.Runner.DaemonXml = M04TaskXml(
            executable,
            arguments: null,
            trigger: "LogonTrigger",
            runLevel: "HighestAvailable");
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();
                    Assert.True(statusWindow.AutoStartCheckBox.IsChecked == true);

                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    Assert.Equal(
                        FakeScheduledTaskState.Enabled,
                        tasks.Runner.State);
                    var restored = System.Xml.Linq.XDocument.Parse(
                        tasks.Runner.DaemonXml!);
                    var ns = restored.Root!.Name.Namespace;
                    var action = Assert.Single(
                        restored.Root.Element(ns + "Actions")!
                            .Elements(ns + "Exec"));
                    Assert.Equal(
                        executable,
                        action.Element(ns + "Command")!.Value);
                    Assert.True(
                        string.IsNullOrWhiteSpace(
                            action.Element(ns + "Arguments")?.Value),
                        "关闭自启后配置写失败必须恢复原无参动作，不能用 --background 重建："
                        + tasks.Runner.DaemonXml);
                    Assert.NotNull(
                        restored.Root.Element(ns + "Triggers")?
                            .Element(ns + "LogonTrigger"));
                    Assert.Equal(
                        "HighestAvailable",
                        restored.Root.Element(ns + "Principals")?
                            .Element(ns + "Principal")?
                            .Element(ns + "RunLevel")?.Value);
                    Assert.Equal(
                        "true",
                        restored.Root.Element(ns + "Settings")?
                            .Element(ns + "Enabled")?.Value);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task M04UnreadableTaskSnapshot_ConfigWriteFailureDoesNotRebuildTheDefaultTask()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        using var services = BuildServices(api, new AuthService(api, _tokenPath));
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(FakeScheduledTaskState.Enabled);
        using var closer = new MessageBoxCloser();
        tasks.Runner.DaemonXml =
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
            + "<Settings><Enabled>true</Enabled></Settings></Task>";
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    Assert.Equal(
                        FakeScheduledTaskState.Missing,
                        tasks.Runner.State);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("回滚失败", StringComparison.Ordinal)
                            && text.Contains("快照", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task M04RegistryBackendConfigWriteFailureRestoresTheOriginalRegistration(
        bool initiallyEnabled)
    {
        const string executable = @"C:\Program Files\PIM\Pim.Client.App.exe";
        var legacyCommand = $"\"{executable}\"";
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = initiallyEnabled;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        using var services = BuildServices(api, new AuthService(api, _tokenPath));
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.RegistryValue = initiallyEnabled ? legacyCommand : null;
        var previousExecutable = TaskSchedulerAutoStartManager.TestExecutablePath;
        TaskSchedulerAutoStartManager.TestExecutablePath = executable;
        using var closer = new MessageBoxCloser();
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();
                    Assert.Equal(
                        initiallyEnabled,
                        statusWindow.AutoStartCheckBox.IsChecked == true);

                    statusWindow.AutoStartCheckBox.IsChecked = !initiallyEnabled;
                    statusWindow.UpdateLayout();

                    Assert.Equal(
                        initiallyEnabled,
                        tasks.RegistryRegistered);
                    Assert.Equal(
                        initiallyEnabled ? "Enabled" : "Disabled",
                        tasks.DescribeRegistryState());
                    Assert.Equal(
                        initiallyEnabled ? legacyCommand : null,
                        tasks.RegistryValue);
                    Assert.Equal(initiallyEnabled, DaemonConfig.Load().AutoStart);
                    Assert.Equal(
                        initiallyEnabled,
                        statusWindow.AutoStartCheckBox.IsChecked == true);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                    Assert.DoesNotContain(
                        closer.Texts,
                        text => text.Contains("回滚失败", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows
                                 .OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            TaskSchedulerAutoStartManager.TestExecutablePath = previousExecutable;
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public void M04RegistryReadFailure_GetStateIsUnknown()
    {
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.QueueRegistryReadFailure();

        var state = AutoStartManager.GetState();

        Assert.True(
            state == ScheduledTaskState.Unknown,
            "a registry read failure must stay Unknown instead of becoming Disabled: "
            + $"state={state}; value={tasks.RegistryValue ?? "(none)"}; "
            + $"failedReads={tasks.RegistryFailedReads}");
    }

    [Fact]
    public void M04RegistryExpandString_GetStateUsesWindowsDefaultExpansion()
    {
        const string executable = FakeTaskSchedulerScope.RegistryExecutable;
        var variableName = "PIM_M04_EXPAND_" + Guid.NewGuid().ToString("N");
        var rawCommand = $"\"%{variableName}%\"";
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        var previousExecutable = TaskSchedulerAutoStartManager.TestExecutablePath;
        var previousVariable = Environment.GetEnvironmentVariable(variableName);
        try
        {
            Environment.SetEnvironmentVariable(variableName, executable);
            TaskSchedulerAutoStartManager.TestExecutablePath = executable;
            tasks.SetRegistryValue(rawCommand, RegistryValueKind.ExpandString);

            var state = AutoStartManager.GetState();

            Assert.True(
                state == ScheduledTaskState.Enabled,
                "REG_EXPAND_SZ must be compared using the Windows default "
                + "environment expansion instead of being treated as Disabled: "
                + $"state={state}; raw={tasks.RegistryValue}; "
                + $"kind={tasks.RegistryKind}; "
                + $"expanded={tasks.ExpandedRegistryValue}");
        }
        finally
        {
            TaskSchedulerAutoStartManager.TestExecutablePath = previousExecutable;
            Environment.SetEnvironmentVariable(variableName, previousVariable);
        }
    }

    [Fact]
    public async Task M04RegistryExpandString_ConfigWriteFailureRestoresKindRawTextAndExpansion()
    {
        const string executable = FakeTaskSchedulerScope.RegistryExecutable;
        var variableName = "PIM_M04_EXPAND_" + Guid.NewGuid().ToString("N");
        var rawCommand = $"\"%{variableName}%\"";
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        using var services = BuildServices(api, new AuthService(api, _tokenPath));
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.SetRegistryValue(rawCommand, RegistryValueKind.ExpandString);
        var previousExecutable = TaskSchedulerAutoStartManager.TestExecutablePath;
        var previousVariable = Environment.GetEnvironmentVariable(variableName);
        using var closer = new MessageBoxCloser();
        try
        {
            Environment.SetEnvironmentVariable(variableName, executable);
            TaskSchedulerAutoStartManager.TestExecutablePath = executable;
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();
                    Assert.True(statusWindow.AutoStartCheckBox.IsChecked == true);

                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    Assert.Equal(rawCommand, tasks.RegistryValue);
                    Assert.True(
                        tasks.RegistryKind == RegistryValueKind.ExpandString,
                        "rollback must restore REG_EXPAND_SZ, not downgrade it to "
                        + "REG_SZ: "
                        + $"value={tasks.RegistryValue}; kind={tasks.RegistryKind}");
                    Assert.Equal($"\"{executable}\"", tasks.ExpandedRegistryValue);
                    var lastWrite = tasks.LastRegistryWrite;
                    Assert.NotNull(lastWrite);
                    Assert.Equal(
                        RegistryValueKind.ExpandString,
                        tasks.LastRegistryWriteKind!.Value);
                    Assert.Equal(rawCommand, lastWrite.Value.Value);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                    Assert.DoesNotContain(
                        closer.Texts,
                        text => text.Contains("回滚失败", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows
                                 .OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            TaskSchedulerAutoStartManager.TestExecutablePath = previousExecutable;
            Environment.SetEnvironmentVariable(variableName, previousVariable);
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public void M04RegistryUnsupportedType_GetStateIsUnknownAndNoSnapshot()
    {
        const string rawBytes = "M04-UNSUPPORTED-REGISTRY-VALUE";
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.SetRegistryData(
            rawBytes,
            RegistryValueKind.Binary);

        var state = AutoStartManager.GetState();

        Assert.True(
            state == ScheduledTaskState.Unknown,
            "an existing unsupported registry value must not become Disabled: "
            + $"state={state}; exists={tasks.RegistryExists}; "
            + $"kind={tasks.RegistryKind}; value={tasks.RegistryValue ?? "(none)"}; "
            + $"reads={tasks.RegistryReads}");
        var snapshot =
            TaskSchedulerAutoStartManager.TryCaptureRegistryAutoStartSnapshot();
        Assert.True(
            snapshot is null,
            "an existing unsupported registry value must not become Absent: "
            + $"snapshot={snapshot}; exists={tasks.RegistryExists}; "
            + $"kind={tasks.RegistryKind}; value={tasks.RegistryValue ?? "(none)"}");
    }

    [Fact]
    public async Task M04RegistryUnsupportedType_ConfigWriteFailureKeepsOriginalValue()
    {
        const string rawBytes = "M04-UNSUPPORTED-REGISTRY-VALUE";
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = false;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        using var services = BuildServices(api, new AuthService(api, _tokenPath));
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.SetRegistryData(
            rawBytes,
            RegistryValueKind.Binary);
        using var closer = new MessageBoxCloser();
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    statusWindow.AutoStartCheckBox.IsChecked = true;
                    statusWindow.UpdateLayout();

                    Assert.True(
                        tasks.RegistryExists,
                        "the unsupported registry value must remain present after "
                        + "the failed configuration save");
                    Assert.Equal(
                        RegistryValueKind.Binary,
                        tasks.RegistryKind);
                    Assert.Equal(rawBytes, tasks.RegistryValue);
                    Assert.DoesNotContain(
                        tasks.RegistryWrites,
                        enabled => enabled);
                    Assert.False(DaemonConfig.Load().AutoStart);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未执行系统修改", StringComparison.Ordinal)
                            && text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows
                                 .OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public void M04RegistryUnhandledType_GetValueReturnsDefaultNull_StateIsUnknown()
    {
        // REG_LINK (kind 6) is the unhandled type in .NET 8: GetValue returns
        // the caller-supplied default (null) instead of byte[]. REG_BINARY
        // returns byte[] and would not reproduce the old Absent misread.
        var regLink = (RegistryValueKind)6;
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true,
            useLowLevelRegistrySeam: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.SetRegistryUnhandledTypeValue(
            "M04-UNHANDLED-REGISTRY-VALUE",
            regLink);

        var state = AutoStartManager.GetState();

        Assert.True(
            state == ScheduledTaskState.Unknown,
            "PIM exists with an unhandled kind whose GetValue returns the default "
            + "null; the strict production read must classify it Unknown, not "
            + "Absent/Disabled: "
            + $"state={state}; operations=[{tasks.DescribeRegistryOperations()}]; "
            + $"exists={tasks.RegistryExists}; kind={tasks.RegistryKind}");
        Assert.Equal(
            ["OpenSubKey", "GetValueNames", "GetValueKind"],
            tasks.RegistryOperations);
        Assert.Null(TaskSchedulerAutoStartManager.TryCaptureRegistryAutoStartSnapshot());
        Assert.Equal(
            ["OpenSubKey", "GetValueNames", "GetValueKind",
             "OpenSubKey", "GetValueNames", "GetValueKind"],
            tasks.RegistryOperations);
    }

    [Fact]
    public async Task M04RegistryUnhandledType_ConfigWriteFailureKeepsOriginalRegistration()
    {
        var regLink = (RegistryValueKind)6;
        const string rawBytes = "M04-UNHANDLED-REGISTRY-VALUE";
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = false;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        using var services = BuildServices(api, new AuthService(api, _tokenPath));
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true,
            useLowLevelRegistrySeam: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.SetRegistryUnhandledTypeValue(rawBytes, regLink);
        using var closer = new MessageBoxCloser();
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    statusWindow.AutoStartCheckBox.IsChecked = true;
                    statusWindow.UpdateLayout();

                    Assert.True(tasks.RegistryExists);
                    Assert.Equal(regLink, tasks.RegistryKind);
                    Assert.Equal(rawBytes, tasks.RegistryValue);
                    Assert.DoesNotContain(tasks.RegistryWrites, enabled => enabled);
                    Assert.False(DaemonConfig.Load().AutoStart);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未执行系统修改", StringComparison.Ordinal)
                            && text.Contains("未保存", StringComparison.Ordinal));
                    Assert.DoesNotContain(
                        closer.Texts,
                        text => text.Contains("回滚成功", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows
                                 .OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public void M04RegistryPimAbsent_GetStateIsDisabledThroughLowLevelSeam()
    {
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true,
            useLowLevelRegistrySeam: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";

        Assert.Equal(ScheduledTaskState.Disabled, AutoStartManager.GetState());
        Assert.Equal(
            ["OpenSubKey", "GetValueNames"],
            tasks.RegistryOperations);
        Assert.Equal(
            RegistryAutoStartSnapshot.Absent,
            TaskSchedulerAutoStartManager.TryCaptureRegistryAutoStartSnapshot());
    }

    [Fact]
    public void M04RegistryKindChangesAfterRead_StateIsUnknownThroughLowLevelSeam()
    {
        var executable = FakeTaskSchedulerScope.RegistryExecutable;
        var rawCommand = $"\"{executable}\"";
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true,
            useLowLevelRegistrySeam: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.SetRegistryValue(rawCommand, RegistryValueKind.String);
        tasks.QueueRegistryKindAfterRead(RegistryValueKind.ExpandString);

        Assert.Equal(ScheduledTaskState.Unknown, AutoStartManager.GetState());
        Assert.Equal(
            ["OpenSubKey", "GetValueNames", "GetValueKind", "GetValue", "GetValueKind"],
            tasks.RegistryOperations);
    }

    [Fact]
    public void M04RegistryLowLevelOperationFailures_StateIsUnknownThroughLowLevelSeam()
    {
        using (var namesFail = new FakeTaskSchedulerScope(
                   FakeScheduledTaskState.Missing,
                   probeSchtasksAvailability: true,
                   useLowLevelRegistrySeam: true))
        {
            namesFail.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
            namesFail.SetRegistryValue("\"C:\\Program Files\\PIM\\Pim.Client.App.exe\"",
                RegistryValueKind.String);
            namesFail.QueueRegistryValueNamesFailure(
                new InvalidOperationException("simulated enumeration failure"));
            Assert.Equal(ScheduledTaskState.Unknown, AutoStartManager.GetState());
            Assert.Equal(["OpenSubKey", "GetValueNames"], namesFail.RegistryOperations);
        }

        using (var kindFail = new FakeTaskSchedulerScope(
                   FakeScheduledTaskState.Missing,
                   probeSchtasksAvailability: true,
                   useLowLevelRegistrySeam: true))
        {
            kindFail.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
            kindFail.SetRegistryValue("\"C:\\Program Files\\PIM\\Pim.Client.App.exe\"",
                RegistryValueKind.String);
            kindFail.QueueRegistryGetValueKindFailure(
                new InvalidOperationException("simulated kind failure"));
            Assert.Equal(ScheduledTaskState.Unknown, AutoStartManager.GetState());
            Assert.Equal(
                ["OpenSubKey", "GetValueNames", "GetValueKind"],
                kindFail.RegistryOperations);
        }

        using (var valueFail = new FakeTaskSchedulerScope(
                   FakeScheduledTaskState.Missing,
                   probeSchtasksAvailability: true,
                   useLowLevelRegistrySeam: true))
        {
            valueFail.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
            valueFail.SetRegistryValue("\"C:\\Program Files\\PIM\\Pim.Client.App.exe\"",
                RegistryValueKind.String);
            valueFail.QueueRegistryGetValueFailure(
                new InvalidOperationException("simulated value failure"));
            Assert.Equal(ScheduledTaskState.Unknown, AutoStartManager.GetState());
            Assert.Equal(
                ["OpenSubKey", "GetValueNames", "GetValueKind", "GetValue"],
                valueFail.RegistryOperations);
        }
    }

    [Fact]
    public void M04RegistryNonStringGetValue_StateIsUnknownThroughLowLevelSeam()
    {
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true,
            useLowLevelRegistrySeam: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.SetRegistryValue("\"C:\\Program Files\\PIM\\Pim.Client.App.exe\"",
            RegistryValueKind.String);
        tasks.SetRegistryGetValueResult(new byte[] { 1, 2, 3 });

        Assert.Equal(ScheduledTaskState.Unknown, AutoStartManager.GetState());
        Assert.Equal(
            ["OpenSubKey", "GetValueNames", "GetValueKind", "GetValue"],
            tasks.RegistryOperations);
    }

    [Fact]
    public void M04RegistryEmptyGetValue_StateIsUnknownThroughLowLevelSeam()
    {
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true,
            useLowLevelRegistrySeam: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.SetRegistryValue("\"C:\\Program Files\\PIM\\Pim.Client.App.exe\"",
            RegistryValueKind.String);
        tasks.SetRegistryGetValueResult("   ");

        Assert.Equal(ScheduledTaskState.Unknown, AutoStartManager.GetState());
        Assert.Equal(
            ["OpenSubKey", "GetValueNames", "GetValueKind", "GetValue"],
            tasks.RegistryOperations);
    }

    [Fact]
    public void M04RegistryValueDisappearsAfterRead_StateIsUnknownThroughLowLevelSeam()
    {
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true,
            useLowLevelRegistrySeam: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.SetRegistryValue("\"\\\\server\\share\\Pim.Client.App.exe\"",
            RegistryValueKind.String);
        tasks.QueueRegistryKindAfterReadDisappearance();

        Assert.Equal(ScheduledTaskState.Unknown, AutoStartManager.GetState());
        Assert.Equal(
            ["OpenSubKey", "GetValueNames", "GetValueKind", "GetValue", "GetValueKind"],
            tasks.RegistryOperations);
    }

    [Fact]
    public void M04RegistryAbsentConfirmation_UsesStrictExistenceEvidence()
    {
        var rawCommand = "\"C:\\Program Files\\PIM\\Pim.Client.App.exe\"";
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";

        Assert.False(tasks.RegistryExists);
        var absentSnapshot =
            TaskSchedulerAutoStartManager.TryCaptureRegistryAutoStartSnapshot();
        Assert.Equal(RegistryAutoStartSnapshot.Absent, absentSnapshot);
        Assert.Equal(ScheduledTaskState.Disabled, AutoStartManager.GetState());

        tasks.SetRegistryValue(rawCommand, RegistryValueKind.String);
        Assert.True(tasks.RegistryExists);
        Assert.True(
            TaskSchedulerAutoStartManager.TryRestoreRegistryAutoStartSnapshot(
                absentSnapshot!.Value));
        Assert.False(tasks.RegistryExists);
        Assert.Null(tasks.RegistryValue);
        Assert.Equal(RegistryValueKind.None, tasks.RegistryKind);
        var after = TaskSchedulerAutoStartManager.TryCaptureRegistryAutoStartSnapshot();
        Assert.Equal(RegistryAutoStartSnapshot.Absent, after);
        Assert.Equal(ScheduledTaskState.Disabled, AutoStartManager.GetState());
    }

    [Fact]
    public void M04RegistrySnapshotReadFailure_ReturnsNull()
    {
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.RegistryValue = "\"C:\\Program Files\\PIM\\Pim.Client.App.exe\"";
        tasks.QueueRegistryReadFailure();

        var snapshot = TaskSchedulerAutoStartManager.TryCaptureRegistryAutoStartSnapshot();

        Assert.True(
            snapshot is null,
            "an unreadable registry value must not become a recoverable Disabled snapshot: "
            + $"snapshot={snapshot}; value={tasks.RegistryValue ?? "(none)"}; "
            + $"failedReads={tasks.RegistryFailedReads}");
    }

    [Fact]
    public async Task M04RegistrySnapshotReadFailure_ConfigWriteFailureDoesNotClaimRollback()
    {
        const string executable = @"C:\Program Files\PIM\Pim.Client.App.exe";
        var legacyCommand = $"\"{executable}\"";
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        using var services = BuildServices(api, new AuthService(api, _tokenPath));
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.RegistryValue = legacyCommand;
        var previousExecutable = TaskSchedulerAutoStartManager.TestExecutablePath;
        TaskSchedulerAutoStartManager.TestExecutablePath = executable;
        using var closer = new MessageBoxCloser();
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();
                    Assert.True(statusWindow.AutoStartCheckBox.IsChecked == true);

                    tasks.QueueRegistryRead(RegistryAutoStartSnapshot.Existing(legacyCommand));
                    tasks.QueueRegistryReadFailure();
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    Assert.Null(tasks.RegistryValue);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("回滚失败", StringComparison.Ordinal)
                            && text.Contains("快照", StringComparison.Ordinal));
                    Assert.DoesNotContain(
                        closer.Texts,
                        text => text.Contains("回滚成功", StringComparison.Ordinal));
                    Assert.False(statusWindow.AutoStartCheckBox.IsChecked == true);
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows
                                 .OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });
        }
        finally
        {
            TaskSchedulerAutoStartManager.TestExecutablePath = previousExecutable;
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public void M04RegistryRestore_RestoresTheExactLegacyCommandAndConfirmedAbsence()
    {
        const string executable = @"C:\Program Files\PIM\Pim.Client.App.exe";
        var legacyCommand = $"\"{executable}\"";
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";

        tasks.RegistryValue = legacyCommand;
        var enabledSnapshot =
            TaskSchedulerAutoStartManager.TryCaptureRegistryAutoStartSnapshot();
        Assert.Equal(
            RegistryAutoStartSnapshot.Existing(legacyCommand),
            enabledSnapshot);
        tasks.RegistryValue = AppLaunchCommand.BackgroundCommandLine(executable);

        Assert.True(
            TaskSchedulerAutoStartManager.TryRestoreRegistryAutoStartSnapshot(
                enabledSnapshot!.Value));
        Assert.Equal(legacyCommand, tasks.RegistryValue);
        Assert.Equal(
            RegistryAutoStartSnapshot.Existing(legacyCommand),
            tasks.LastRegistryWrite);

        tasks.RegistryValue = null;
        var absentSnapshot =
            TaskSchedulerAutoStartManager.TryCaptureRegistryAutoStartSnapshot();
        Assert.Equal(RegistryAutoStartSnapshot.Absent, absentSnapshot);
        tasks.RegistryValue = AppLaunchCommand.BackgroundCommandLine(executable);

        Assert.True(
            TaskSchedulerAutoStartManager.TryRestoreRegistryAutoStartSnapshot(
                absentSnapshot!.Value));
        Assert.Null(tasks.RegistryValue);
        Assert.Equal(RegistryAutoStartSnapshot.Absent, tasks.LastRegistryWrite);
    }

    [Fact]
    public void M04RegistryRestore_WriteOrReadbackFailureIsNotReportedAsSuccess()
    {
        const string executable = @"C:\Program Files\PIM\Pim.Client.App.exe";
        var legacyCommand = $"\"{executable}\"";
        var backgroundCommand = AppLaunchCommand.BackgroundCommandLine(executable);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Missing,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput = "ERROR: schtasks not found";
        tasks.RegistryValue = legacyCommand;
        var snapshot =
            TaskSchedulerAutoStartManager.TryCaptureRegistryAutoStartSnapshot();
        Assert.NotNull(snapshot);

        tasks.RegistryValue = backgroundCommand;
        tasks.FailNextRegistryWrite = true;
        Assert.False(
            TaskSchedulerAutoStartManager.TryRestoreRegistryAutoStartSnapshot(
                snapshot!.Value));
        Assert.Equal(backgroundCommand, tasks.RegistryValue);

        tasks.FailNextRegistryWrite = false;
        tasks.QueueRegistryRead(
            RegistryAutoStartSnapshot.Existing(backgroundCommand));
        Assert.False(
            TaskSchedulerAutoStartManager.TryRestoreRegistryAutoStartSnapshot(
                snapshot.Value));
        Assert.Equal(legacyCommand, tasks.RegistryValue);
    }

    [Fact]
    public async Task StatusWindowSavesAutoStartAndNewTargetBeforeProbeCommit_KeepsLatestState()
    {
        const string oldTarget = "https://a.example.test";
        const string newTarget = "https://b.example.test";

        var config = DaemonConfig.Load();
        config.ServerUrl = oldTarget;
        config.VerifiedServerUrl = oldTarget;
        config.ProbeTicket = string.Empty;
        config.ProbeTicketServerUrl = string.Empty;
        config.AutoStart = false;
        Assert.True(config.TrySave(out var saveError), saveError);

        var statusHandler = new StatusHandler();
        var api = new ApiClient(() => statusHandler);
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var autoStart = new AutoStartTestScope();
        using var probeStore = new GatedProductionPreferencesStore();
        var probeHandler = new VersionOnlyHandler();
        try
        {
            TaskCompletionSource<(bool ServerPage, bool LoginPage)>? loginSeen = null;
            LoginWindowObserver? observer = null;
            await _wpf.RunAsync(async () =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    // 状态窗口先完成自启关闭与目标切换，探测随后只能提交当前票据。
                    statusWindow.AutoStartCheckBox.IsChecked = true;
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    Assert.False(DaemonConfig.Load().AutoStart);
                    SelectSettingsPage(statusWindow, "Account");

                    var saveButton = FindButtonByContent(statusWindow, "保存");
                    Assert.NotNull(saveButton);
                    statusWindow.ServerUrlBox.Text = newTarget;

                    loginSeen = new TaskCompletionSource<(bool ServerPage, bool LoginPage)>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    observer = new LoginWindowObserver(statusWindow.Dispatcher, loginSeen);
                    using var closer = new MessageBoxCloser();
                    saveButton!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await loginSeen.Task.WaitAsync(TimeSpan.FromSeconds(20));

                    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                    while (DateTime.UtcNow < deadline
                        && (!statusWindow.IsEnabled
                            || Application.Current.Windows.OfType<LoginWindow>().Any()))
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(20));
                    }

                    Assert.True(
                        statusWindow.IsEnabled,
                        "status window did not return from the modal connection entry");
                    var saved = DaemonConfig.Load();
                    Assert.Equal(newTarget, saved.ServerUrl);
                    Assert.Equal(string.Empty, saved.VerifiedServerUrl);
                    Assert.False(saved.AutoStart);
                }
                finally
                {
                    statusWindow.Close();
                    observer?.Dispose();
                    CloseLoginWindows();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }
            });

            await _wpf.RunAsync(async () =>
            {
                var probeWindow = new LoginWindow(
                    auth,
                    probeStore,
                    () => new ApiClient(() => probeHandler),
                    startAtServerPage: true,
                    dialogMode: false);
                try
                {
                    probeWindow.Show();
                    probeWindow.UpdateLayout();
                    Assert.Equal(newTarget, probeWindow.ServerUrlBox.Text);
                    probeWindow.ConnectButton.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    await probeStore.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    var probeOperation = probeWindow.ActiveOperation;
                    probeStore.Release.TrySetResult();
                    await probeOperation.WaitAsync(TimeSpan.FromSeconds(15));
                }
                finally
                {
                    probeWindow.Close();
                    CloseLoginWindows();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }
            });

            AssertDefaultConfigUnchanged();
            var persisted = DaemonConfig.Load();
            Assert.False(persisted.AutoStart);
            Assert.Equal(newTarget, persisted.ServerUrl);
            Assert.Equal(newTarget, persisted.VerifiedServerUrl);
            Assert.Equal(string.Empty, persisted.ProbeTicket);
            Assert.Equal(string.Empty, persisted.ProbeTicketServerUrl);
            var reopenedStore = new DaemonAccountPreferencesStore();
            Assert.Equal(newTarget, reopenedStore.ReadServerUrl());
            Assert.Equal(newTarget, reopenedStore.ReadVerifiedServerUrl());
            Assert.Equal(new[] { true, false }, autoStart.Calls);
            Assert.Single(probeHandler.Requests);
            Assert.NotNull(loginSeen);
            var observed = await loginSeen!.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(observed.ServerPage);
            Assert.False(observed.LoginPage);
        }
        finally
        {
            probeStore.Release.TrySetResult();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task OpeningStatusWindow_WithAutoStartEnabled_DoesNotCallSystemSetterOrSave()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var autoStart = new AutoStartTestScope(initialState: true);
        using var closer = new MessageBoxCloser();
        BlockConfigWrites();
        try
        {
            await _wpf.RunAsync(async () =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();

                    Assert.True(
                        autoStart.SetterCalls == 0,
                        $"initialization setters={autoStart.DescribeCalls()}; "
                        + $"getters={autoStart.GetterCalls}; "
                        + $"events={autoStart.DescribeEvents()}");
                    Assert.Equal(0, autoStart.GetterCalls);
                    Assert.True(
                        statusWindow.AutoStartCheckBox.IsChecked == true,
                        $"checkbox expected=true actual={statusWindow.AutoStartCheckBox.IsChecked}; "
                        + $"events={autoStart.DescribeEvents()}");
                    Assert.Equal(0, closer.SeenCount);
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }
            });

            Assert.True(
                autoStart.SystemState,
                $"system auto-start expected=true actual={autoStart.SystemState}; "
                + $"events={autoStart.DescribeEvents()}");
            var persisted = DaemonConfig.Load();
            Assert.True(
                persisted.AutoStart,
                $"persisted AutoStart expected=true actual={persisted.AutoStart}; "
                + $"events={autoStart.DescribeEvents()}");
            Assert.Equal(0, autoStart.SetterCalls);
            Assert.Empty(closer.Texts);
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UserToggleSaveFailure_RollsBackToPreviousSystemState(
        bool initialEnabled,
        bool toggledEnabled)
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = initialEnabled;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var autoStart = new AutoStartTestScope(initialState: initialEnabled);
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(async () =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    BlockConfigWrites();
                    autoStart.ResetCalls();

                    statusWindow.AutoStartCheckBox.IsChecked = toggledEnabled;
                    statusWindow.UpdateLayout();

                    Assert.Equal(
                        new[] { toggledEnabled, initialEnabled },
                        autoStart.Calls);
                    Assert.Equal(new[] { true, true }, autoStart.Results);
                    Assert.True(
                        autoStart.GetterCallsBeforeFirstSetter >= 1,
                        $"expected a system-state read before Set; events={autoStart.DescribeEvents()}");
                    Assert.True(
                        autoStart.SystemState == initialEnabled,
                        $"system auto-start expected={initialEnabled} actual={autoStart.SystemState}; "
                        + $"events={autoStart.DescribeEvents()}");
                    Assert.True(
                        statusWindow.AutoStartCheckBox.IsChecked == initialEnabled,
                        $"checkbox expected={initialEnabled} actual={statusWindow.AutoStartCheckBox.IsChecked}; "
                        + $"events={autoStart.DescribeEvents()}");
                    var persisted = DaemonConfig.Load();
                    Assert.True(
                        persisted.AutoStart == initialEnabled,
                        $"persisted AutoStart expected={initialEnabled} actual={persisted.AutoStart}; "
                        + $"events={autoStart.DescribeEvents()}");
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                    Assert.DoesNotContain(
                        closer.Texts,
                        text => text.Contains("回滚失败", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }
            });
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task UserToggleRollbackFailure_SyncsCheckBoxToActualSystemState()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var autoStart = new AutoStartTestScope(initialState: true);
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(async () =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    BlockConfigWrites();
                    autoStart.ResetCalls();
                    autoStart.QueueResult(true);
                    autoStart.QueueResult(false);

                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    Assert.Equal(new[] { false, true }, autoStart.Calls);
                    Assert.Equal(new[] { true, false }, autoStart.Results);
                    Assert.False(
                        autoStart.SystemState,
                        $"system auto-start expected=false actual={autoStart.SystemState}; "
                        + $"events={autoStart.DescribeEvents()}");
                    Assert.False(
                        statusWindow.AutoStartCheckBox.IsChecked == true,
                        $"checkbox expected=false actual={statusWindow.AutoStartCheckBox.IsChecked}; "
                        + $"events={autoStart.DescribeEvents()}");
                    var persisted = DaemonConfig.Load();
                    Assert.True(
                        persisted.AutoStart,
                        $"persisted AutoStart expected=true actual={persisted.AutoStart}; "
                        + $"events={autoStart.DescribeEvents()}");
                    Assert.True(
                        autoStart.GetterCalls >= 2,
                        $"expected at least two system-state reads; events={autoStart.DescribeEvents()}");
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("回滚失败", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }
            });
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task DisabledScheduledTask_IsNotReportedAsEnabledByProductionQuery()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(FakeScheduledTaskState.Disabled);
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var reported = AutoStartManager.IsRegistered;
                    Assert.False(
                        reported,
                        "disabled scheduled task reported as enabled: "
                        + $"IsRegistered expected=false actual={reported}; "
                        + $"systemState={tasks.Runner.DescribeState()}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; "
                        + $"registryReads={tasks.RegistryReads}");
                    Assert.True(
                        tasks.Runner.QueryCalls > 0,
                        $"expected the production task query to run; calls={tasks.Runner.DescribeCalls()}");
                    Assert.Equal(0, tasks.RegistryReads);
                    Assert.True(
                        statusWindow.AutoStartCheckBox.IsChecked == true,
                        $"checkbox expected=true from persisted config actual={statusWindow.AutoStartCheckBox.IsChecked}; "
                        + $"calls={tasks.Runner.DescribeCalls()}");
                    Assert.Equal(0, closer.SeenCount);
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task ConfigWriteFailure_AfterDisablingAutoStart_KeepsDisabledTaskDisabled()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(FakeScheduledTaskState.Disabled);
        using var closer = new MessageBoxCloser();
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialReported = AutoStartManager.IsRegistered;
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    Assert.True(
                        finalState != FakeScheduledTaskState.Enabled
                            && !checkboxEnabled
                            && persistedAutoStart,
                        "disabling auto-start must not re-enable a manually disabled scheduled task "
                        + "after a config write failure: "
                        + $"initialReportedIsRegistered={initialReported}; "
                        + $"systemState={finalState}; checkboxEnabled={checkboxEnabled}; "
                        + $"persistedAutoStart={persistedAutoStart}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; "
                        + $"registryWrites={tasks.DescribeRegistryWrites()}; "
                        + $"messages={closer.SeenCount}");
                    Assert.Equal(0, tasks.Runner.CreateCalls);
                    Assert.Equal(0, tasks.RegistryReads);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task ConfigWriteFailure_AfterDisablingEnabledAutoStart_RestoresEnabledTask()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(FakeScheduledTaskState.Enabled);
        using var closer = new MessageBoxCloser();
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialReported = AutoStartManager.IsRegistered;
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    Assert.True(
                        initialReported && finalState == FakeScheduledTaskState.Enabled
                            && checkboxEnabled && persistedAutoStart,
                        "an enabled task must be restored to enabled after a config write failure: "
                        + $"initialReportedIsRegistered={initialReported}; "
                        + $"systemState={finalState}; checkboxEnabled={checkboxEnabled}; "
                        + $"persistedAutoStart={persistedAutoStart}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; "
                        + $"registryWrites={tasks.DescribeRegistryWrites()}");
                    Assert.Equal(1, tasks.Runner.DaemonDeleteCalls);
                    Assert.Equal(1, tasks.Runner.CreateCalls);
                    Assert.Equal(0, tasks.RegistryReads);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task ConfigWriteFailure_AfterDisablingMissingAutoStart_LeavesTaskMissing()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(FakeScheduledTaskState.Missing);
        using var closer = new MessageBoxCloser();
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialReported = AutoStartManager.IsRegistered;
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    Assert.True(
                        !initialReported && finalState == FakeScheduledTaskState.Missing
                            && !checkboxEnabled && persistedAutoStart,
                        "a missing task must stay missing after a config write failure: "
                        + $"initialReportedIsRegistered={initialReported}; "
                        + $"systemState={finalState}; checkboxEnabled={checkboxEnabled}; "
                        + $"persistedAutoStart={persistedAutoStart}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; "
                        + $"registryWrites={tasks.DescribeRegistryWrites()}");
                    Assert.Equal(0, tasks.Runner.DaemonDeleteCalls);
                    Assert.Equal(0, tasks.Runner.CreateCalls);
                    Assert.Equal(0, tasks.RegistryReads);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task XmlQueryUnavailable_DisabledTask_IsNotReportedAsEnabledByProductionQuery()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Disabled,
            xmlQueryUnavailable: true);
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var reported = AutoStartManager.IsRegistered;
                    var finalState = tasks.Runner.State;
                    Assert.False(
                        reported,
                        "xml query failure with a successful plain query must not report the disabled task as enabled: "
                        + $"IsRegistered expected=false actual={reported}; "
                        + $"systemState={finalState}; xmlQueryUnavailable={tasks.Runner.XmlQueryUnavailable}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; "
                        + $"registryReads={tasks.RegistryReads}");
                    Assert.Equal(FakeScheduledTaskState.Disabled, finalState);
                    Assert.True(
                        tasks.Runner.XmlQueryCalls > 0,
                        $"expected the production XML query to run; calls={tasks.Runner.DescribeCalls()}");
                    Assert.True(
                        tasks.Runner.PlainQueryCalls > 0,
                        $"expected the production plain query fallback to run; calls={tasks.Runner.DescribeCalls()}");
                    Assert.Equal(0, tasks.RegistryReads);
                    Assert.Equal(0, closer.SeenCount);
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task XmlQueryUnavailable_ConfigWriteFailure_AfterDisablingAutoStart_KeepsDisabledTaskDisabled()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Disabled,
            xmlQueryUnavailable: true);
        using var closer = new MessageBoxCloser();
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialReported = AutoStartManager.IsRegistered;
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    Assert.True(
                        !initialReported
                            && finalState == FakeScheduledTaskState.Disabled
                            && checkboxEnabled
                            && persistedAutoStart,
                        "an unknown original task state must keep the persisted AutoStart value on a "
                        + "config-write failure without re-enabling a disabled task: "
                        + $"initialReportedIsRegistered={initialReported}; "
                        + $"systemState={finalState}; xmlQueryUnavailable={tasks.Runner.XmlQueryUnavailable}; "
                        + $"checkboxEnabled={checkboxEnabled}; persistedAutoStart={persistedAutoStart}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; "
                        + $"registryWrites={tasks.DescribeRegistryWrites()}; "
                        + $"messages={closer.SeenCount}");
                    Assert.Equal(0, tasks.Runner.DaemonDeleteCalls);
                    Assert.Equal(0, tasks.Runner.CreateCalls);
                    Assert.Equal(0, tasks.RegistryReads);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("无法确认", StringComparison.Ordinal));
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task XmlQueryUnavailable_EnabledTask_DisableAutoStart_ClosesTaskBeforePersistingFalse()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Enabled,
            xmlQueryUnavailable: true);
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        finalState != FakeScheduledTaskState.Enabled
                            && !persistedAutoStart
                            && !checkboxEnabled,
                        "disabling auto-start must not persist false while the task is still enabled: "
                        + $"finalState={finalState}; persistedAutoStart={persistedAutoStart}; "
                        + $"checkboxEnabled={checkboxEnabled}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"xmlQueryUnavailable={tasks.Runner.XmlQueryUnavailable}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}");
                    Assert.True(
                        tasks.Runner.DaemonDeleteCalls + tasks.Runner.DaemonChangeCalls > 0,
                        "expected the daemon task to be closed through a production task operation: "
                        + $"calls={tasks.Runner.DescribeCalls()}");
                    Assert.Equal(0, tasks.Runner.CreateCalls);
                    Assert.Equal(0, closer.SeenCount);
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task XmlQueryUnavailable_EnabledTask_DisableFailure_KeepsAutoStartTrueAndReportsUnknown()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Enabled,
            xmlQueryUnavailable: true);
        tasks.Runner.FailDisable = true;
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        finalState == FakeScheduledTaskState.Enabled
                            && persistedAutoStart
                            && checkboxEnabled,
                        "an unconfirmed disable must keep AutoStart=true and must not claim the task was closed: "
                        + $"finalState={finalState}; persistedAutoStart={persistedAutoStart}; "
                        + $"checkboxEnabled={checkboxEnabled}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                    Assert.Equal(0, tasks.Runner.CreateCalls);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("无法确认", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task XmlQueryUnavailable_DisabledTask_EnableConfigWriteFailure_DoesNotTouchSystemTask()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = false;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Disabled,
            xmlQueryUnavailable: true);
        using var closer = new MessageBoxCloser();
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    statusWindow.AutoStartCheckBox.IsChecked = true;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        finalState == FakeScheduledTaskState.Disabled
                            && !persistedAutoStart
                            && !checkboxEnabled
                            && tasks.Runner.CreateCalls == 0
                            && tasks.Runner.DaemonDeleteCalls == 0
                            && tasks.Runner.DaemonChangeCalls == 0
                            && tasks.LegacyCleanupCalls == 0,
                        "a config-write failure in the unknown enable direction must not touch the task: "
                        + $"finalState={finalState}; persistedAutoStart={persistedAutoStart}; "
                        + $"checkboxEnabled={checkboxEnabled}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"legacyCleanupCalls={tasks.LegacyCleanupCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("无法确认", StringComparison.Ordinal)
                            && text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task XmlQueryUnavailable_EnabledTask_EnableThenConfigWriteFailure_KeepsEnabledTaskAndExplainsUnknownOriginalState()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = false;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Enabled,
            xmlQueryUnavailable: true);
        using var closer = new MessageBoxCloser();
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    statusWindow.AutoStartCheckBox.IsChecked = true;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        finalState == FakeScheduledTaskState.Enabled
                            && !persistedAutoStart
                            && !checkboxEnabled
                            && tasks.Runner.CreateCalls == 0
                            && tasks.Runner.DaemonDeleteCalls == 0
                            && tasks.Runner.DaemonChangeCalls == 0
                            && tasks.LegacyCleanupCalls == 0,
                        "an unknown original state must not turn an already enabled task into a disabled one: "
                        + $"finalState={finalState}; persistedAutoStart={persistedAutoStart}; "
                        + $"checkboxEnabled={checkboxEnabled}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"legacyCleanupCalls={tasks.LegacyCleanupCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("无法确认", StringComparison.Ordinal)
                            && text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task XmlQueryUnavailable_DisabledTask_EnableCreateFailure_RestoresConfigAndReportsFailure()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = false;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Disabled,
            xmlQueryUnavailable: true);
        tasks.Runner.FailCreate = true;
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    statusWindow.AutoStartCheckBox.IsChecked = true;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        finalState == FakeScheduledTaskState.Disabled
                            && !persistedAutoStart
                            && !checkboxEnabled,
                        "a system change failure after the config was persisted must restore the previous config: "
                        + $"finalState={finalState}; persistedAutoStart={persistedAutoStart}; "
                        + $"checkboxEnabled={checkboxEnabled}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                    Assert.Equal(2, tasks.Runner.CreateCalls);
                    Assert.Equal(0, tasks.Runner.DaemonDeleteCalls);
                    Assert.Equal(0, tasks.Runner.DaemonChangeCalls);
                    Assert.True(
                        closer.Texts.Any(
                            text => text.Contains("未保存", StringComparison.Ordinal)
                                && text.Contains("配置已恢复", StringComparison.Ordinal)),
                        "expected the prompt to explain the config restore: "
                        + $"messages={closer.SeenCount}; texts={string.Join(" | ", closer.Texts)}");
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task XmlQueryUnavailable_EnabledTask_ConfigWriteFailure_PreservesEnabledTaskAndExplainsUnknownOriginalState()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Enabled,
            xmlQueryUnavailable: true);
        using var closer = new MessageBoxCloser();
        try
        {
            BlockConfigWrites();
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialReported = AutoStartManager.IsRegistered;
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        finalState == FakeScheduledTaskState.Enabled
                            && persistedAutoStart
                            && checkboxEnabled,
                        "an unknown original task state must not let a config-write failure leave the enabled task disabled: "
                        + $"initialReportedIsRegistered={initialReported}; "
                        + $"systemState={finalState}; "
                        + $"persistedAutoStart={persistedAutoStart}; "
                        + $"checkboxEnabled={checkboxEnabled}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"xmlQueryUnavailable={tasks.Runner.XmlQueryUnavailable}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}");
                    Assert.Equal(0, tasks.Runner.DaemonDeleteCalls);
                    Assert.Equal(0, tasks.Runner.DaemonChangeCalls);
                    Assert.Equal(0, tasks.Runner.CreateCalls);
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("无法确认", StringComparison.Ordinal));
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            UnblockConfigWrites();
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task AllQueriesAccessDenied_EnabledTask_DisableAutoStart_KeepsSettingAndReportsFailure()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(FakeScheduledTaskState.Enabled);
        tasks.Runner.FailAllQueriesWithAccessDenied = true;
        tasks.Runner.FailDisable = true;
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialReported = AutoStartManager.IsRegistered;
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        finalState == FakeScheduledTaskState.Enabled
                            && persistedAutoStart
                            && checkboxEnabled,
                        "access-denied queries must not be treated as a missing task and must not persist AutoStart=false: "
                        + $"initialReportedIsRegistered={initialReported}; "
                        + $"systemState={finalState}; "
                        + $"persistedAutoStart={persistedAutoStart}; "
                        + $"checkboxEnabled={checkboxEnabled}; "
                        + $"xmlQueryCalls={tasks.Runner.XmlQueryCalls}; "
                        + $"plainQueryCalls={tasks.Runner.PlainQueryCalls}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                    Assert.True(
                        tasks.Runner.XmlQueryCalls > 0 && tasks.Runner.PlainQueryCalls > 0,
                        "expected both production query forms to run: "
                        + $"calls={tasks.Runner.DescribeCalls()}");
                    Assert.True(
                        tasks.Runner.DaemonChangeCalls > 0,
                        "expected the production disable path to attempt closing the daemon task: "
                        + $"calls={tasks.Runner.DescribeCalls()}");
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("无法确认", StringComparison.Ordinal));
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task ServiceNotFoundQueryError_EnabledTask_DisableAutoStart_KeepsTaskAndSettingAndReportsFailure()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(FakeScheduledTaskState.Enabled);
        tasks.Runner.XmlQueryUnavailable = true;
        tasks.Runner.PlainQueryFailureOutput =
            "The specified service does not exist as an installed service.";
        tasks.Runner.FailDisable = true;
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialState = AutoStartManager.GetState();
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        initialState == ScheduledTaskState.Unknown
                            && finalState == FakeScheduledTaskState.Enabled
                            && persistedAutoStart
                            && checkboxEnabled
                            && tasks.Runner.DaemonChangeCalls > 0,
                        "a service 1060 error must not be classified as a missing task: "
                        + $"initialState={initialState}; finalState={finalState}; "
                        + $"persistedAutoStart={persistedAutoStart}; "
                        + $"checkboxEnabled={checkboxEnabled}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("无法确认", StringComparison.Ordinal)
                            && text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task LogonSessionMissingQueryError_EnabledTask_DisableAutoStart_KeepsTaskAndSettingAndReportsFailure()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(FakeScheduledTaskState.Enabled);
        tasks.Runner.XmlQueryUnavailable = true;
        tasks.Runner.PlainQueryFailureOutput = "A specified logon session does not exist.";
        tasks.Runner.FailDisable = true;
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialState = AutoStartManager.GetState();
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        initialState == ScheduledTaskState.Unknown
                            && finalState == FakeScheduledTaskState.Enabled
                            && persistedAutoStart
                            && checkboxEnabled
                            && tasks.Runner.DaemonChangeCalls > 0,
                        "a logon-session 1312 error must not be classified as a missing task: "
                        + $"initialState={initialState}; finalState={finalState}; "
                        + $"persistedAutoStart={persistedAutoStart}; "
                        + $"checkboxEnabled={checkboxEnabled}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("无法确认", StringComparison.Ordinal)
                            && text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public void AvailabilityProbeStartupFailure_GetStateAndSetFalse_DoNotFallBackToRegistry()
    {
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Enabled,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput =
            DefaultSchtasksRunner.StartFailurePrefix + ProcessStartFailureText;

        var state = AutoStartManager.GetState();
        var setResult = AutoStartManager.Set(false);

        Assert.True(
            state == ScheduledTaskState.Unknown
                && !setResult
                && tasks.Runner.State == FakeScheduledTaskState.Enabled
                && tasks.Runner.AvailabilityProbeCalls > 0
                && tasks.RegistryReads == 0
                && tasks.RegistryWrites.Count == 0
                && tasks.Runner.DaemonDeleteCalls == 0
                && tasks.Runner.DaemonChangeCalls == 0
                && tasks.Runner.CreateCalls == 0
                && tasks.LegacyCleanupCalls == 0,
            "a schtasks startup failure must remain unknown and must not fall back to the registry: "
            + $"state={state}; setResult={setResult}; task={tasks.Runner.State}; "
            + $"availabilityProbes={tasks.Runner.AvailabilityProbeCalls}; "
            + $"registryReads={tasks.RegistryReads}; registryWrites={tasks.DescribeRegistryWrites()}; "
            + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
            + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
            + $"createCalls={tasks.Runner.CreateCalls}; "
            + $"legacyCleanupCalls={tasks.LegacyCleanupCalls}; "
            + $"calls={tasks.Runner.DescribeCalls()}");
    }

    [Fact]
    public async Task ProcessStartFailure_EnabledTask_DisableAutoStart_KeepsTaskAndSettingAndReportsFailure()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Enabled,
            xmlQueryUnavailable: true);
        tasks.Runner.PlainQueryFailureOutput = ProcessStartFailureText;
        tasks.Runner.FailDisable = true;
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialState = AutoStartManager.GetState();
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        initialState == ScheduledTaskState.Unknown
                            && finalState == FakeScheduledTaskState.Enabled
                            && persistedAutoStart
                            && checkboxEnabled
                            && tasks.Runner.DaemonChangeCalls > 0,
                        "a schtasks Process.Start failure must not be treated as a missing task: "
                        + $"initialState={initialState}; finalState={finalState}; "
                        + $"persistedAutoStart={persistedAutoStart}; "
                        + $"checkboxEnabled={checkboxEnabled}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("无法确认", StringComparison.Ordinal)
                            && text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task AvailabilityProbeStartupFailure_EnabledTask_DisableAutoStart_KeepsTaskAndSettingAndReportsFailure()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Enabled,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput =
            DefaultSchtasksRunner.StartFailurePrefix + ProcessStartFailureText;
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialState = AutoStartManager.GetState();
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        initialState == ScheduledTaskState.Unknown
                            && finalState == FakeScheduledTaskState.Enabled
                            && persistedAutoStart
                            && checkboxEnabled
                            && tasks.Runner.AvailabilityProbeCalls > 0
                            && tasks.RegistryReads == 0
                            && tasks.RegistryWrites.Count == 0
                            && tasks.Runner.DaemonDeleteCalls == 0
                            && tasks.Runner.DaemonChangeCalls == 0
                            && tasks.Runner.CreateCalls == 0
                            && tasks.LegacyCleanupCalls == 0,
                        "a schtasks availability startup failure must not fall back to the registry: "
                        + $"initialState={initialState}; finalState={finalState}; "
                        + $"persistedAutoStart={persistedAutoStart}; checkboxEnabled={checkboxEnabled}; "
                        + $"availabilityProbes={tasks.Runner.AvailabilityProbeCalls}; "
                        + $"registryReads={tasks.RegistryReads}; registryWrites={tasks.DescribeRegistryWrites()}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"legacyCleanupCalls={tasks.LegacyCleanupCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("无法确认", StringComparison.Ordinal)
                            && text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public void AvailabilityProbe_SuccessfulListingWithReportNotFoundTaskName_RemainsAvailable()
    {
        var runner = new FakeSchtasksRunner(FakeScheduledTaskState.Enabled)
        {
            AvailabilityProbeSuccessOutput = "TaskName: \\Diagnostics\\Report not found",
        };
        var service = new ScheduledTaskService(runner);

        var availability = service.GetAvailability();
        var isAvailable = service.IsAvailable();

        Assert.True(
            availability == SchtasksAvailability.Available && isAvailable,
            "a successful task listing whose task name contains 'not found' must remain Available: "
            + $"availability={availability}; isAvailable={isAvailable}; "
            + $"calls={runner.DescribeCalls()}");
    }

    [Fact]
    public void AvailabilityProbe_SuccessfulListingWithNoSuchFileDetail_RemainsAvailable()
    {
        var runner = new FakeSchtasksRunner(FakeScheduledTaskState.Enabled)
        {
            AvailabilityProbeSuccessOutput = "TaskName: \\Diagnostics\\No such file",
        };
        var service = new ScheduledTaskService(runner);

        var availability = service.GetAvailability();
        var isAvailable = service.IsAvailable();

        Assert.True(
            availability == SchtasksAvailability.Available && isAvailable,
            "a successful task listing whose detail contains 'No such file' must remain Available: "
            + $"availability={availability}; isAvailable={isAvailable}; "
            + $"calls={runner.DescribeCalls()}");
    }

    [Fact]
    public void AvailabilityProbe_SuccessfulListingWithStartFailureKeyword_RemainsAvailable()
    {
        var runner = new FakeSchtasksRunner(FakeScheduledTaskState.Enabled)
        {
            AvailabilityProbeSuccessOutput = "TaskName: \\Diagnostics\\Failed to start schtasks",
        };
        var service = new ScheduledTaskService(runner);

        var availability = service.GetAvailability();
        var isAvailable = service.IsAvailable();

        Assert.True(
            availability == SchtasksAvailability.Available && isAvailable,
            "a successful task listing whose task name contains 'failed to start schtasks' "
            + "must remain Available: "
            + $"availability={availability}; isAvailable={isAvailable}; "
            + $"calls={runner.DescribeCalls()}");
    }

    [Fact]
    public void AvailabilityProbe_NonZeroModuleLoadError_RemainsUnknown()
    {
        var runner = new FakeSchtasksRunner(FakeScheduledTaskState.Enabled)
        {
            AvailabilityProbeFailureOutput =
                "ERROR: The specified module could not be found.",
        };
        var service = new ScheduledTaskService(runner);

        var availability = service.GetAvailability();
        var isAvailable = service.IsAvailable();

        Assert.True(
            availability == SchtasksAvailability.Unknown && !isAvailable,
            "a non-zero module-load error must remain Unknown instead of Unavailable: "
            + $"availability={availability}; isAvailable={isAvailable}; "
            + $"calls={runner.DescribeCalls()}");
    }

    [Fact]
    public async Task AvailabilityProbeSuccessListWithKeyword_EnabledTask_DisableAutoStart_ClosesDaemonTaskBeforePersistingFalse()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Enabled,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeSuccessOutput =
            "TaskName: \\Diagnostics\\Report not found\r\n"
            + "Task To Run: C:\\Tools\\No such file";
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialState = AutoStartManager.GetState();
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        initialState == ScheduledTaskState.Enabled
                            && finalState is FakeScheduledTaskState.Missing
                                or FakeScheduledTaskState.Disabled
                            && !persistedAutoStart
                            && !checkboxEnabled
                            && tasks.Runner.AvailabilityProbeCalls > 0
                            && (tasks.Runner.DaemonDeleteCalls > 0
                                || tasks.Runner.DaemonChangeCalls > 0),
                        "a successful availability listing containing keywords must remain Available "
                        + "and close the daemon task: "
                        + $"initialState={initialState}; finalState={finalState}; "
                        + $"persistedAutoStart={persistedAutoStart}; checkboxEnabled={checkboxEnabled}; "
                        + $"availabilityProbes={tasks.Runner.AvailabilityProbeCalls}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task AvailabilityProbeSuccessListWithStartFailureKeyword_EnabledTask_DisableAutoStart_ClosesDaemonTaskBeforePersistingFalse()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Enabled,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeSuccessOutput =
            "TaskName: \\Diagnostics\\Failed to start schtasks";
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialState = AutoStartManager.GetState();
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        initialState == ScheduledTaskState.Enabled
                            && finalState is FakeScheduledTaskState.Missing
                                or FakeScheduledTaskState.Disabled
                            && !persistedAutoStart
                            && !checkboxEnabled
                            && tasks.Runner.AvailabilityProbeCalls > 0
                            && (tasks.Runner.DaemonDeleteCalls > 0
                                || tasks.Runner.DaemonChangeCalls > 0),
                        "a successful availability listing containing 'failed to start schtasks' "
                        + "must remain Available and close the daemon task: "
                        + $"initialState={initialState}; finalState={finalState}; "
                        + $"persistedAutoStart={persistedAutoStart}; checkboxEnabled={checkboxEnabled}; "
                        + $"availabilityProbes={tasks.Runner.AvailabilityProbeCalls}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task AvailabilityProbeModuleLoadError_EnabledTask_DisableAutoStart_KeepsTaskAndSettingAndReportsFailure()
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = "https://pim.example.test";
        config.AutoStart = true;
        Assert.True(config.TrySave(out var saveError), saveError);

        var api = new ApiClient(() => new StatusHandler());
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildServices(api, auth);
        var previousServices = SwapServices(services);
        using var tasks = new FakeTaskSchedulerScope(
            FakeScheduledTaskState.Enabled,
            probeSchtasksAvailability: true);
        tasks.Runner.AvailabilityProbeFailureOutput =
            "ERROR: The specified module could not be found.";
        using var closer = new MessageBoxCloser();
        try
        {
            await _wpf.RunAsync(() =>
            {
                var statusWindow = new StatusWindow();
                try
                {
                    statusWindow.Show();
                    statusWindow.UpdateLayout();
                    SelectSettingsTab(statusWindow, "Maintenance");
                    statusWindow.UpdateLayout();

                    var initialState = AutoStartManager.GetState();
                    statusWindow.AutoStartCheckBox.IsChecked = false;
                    statusWindow.UpdateLayout();

                    var finalState = tasks.Runner.State;
                    var persistedAutoStart = DaemonConfig.Load().AutoStart;
                    var checkboxEnabled = statusWindow.AutoStartCheckBox.IsChecked == true;
                    Assert.True(
                        initialState == ScheduledTaskState.Unknown
                            && finalState == FakeScheduledTaskState.Enabled
                            && persistedAutoStart
                            && checkboxEnabled
                            && tasks.Runner.AvailabilityProbeCalls > 0
                            && tasks.RegistryReads == 0
                            && tasks.RegistryWrites.Count == 0
                            && tasks.Runner.DaemonDeleteCalls == 0
                            && tasks.Runner.DaemonChangeCalls == 0
                            && tasks.Runner.CreateCalls == 0
                            && tasks.LegacyCleanupCalls == 0,
                        "a non-zero module-load error must stay Unknown and must not fall back "
                        + "to the registry: "
                        + $"initialState={initialState}; finalState={finalState}; "
                        + $"persistedAutoStart={persistedAutoStart}; checkboxEnabled={checkboxEnabled}; "
                        + $"availabilityProbes={tasks.Runner.AvailabilityProbeCalls}; "
                        + $"registryReads={tasks.RegistryReads}; "
                        + $"registryWrites={tasks.DescribeRegistryWrites()}; "
                        + $"deleteCalls={tasks.Runner.DaemonDeleteCalls}; "
                        + $"changeCalls={tasks.Runner.DaemonChangeCalls}; "
                        + $"createCalls={tasks.Runner.CreateCalls}; "
                        + $"legacyCleanupCalls={tasks.LegacyCleanupCalls}; "
                        + $"calls={tasks.Runner.DescribeCalls()}; messages={closer.SeenCount}; "
                        + $"texts={string.Join(" | ", closer.Texts)}");
                    Assert.Contains(
                        closer.Texts,
                        text => text.Contains("无法确认", StringComparison.Ordinal)
                            && text.Contains("未保存", StringComparison.Ordinal));
                }
                finally
                {
                    statusWindow.Close();
                    foreach (var leftover in Application.Current.Windows.OfType<Window>().ToArray())
                    {
                        leftover.Close();
                    }
                }

                return Task.CompletedTask;
            });

            AssertDefaultConfigUnchanged();
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public void AccessDeniedTaskQueries_ReportUnknownNotMissing()
    {
        var runner = new FakeSchtasksRunner(FakeScheduledTaskState.Enabled)
        {
            FailAllQueriesWithAccessDenied = true,
        };
        var service = new ScheduledTaskService(runner);

        var state = service.GetTaskState(ScheduledTaskService.DaemonTaskPath);

        Assert.True(
            state == ScheduledTaskState.Unknown,
            "access-denied query failures must propagate Unknown instead of Missing: "
            + $"state={state}; IsDaemonTaskRegistered={service.IsDaemonTaskRegistered()}; "
            + $"calls={runner.DescribeCalls()}");
        Assert.False(service.IsDaemonTaskRegistered());
    }

    [Fact]
    public void MissingTaskWithXmlUnavailable_RemainsMissing()
    {
        var runner = new FakeSchtasksRunner(FakeScheduledTaskState.Missing)
        {
            XmlQueryUnavailable = true,
        };
        var service = new ScheduledTaskService(runner);

        var state = service.GetTaskState(ScheduledTaskService.DaemonTaskPath);

        Assert.True(
            state == ScheduledTaskState.Missing,
            "a plain query that explicitly reports a missing task must remain Missing: "
            + $"state={state}; calls={runner.DescribeCalls()}");
    }

    private void BlockConfigWrites()
    {
        Directory.CreateDirectory(_configPath + ".tmp");
    }

    private static System.Xml.Linq.XElement ReadTaskDefinition(string taskPath)
    {
        var result = new DefaultSchtasksRunner().Exec("/query", "/tn", taskPath, "/xml");
        Assert.Equal(0, result.ExitCode);
        var text = result.Output.Replace("\0", string.Empty, StringComparison.Ordinal);
        var start = text.IndexOf('<');
        Assert.True(start >= 0, "Task Scheduler did not return a task XML document.");
        return System.Xml.Linq.XDocument.Parse(text[start..]).Root!;
    }

    private static string M04TaskXml(
        string command,
        string? arguments,
        string trigger,
        string runLevel,
        bool enabled = true)
    {
        var escapedCommand = System.Security.SecurityElement.Escape(command)!;
        var argumentElement = arguments is null
            ? string.Empty
            : $"<Arguments>{System.Security.SecurityElement.Escape(arguments)}</Arguments>";
        return "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
            + $"<Settings><Enabled>{(enabled ? "true" : "false")}</Enabled></Settings>"
            + $"<Triggers><{trigger}><Enabled>true</Enabled></{trigger}></Triggers>"
            + "<Principals><Principal>"
            + $"<RunLevel>{System.Security.SecurityElement.Escape(runLevel)}</RunLevel>"
            + "</Principal></Principals>"
            + $"<Actions><Exec><Command>{escapedCommand}</Command>{argumentElement}</Exec></Actions>"
            + "</Task>";
    }

    private void UnblockConfigWrites()
    {
        try
        {
            Directory.Delete(_configPath + ".tmp");
        }
        catch
        {
        }
    }

    private void AssertDefaultConfigUnchanged()
    {
        if (_defaultConfigBytes is null)
        {
            Assert.False(File.Exists(_defaultConfigPath));
            return;
        }

        Assert.Equal(_defaultConfigBytes, File.ReadAllBytes(_defaultConfigPath));
    }

    private ServiceProvider BuildServices(
        ApiClient api,
        AuthService auth,
        INotificationInboxApi? notificationApi = null,
        INotificationCheckpointStore? notificationCheckpointStore = null)
    {
        var root = Path.Combine(_dir, "services");
        var downloader = new NoopArtifactDownloader();
        var disk = new FixedDiskSpaceProbe();
        var services = new ServiceCollection();
        services.AddSingleton(api);
        services.AddSingleton(auth);
        services.AddSingleton(new KeyStatsCollectorService(api));
        services.AddSingleton(new KeyStatsProcessManager());
        services.AddSingleton(new ModelInstallStore(
            Path.Combine(root, "models"),
            downloader,
            disk));
        services.AddSingleton(new RuntimeInstallStore(
            Path.Combine(root, "runtimes"),
            downloader,
            disk));
        services.AddSingleton(new LocalAsrBacklogViewModel(
            null,
            new LocalAsrSchedulerSettingsStore(Path.Combine(root, "scheduler.json"))));
        services.AddSingleton(new LocalRuntimeCatalogProvider(
            operatorPath: Path.Combine(root, "catalog.json"),
            shippedDirectory: Path.Combine(root, "shipped")));
        services.AddSingleton<INotificationInboxApi>(notificationApi ?? new EmptyNotificationInboxApi());
        services.AddSingleton<INotificationCheckpointStore>(
            notificationCheckpointStore ?? new EmptyNotificationCheckpointStore());
        services.AddSingleton<INotificationToastHost, DisabledNotificationToastHost>();
        services.AddSingleton<NotificationDetailTargetRouter>();
        services.AddSingleton<NotificationInboxConsumer>();
        return services.BuildServiceProvider();
    }

    private sealed class EmptyNotificationInboxApi : INotificationInboxApi
    {
        public IDisposable BeginScope() => new EmptyNotificationScope();

        public Task<NotificationCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct)
            => Task.FromResult<NotificationCapabilitiesDto?>(null);

        public Task<NotificationPreferenceDto?> GetPreferencesAsync(string? deviceId, CancellationToken ct)
            => Task.FromResult<NotificationPreferenceDto?>(null);

        public Task<NotificationPreferenceDto?> UpdatePreferencesAsync(
            string deviceId,
            UpdateNotificationPreferencesRequest request,
            CancellationToken ct)
            => Task.FromResult<NotificationPreferenceDto?>(null);

        public Task<NotificationListResponse?> GetInboxAsync(
            string? deviceId,
            int limit,
            long? before,
            CancellationToken ct)
            => Task.FromResult<NotificationListResponse?>(null);

        public Task<NotificationDto?> GetNotificationByIdAsync(
            Guid notificationId,
            string deviceId,
            CancellationToken ct)
            => Task.FromResult<NotificationDto?>(null);

        public Task<NotificationSubscriptionDto?> RegisterSubscriptionAsync(
            CreateNotificationSubscriptionRequest request,
            CancellationToken ct)
            => Task.FromResult<NotificationSubscriptionDto?>(null);

        public Task<NotificationSubscriptionRevokeResponse?> RevokeCurrentSubscriptionAsync(
            RevokeCurrentNotificationSubscriptionRequest request,
            CancellationToken ct)
            => Task.FromResult<NotificationSubscriptionRevokeResponse?>(null);

        public Task<bool> SendReceiptAsync(
            NotificationReceipt receipt,
            string deviceId,
            CancellationToken ct)
            => Task.FromResult(false);
    }

    private sealed class EmptyNotificationCheckpointStore : INotificationCheckpointStore
    {
        public NotificationInboxCheckpoint Load(string scopeId) => new();

        public void Save(string scopeId, NotificationInboxCheckpoint checkpoint)
        {
        }
    }

    private sealed class DisabledNotificationToastHost : INotificationToastHost
    {
        public bool IsPermissionGranted => false;

        public event Action<NotificationToastAction>? Activated
        {
            add { }
            remove { }
        }

        public event Action<NotificationToastAction>? UserDismissed
        {
            add { }
            remove { }
        }

        public bool TryPost(NotificationToastPayload notification) => false;
    }

    private sealed class EmptyNotificationScope : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private static NotificationDto HistoryNotification(
        long cursor,
        bool isRead,
        string? detailUrl = null)
        => new()
        {
            Body = $"通知正文 {cursor}",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-cursor),
            Cursor = cursor,
            DetailUrl = detailUrl,
            Id = Guid.NewGuid().ToString("D"),
            IsRead = isRead,
            Title = $"通知标题 {cursor}",
            Type = "notes.summary_ready",
        };

    private static NotificationListResponse NotificationPage(List<NotificationDto> items)
        => new()
        {
            Items = items,
            UnreadCount = items.Count(item => !item.IsRead),
        };

    private sealed class ScriptedNotificationInboxApi : INotificationInboxApi
    {
        private int _inboxCallCount;

        public Func<string?, int, long?, int, Task<NotificationListResponse?>> InboxHandler { get; set; }
            = (_, _, _, _) => Task.FromResult<NotificationListResponse?>(NotificationPage([]));

        public List<long?> BeforeCursors { get; } = [];
        public List<(string? DeviceId, int Limit, long? Before)> Requests { get; } = [];

        public IDisposable BeginScope() => new EmptyNotificationScope();

        public Task<NotificationCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct)
            => Task.FromResult<NotificationCapabilitiesDto?>(null);

        public Task<NotificationPreferenceDto?> GetPreferencesAsync(string? deviceId, CancellationToken ct)
            => Task.FromResult<NotificationPreferenceDto?>(null);

        public Task<NotificationPreferenceDto?> UpdatePreferencesAsync(
            string deviceId,
            UpdateNotificationPreferencesRequest request,
            CancellationToken ct)
            => Task.FromResult<NotificationPreferenceDto?>(null);

        public Task<NotificationListResponse?> GetInboxAsync(
            string? deviceId,
            int limit,
            long? before,
            CancellationToken ct)
        {
            Requests.Add((deviceId, limit, before));
            BeforeCursors.Add(before);
            return InboxHandler(deviceId, limit, before, ++_inboxCallCount);
        }

        public Task<NotificationDto?> GetNotificationByIdAsync(
            Guid notificationId,
            string deviceId,
            CancellationToken ct)
            => Task.FromResult<NotificationDto?>(null);

        public Task<NotificationSubscriptionDto?> RegisterSubscriptionAsync(
            CreateNotificationSubscriptionRequest request,
            CancellationToken ct)
            => Task.FromResult<NotificationSubscriptionDto?>(null);

        public Task<NotificationSubscriptionRevokeResponse?> RevokeCurrentSubscriptionAsync(
            RevokeCurrentNotificationSubscriptionRequest request,
            CancellationToken ct)
            => Task.FromResult<NotificationSubscriptionRevokeResponse?>(null);

        public Task<bool> SendReceiptAsync(
            NotificationReceipt receipt,
            string deviceId,
            CancellationToken ct)
            => Task.FromResult(false);
    }

    private sealed class MemoryNotificationCheckpointStore : INotificationCheckpointStore
    {
        private readonly Dictionary<string, NotificationInboxCheckpoint> _checkpoints = new(StringComparer.Ordinal);

        public NotificationInboxCheckpoint Load(string scopeId)
            => _checkpoints.TryGetValue(scopeId, out var checkpoint)
                ? checkpoint
                : new NotificationInboxCheckpoint();

        public void Save(string scopeId, NotificationInboxCheckpoint checkpoint)
            => _checkpoints[scopeId] = checkpoint;
    }

    private static IServiceProvider? SwapServices(IServiceProvider? provider)
    {
        var property = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)property.GetValue(null);
        property.SetValue(null, provider);
        return previous;
    }

    private static void SelectSettingsTab(DependencyObject root, string section = "Account")
    {
        SelectTab(root, "设置");
        SelectSettingsPage(root, section);
    }

    private static void SelectSettingsPage(DependencyObject root, string section)
    {
        if (root is StatusWindow window)
        {
            window.SettingsNavigationList.SelectedValue = section;
        }
    }

    private static void SelectTab(DependencyObject root, string header)
    {
        foreach (var tabControl in FindVisualChildren<TabControl>(root))
        {
            var tab = tabControl.Items
                .OfType<TabItem>()
                .FirstOrDefault(candidate => string.Equals(
                    candidate.Header as string,
                    header,
                    StringComparison.Ordinal));
            if (tab is not null)
            {
                tab.IsSelected = true;
                return;
            }
        }
    }

    private static Button? FindButtonByContent(DependencyObject root, string content)
    {
        if (root is Button button
            && string.Equals(button.Content as string, content, StringComparison.Ordinal))
        {
            return button;
        }

        foreach (var child in FindVisualChildren<DependencyObject>(root))
        {
            if (child is Button candidate
                && string.Equals(candidate.Content as string, content, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var descendant in FindVisualChildren<T>(child))
            {
                yield return descendant;
            }
        }
    }

    private static void CloseLoginWindows()
    {
        foreach (var window in Application.Current.Windows.OfType<LoginWindow>().ToArray())
        {
            window.Close();
        }
    }

    private sealed class LoginWindowObserver : IDisposable
    {
        private readonly DispatcherTimer _timer;

        public LoginWindowObserver(
            Dispatcher dispatcher,
            TaskCompletionSource<(bool ServerPage, bool LoginPage)> seen)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(50),
            };
            _timer.Tick += (_, _) =>
            {
                var window = Application.Current.Windows.OfType<LoginWindow>().FirstOrDefault();
                if (window is null)
                {
                    return;
                }

                seen.TrySetResult((window.ServerPageVisible, window.LoginPageVisible));
                window.Close();
                _timer.Stop();
            };
            _timer.Start();
        }

        public void Dispose()
        {
            _timer.Stop();
        }
    }

    private sealed class MessageBoxCloser : IDisposable
    {
        private const uint WmCommand = 0x0111;
        private const uint WmClose = 0x0010;
        private const int IdOk = 1;

        private readonly CancellationTokenSource _stop = new();
        private readonly Thread _thread;
        private readonly List<string> _texts = [];

        public MessageBoxCloser()
        {
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "PIM test message box closer",
            };
            _thread.Start();
        }

        public int SeenCount
        {
            get
            {
                lock (_texts)
                {
                    return _texts.Count;
                }
            }
        }

        public IReadOnlyList<string> Texts
        {
            get
            {
                lock (_texts)
                {
                    return _texts.ToArray();
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _thread.Join(TimeSpan.FromSeconds(2));
            _stop.Dispose();
        }

        private void Run()
        {
            while (!_stop.IsCancellationRequested)
            {
                var hwnd = FindWindow("#32770", "PIM");
                if (hwnd != IntPtr.Zero)
                {
                    GetWindowThreadProcessId(hwnd, out var processId);
                    if (processId == (uint)Environment.ProcessId)
                    {
                        var text = ReadDialogText(hwnd);
                        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                        while (string.IsNullOrWhiteSpace(text)
                            && IsWindow(hwnd)
                            && DateTime.UtcNow < deadline)
                        {
                            Thread.Sleep(20);
                            text = ReadDialogText(hwnd);
                        }

                        lock (_texts)
                        {
                            _texts.Add(text);
                        }

                        var no = GetDlgItem(hwnd, 7);
                        PostMessage(hwnd, WmCommand, no == IntPtr.Zero ? (IntPtr)IdOk : (IntPtr)7, no);
                        Thread.Sleep(50);
                        if (IsWindow(hwnd))
                        {
                            PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
                        }
                    }
                }

                Thread.Sleep(20);
            }
        }

        private static string ReadDialogText(IntPtr hwnd)
        {
            var parts = new List<string>();
            EnumChildWindows(hwnd, (child, _) =>
            {
                var className = new System.Text.StringBuilder(64);
                GetClassName(child, className, className.Capacity);
                if (string.Equals(className.ToString(), "Button", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                var buffer = new System.Text.StringBuilder(512);
                var length = GetWindowText(child, buffer, buffer.Capacity);
                if (length > 0)
                {
                    var value = buffer.ToString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        parts.Add(value);
                    }
                }

                return true;
            }, IntPtr.Zero);
            return string.Join(" | ", parts);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string? className, string? windowName);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDlgItem(IntPtr window, int id);

        private delegate bool EnumChildWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(
            IntPtr hWndParent,
            EnumChildWindowsProc lpEnumFunc,
            IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(
            IntPtr hWnd,
            System.Text.StringBuilder text,
            int count);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(
            IntPtr hWnd,
            System.Text.StringBuilder className,
            int count);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(
            IntPtr hwnd,
            uint message,
            IntPtr wParam,
            IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hwnd);
    }

    private sealed class NoopArtifactDownloader : IArtifactDownloader
    {
        public Task DownloadAsync(
            Uri source,
            string destinationPath,
            long maxBytes,
            IProgress<long>? progress,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FixedDiskSpaceProbe : IDiskSpaceProbe
    {
        public long GetAvailableFreeBytes(string directoryPath) => long.MaxValue;
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        public StatusHandler(string role = "user", string username = "old@example.test")
        {
            Role = role;
            Username = username;
        }

        public string Role { get; set; }

        public string Username { get; set; }

        public List<Uri> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            if (request.Content is not null)
            {
                await request.Content.ReadAsStringAsync(cancellationToken);
            }

            if (uri.AbsolutePath.EndsWith("/api/v1/auth/login", StringComparison.Ordinal))
            {
                return Json(
                    $$"""
                    {
                      "code": 0,
                      "message": "ok",
                      "timestamp": "2026-12-01T00:00:00Z",
                      "data": {
                        "accessToken": "old-access-token",
                        "refreshToken": "old-refresh-token",
                        "expiresAt": "{{DateTimeOffset.UtcNow.AddHours(2):O}}",
                        "user": {
                          "id": "dddddddd-dddd-dddd-dddd-dddddddddddd",
                          "username": "{{Username}}",
                          "displayName": "Old User",
                          "role": "{{Role}}"
                        }
                      }
                    }
                    """);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string json)
            => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    json,
                    System.Text.Encoding.UTF8,
                    "application/json"),
            };
    }

    private sealed class VersionOnlyHandler : HttpMessageHandler
    {
        private readonly List<Uri> _requests = [];

        public IReadOnlyList<Uri> Requests
        {
            get
            {
                lock (_requests)
                {
                    return _requests.ToArray();
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
            lock (_requests)
            {
                _requests.Add(request.RequestUri!);
            }

            var response = request.RequestUri!.AbsolutePath.EndsWith(
                    "/api/version",
                    StringComparison.Ordinal)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"version\":\"26.11.1073\",\"capabilities\":[\"androidEmbedV1\"]}",
                        System.Text.Encoding.UTF8,
                        "application/json"),
                }
                : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            return response;
        }
    }

    private enum FakeScheduledTaskState
    {
        Missing,
        Disabled,
        Enabled,
    }

    private sealed class FakeSchtasksRunner : ISchtasksRunner
    {
        private readonly object _gate = new();
        private readonly List<string[]> _calls = [];
        private FakeScheduledTaskState _state;

        public FakeSchtasksRunner(FakeScheduledTaskState initialState)
        {
            _state = initialState;
        }

        public bool XmlQueryUnavailable { get; set; }

        public bool FailAllQueriesWithAccessDenied { get; set; }

        public string? PlainQueryFailureOutput { get; set; }

        public string? AvailabilityProbeFailureOutput { get; set; }

        public string? AvailabilityProbeSuccessOutput { get; set; }

        public bool FailDisable { get; set; }

        public bool FailCreate { get; set; }

        public string? DaemonXml { get; set; }

        public string? LastCreatedXml { get; private set; }

        public FakeScheduledTaskState State
        {
            get
            {
                lock (_gate)
                {
                    return _state;
                }
            }
        }

        public IReadOnlyList<string[]> Calls
        {
            get
            {
                lock (_gate)
                {
                    return _calls.Select(call => call.ToArray()).ToArray();
                }
            }
        }

        public int QueryCalls => Calls.Count(call => call.Length > 0 && call[0] == "/query");

        public int XmlQueryCalls => Calls.Count(
            call => call.Length > 0
                && call[0] == "/query"
                && call.Contains("/xml"));

        public int PlainQueryCalls => Calls.Count(
            call => call.Length > 0
                && call[0] == "/query"
                && !call.Contains("/xml"));

        public int AvailabilityProbeCalls => Calls.Count(
            call => call.Length > 0
                && call[0] == "/query"
                && !call.Contains("/tn"));

        public int CreateCalls => Calls.Count(call => call.Length > 0 && call[0] == "/create");

        public int DaemonDeleteCalls => Calls.Count(
            call => call.Length > 2
                && call[0] == "/delete"
                && string.Equals(
                    call[2],
                    ScheduledTaskService.DaemonTaskPath,
                    StringComparison.OrdinalIgnoreCase));

        public int DaemonChangeCalls => Calls.Count(
            call => call.Length > 2
                && call[0] == "/change"
                && string.Equals(
                    call[2],
                    ScheduledTaskService.DaemonTaskPath,
                    StringComparison.OrdinalIgnoreCase));

        public string DescribeState() => State.ToString();

        public string DescribeCalls()
            => string.Join("; ", Calls.Select(call => string.Join(" ", call)));

        public (int ExitCode, string Output) Exec(params string[] args)
        {
            lock (_gate)
            {
                _calls.Add(args.ToArray());
                var action = args.Length > 0 ? args[0] : string.Empty;
                var pathIndex = Array.IndexOf(args, "/tn");
                var taskPath = pathIndex >= 0 && pathIndex + 1 < args.Length
                    ? args[pathIndex + 1]
                    : string.Empty;
                if (action == "/query" && !args.Contains("/tn"))
                {
                    if (AvailabilityProbeFailureOutput is not null)
                    {
                        return (1, AvailabilityProbeFailureOutput);
                    }

                    if (AvailabilityProbeSuccessOutput is not null)
                    {
                        return (0, AvailabilityProbeSuccessOutput);
                    }
                }

                var isDaemonTask = string.Equals(
                    taskPath,
                    ScheduledTaskService.DaemonTaskPath,
                    StringComparison.OrdinalIgnoreCase);
                if (!isDaemonTask)
                {
                    return (1, "ERROR: The system cannot find the file specified.");
                }

                if (FailAllQueriesWithAccessDenied && action == "/query")
                {
                    return (1, "ERROR: Access is denied.");
                }

                if (action == "/query" && !args.Contains("/xml") && PlainQueryFailureOutput is not null)
                {
                    return (1, PlainQueryFailureOutput);
                }

                return action switch
                {
                    "/query" when _state != FakeScheduledTaskState.Missing
                        && XmlQueryUnavailable
                        && args.Contains("/xml") =>
                        (1, "ERROR: XML query is not supported."),
                    "/query" when _state != FakeScheduledTaskState.Missing =>
                        (0, TaskXml(_state == FakeScheduledTaskState.Enabled)),
                    "/delete" when _state != FakeScheduledTaskState.Missing =>
                        DeleteTask(),
                    "/change" when _state != FakeScheduledTaskState.Missing && !FailDisable =>
                        DisableTask(),
                    "/change" when _state != FakeScheduledTaskState.Missing =>
                        (1, "ERROR: Access is denied."),
                    "/create" when !FailCreate => CreateTask(args),
                    "/create" => (1, "ERROR: Access is denied."),
                    _ => (1, "ERROR: The system cannot find the file specified."),
                };
            }
        }

        private (int ExitCode, string Output) DeleteTask()
        {
            _state = FakeScheduledTaskState.Missing;
            return (0, "SUCCESS: The scheduled task was successfully deleted.");
        }

        private (int ExitCode, string Output) DisableTask()
        {
            if (DaemonXml is not null)
            {
                DaemonXml = DaemonXml.Replace(
                    "<Enabled>true</Enabled>",
                    "<Enabled>false</Enabled>",
                    StringComparison.Ordinal);
            }
            _state = FakeScheduledTaskState.Disabled;
            return (0, "SUCCESS: The scheduled task was successfully changed.");
        }

        private (int ExitCode, string Output) CreateTask(string[] args)
        {
            var xmlIndex = Array.IndexOf(args, "/xml");
            if (xmlIndex >= 0 && xmlIndex + 1 < args.Length)
            {
                var xml = File.ReadAllText(args[xmlIndex + 1]);
                LastCreatedXml = xml;
                DaemonXml = xml;
                _state = xml.Contains("<Enabled>false</Enabled>", StringComparison.Ordinal)
                    ? FakeScheduledTaskState.Disabled
                    : FakeScheduledTaskState.Enabled;
                return (0, "SUCCESS: The scheduled task was successfully created.");
            }

            _state = FakeScheduledTaskState.Enabled;
            // A real schtasks /create is followed by /query /xml. Keep the
            // created default definition readable so a failed rollback can be
            // asserted on its action instead of failing to parse null XML.
            DaemonXml = DefaultTaskXml(true);
            return (0, "SUCCESS: The scheduled task was successfully created.");
        }

        private string TaskXml(bool enabled)
            => DaemonXml ?? DefaultTaskXml(enabled);

        private static string DefaultTaskXml(bool enabled)
            => "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
               + $"<Settings><Enabled>{(enabled ? "true" : "false")}</Enabled></Settings>"
               + "<Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>"
               + "<Principals><Principal><RunLevel>HighestAvailable</RunLevel></Principal></Principals>"
               + $"<Actions><Exec><Command>{System.Security.SecurityElement.Escape(Environment.ProcessPath)}</Command>"
               + "<Arguments>--background</Arguments></Exec></Actions></Task>";
    }

    private sealed class FakeTaskSchedulerScope : IDisposable
    {
        public const string RegistryExecutable =
            @"C:\Program Files\PIM\Pim.Client.App.exe";

        private readonly ISchtasksRunner? _previousRunner;
        private readonly Action<bool>? _previousSetRegistry;
        private readonly Func<bool>? _previousIsRegistryRegistered;
        private readonly Func<RegistryAutoStartSnapshot?>? _previousReadRegistry;
        private readonly Func<RegistryAutoStartSnapshot, bool>? _previousWriteRegistry;
        private readonly Action? _previousCleanLegacyRunEntries;
        private readonly bool? _previousProbeSchtasksAvailability;
        private readonly object _registryGate = new();
        private readonly List<bool> _registryWrites = [];
        private readonly List<RegistryAutoStartSnapshot> _registryCommandWrites = [];
        private readonly Queue<RegistryAutoStartSnapshot?> _queuedRegistryReads = [];
        private string? _registryValue;
        private RegistryValueKind _registryKind = RegistryValueKind.String;
        private bool _registryExists;
        private bool _registryValueIsUnhandledType;
        private object? _registryGetValueOverride;
        private bool _registryGetValueOverrideSet;
        private readonly List<string> _registryOperations = [];
        private readonly Queue<RegistryValueKind?> _queuedRegistryKindAfterRead = [];
        private bool _registryRunKeyExists = true;
        private int _registryKindCallsForRead;
        private Exception? _registryGetValueNamesFailure;
        private Exception? _registryGetValueKindFailure;
        private readonly bool _useLowLevelRegistrySeam;
        private bool _failNextRegistryWrite;
        private int _registryReads;
        private int _registryFailedReads;
        private int _legacyCleanupCalls;

        public FakeTaskSchedulerScope(
            FakeScheduledTaskState initialState,
            bool xmlQueryUnavailable = false,
            bool probeSchtasksAvailability = false,
            bool useLowLevelRegistrySeam = false)
        {
            _useLowLevelRegistrySeam = useLowLevelRegistrySeam;
            _previousRunner = TaskSchedulerAutoStartManager.TestRunner;
            _previousProbeSchtasksAvailability =
                TaskSchedulerAutoStartManager.TestProbeSchtasksAvailability;
            _previousSetRegistry = TaskSchedulerAutoStartManager.TestSetRegistry;
            _previousIsRegistryRegistered =
                TaskSchedulerAutoStartManager.TestIsRegistryRegistered;
            _previousReadRegistry =
                TaskSchedulerAutoStartManager.TestReadRegistryAutoStart;
            _previousWriteRegistry =
                TaskSchedulerAutoStartManager.TestWriteRegistryAutoStart;
            _previousCleanLegacyRunEntries =
                TaskSchedulerAutoStartManager.TestCleanLegacyRunEntries;

            Runner = new FakeSchtasksRunner(initialState)
            {
                XmlQueryUnavailable = xmlQueryUnavailable,
            };
            TaskSchedulerAutoStartManager.TestRunner = Runner;
            if (probeSchtasksAvailability)
            {
                TaskSchedulerAutoStartManager.TestProbeSchtasksAvailability = true;
            }

            TaskSchedulerAutoStartManager.TestSetRegistry = enabled =>
            {
                lock (_registryGate)
                {
                    _registryWrites.Add(enabled);
                    _registryValue = enabled
                        ? AppLaunchCommand.BackgroundCommandLine(RegistryExecutable)
                        : null;
                    _registryKind = enabled
                        ? RegistryValueKind.String
                        : RegistryValueKind.None;
                    _registryExists = enabled;
                }
            };
            TaskSchedulerAutoStartManager.TestReadRegistryAutoStart = () =>
            {
                Interlocked.Increment(ref _registryReads);
                lock (_registryGate)
                {
                    if (_queuedRegistryReads.Count > 0)
                    {
                        var queued = _queuedRegistryReads.Dequeue();
                        if (queued is null)
                        {
                            Interlocked.Increment(ref _registryFailedReads);
                        }

                        return queued;
                    }

                    if (!_registryExists)
                    {
                        return RegistryAutoStartSnapshot.Absent;
                    }

                    if (_registryValue is null)
                    {
                        return RegistryAutoStartSnapshot.Absent;
                    }

                    if (!IsSupportedKind(_registryKind))
                    {
                        // Production first proves existence and reads the kind
                        // before asking for a string. The test seam is below
                        // that strict validation, so hand the raw classified
                        // snapshot upward and let NormalizeRegistrySnapshot
                        // reject it as Unknown. Returning Absent here would
                        // model the old GetValue-default shortcut, not the
                        // product's strict read.
                        return new RegistryAutoStartSnapshot(
                            Exists: true,
                            Value: _registryValue,
                            Kind: _registryKind);
                    }

                    return SnapshotForKind(_registryValue, _registryKind);
                }
            };
            TaskSchedulerAutoStartManager.TestWriteRegistryAutoStart = snapshot =>
            {
                lock (_registryGate)
                {
                    _registryCommandWrites.Add(snapshot);
                    if (_failNextRegistryWrite)
                    {
                        _failNextRegistryWrite = false;
                        return false;
                    }

                    _registryValue = snapshot.Exists ? snapshot.Value : null;
                    _registryExists = snapshot.Exists;
                    _registryKind = snapshot.Exists
                        ? KindOf(snapshot)
                        : RegistryValueKind.None;
                    _registryValueIsUnhandledType = false;
                    _registryGetValueOverrideSet = false;
                    return true;
                }
            };
            if (_useLowLevelRegistrySeam)
            {
                InstallLowLevelRegistrySeam();
            }
            TaskSchedulerAutoStartManager.TestCleanLegacyRunEntries = () =>
            {
                Interlocked.Increment(ref _legacyCleanupCalls);
            };
        }

        public FakeSchtasksRunner Runner { get; }

        public int RegistryReads => Volatile.Read(ref _registryReads);

        public int RegistryFailedReads => Volatile.Read(ref _registryFailedReads);

        public int LegacyCleanupCalls => Volatile.Read(ref _legacyCleanupCalls);

        public bool RegistryRegistered
        {
            get
            {
                lock (_registryGate)
                {
                    return ExpandedRegistryValueLocked() is { } expanded
                        && AppLaunchCommand.IsDaemonRunEntry(
                            expanded,
                            RegistryExecutable);
                }
            }
        }

        public string? RegistryValue
        {
            get
            {
                lock (_registryGate)
                {
                    return _registryValue;
                }
            }

            set
            {
                lock (_registryGate)
                {
                    _registryValue = value;
                    _registryExists = value is not null;
                    _registryKind = value is null
                        ? RegistryValueKind.None
                        : RegistryValueKind.String;
                }
            }
        }

        public bool RegistryExists
        {
            get
            {
                lock (_registryGate)
                {
                    return _registryExists;
                }
            }
        }

        public IReadOnlyList<string> RegistryOperations
        {
            get
            {
                lock (_registryGate)
                {
                    return _registryOperations.ToArray();
                }
            }
        }

        public string DescribeRegistryOperations()
            => string.Join(",", RegistryOperations);

        public RegistryValueKind RegistryKind
        {
            get
            {
                lock (_registryGate)
                {
                    return _registryKind;
                }
            }
        }

        public string? ExpandedRegistryValue
        {
            get
            {
                lock (_registryGate)
                {
                    return ExpandedRegistryValueLocked();
                }
            }
        }

        public bool FailNextRegistryWrite
        {
            get
            {
                lock (_registryGate)
                {
                    return _failNextRegistryWrite;
                }
            }

            set
            {
                lock (_registryGate)
                {
                    _failNextRegistryWrite = value;
                }
            }
        }

        public IReadOnlyList<bool> RegistryWrites
        {
            get
            {
                lock (_registryGate)
                {
                    return _registryWrites.ToArray();
                }
            }
        }

        public RegistryAutoStartSnapshot? LastRegistryWrite
        {
            get
            {
                lock (_registryGate)
                {
                    return _registryCommandWrites.Count == 0
                        ? null
                        : _registryCommandWrites[^1];
                }
            }
        }

        public RegistryValueKind? LastRegistryWriteKind
        {
            get
            {
                lock (_registryGate)
                {
                    return _registryCommandWrites.Count == 0
                        ? null
                        : KindOf(_registryCommandWrites[^1]);
                }
            }
        }

        public string DescribeRegistryWrites()
            => "[" + string.Join(",", RegistryWrites.Select(value => value ? "true" : "false")) + "]";

        public string DescribeRegistryState()
            => RegistryRegistered ? "Enabled" : "Disabled";

        public void QueueRegistryRead(RegistryAutoStartSnapshot snapshot)
        {
            lock (_registryGate)
            {
                _queuedRegistryReads.Enqueue(snapshot);
            }
        }

        public void QueueRegistryReadFailure()
        {
            lock (_registryGate)
            {
                _queuedRegistryReads.Enqueue(null);
            }
        }

        public void SetRegistryValue(string value, RegistryValueKind kind)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (kind is not RegistryValueKind.String and not RegistryValueKind.ExpandString)
            {
                throw new ArgumentOutOfRangeException(nameof(kind));
            }

            lock (_registryGate)
            {
                _registryValue = value;
                _registryExists = true;
                _registryKind = kind;
            }
        }

        public void SetRegistryData(string value, RegistryValueKind kind)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            lock (_registryGate)
            {
                _registryValue = value;
                _registryExists = true;
                _registryKind = kind;
                _registryValueIsUnhandledType = false;
                _registryGetValueOverrideSet = false;
            }
        }

        public void SetRegistryUnhandledTypeValue(string value, RegistryValueKind kind)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (IsSupportedKind(kind))
            {
                throw new ArgumentOutOfRangeException(nameof(kind));
            }

            lock (_registryGate)
            {
                _registryValue = value;
                _registryExists = true;
                _registryKind = kind;
                _registryValueIsUnhandledType = true;
                _registryGetValueOverrideSet = false;
            }
        }

        public void QueueRegistryKindAfterRead(RegistryValueKind kind)
        {
            lock (_registryGate)
            {
                _queuedRegistryKindAfterRead.Enqueue(kind);
            }
        }

        public void QueueRegistryKindAfterReadDisappearance()
        {
            lock (_registryGate)
            {
                _queuedRegistryKindAfterRead.Enqueue(null);
            }
        }

        public void QueueRegistryValueNamesFailure(Exception failure)
        {
            lock (_registryGate)
            {
                _registryGetValueNamesFailure = failure;
            }
        }

        public void QueueRegistryGetValueKindFailure(Exception failure)
        {
            lock (_registryGate)
            {
                _registryGetValueKindFailure = failure;
            }
        }

        public void SetRegistryGetValueResult(object? value)
        {
            lock (_registryGate)
            {
                _registryGetValueOverride = value;
                _registryGetValueOverrideSet = true;
            }
        }

        public void QueueRegistryGetValueFailure(Exception failure)
        {
            lock (_registryGate)
            {
                _registryGetValueOverride = failure;
                _registryGetValueOverrideSet = true;
            }
        }

        private string? ExpandedRegistryValueLocked()
            => _registryValue is null
                ? null
                : _registryKind == RegistryValueKind.ExpandString
                    ? Environment.ExpandEnvironmentVariables(_registryValue)
                    : _registryValue;

        private void InstallLowLevelRegistrySeam()
        {
            SetTestRegistryReader(
                () =>
                {
                    lock (_registryGate)
                    {
                        _registryOperations.Add("OpenSubKey");
                        _registryKindCallsForRead = 0;
                        return _registryRunKeyExists ? new FakeRegistryKeyReader(this) : null;
                    }
                },
                () =>
                {
                    lock (_registryGate)
                    {
                        _registryOperations.Add("GetValueNames");
                        if (_registryGetValueNamesFailure is not null)
                        {
                            var failure = _registryGetValueNamesFailure;
                            _registryGetValueNamesFailure = null;
                            throw failure;
                        }

                        return _registryExists ? ["PIM"] : [];
                    }
                },
                () =>
                {
                    lock (_registryGate)
                    {
                        _registryOperations.Add("GetValueKind");
                        if (_registryGetValueKindFailure is not null)
                        {
                            var failure = _registryGetValueKindFailure;
                            _registryGetValueKindFailure = null;
                            throw failure;
                        }

                        if (_registryKindCallsForRead++ == 0)
                        {
                            if (!_registryExists)
                            {
                                throw new ArgumentException(
                                    "The specified value does not exist.",
                                    "PIM");
                            }

                            return _registryKind;
                        }

                        if (_queuedRegistryKindAfterRead.Count > 0)
                        {
                            var afterKind = _queuedRegistryKindAfterRead.Dequeue();
                            if (afterKind is null)
                            {
                                throw new ArgumentException(
                                    "The specified value does not exist.",
                                    "PIM");
                            }

                            return afterKind.Value;
                        }

                        return _registryKind;
                    }
                },
                () =>
                {
                    lock (_registryGate)
                    {
                        _registryOperations.Add("GetValue");
                        if (_registryGetValueOverrideSet)
                        {
                            _registryGetValueOverrideSet = false;
                            var result = _registryGetValueOverride;
                            _registryGetValueOverride = null;
                            if (result is Exception failure)
                            {
                                throw failure;
                            }

                            return result;
                        }

                        if (!_registryExists)
                        {
                            return null;
                        }

                        if (_registryValueIsUnhandledType
                            || !IsSupportedKind(_registryKind))
                        {
                            return null;
                        }

                        return _registryValue;
                    }
                });
        }

        private static void SetTestRegistryReader(
            Func<object?> openSubKey,
            Func<string[]> getValueNames,
            Func<RegistryValueKind> getValueKind,
            Func<object?> getValue)
        {
            var readerType = typeof(TaskSchedulerAutoStartManager).Assembly.GetType(
                "Pim.Client.App.TaskSchedulerAutoStartManager+TestRegistryKeyReader");
            if (readerType is null)
            {
                return;
            }

            readerType.GetProperty(
                    "TestOpenSubKey",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                ?.SetValue(null, openSubKey);
            readerType.GetProperty(
                    "TestGetValueNames",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                ?.SetValue(null, getValueNames);
            readerType.GetProperty(
                    "TestGetValueKind",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                ?.SetValue(null, getValueKind);
            readerType.GetProperty(
                    "TestGetValue",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                ?.SetValue(null, getValue);
        }

        private sealed class FakeRegistryKeyReader(FakeTaskSchedulerScope owner)
        {
            public FakeTaskSchedulerScope Owner { get; } = owner;
        }

        private static RegistryAutoStartSnapshot SnapshotForKind(
            string value,
            RegistryValueKind kind)
        {
            if (!IsSupportedKind(kind))
            {
                return new RegistryAutoStartSnapshot(
                    Exists: true,
                    Value: value,
                    Kind: kind);
            }

            var factory = typeof(RegistryAutoStartSnapshot).GetMethod(
                "Existing",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                binder: null,
                types: [typeof(string), typeof(RegistryValueKind)],
                modifiers: null);
            return factory is not null
                ? (RegistryAutoStartSnapshot)factory.Invoke(
                    null,
                    [value, kind])!
                : RegistryAutoStartSnapshot.Existing(value);
        }

        private static bool IsSupportedKind(RegistryValueKind kind)
            => kind is RegistryValueKind.String or RegistryValueKind.ExpandString;

        private static RegistryValueKind KindOf(RegistryAutoStartSnapshot snapshot)
        {
            var property = typeof(RegistryAutoStartSnapshot).GetProperty(
                "Kind",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return property?.GetValue(snapshot) is RegistryValueKind kind
                ? kind
                : RegistryValueKind.String;
        }

        public void Dispose()
        {
            if (_useLowLevelRegistrySeam)
            {
                ClearTestRegistryReader();
            }
            TaskSchedulerAutoStartManager.TestRunner = _previousRunner;
            TaskSchedulerAutoStartManager.TestProbeSchtasksAvailability =
                _previousProbeSchtasksAvailability;
            TaskSchedulerAutoStartManager.TestSetRegistry = _previousSetRegistry;
            TaskSchedulerAutoStartManager.TestIsRegistryRegistered =
                _previousIsRegistryRegistered;
            TaskSchedulerAutoStartManager.TestReadRegistryAutoStart =
                _previousReadRegistry;
            TaskSchedulerAutoStartManager.TestWriteRegistryAutoStart =
                _previousWriteRegistry;
            TaskSchedulerAutoStartManager.TestCleanLegacyRunEntries =
                _previousCleanLegacyRunEntries;
            Assert.Null(TaskSchedulerAutoStartManager.TestRunner);
            Assert.Null(TaskSchedulerAutoStartManager.TestProbeSchtasksAvailability);
            Assert.Null(TaskSchedulerAutoStartManager.TestSetRegistry);
            Assert.Null(TaskSchedulerAutoStartManager.TestIsRegistryRegistered);
            Assert.Null(TaskSchedulerAutoStartManager.TestReadRegistryAutoStart);
            Assert.Null(TaskSchedulerAutoStartManager.TestWriteRegistryAutoStart);
            Assert.Null(TaskSchedulerAutoStartManager.TestCleanLegacyRunEntries);
        }

        private static void ClearTestRegistryReader()
        {
            var readerType = typeof(TaskSchedulerAutoStartManager).Assembly.GetType(
                "Pim.Client.App.TaskSchedulerAutoStartManager+TestRegistryKeyReader");
            if (readerType is null)
            {
                return;
            }

            foreach (var propertyName in new[]
                     {
                         "TestOpenSubKey", "TestGetValueNames",
                         "TestGetValueKind", "TestGetValue",
                     })
            {
                readerType.GetProperty(
                        propertyName,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    ?.SetValue(null, null);
            }
        }
    }

    private sealed class AutoStartTestScope : IDisposable
    {
        private readonly Func<bool, bool>? _previousSetter;
        private readonly Func<bool>? _previousGetter;
        private readonly List<bool> _calls = [];
        private readonly List<bool> _results = [];
        private readonly List<string> _events = [];
        private readonly Queue<bool> _queuedResults = new();
        private bool _systemState;
        private int _setterCalls;
        private int _getterCalls;
        private int _getterCallsBeforeFirstSetter;

        public AutoStartTestScope(bool initialState = false)
        {
            _previousSetter = AutoStartManager.TestSetter;
            _previousGetter = AutoStartManager.TestIsRegistered;
            _systemState = initialState;
            AutoStartManager.TestSetter = enabled =>
            {
                bool result;
                lock (_calls)
                {
                    _calls.Add(enabled);
                    _setterCalls++;
                    result = _queuedResults.Count > 0
                        ? _queuedResults.Dequeue()
                        : true;
                    _results.Add(result);
                    _events.Add($"Set({enabled})={(result ? "ok" : "fail")}");
                }

                if (result)
                {
                    lock (_calls)
                    {
                        _systemState = enabled;
                    }
                }

                if (!enabled)
                {
                    FalseCalled.TrySetResult();
                }

                return result;
            };
            AutoStartManager.TestIsRegistered = () =>
            {
                lock (_calls)
                {
                    _getterCalls++;
                    if (_setterCalls == 0)
                    {
                        _getterCallsBeforeFirstSetter++;
                    }

                    _events.Add($"Get={_systemState}");
                    return _systemState;
                }
            };
        }

        public TaskCompletionSource FalseCalled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int SetterCalls
        {
            get
            {
                lock (_calls)
                {
                    return _setterCalls;
                }
            }
        }

        public int GetterCalls
        {
            get
            {
                lock (_calls)
                {
                    return _getterCalls;
                }
            }
        }

        public int GetterCallsBeforeFirstSetter
        {
            get
            {
                lock (_calls)
                {
                    return _getterCallsBeforeFirstSetter;
                }
            }
        }

        public bool SystemState
        {
            get
            {
                lock (_calls)
                {
                    return _systemState;
                }
            }
        }

        public void QueueResult(bool result)
        {
            lock (_calls)
            {
                _queuedResults.Enqueue(result);
            }
        }

        public void ResetCalls()
        {
            lock (_calls)
            {
                _calls.Clear();
                _results.Clear();
                _events.Clear();
                _queuedResults.Clear();
                _setterCalls = 0;
                _getterCalls = 0;
                _getterCallsBeforeFirstSetter = 0;
            }
        }

        public IReadOnlyList<bool> Calls
        {
            get
            {
                lock (_calls)
                {
                    return _calls.ToArray();
                }
            }
        }

        public IReadOnlyList<bool> Results
        {
            get
            {
                lock (_calls)
                {
                    return _results.ToArray();
                }
            }
        }

        public IReadOnlyList<string> Events
        {
            get
            {
                lock (_calls)
                {
                    return _events.ToArray();
                }
            }
        }

        public string DescribeCalls()
            => string.Join(",", Calls.Select(call => call ? "true" : "false"));

        public string DescribeEvents() => string.Join(";", Events);

        public void Dispose()
        {
            AutoStartManager.TestSetter = _previousSetter;
            AutoStartManager.TestIsRegistered = _previousGetter;
            Assert.Null(AutoStartManager.TestSetter);
            Assert.Null(AutoStartManager.TestIsRegistered);
        }
    }

    private sealed class GatedProductionPreferencesStore
        : IAccountPreferencesStore, IDisposable
    {
        private static readonly object ProductionGate =
            typeof(DaemonAccountPreferencesStore)
                .GetField("ConfigGate", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!;

        private readonly DaemonAccountPreferencesStore _inner = new();

        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? ReadServerUrl() => _inner.ReadServerUrl();

        public string? ReadVerifiedServerUrl() => _inner.ReadVerifiedServerUrl();

        public string? ReadLastUsername(string serverUrl)
            => _inner.ReadLastUsername(serverUrl);

        public bool TryWriteLastUsername(
            string serverUrl,
            string username,
            out string? error)
            => _inner.TryWriteLastUsername(serverUrl, username, out error);

        public bool TryCommitServerTargetAndBeginProbe(
            string serverUrl,
            out string probeTicket,
            out string? error)
            => _inner.TryCommitServerTargetAndBeginProbe(
                serverUrl,
                out probeTicket,
                out error);

        public ProbeCommitOutcome TryCommitProbeResult(
            string serverUrl,
            string probeTicket,
            bool verified,
            out string? error)
        {
            // 与生产存储共用 ConfigGate，并在「票据匹配后、写盘前」插入确定性门闩。
            lock (ProductionGate)
            {
                var config = DaemonConfig.Load();
                var ticketIsCurrent =
                    ServerUrlPolicy.AreSameTarget(config.ServerUrl, serverUrl)
                    && string.Equals(
                        config.ProbeTicket,
                        probeTicket,
                        StringComparison.Ordinal)
                    && ServerUrlPolicy.AreSameTarget(
                        config.ProbeTicketServerUrl,
                        serverUrl);
                if (!ticketIsCurrent)
                {
                    error = null;
                    return ProbeCommitOutcome.Stale;
                }

                Entered.TrySetResult();
                if (!Release.Task.Wait(TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException(
                        "[WPF-GATE] production probe commit gate timed out");
                }

                config.VerifiedServerUrl = verified ? serverUrl : string.Empty;
                config.ProbeTicket = string.Empty;
                config.ProbeTicketServerUrl = string.Empty;
                return config.TrySave(out error)
                    ? ProbeCommitOutcome.Committed
                    : ProbeCommitOutcome.Failed;
            }
        }

        public bool TryRestoreServerTarget(
            string serverUrl,
            string verifiedServerUrl,
            out string? error)
            => _inner.TryRestoreServerTarget(
                serverUrl,
                verifiedServerUrl,
                out error);

        public bool TrySaveServerTarget(
            string serverUrl,
            out bool targetChanged,
            out string? error)
        {
            lock (ProductionGate)
            {
                var config = DaemonConfig.Load();
                targetChanged = string.IsNullOrWhiteSpace(config.ServerUrl)
                    || !ServerUrlPolicy.AreSameTarget(config.ServerUrl, serverUrl);
                config.ServerUrl = serverUrl;
                if (targetChanged)
                {
                    config.VerifiedServerUrl = string.Empty;
                }

                config.ProbeTicket = string.Empty;
                config.ProbeTicketServerUrl = string.Empty;
                return config.TrySave(out error);
            }
        }

        public void Dispose() => Release.TrySetResult();
    }
}
