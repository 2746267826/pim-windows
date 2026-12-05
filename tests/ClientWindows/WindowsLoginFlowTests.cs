using System.Net;
using System.Net.Http;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Xunit;
using Application = System.Windows.Application;
using WpfButton = System.Windows.Controls.Button;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class WindowsLoginFlowTests : IDisposable
{
    private readonly WpfApplicationFixture _wpf;
    private readonly string _dir;
    private readonly string _tokenPath;

    public WindowsLoginFlowTests(WpfApplicationFixture wpf)
    {
        _wpf = wpf;
        _dir = Path.Combine(
            Path.GetTempPath(),
            "pim-wpf-login-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _tokenPath = Path.Combine(_dir, "token.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task FirstLaunch_ConnectThenLogin_UsesRealWpfControlsAndGeneratedOperations()
    {
        var handler = new LoginFlowHandler();
        var preferences = new InMemoryPreferencesStore();
        var api = new ApiClient(() => handler);
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildAppServices(api, auth);
        var previousServices = SwapServices(services);

        try
        {
            await _wpf.RunAsync(async () =>
            {
                var window = new LoginWindow(
                    auth,
                    preferences,
                    () => new ApiClient(() => handler),
                    startAtServerPage: true,
                    dialogMode: false);
                try
                {
                    window.Show();

                    Assert.True(window.ServerPageVisible);
                    Assert.False(window.LoginPageVisible);
                    Assert.True(window.ConnectButton.IsVisible);
                    Assert.False(File.Exists(_tokenPath));

                    window.ServerUrlBox.Text = "https://pim.example.test";
                    window.ConnectButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                    await window.ActiveOperation.WaitAsync(TimeSpan.FromSeconds(10));

                    Assert.False(window.ServerPageVisible);
                    Assert.True(window.LoginPageVisible);
                    Assert.Equal("https://pim.example.test", preferences.ServerUrl);
                    Assert.Equal(1, handler.Requests.Count);
                    Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
                    Assert.Equal("/api/version", handler.Requests[0].Path);
                    Assert.Null(handler.Requests[0].Authorization);
                    Assert.Contains("连接成功", window.ServerStatusText.Text);

                    window.UsernameBox.Text = "alice@example.test";
                    window.PasswordBox.Password = "synthetic-password";
                    window.ShowPasswordCheckBox.IsChecked = true;

                    Assert.Equal(Visibility.Visible, window.PasswordVisibleBox.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.PasswordBox.Visibility);
                    Assert.Equal("synthetic-password", window.PasswordVisibleBox.Text);

                    window.LoginButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                    await window.ActiveOperation.WaitAsync(TimeSpan.FromSeconds(10));

                    Assert.True(auth.IsAuthenticated);
                    Assert.Equal("alice@example.test", auth.CurrentUsername);
                    Assert.Single(handler.Requests, request => request.Path == "/api/version");
                    var login = Assert.Single(
                        handler.Requests,
                        request => request.Path == "/api/v1/auth/login");
                    Assert.Equal(2, handler.Requests.Count(
                        request => request.Path == "/api/version"
                            || request.Path == "/api/v1/auth/login"));
                    Assert.Equal(HttpMethod.Post, login.Method);
                    Assert.Contains("\"username\":\"alice@example.test\"", login.Body);
                    Assert.Contains("\"password\":\"synthetic-password\"", login.Body);
                    Assert.True(File.Exists(_tokenPath));
                }
                finally
                {
                    window.Close();
                    CloseTodayWindows();
                }
            });
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task ClosingLoginWindow_DiscardsLateLoginSuccess()
    {
        var handler = new LoginFlowHandler { DelayLogin = true };
        var preferences = new InMemoryPreferencesStore();
        var auth = new AuthService(new ApiClient(() => handler), _tokenPath);
        var sessionChanges = 0;
        auth.SessionChanged += () => Interlocked.Increment(ref sessionChanges);

        await _wpf.RunAsync(async () =>
        {
            var window = new LoginWindow(
                auth,
                preferences,
                () => new ApiClient(() => handler),
                startAtServerPage: true,
                dialogMode: false);
            try
            {
                window.Show();
                window.ServerUrlBox.Text = "https://pim.example.test";
                window.ConnectButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                await window.ActiveOperation.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(window.LoginPageVisible);

                var changesBeforeLogin = Volatile.Read(ref sessionChanges);
                window.UsernameBox.Text = "late@example.test";
                window.PasswordBox.Password = "synthetic-password";
                window.LoginButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                await handler.LoginReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));

                window.Close();
                handler.ReleaseLogin.TrySetResult();
                await window.ActiveOperation.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.False(auth.IsAuthenticated);
                Assert.Null(auth.CurrentUsername);
                Assert.Null(auth.CurrentUserId);
                Assert.False(File.Exists(_tokenPath));
                Assert.Null(preferences.LastUsername);
                Assert.Equal(changesBeforeLogin, Volatile.Read(ref sessionChanges));
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }

                CloseTodayWindows();
            }
        });
    }

    [Fact]
    public async Task ProbeFailure_RequiresSuccessBeforeLoginAcrossDeferAndReopen()
    {
        var handler = new LoginFlowHandler { FailVersion = true };
        var preferences = new InMemoryPreferencesStore();
        var auth = new AuthService(new ApiClient(() => handler), _tokenPath);

        await _wpf.RunAsync(async () =>
        {
            var window = new LoginWindow(
                auth,
                preferences,
                () => new ApiClient(() => handler),
                startAtServerPage: true,
                dialogMode: false);
            try
            {
                window.Show();
                window.ServerUrlBox.Text = "https://pim.example.test";
                window.ConnectButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                await window.ActiveOperation.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.True(window.ServerPageVisible);
                Assert.False(window.LoginPageVisible);
                Assert.True(window.ServerErrorText.IsVisible);
                Assert.Equal("https://pim.example.test", preferences.ServerUrl);
                Assert.Equal(1, handler.Requests.Count);
                Assert.False(File.Exists(_tokenPath));

                window.ServerCancelButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                Assert.False(window.IsVisible);
                Assert.False(window.LoginPageVisible);
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }
            }

            var reopened = new LoginWindow(
                auth,
                preferences,
                () => new ApiClient(() => handler),
                startAtServerPage: false,
                dialogMode: false);
            try
            {
                reopened.Show();
                Assert.True(reopened.ServerPageVisible);
                Assert.False(reopened.LoginPageVisible);
                Assert.Equal("https://pim.example.test", reopened.ServerUrlBox.Text);

                handler.FailVersion = false;
                reopened.ConnectButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                await reopened.ActiveOperation.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.False(reopened.ServerPageVisible);
                Assert.True(reopened.LoginPageVisible);
            }
            finally
            {
                reopened.Close();
                CloseTodayWindows();
            }
        });
    }

    [Fact]
    public async Task FirstRunSuccessfulLogin_ShowsNativeTodayWindow()
    {
        var handler = new LoginFlowHandler();
        var preferences = new InMemoryPreferencesStore();
        var api = new ApiClient(() => handler);
        var auth = new AuthService(api, _tokenPath);
        using var services = BuildAppServices(api, auth);
        var previousServices = SwapServices(services);

        try
        {
            await _wpf.RunAsync(async () =>
            {
                CloseTodayWindows();
                var window = new LoginWindow(
                    auth,
                    preferences,
                    () => new ApiClient(() => handler),
                    startAtServerPage: true,
                    dialogMode: false);
                try
                {
                    window.Show();
                    window.ServerUrlBox.Text = "https://pim.example.test";
                    window.ConnectButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                    await window.ActiveOperation.WaitAsync(TimeSpan.FromSeconds(10));

                    window.UsernameBox.Text = "today@example.test";
                    window.PasswordBox.Password = "synthetic-password";
                    window.LoginButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                    await window.ActiveOperation.WaitAsync(TimeSpan.FromSeconds(10));

                    Assert.True(auth.IsAuthenticated);
                    var today = Assert.Single(
                        Application.Current.Windows.OfType<NativeTodayWindow>());
                    Assert.True(today.IsVisible);
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    while (DateTime.UtcNow < deadline
                        && today.TodayStateText.Text != "今日数据已刷新。")
                    {
                        await Task.Delay(20);
                    }

                    Assert.Equal("今日数据已刷新。", today.TodayStateText.Text);
                }
                finally
                {
                    window.Close();
                    CloseTodayWindows();
                }
            });
        }
        finally
        {
            SwapServices(previousServices);
        }
    }

    [Fact]
    public void Reopen_ShowsKnownUsernameAndRequiresPasswordAgain()
    {
        var handler = new LoginFlowHandler();
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://pim.example.test",
            VerifiedServerUrl = "https://pim.example.test",
            LastUsername = "known@example.test",
            LastUsernameServerUrl = "https://pim.example.test",
        };
        var auth = new AuthService(new ApiClient(() => handler), _tokenPath);

        _wpf.Run(() =>
        {
            var window = new LoginWindow(
                auth,
                preferences,
                () => new ApiClient(() => handler),
                startAtServerPage: false,
                dialogMode: false);
            try
            {
                window.Show();

                Assert.False(window.ServerPageVisible);
                Assert.True(window.LoginPageVisible);
                Assert.Equal("known@example.test", window.UsernameBox.Text);
                Assert.Equal(string.Empty, window.PasswordBox.Password);
                Assert.Equal("服务器：https://pim.example.test", window.ServerSummaryText.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task LocalRuntimeScopeUsesTheSameServerRootAsTheApiTarget()
    {
        var handler = new LoginFlowHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://pim.example.test/tenant-a");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("scope-user", "synthetic-password"));

        var scope = Startup.CurrentLocalAsrScope(auth);

        Assert.NotNull(scope);
        Assert.Equal("https://pim.example.test/tenant-a", scope.ServerBaseAddress);
        Assert.DoesNotContain("/api/v1", scope.ServerBaseAddress);
        Assert.Equal(
            "https://pim.example.test/tenant-a/api/v1",
            api.CurrentBaseUrl);
    }

    private sealed class InMemoryPreferencesStore : IAccountPreferencesStore
    {
        private string _probeTicket = string.Empty;
        private string _probeTicketServerUrl = string.Empty;

        public string? ServerUrl { get; set; }
        public string? VerifiedServerUrl { get; set; }
        public string? LastUsername { get; set; }
        public string? LastUsernameServerUrl { get; set; }

        public string? ReadServerUrl() => ServerUrl;

        public string? ReadVerifiedServerUrl() => VerifiedServerUrl;

        public string? ReadLastUsername(string serverUrl)
            => ServerUrlPolicy.AreSameTarget(LastUsernameServerUrl, serverUrl)
                ? LastUsername
                : null;

        public bool TryWriteLastUsername(string serverUrl, string username, out string? error)
        {
            LastUsername = username;
            LastUsernameServerUrl = serverUrl;
            error = null;
            return true;
        }

        public bool TryCommitServerTargetAndBeginProbe(
            string serverUrl,
            out string probeTicket,
            out string? error)
        {
            var targetChanged = string.IsNullOrWhiteSpace(ServerUrl)
                || !ServerUrlPolicy.AreSameTarget(ServerUrl, serverUrl);
            ServerUrl = serverUrl;
            if (targetChanged)
            {
                VerifiedServerUrl = string.Empty;
            }

            _probeTicket = Guid.NewGuid().ToString("N");
            _probeTicketServerUrl = serverUrl;
            probeTicket = _probeTicket;
            error = null;
            return true;
        }

        public ProbeCommitOutcome TryCommitProbeResult(
            string serverUrl,
            string probeTicket,
            bool verified,
            out string? error)
        {
            if (!ServerUrlPolicy.AreSameTarget(ServerUrl, serverUrl)
                || !string.Equals(_probeTicket, probeTicket, StringComparison.Ordinal)
                || !ServerUrlPolicy.AreSameTarget(_probeTicketServerUrl, serverUrl))
            {
                error = null;
                return ProbeCommitOutcome.Stale;
            }

            VerifiedServerUrl = verified ? serverUrl : string.Empty;
            _probeTicket = string.Empty;
            _probeTicketServerUrl = string.Empty;
            error = null;
            return ProbeCommitOutcome.Committed;
        }

        public bool TryRestoreServerTarget(
            string serverUrl,
            string verifiedServerUrl,
            out string? error)
        {
            ServerUrl = serverUrl;
            VerifiedServerUrl = verifiedServerUrl;
            _probeTicket = string.Empty;
            _probeTicketServerUrl = string.Empty;
            error = null;
            return true;
        }
    }

    private sealed class LoginFlowHandler : HttpMessageHandler
    {
        private readonly List<RecordedRequest> _requests = [];
        public IReadOnlyList<RecordedRequest> Requests
        {
            get
            {
                lock (_requests)
                {
                    return _requests.ToArray();
                }
            }
        }

        public TaskCompletionSource LoginReceived { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseLogin { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool DelayLogin { get; init; }
        public bool FailVersion { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_requests)
            {
                _requests.Add(new RecordedRequest(
                    request.Method,
                    request.RequestUri!.AbsolutePath,
                    body,
                    request.Headers.Authorization?.Parameter));
            }

            if (request.RequestUri.AbsolutePath == "/api/version")
            {
                if (FailVersion)
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                }

                return Json(
                    "{\"version\":\"26.11.1073\",\"capabilities\":[\"androidEmbedV1\"]}");
            }

            if (request.RequestUri.AbsolutePath.EndsWith(
                    "/api/v1/auth/login",
                    StringComparison.Ordinal))
            {
                LoginReceived.TrySetResult();
                if (DelayLogin)
                {
                    await ReleaseLogin.Task.WaitAsync(cancellationToken);
                }

                return Json(
                    $$"""
                    {
                      "code": 0,
                      "message": "ok",
                      "timestamp": "2026-12-01T00:00:00Z",
                      "data": {
                        "accessToken": "access-token",
                        "refreshToken": "refresh-token",
                        "expiresAt": "{{DateTimeOffset.UtcNow.AddHours(2):O}}",
                        "user": {
                          "id": "cccccccc-cccc-cccc-cccc-cccccccccccc",
                          "username": "alice@example.test",
                          "displayName": "Alice",
                          "role": "user"
                        }
                      }
                    }
                    """);
            }

            var payload = request.RequestUri.AbsolutePath switch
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
                _ => null,
            };
            if (payload is not null)
            {
                return Json(
                    $$"""
                    {
                      "code": 0,
                      "message": "ok",
                      "timestamp": "2026-12-01T00:00:00Z",
                      "data": {{payload}}
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string json)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
    }

    private static ServiceProvider BuildAppServices(ApiClient api, AuthService auth)
    {
        var services = new ServiceCollection();
        services.AddSingleton(api);
        services.AddSingleton(auth);
        services.AddSingleton(new CalendarTaskService(api));
        return services.BuildServiceProvider();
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

    private static void CloseTodayWindows()
    {
        foreach (var window in Application.Current.Windows.OfType<NativeTodayWindow>().ToArray())
        {
            window.Close();
        }
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Path,
        string? Body,
        string? Authorization);
}
