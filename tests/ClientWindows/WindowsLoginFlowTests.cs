using System.Net;
using System.Net.Http;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.App.Services;
using Pim.Client.Core.Services;
using Serilog;
using Serilog.Core;
using Serilog.Events;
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
    private readonly string _configDir;
    private readonly string? _previousConfigDir;

    public WindowsLoginFlowTests(WpfApplicationFixture wpf)
    {
        _wpf = wpf;
        _dir = Path.Combine(
            Path.GetTempPath(),
            "pim-wpf-login-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _tokenPath = Path.Combine(_dir, "token.json");
        _configDir = Path.Combine(_dir, "config");
        Directory.CreateDirectory(_configDir);
        _previousConfigDir = Environment.GetEnvironmentVariable("PIM_CONFIG_DIR");
        Environment.SetEnvironmentVariable("PIM_CONFIG_DIR", _configDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PIM_CONFIG_DIR", _previousConfigDir);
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
    public async Task EmptyVersionAfterClose_KeepsExistingVerificationAndSession()
    {
        const string target = "https://pim.example.test";
        var handler = new LoginFlowHandler { EmptyVersion = true };
        var api = new ApiClient(() => handler);
        api.SetBaseUrl(target);
        var auth = new AuthService(api, _tokenPath);
        var preferences = new DaemonAccountPreferencesStore();

        var config = DaemonConfig.Load();
        config.ServerUrl = target;
        config.VerifiedServerUrl = target;
        config.AutoStart = false;
        Assert.True(config.TrySave(out var saveError), saveError);

        var seed = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => handler));
        Assert.True((await seed.LoginAsync(
            "old@example.test",
            "synthetic-password")).Success);
        var tokenBytes = await File.ReadAllBytesAsync(_tokenPath);
        var sessionChanges = 0;
        auth.SessionChanged += () => Interlocked.Increment(ref sessionChanges);
        var changesBefore = Volatile.Read(ref sessionChanges);
        Assert.Equal("old@example.test", preferences.ReadLastUsername(target));

        using var gate = new InvalidPayloadLogGate();
        var previousLogger = InstallLogGate(gate);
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
                Task oldOperation = Task.CompletedTask;
                try
                {
                    window.Show();
                    window.ServerUrlBox.Text = target;
                    window.ConnectButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                    await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    oldOperation = window.ActiveOperation;
                    Assert.Equal(1, handler.VersionRequests);
                    window.Close();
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
                    Assert.False(reopened.ServerPageVisible);
                    Assert.True(reopened.LoginPageVisible);
                    Assert.Equal(1, handler.VersionRequests);

                    gate.Release.TrySetResult();
                    await oldOperation.WaitAsync(TimeSpan.FromSeconds(10));

                    Assert.Equal(target, DaemonConfig.Load().VerifiedServerUrl);
                    Assert.Equal(tokenBytes, await File.ReadAllBytesAsync(_tokenPath));
                    Assert.True(auth.IsAuthenticated);
                    Assert.Equal("old@example.test", preferences.ReadLastUsername(target));
                    Assert.Equal(changesBefore, Volatile.Read(ref sessionChanges));

                    var loginsBefore = handler.LoginRequests;
                    reopened.UsernameBox.Text = "old@example.test";
                    reopened.PasswordBox.Password = "synthetic-password";
                    reopened.LoginButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                    await reopened.ActiveOperation.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(loginsBefore + 1, handler.LoginRequests);
                }
                finally
                {
                    reopened.Close();
                    CloseTodayWindows();
                }
            });
        }
        finally
        {
            gate.Release.TrySetResult();
            RestoreLogGate(previousLogger);
            SwapServices(previousServices);
        }
    }

    [Fact]
    public async Task ValidVersionCommitPausedAfterClose_DoesNotWriteVerification()
    {
        const string target = "https://pim.example.test";
        var handler = new LoginFlowHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl(target);
        var auth = new AuthService(api, _tokenPath);

        var config = DaemonConfig.Load();
        config.ServerUrl = target;
        config.VerifiedServerUrl = string.Empty;
        config.AutoStart = false;
        Assert.True(config.TrySave(out var saveError), saveError);

        using var preferences = new GatedCommitPreferencesStore();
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
                window.ServerUrlBox.Text = target;
                window.ConnectButton.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
                await preferences.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Equal(1, handler.VersionRequests);
                var operation = window.ActiveOperation;
                window.Close();
                preferences.Release.TrySetResult();
                await operation.WaitAsync(TimeSpan.FromSeconds(10));

                var persisted = DaemonConfig.Load();
                Assert.Equal(target, persisted.ServerUrl);
                Assert.Equal(string.Empty, persisted.VerifiedServerUrl);
                Assert.False(string.IsNullOrEmpty(persisted.ProbeTicket));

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
                }
                finally
                {
                    reopened.Close();
                }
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

    [Fact]
    public void LoginWindow_Foregrounds_UseThemeSemanticBrushes_O02()
    {
        var handler = new LoginFlowHandler();
        var preferences = new InMemoryPreferencesStore();
        var auth = new AuthService(new ApiClient(() => handler), _tokenPath);

        _wpf.Run(() =>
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

                Assert.Same(
                    Application.Current.FindResource("PimLoginErrorBrush"),
                    window.ServerErrorText.Foreground);
                Assert.Same(
                    Application.Current.FindResource("PimLoginSuccessBrush"),
                    window.ServerStatusText.Foreground);
                Assert.Same(
                    Application.Current.FindResource("PimLoginErrorBrush"),
                    window.ErrorText.Foreground);
                Assert.Same(
                    Application.Current.FindResource("PimMutedTextBrush"),
                    window.ServerSummaryText.Foreground);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static readonly System.Reflection.FieldInfo SerilogField =
        typeof(Pim.Client.App.Services.Logger).GetField(
            "_serilog",
            System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Static)!;

    private static ILogger? InstallLogGate(ILogEventSink sink)
    {
        var previous = (ILogger?)SerilogField.GetValue(null);
        var logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(sink)
            .CreateLogger();
        SerilogField.SetValue(null, logger);
        return previous;
    }

    private static void RestoreLogGate(ILogger? previous)
    {
        var current = (ILogger?)SerilogField.GetValue(null);
        SerilogField.SetValue(null, previous);
        (current as IDisposable)?.Dispose();
    }

    private sealed class InvalidPayloadLogGate : ILogEventSink, IDisposable
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Emit(LogEvent logEvent)
        {
            var message = logEvent.RenderMessage();
            if (!message.Contains("stage=probe", StringComparison.Ordinal)
                || !message.Contains("result=invalid-payload", StringComparison.Ordinal))
            {
                return;
            }

            Entered.TrySetResult();
            if (!Release.Task.Wait(TimeSpan.FromSeconds(20)))
            {
                throw new TimeoutException(
                    "[WPF-GATE] invalid-payload log gate timed out");
            }
        }

        public void Dispose() => Release.TrySetResult();
    }

    private sealed class GatedCommitPreferencesStore
        : IAccountPreferencesStore, IDisposable
    {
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
            Entered.TrySetResult();
            if (!Release.Task.Wait(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException(
                    "[WPF-GATE] valid-version commit gate timed out");
            }

            return _inner.TryCommitProbeResult(
                serverUrl,
                probeTicket,
                verified,
                out error);
        }

        public ProbeCommitOutcome TryCommitProbeResult(
            string serverUrl,
            string probeTicket,
            bool verified,
            CancellationToken cancellationToken,
            out string? error)
        {
            Entered.TrySetResult();
            if (!Release.Task.Wait(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException(
                    "[WPF-GATE] valid-version commit gate timed out");
            }

            // 生产修复后接口新增取消令牌重载；测试宿主直接委托该重载，
            // 由生产存储在同一提交边界内复查取消。
            var method = typeof(DaemonAccountPreferencesStore).GetMethod(
                "TryCommitProbeResult",
                System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public,
                binder: null,
                new[]
                {
                    typeof(string),
                    typeof(string),
                    typeof(bool),
                    typeof(CancellationToken),
                    typeof(string).MakeByRefType(),
                },
                modifiers: null);
            if (method is null)
            {
                return _inner.TryCommitProbeResult(
                    serverUrl,
                    probeTicket,
                    verified,
                    out error);
            }

            object?[] arguments =
            {
                serverUrl,
                probeTicket,
                verified,
                cancellationToken,
                null,
            };
            ProbeCommitOutcome outcome;
            try
            {
                outcome = (ProbeCommitOutcome)method.Invoke(_inner, arguments)!;
            }
            catch (System.Reflection.TargetInvocationException ex)
                when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo
                    .Capture(ex.InnerException)
                    .Throw();
                throw;
            }

            error = (string?)arguments[4];
            return outcome;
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

        public void Dispose() => Release.TrySetResult();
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

        public bool TrySaveServerTarget(
            string serverUrl,
            out bool targetChanged,
            out string? error)
        {
            targetChanged = string.IsNullOrWhiteSpace(ServerUrl)
                || !ServerUrlPolicy.AreSameTarget(ServerUrl, serverUrl);
            ServerUrl = serverUrl;
            if (targetChanged)
            {
                VerifiedServerUrl = string.Empty;
            }

            _probeTicket = string.Empty;
            _probeTicketServerUrl = string.Empty;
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
        public bool EmptyVersion { get; init; }

        public int VersionRequests => Volatile.Read(ref _versionRequests);
        public int LoginRequests => Volatile.Read(ref _loginRequests);
        private int _versionRequests;
        private int _loginRequests;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            // 合成响应也必须在池线程完成：门闩测试要在响应/提交交界处暂停，
            // 不能把 WPF UI 线程阻塞在门闩上。
            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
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

            if (request.RequestUri.AbsolutePath.EndsWith(
                    "/api/version",
                    StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _versionRequests);
                if (FailVersion)
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                }

                if (EmptyVersion)
                {
                    return Json("{\"version\":\"\",\"capabilities\":[]}");
                }

                return Json(
                    "{\"version\":\"26.11.1073\",\"capabilities\":[\"androidEmbedV1\"]}");
            }

            if (request.RequestUri.AbsolutePath.EndsWith(
                    "/api/v1/auth/login",
                    StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _loginRequests);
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
