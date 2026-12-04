using System.Net;
using System.Net.Http;
using System.IO;
using System.Text;
using System.Windows;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Xunit;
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
                Assert.Equal(2, handler.Requests.Count);
                Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
                Assert.Equal("/api/v1/auth/login", handler.Requests[1].Path);
                Assert.Contains("\"username\":\"alice@example.test\"", handler.Requests[1].Body);
                Assert.Contains("\"password\":\"synthetic-password\"", handler.Requests[1].Body);
                Assert.True(File.Exists(_tokenPath));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Reopen_ShowsKnownUsernameAndRequiresPasswordAgain()
    {
        var handler = new LoginFlowHandler();
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://pim.example.test",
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
        public string? ServerUrl { get; set; }
        public string? LastUsername { get; set; }
        public string? LastUsernameServerUrl { get; set; }

        public string? ReadServerUrl() => ServerUrl;

        public bool TryWriteServerUrl(string serverUrl, out string? error)
        {
            ServerUrl = serverUrl;
            error = null;
            return true;
        }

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
    }

    private sealed class LoginFlowHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!.AbsolutePath,
                body,
                request.Headers.Authorization?.Parameter));

            if (request.RequestUri.AbsolutePath == "/api/version")
            {
                return Json(
                    "{\"version\":\"26.11.1073\",\"capabilities\":[\"androidEmbedV1\"]}");
            }

            if (request.RequestUri.AbsolutePath.EndsWith(
                    "/api/v1/auth/login",
                    StringComparison.Ordinal))
            {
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

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string json)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Path,
        string? Body,
        string? Authorization);
}
