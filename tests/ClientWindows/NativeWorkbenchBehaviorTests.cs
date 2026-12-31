using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.App.Services;
using Pim.Client.Core.Services;
using Xunit;
using Forms = System.Windows.Forms;
using WpfButton = System.Windows.Controls.Button;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfListBox = System.Windows.Controls.ListBox;
using WpfApplication = System.Windows.Application;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeWorkbenchBehaviorTests(WpfApplicationFixture wpf)
{
    [Fact]
    public void WebCompatibilityUrlNormalizesApiRootAndNeverCarriesQueryCredentials()
    {
        Assert.Equal(
            "https://pim.example.test/today",
            WebCompatibilityLinks.BuildUrl("https://pim.example.test/api/v1", "/today"));
        Assert.Equal(
            "https://pim.example.test/quick-notes",
            WebCompatibilityLinks.BuildUrl("https://pim.example.test/api/v1/", "quick-notes"));
        Assert.Equal(
            "https://pim.example.test/data-center",
            WebCompatibilityLinks.BuildUrl("https://pim.example.test/api/v1", "/data-center"));
        Assert.Equal(
            "https://pim.example.test/",
            WebCompatibilityLinks.BuildUrl("https://pim.example.test/api/v1", "/"));
        Assert.DoesNotContain(
            "token",
            WebCompatibilityLinks.BuildUrl("https://pim.example.test/api/v1", "/today"),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SidebarPreferenceStorePersistsExpandedAndCollapsedState()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "pim-workbench-sidebar-" + Guid.NewGuid().ToString("N"));
        var store = new WorkbenchSidebarPreferenceStore(
            Path.Combine(root, "workspace", "sidebar.state"));
        try
        {
            Assert.True(store.TryReadCollapsed(out var collapsed, out var error), error);
            Assert.False(collapsed);

            Assert.True(store.TrySaveCollapsed(true, out error), error);
            var restoredStore = new WorkbenchSidebarPreferenceStore(
                Path.Combine(root, "workspace", "sidebar.state"));
            Assert.True(restoredStore.TryReadCollapsed(out collapsed, out error), error);
            Assert.True(collapsed);

            Assert.True(restoredStore.TrySaveCollapsed(false, out error), error);
            Assert.True(store.TryReadCollapsed(out collapsed, out error), error);
            Assert.False(collapsed);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WorkbenchSidebarGroupsEntriesPersistsChoiceAndControlsNarrowDrawerFocus()
    {
        using var session = await PlannerSession.CreateAsync(
            authenticated: false,
            failBusinessRequests: false);
        var root = Path.Combine(
            Path.GetTempPath(),
            "pim-workbench-sidebar-ui-" + Guid.NewGuid().ToString("N"));
        var store = new WorkbenchSidebarPreferenceStore(
            Path.Combine(root, "workspace", "sidebar.state"));

        try
        {
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(
                    session.Auth,
                    session.Api,
                    sidebarPreferenceStore: store);
                try
                {
                    workbench.Show();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                    var navigationColumn = Assert.IsType<ColumnDefinition>(
                        workbench.FindName("NavigationColumn"));
                    Assert.Equal(232, navigationColumn.Width.Value);
                    var navigationItems = Assert.IsType<StackPanel>(
                        workbench.FindName("NavigationItemsPanel"));
                    var buttons = navigationItems.Children.OfType<WpfButton>().ToArray();
                    Assert.Equal(18, buttons.Length);
                    var storageCacheButton = Assert.IsType<WpfButton>(
                        workbench.FindName("StorageCacheButton"));
                    Assert.Equal("StorageCache", storageCacheButton.Tag);
                    Assert.Equal(
                        "存储与缓存",
                        AutomationProperties.GetName(storageCacheButton));
                    Assert.Equal(
                        ["工作", "洞察", "收集", "治理", "系统"],
                        navigationItems.Children
                            .OfType<TextBlock>()
                            .Where(header => header.Name.EndsWith(
                                "GroupHeader",
                                StringComparison.Ordinal))
                            .Select(header => header.Text)
                            .ToArray());
                    Assert.Equal(
                        "数据中心（Web 兼容）",
                        AutomationProperties.GetName(
                            Assert.IsType<WpfButton>(workbench.FindName("DataCenterButton"))));

                    var toggle = Assert.IsType<WpfButton>(
                        workbench.FindName("ToggleNavigationButton"));
                    toggle.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                    Assert.Equal(64, navigationColumn.Width.Value);
                    var workbenchButton = Assert.IsType<WpfButton>(
                        workbench.FindName("WorkbenchButton"));
                    Assert.Equal("⌂", Assert.IsType<string>(workbenchButton.Content));
                    Assert.True(store.TryReadCollapsed(out var collapsed, out var error), error);
                    Assert.True(collapsed);

                    var restoredWorkbench = new NativeWorkbenchWindow(
                        session.Auth,
                        session.Api,
                        sidebarPreferenceStore: store);
                    try
                    {
                        restoredWorkbench.Show();
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        var restoredNavigationColumn = Assert.IsType<ColumnDefinition>(
                            restoredWorkbench.FindName("NavigationColumn"));
                        Assert.Equal(64, restoredNavigationColumn.Width.Value);
                    }
                    finally
                    {
                        restoredWorkbench.Close();
                        workbench.Activate();
                    }

                    toggle.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                    Assert.Equal(232, navigationColumn.Width.Value);
                    Assert.True(store.TryReadCollapsed(out collapsed, out error), error);
                    Assert.False(collapsed);

                    workbench.Width = 600;
                    await WaitUntilAsync(
                        () => workbench.ActualWidth is > 0 and < 640,
                        "narrow workbench layout");
                    Assert.Equal(0, navigationColumn.Width.Value);
                    Assert.Equal(Visibility.Visible, workbench.OpenNavigationButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, workbench.NavigationPanel.Visibility);

                    workbench.OpenNavigationButton.RaiseEvent(
                        new RoutedEventArgs(WpfButton.ClickEvent));
                    Assert.Equal(280, workbench.NavigationPanel.Width);
                    Assert.Equal(Visibility.Visible, workbench.NavigationPanel.Visibility);
                    Assert.Equal(Visibility.Visible, workbench.NavigationScrim.Visibility);
                    Assert.Equal("工作台", Assert.IsType<string>(workbenchButton.Content));

                    var lastNavigationItem = buttons[^1];
                    Assert.True(lastNavigationItem.Focus());
                    Assert.True(workbench.HandleNavigationKey(Key.Tab, ModifierKeys.None));
                    Assert.True(toggle.IsKeyboardFocused);
                    Assert.True(workbench.HandleNavigationKey(Key.Tab, ModifierKeys.Shift));
                    Assert.True(lastNavigationItem.IsKeyboardFocused);

                    Assert.True(workbench.HandleNavigationKey(Key.Escape, ModifierKeys.None));
                    Assert.Equal(Visibility.Collapsed, workbench.NavigationPanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, workbench.NavigationScrim.Visibility);
                    Assert.True(workbench.OpenNavigationButton.IsKeyboardFocused);

                    workbench.OpenNavigationButton.RaiseEvent(
                        new RoutedEventArgs(WpfButton.ClickEvent));
                    var scrimArgs = new MouseButtonEventArgs(
                        Mouse.PrimaryDevice,
                        Environment.TickCount,
                        MouseButton.Left)
                    {
                        RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                    };
                    workbench.NavigationScrim.RaiseEvent(scrimArgs);
                    Assert.Equal(Visibility.Collapsed, workbench.NavigationPanel.Visibility);
                    Assert.True(workbench.OpenNavigationButton.IsKeyboardFocused);

                    workbench.OpenNavigationButton.RaiseEvent(
                        new RoutedEventArgs(WpfButton.ClickEvent));
                    workbenchButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                    Assert.Equal("工作台", workbench.SelectedPageText.Text);
                    Assert.Equal(Visibility.Collapsed, workbench.NavigationPanel.Visibility);

                    workbench.Width = 980;
                    await WaitUntilAsync(
                        () => workbench.ActualWidth >= 640,
                        "wide workbench layout");
                    Assert.Equal(232, navigationColumn.Width.Value);
                    Assert.Equal(Visibility.Collapsed, workbench.OpenNavigationButton.Visibility);
                    Assert.True(workbenchButton.IsKeyboardFocused);

                    workbench.Width = 600;
                    await WaitUntilAsync(
                        () => workbench.ActualWidth is > 0 and < 640,
                        "narrow layout focus restoration");
                    Assert.True(workbench.OpenNavigationButton.IsKeyboardFocused);

                    workbench.OpenNavigationButton.RaiseEvent(
                        new RoutedEventArgs(WpfButton.ClickEvent));
                    Assert.True(lastNavigationItem.Focus());
                    workbench.Width = 980;
                    await WaitUntilAsync(
                        () => workbench.ActualWidth >= 640,
                        "wide layout closes the open drawer");
                    Assert.Equal(Visibility.Visible, workbench.NavigationPanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, workbench.NavigationScrim.Visibility);
                    Assert.True(workbenchButton.IsKeyboardFocused);
                }
                finally
                {
                    workbench.Close();
                }
            });
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TrayOpensNativeWorkbenchAndPlannerWithoutLoginAndWithoutNetwork()
    {
        var session = await PlannerSession.CreateAsync(
            authenticated: false,
            failBusinessRequests: false);
        using (session)
        {
            await wpf.RunAsync(async () =>
            {
                using var provider = session.BuildProvider();
                var previous = SetAppServices(provider);
                try
                {
                    var tray = new TrayIcon();
                    using var menu = new Forms.ContextMenuStrip();
                    tray.BuildContextMenu(menu);

                    Click(menu, "原生工作台");
                    await Dispatcher.Yield(DispatcherPriority.Background);

                    var workbench = Assert.Single(
                        WpfApplication.Current.Windows.OfType<NativeWorkbenchWindow>());
                    try
                    {
                        Assert.Equal(
                            "账户状态：未登录",
                            Text(workbench, "AccountStateText"));

                        var plannerButton = Assert.IsType<WpfButton>(workbench.FindName("PlannerButton"));
                        plannerButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                        await Dispatcher.Yield(DispatcherPriority.Background);

                        var planner = Assert.Single(
                            WpfApplication.Current.Windows.OfType<NativePlannerWindow>());
                        try
                        {
                            await planner.RefreshEventsAsync();
                            await planner.RefreshTasksAsync();

                            Assert.Contains(
                                "请先登录",
                                Text(planner, "EventListStateText"),
                                StringComparison.Ordinal);
                            Assert.Contains(
                                "请先登录",
                                Text(planner, "TaskListStateText"),
                                StringComparison.Ordinal);
                            Assert.Equal(0, session.Handler.BusinessRequests);
                        }
                        finally
                        {
                            planner.Close();
                        }
                    }
                    finally
                    {
                        workbench.Close();
                    }
                }
                finally
                {
                    SetAppServices(previous!);
                }
            });
        }
    }

    [Fact]
    public async Task PlannerReportsLoadFailuresAndClearsAccountScopedTaskBooks()
    {
        var session = await PlannerSession.CreateAsync(
            authenticated: true,
            failBusinessRequests: true);
        using (session)
        {
            await wpf.RunAsync(async () =>
            {
                var failures = new List<(string Title, string Message)>();
                var planner = new NativePlannerWindow(session.Planner, session.Auth, session.Api)
                {
                    FailureDialog = (title, message) => failures.Add((title, message)),
                };
                try
                {
                    Assert.IsType<WpfListBox>(planner.FindName("TaskBooksList")).ItemsSource =
                        new object[] { "stale-task-book" };

                    await planner.RefreshEventsAsync();
                    await planner.RefreshTasksAsync();

                    Assert.Equal("读取日程失败。", Text(planner, "EventListStateText"));
                    Assert.Equal("读取任务失败。", Text(planner, "TaskListStateText"));
                    var calendarFilter = Assert.IsType<WpfComboBox>(
                        planner.FindName("CalendarFilterBox"));
                    Assert.Single(calendarFilter.Items);
                    Assert.Equal(0, calendarFilter.SelectedIndex);
                    Assert.Null(planner.FindName("TaskBooksList") is WpfListBox books
                        ? books.ItemsSource
                        : null);
                    Assert.Equal(
                        ["读取日程失败", "读取任务失败"],
                        failures.Select(failure => failure.Title).ToArray());
                    Assert.All(
                        failures,
                        failure => Assert.Contains(
                            "无法连接服务器",
                            failure.Message,
                            StringComparison.Ordinal));
                }
                finally
                {
                    planner.Close();
                }
            });
        }
    }

    [Fact]
    public async Task TodayReportsLoggedOutAndLoadFailureStatesWithoutOpeningAWebPage()
    {
        var loggedOut = await PlannerSession.CreateAsync(
            authenticated: false,
            failBusinessRequests: false);
        using (loggedOut)
        {
            await wpf.RunAsync(async () =>
            {
                var today = new NativeTodayWindow(loggedOut.Planner, loggedOut.Auth, loggedOut.Api);
                try
                {
                    await today.RefreshTodayAsync();

                    Assert.Equal("今日任务：未登录", Text(today, "TaskSummaryText"));
                    Assert.Equal("今日日程：未登录", Text(today, "EventSummaryText"));
                    Assert.Contains("未登录", Text(today, "TodayStateText"), StringComparison.Ordinal);
                    Assert.Equal(0, loggedOut.Handler.BusinessRequests);
                }
                finally
                {
                    today.Close();
                }
            });
        }

        var failing = await PlannerSession.CreateAsync(
            authenticated: true,
            failBusinessRequests: true);
        using (failing)
        {
            await wpf.RunAsync(async () =>
            {
                var failures = new List<string>();
                var today = new NativeTodayWindow(failing.Planner, failing.Auth, failing.Api)
                {
                    FailureDialog = (_, message) => failures.Add(message),
                };
                try
                {
                    await today.RefreshTodayAsync();

                    Assert.Equal("今日任务：读取失败", Text(today, "TaskSummaryText"));
                    Assert.Equal("今日日程：读取失败", Text(today, "EventSummaryText"));
                    Assert.Contains(
                        "今日数据部分或全部读取失败",
                        Text(today, "TodayStateText"),
                        StringComparison.Ordinal);
                    Assert.Equal(2, failures.Count);
                }
                finally
                {
                    today.Close();
                }
            });
        }
    }

    [Fact]
    public async Task LoadedPlannerFailureClearsCalendarFilterWithoutAutomaticRetry()
    {
        var session = await PlannerSession.CreateAsync(
            authenticated: true,
            failBusinessRequests: true);
        using (session)
        {
            await wpf.RunAsync(async () =>
            {
                var planner = new NativePlannerWindow(session.Planner, session.Auth, session.Api)
                {
                    FailureDialog = (_, _) => { },
                };
                try
                {
                    var calendarFilter = Assert.IsType<WpfComboBox>(
                        planner.FindName("CalendarFilterBox"));
                    calendarFilter.ItemsSource = new[] { "stale-calendar" };
                    calendarFilter.SelectedIndex = 0;

                    planner.Show();
                    await WaitUntilAsync(
                        () => Text(planner, "EventListStateText") == "读取日程失败。"
                            && Text(planner, "TaskListStateText") == "读取任务失败。",
                        "loaded planner failure states");
                    await Task.Delay(150);

                    Assert.Equal(2, session.Handler.BusinessRequests);
                    Assert.Single(calendarFilter.Items);
                    Assert.Equal(0, calendarFilter.SelectedIndex);
                }
                finally
                {
                    planner.Close();
                }
            });
        }
    }

    [Fact]
    public async Task LoadedPlannerAndWorkbenchInvalidateSessionOnServerChangeWithoutExtraRequests()
    {
        var session = await PlannerSession.CreateAsync(
            authenticated: true,
            failBusinessRequests: false);
        using (session)
        {
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(session.Auth, session.Api);
                var planner = new NativePlannerWindow(session.Planner, session.Auth, session.Api);
                try
                {
                    workbench.Show();
                    planner.Show();
                    await WaitUntilAsync(
                        () => Text(workbench, "AccountStateText").Contains(
                                "已登录",
                                StringComparison.Ordinal)
                            && session.Handler.BusinessRequests == 4,
                        "initial loaded planner requests");

                    session.Auth.ServerUrl = "https://other.example.test";
                    await WaitUntilAsync(
                        () => Text(workbench, "AccountStateText") == "账户状态：未登录"
                            && Text(planner, "EventListStateText").Contains(
                                "账号或服务器已变更",
                                StringComparison.Ordinal),
                        "server change scope clear");
                    await Task.Delay(100);

                    Assert.Equal(4, session.Handler.BusinessRequests);
                    Assert.Equal(
                        "服务器：https://other.example.test/api/v1",
                        Text(workbench, "ServerStateText"));
                    Assert.Equal(
                        "原生入口仍可打开；登录后才能读取当前账户的数据。",
                        Text(workbench, "WorkspaceStateText"));
                    Assert.Contains(
                        "账号或服务器已变更",
                        Text(planner, "TaskListStateText"),
                        StringComparison.Ordinal);
                    var calendarFilter = Assert.IsType<WpfComboBox>(
                        planner.FindName("CalendarFilterBox"));
                    Assert.Single(calendarFilter.Items);
                    Assert.Equal(0, calendarFilter.SelectedIndex);
                }
                finally
                {
                    planner.Close();
                    workbench.Close();
                }
            });
        }
    }

    [Fact]
    public async Task PlannerSendsTheSharedMultiStatusSelectionToTheTypedTaskQuery()
    {
        var session = await PlannerSession.CreateAsync(
            authenticated: true,
            failBusinessRequests: false);
        using (session)
        {
            await wpf.RunAsync(async () =>
            {
                var planner = new NativePlannerWindow(session.Planner, session.Auth, session.Api);
                try
                {
                    var filter = Assert.IsType<TaskStatusFilterControl>(
                        planner.FindName("TaskStatusFilter"));
                    ((WpfCheckBox)filter.FindName("NeedsActionCheck")!).IsChecked = true;
                    ((WpfCheckBox)filter.FindName("InProcessCheck")!).IsChecked = true;

                    await planner.RefreshTasksAsync();

                    var taskQuery = Assert.Single(
                        session.Handler.Calls,
                        call => call.Path == "/api/v1/calendar/tasks").Query;
                    Assert.Contains("status=NEEDS-ACTION", taskQuery, StringComparison.Ordinal);
                    Assert.Contains("status=IN-PROCESS", taskQuery, StringComparison.Ordinal);
                }
                finally
                {
                    planner.Close();
                }
            });
        }
    }

    [Fact]
    public async Task AccountOrServerChangeClearsPlannerAndTodayRows()
    {
        var session = await PlannerSession.CreateAsync(
            authenticated: true,
            failBusinessRequests: false);
        using (session)
        {
            await wpf.RunAsync(async () =>
            {
                var planner = new NativePlannerWindow(session.Planner, session.Auth, session.Api);
                var today = new NativeTodayWindow(session.Planner, session.Auth, session.Api);
                try
                {
                    await planner.RefreshEventsAsync();
                    await planner.RefreshTasksAsync();
                    await today.RefreshTodayAsync();

                    session.Auth.ServerUrl = "https://other.example.test";
                    await Dispatcher.Yield(DispatcherPriority.Background);

                    Assert.Contains(
                        "账号或服务器已变更",
                        Text(planner, "EventListStateText"),
                        StringComparison.Ordinal);
                    Assert.Contains(
                        "账号或服务器已变更",
                        Text(planner, "TaskListStateText"),
                        StringComparison.Ordinal);
                    Assert.Null(Assert.IsType<WpfListBox>(
                        planner.FindName("TaskBooksList")).ItemsSource);
                    Assert.Contains(
                        "账号或服务器已变更",
                        Text(today, "TodayStateText"),
                        StringComparison.Ordinal);
                }
                finally
                {
                    today.Close();
                    planner.Close();
                }
            });
        }
    }

    private static string Text(Window window, string name)
        => Assert.IsType<TextBlock>(window.FindName(name)).Text;

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.True(condition(), $"Timed out waiting for {description}.");
    }

    private static void Click(Forms.ContextMenuStrip menu, string text)
    {
        var item = menu.Items
            .OfType<Forms.ToolStripMenuItem>()
            .Single(candidate => candidate.Text == text);
        item.PerformClick();
    }

    private static IServiceProvider? SetAppServices(IServiceProvider provider)
    {
        var property = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)property.GetValue(null);
        property.SetValue(null, provider);
        return previous;
    }

    private sealed class PlannerSession : IDisposable
    {
        private readonly string _root;

        private PlannerSession(
            string root,
            ApiClient api,
            AuthService auth,
            CalendarTaskService planner,
            PlannerHandler handler)
        {
            _root = root;
            Api = api;
            Auth = auth;
            Planner = planner;
            Handler = handler;
        }

        public ApiClient Api { get; }
        public AuthService Auth { get; }
        public CalendarTaskService Planner { get; }
        public PlannerHandler Handler { get; }

        public static async Task<PlannerSession> CreateAsync(
            bool authenticated,
            bool failBusinessRequests)
        {
            var root = Path.Combine(
                Path.GetTempPath(),
                "pim-m06-workbench-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var handler = new PlannerHandler(failBusinessRequests);
            var api = new ApiClient(() => handler);
            var auth = new AuthService(
                api,
                Path.Combine(root, "token.json"),
                tokenProtector: new PassthroughTokenProtector());
            if (authenticated)
            {
                Assert.True(await auth.LoginAsync("m06-user", "synthetic-password"));
            }

            return new PlannerSession(
                root,
                api,
                auth,
                new CalendarTaskService(api),
                handler);
        }

        public ServiceProvider BuildProvider()
            => new ServiceCollection()
                .AddSingleton(Api)
                .AddSingleton(Auth)
                .AddSingleton(Planner)
                .AddSingleton(new FileTransferQueueStore(
                    Path.Combine(_root, "file-transfers.bin"),
                    new PassthroughTokenProtector()))
                .BuildServiceProvider();

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class PlannerHandler(bool failBusinessRequests) : HttpMessageHandler
    {
        public List<(string Path, string Query)> Calls { get; } = [];
        public int BusinessRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/auth/login", StringComparison.Ordinal))
            {
                return Task.FromResult(Json(
                    """
                    {
                      "code": 0,
                      "message": "ok",
                      "timestamp": "2026-11-25T00:00:00Z",
                      "data": {
                        "accessToken": "synthetic-m06-token",
                        "refreshToken": "synthetic-m06-refresh",
                        "expiresAt": "2099-01-01T00:00:00Z",
                        "user": {
                          "id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                          "username": "m06-user",
                          "displayName": "M06 User",
                          "role": "user"
                        }
                      }
                    }
                    """));
            }

            BusinessRequests++;
            Calls.Add((path, request.RequestUri.Query));
            if (failBusinessRequests)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent(
                        "synthetic upstream failure",
                        Encoding.UTF8,
                        "text/plain"),
                });
            }

            var payload = path switch
            {
                "/api/v1/calendar/calendars" => "[]",
                "/api/v1/calendar/task-books" => "[]",
                "/api/v1/calendar/events" =>
                    """
                    {
                      "items": [],
                      "page": 1,
                      "pageSize": 200,
                      "totalCount": 0,
                      "totalPages": 0
                    }
                    """,
                "/api/v1/calendar/tasks" =>
                    """
                    {
                      "items": [],
                      "page": 1,
                      "pageSize": 200,
                      "totalCount": 0,
                      "totalPages": 0
                    }
                    """,
                _ => throw new InvalidOperationException($"Unexpected request path: {path}"),
            };
            return Task.FromResult(Json(
                $$"""
                {
                  "code": 0,
                  "message": "ok",
                  "timestamp": "2026-11-25T00:00:00Z",
                  "data": {{payload}}
                }
                """));
        }

        private static HttpResponseMessage Json(string json)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
    }

    private sealed class PassthroughTokenProtector : ITokenProtector
    {
        public bool CanProtect => false;
        public bool ShouldMigratePlaintext => false;
        public byte[] Protect(byte[] plaintext) => plaintext;
        public byte[] Unprotect(byte[] payload) => payload;
    }
}
