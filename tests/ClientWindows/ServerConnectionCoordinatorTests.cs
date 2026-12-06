using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

public sealed class ServerConnectionCoordinatorTests : IDisposable
{
    private readonly string _dir;
    private readonly string _tokenPath;

    public ServerConnectionCoordinatorTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pim-l09-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _tokenPath = Path.Combine(_dir, "token.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ConnectAndContinue_SavesTargetProbesApiVersionAndSwitchesAuthTarget()
    {
        var handler = new AccountHandler();
        var preferences = new InMemoryPreferencesStore();
        var api = new ApiClient(() => handler);
        var auth = new AuthService(api, _tokenPath);
        var coordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => handler));

        var result = await coordinator.ConnectAndContinueAsync("https://pim.example.test");

        Assert.True(result.Success);
        Assert.Equal("https://pim.example.test", result.ServerUrl);
        Assert.Equal("26.11.1073", result.ServerVersion);
        Assert.Equal("https://pim.example.test", preferences.ServerUrl);
        Assert.Equal("https://pim.example.test/api/v1", auth.ServerUrl);
        var probe = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, probe.Method);
        Assert.Equal("/api/version", probe.Path);
        Assert.Equal("pim.example.test", probe.Host);
        Assert.Null(probe.Authorization);

        // 输入不带协议时，远程地址按现有规则补 https；本机地址仍补 http。
        Assert.True(ServerUrlPolicy.TryNormalize("127.0.0.1:5858", out var local, out _));
        Assert.Equal("http://127.0.0.1:5858", local);
    }

    [Fact]
    public async Task ConnectAndContinue_SaveFailureKeepsCommittedTargetAndOldSession()
    {
        var handler = new AccountHandler();
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://old.example.test",
        };
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://old.example.test");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("old-user", "synthetic-password"));
        Assert.True(auth.IsAuthenticated);

        preferences.FailSave = true;
        var coordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => handler));
        var requestCount = handler.Requests.Count;

        var result = await coordinator.ConnectAndContinueAsync("https://new.example.test");

        Assert.False(result.Success);
        Assert.Equal(ServerConnectFailure.SaveFailed, result.Failure);
        Assert.Equal("https://old.example.test", preferences.ServerUrl);
        Assert.True(auth.IsAuthenticated);
        Assert.Equal("https://old.example.test/api/v1", auth.ServerUrl);
        Assert.Equal(requestCount, handler.Requests.Count);
        Assert.True(File.Exists(_tokenPath));
    }

    [Fact]
    public async Task ConnectAndContinue_ClearVerificationFailureKeepsOldTargetAndSession()
    {
        var handler = new AccountHandler();
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://old.example.test",
            VerifiedServerUrl = "https://old.example.test",
        };
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://old.example.test");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("old-user", "synthetic-password"));
        var tokenBytes = await File.ReadAllBytesAsync(_tokenPath);
        var coordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => handler));
        var requestCount = handler.Requests.Count;
        preferences.FailVerifiedWrite = true;

        var result = await coordinator.ConnectAndContinueAsync("https://new.example.test");

        Assert.False(result.Success);
        Assert.Equal(ServerConnectFailure.SaveFailed, result.Failure);
        Assert.Equal("https://old.example.test", preferences.ServerUrl);
        Assert.Equal("https://old.example.test", preferences.VerifiedServerUrl);
        Assert.True(coordinator.IsTargetVerified);
        Assert.True(auth.IsAuthenticated);
        Assert.Equal("https://old.example.test/api/v1", auth.ServerUrl);
        Assert.True(File.Exists(_tokenPath));
        Assert.Equal(tokenBytes, await File.ReadAllBytesAsync(_tokenPath));
        Assert.Equal(requestCount, handler.Requests.Count);
    }

    [Fact]
    public async Task ConnectAndContinue_NewTargetWriteRejectionReopensOldVerifiedTargetAndSession()
    {
        var storePath = Path.Combine(_dir, "preferences.json");
        var preferences = new FileBackedPreferencesStore(storePath);
        preferences.Seed(
            "https://old.example.test",
            "https://old.example.test");

        var handler = new AccountHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://old.example.test");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("old-user", "synthetic-password"));
        var tokenBytes = await File.ReadAllBytesAsync(_tokenPath);
        var probeRequests = handler.Requests.Count;

        var coordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => handler));
        preferences.RejectServerTargetChange = true;

        var result = await coordinator.ConnectAndContinueAsync("https://new.example.test");

        Assert.False(result.Success);
        Assert.Equal(ServerConnectFailure.SaveFailed, result.Failure);
        Assert.Equal(tokenBytes, await File.ReadAllBytesAsync(_tokenPath));
        Assert.True(auth.IsAuthenticated);
        Assert.Equal("https://old.example.test/api/v1", auth.ServerUrl);
        Assert.Equal(probeRequests, handler.Requests.Count);

        // 必须从原文件重新打开读取，而不是相信失败路径留下的内存状态。
        var reopened = new FileBackedPreferencesStore(storePath);
        Assert.Equal("https://old.example.test", reopened.ReadServerUrl());
        Assert.Equal("https://old.example.test", reopened.ReadVerifiedServerUrl());
    }

    [Fact]
    public async Task LateProbeFailureAfterNewWindowVerification_KeepsNewVerifiedTarget()
    {
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://a.example.test",
            VerifiedServerUrl = "https://a.example.test",
        };
        var auth = await LoggedInAtAsync("https://a.example.test");
        var oldHandler = new GatedProbeHandler(fail: true);
        using var failureLog = new FailureLogGate();
        using var closed = new CancellationTokenSource();
        var oldCoordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => oldHandler),
            failureLog.Log);

        var oldConnect = oldCoordinator.ConnectAndContinueAsync(
            "https://a.example.test",
            closed.Token);
        await oldHandler.RequestSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        oldHandler.Release.TrySetResult();
        await failureLog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        closed.Cancel();

        var newHandler = new AccountHandler();
        var newCoordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => newHandler));
        var reopened = await newCoordinator.ConnectAndContinueAsync(
            "https://a.example.test");
        Assert.True(reopened.Success);

        failureLog.Release.Set();
        await IgnoreCancellationAsync(oldConnect);

        Assert.Equal("https://a.example.test", preferences.ReadVerifiedServerUrl());
        Assert.True(newCoordinator.IsTargetVerified);
        Assert.True((await newCoordinator.LoginAsync(
            "a-user",
            "synthetic-password")).Success);
    }

    [Fact]
    public async Task LateProbeFailureBeforeNewProbe_DoesNotBlockNewVerification()
    {
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://a.example.test",
            VerifiedServerUrl = "https://a.example.test",
        };
        var auth = await LoggedInAtAsync("https://a.example.test");
        var oldHandler = new GatedProbeHandler(fail: true);
        using var failureLog = new FailureLogGate();
        using var closed = new CancellationTokenSource();
        var oldCoordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => oldHandler),
            failureLog.Log);

        var oldConnect = oldCoordinator.ConnectAndContinueAsync(
            "https://a.example.test",
            closed.Token);
        await oldHandler.RequestSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        oldHandler.Release.TrySetResult();
        await failureLog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        closed.Cancel();
        failureLog.Release.Set();
        await IgnoreCancellationAsync(oldConnect);

        var newHandler = new AccountHandler();
        var newCoordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => newHandler));
        var reopened = await newCoordinator.ConnectAndContinueAsync(
            "https://a.example.test");

        Assert.True(reopened.Success);
        Assert.Equal("https://a.example.test", preferences.ReadVerifiedServerUrl());
        Assert.True(newCoordinator.IsTargetVerified);
    }

    [Fact]
    public async Task LateProbeSuccessAfterNewWindowVerification_DoesNotRewriteVerification()
    {
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://a.example.test",
            VerifiedServerUrl = "https://a.example.test",
        };
        var auth = await LoggedInAtAsync("https://a.example.test");
        var oldHandler = new GatedProbeHandler(fail: false);
        var oldCoordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => oldHandler));

        var oldConnect = oldCoordinator.ConnectAndContinueAsync(
            "https://a.example.test");
        await oldHandler.RequestSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var newHandler = new AccountHandler();
        var newCoordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => newHandler));
        Assert.True((await newCoordinator.ConnectAndContinueAsync(
            "https://a.example.test")).Success);
        var writesAfterNewProbe = preferences.VerifiedWriteCount;

        oldHandler.Release.TrySetResult();
        await oldConnect.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            writesAfterNewProbe,
            preferences.VerifiedWriteCount);
        Assert.Equal("https://a.example.test", preferences.ReadVerifiedServerUrl());
    }

    [Fact]
    public async Task VerificationReadInterleavedWithLateFailure_KeepsNewVerifiedTarget()
    {
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://a.example.test",
            VerifiedServerUrl = "https://a.example.test",
        };
        var auth = await LoggedInAtAsync("https://a.example.test");
        var oldHandler = new GatedProbeHandler(fail: true);
        using var failureLog = new FailureLogGate();
        using var closed = new CancellationTokenSource();
        var oldCoordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => oldHandler),
            failureLog.Log);

        var oldConnect = oldCoordinator.ConnectAndContinueAsync(
            "https://a.example.test",
            closed.Token);
        await oldHandler.RequestSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        oldHandler.Release.TrySetResult();
        await failureLog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        closed.Cancel();

        preferences.GateNextVerifiedRead = true;
        var reopenedRead = Task.Run(() => new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => new AccountHandler()))
            .IsTargetVerified);
        await preferences.VerifiedReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        failureLog.Release.Set();
        await IgnoreCancellationAsync(oldConnect);
        preferences.ReleaseVerifiedRead.TrySetResult();

        Assert.True(await reopenedRead.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("https://a.example.test", preferences.ReadVerifiedServerUrl());
    }

    [Fact]
    public async Task ConnectAndContinue_LateProbeSuccessAfterNewTargetKeepsNewVerification()
    {
        var handler = new TargetProbeHandler();
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://a.example.test",
            VerifiedServerUrl = "https://a.example.test",
        };
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://a.example.test");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("a-user", "synthetic-password"));
        var coordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => handler));

        var late = coordinator.ConnectAndContinueAsync("https://a.example.test");
        await handler.ARequestSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var current = await coordinator.ConnectAndContinueAsync("https://b.example.test");
        Assert.True(current.Success);

        handler.ReleaseA.TrySetResult();
        var lateResult = await late.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("https://b.example.test", preferences.VerifiedServerUrl);
        Assert.True(coordinator.IsTargetVerified);
        Assert.False(lateResult.Success);
        Assert.Equal("https://b.example.test", coordinator.CommittedServerUrl);
        Assert.Equal("https://b.example.test", preferences.ServerUrl);

        var login = await coordinator.LoginAsync("b-user", "synthetic-password");
        Assert.True(login.Success);
    }

    [Fact]
    public async Task ConnectAndContinue_LateProbeFailureAfterNewTargetKeepsNewVerification()
    {
        var handler = new TargetProbeHandler { FailA = true };
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://a.example.test",
            VerifiedServerUrl = "https://a.example.test",
        };
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://a.example.test");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("a-user", "synthetic-password"));
        var coordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => handler));

        var late = coordinator.ConnectAndContinueAsync("https://a.example.test");
        await handler.ARequestSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var current = await coordinator.ConnectAndContinueAsync("https://b.example.test");
        Assert.True(current.Success);

        handler.ReleaseA.TrySetResult();
        var lateResult = await late.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("https://b.example.test", preferences.VerifiedServerUrl);
        Assert.True(coordinator.IsTargetVerified);
        Assert.False(lateResult.Success);
        Assert.Equal("https://b.example.test", coordinator.CommittedServerUrl);

        var login = await coordinator.LoginAsync("b-user", "synthetic-password");
        Assert.True(login.Success);
    }

    [Fact]
    public async Task ConnectAndContinue_ProbeFailureStillCommitsTargetAndClearsOldSession()
    {
        var handler = new AccountHandler { FailVersion = true };
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://old.example.test",
        };
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://old.example.test");
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync("old-user", "synthetic-password"));

        var coordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => handler));

        var result = await coordinator.ConnectAndContinueAsync("https://new.example.test");

        Assert.False(result.Success);
        Assert.Equal(ServerConnectFailure.Unreachable, result.Failure);
        Assert.Equal("https://new.example.test", preferences.ServerUrl);
        Assert.False(auth.IsAuthenticated);
        Assert.False(File.Exists(_tokenPath));
        Assert.Equal("https://new.example.test/api/v1", auth.ServerUrl);
    }

    [Fact]
    public async Task Login_UsesGeneratedLoginOperationAndPersistsServerBoundToken()
    {
        var handler = new AccountHandler();
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://pim.example.test",
            VerifiedServerUrl = "https://pim.example.test",
        };
        var auth = new AuthService(new ApiClient(() => handler), _tokenPath);
        var coordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => handler));

        var result = await coordinator.LoginAsync("alice@example.test", "synthetic-password");

        Assert.True(result.Success);
        Assert.True(auth.IsAuthenticated);
        // 客户端必须采用服务端确认的账号，而不是把输入原样当成本地身份。
        Assert.Equal("login-user", auth.CurrentUsername);
        Assert.Equal("alice@example.test", preferences.LastUsername);
        var login = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, login.Method);
        Assert.Equal("/api/v1/auth/login", login.Path);
        Assert.Contains("\"username\":\"alice@example.test\"", login.Body);
        Assert.Contains("\"password\":\"synthetic-password\"", login.Body);
        Assert.True(File.Exists(_tokenPath));
        using var token = JsonDocument.Parse(await File.ReadAllTextAsync(_tokenPath));
        Assert.Equal(
            "https://pim.example.test/api/v1",
            token.RootElement.GetProperty("ServerBaseUrl").GetString());
    }

    [Fact]
    public async Task Login_LogoutDuringInFlightLoginDiscardsLateResponse()
    {
        var handler = new AccountHandler { DelayLogin = true };
        var preferences = new InMemoryPreferencesStore
        {
            ServerUrl = "https://pim.example.test",
            VerifiedServerUrl = "https://pim.example.test",
        };
        var auth = new AuthService(new ApiClient(() => handler), _tokenPath);
        var coordinator = new ServerConnectionCoordinator(
            auth,
            preferences,
            () => new ApiClient(() => handler));

        var login = coordinator.LoginAsync("late-user", "synthetic-password");
        await handler.LoginReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        coordinator.Logout();
        handler.ReleaseLogin.TrySetResult();

        var late = await login.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(late.Success);
        Assert.False(auth.IsAuthenticated);
        Assert.Null(auth.CurrentUsername);
        Assert.False(File.Exists(_tokenPath));
    }

    [Fact]
    public async Task Restore_ExpiredTokenRefreshesGeneratedOperationAndKeepsServerBinding()
    {
        var handler = new AccountHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://pim.example.test");
        var auth = new AuthService(api, _tokenPath);

        await WriteTokenAsync(
            accessToken: "expired-access",
            refreshToken: "refresh-old",
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(-30),
            serverBaseUrl: "https://pim.example.test/api/v1");

        var result = await auth.TryRestoreTokenDetailedAsync();

        Assert.Equal(Pim.Client.Core.Models.TokenRestoreResult.Success, result);
        Assert.True(auth.IsAuthenticated);
        var refresh = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, refresh.Method);
        Assert.Equal("/api/v1/auth/refresh", refresh.Path);
        using var token = JsonDocument.Parse(await File.ReadAllTextAsync(_tokenPath));
        Assert.Equal("access-refreshed", token.RootElement.GetProperty("AccessToken").GetString());
        Assert.Equal(
            "https://pim.example.test/api/v1",
            token.RootElement.GetProperty("ServerBaseUrl").GetString());
    }

    [Fact]
    public async Task Restore_ValidBoundTokenRecoversSessionWithoutNetwork()
    {
        var handler = new AccountHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://pim.example.test");
        var first = new AuthService(api, _tokenPath);
        Assert.True(await first.LoginAsync("alice@example.test", "synthetic-password"));
        Assert.True(File.Exists(_tokenPath));
        var requestCount = handler.Requests.Count;

        var reopenedApi = new ApiClient(() => handler);
        reopenedApi.SetBaseUrl("https://pim.example.test");
        var reopened = new AuthService(reopenedApi, _tokenPath);
        var result = await reopened.TryRestoreTokenDetailedAsync();

        Assert.Equal(Pim.Client.Core.Models.TokenRestoreResult.Success, result);
        Assert.True(reopened.IsAuthenticated);
        Assert.Equal("login-user", reopened.CurrentUsername);
        Assert.Equal(requestCount, handler.Requests.Count);
    }

    [Fact]
    public async Task Restore_NetworkFailureKeepsCredentialFileForReopen()
    {
        var handler = new AccountHandler { FailRefresh = true };
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://pim.example.test");
        var auth = new AuthService(api, _tokenPath);

        await WriteTokenAsync(
            accessToken: "expired-access",
            refreshToken: "refresh-old",
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(-30),
            serverBaseUrl: "https://pim.example.test/api/v1");

        var first = await auth.TryRestoreTokenDetailedAsync();

        Assert.Equal(Pim.Client.Core.Models.TokenRestoreResult.PendingNetwork, first);
        Assert.True(File.Exists(_tokenPath));
        Assert.False(auth.IsAuthenticated);
        Assert.Equal("offline-user", auth.CurrentUsername);

        // “重开”等价于新进程用同一份 token 再恢复：仍然保留凭据，不把一次超时当登出。
        var reopenedApi = new ApiClient(() => handler);
        reopenedApi.SetBaseUrl("https://pim.example.test");
        var reopened = new AuthService(reopenedApi, _tokenPath);
        var second = await reopened.TryRestoreTokenDetailedAsync();
        Assert.Equal(Pim.Client.Core.Models.TokenRestoreResult.PendingNetwork, second);
        Assert.True(File.Exists(_tokenPath));
    }

    [Fact]
    public async Task Restore_TokenFromDifferentServerIsDiscardedWithoutAnyRequest()
    {
        var handler = new AccountHandler();
        var apiA = new ApiClient(() => handler);
        apiA.SetBaseUrl("https://one.example.test");
        var authA = new AuthService(apiA, _tokenPath);
        Assert.True(await authA.LoginAsync("user-a", "synthetic-password"));
        Assert.True(File.Exists(_tokenPath));
        var requestCount = handler.Requests.Count;

        var apiB = new ApiClient(() => handler);
        apiB.SetBaseUrl("https://two.example.test");
        var authB = new AuthService(apiB, _tokenPath);

        var result = await authB.TryRestoreTokenDetailedAsync();

        Assert.Equal(Pim.Client.Core.Models.TokenRestoreResult.NoSavedToken, result);
        Assert.False(authB.IsAuthenticated);
        Assert.False(File.Exists(_tokenPath));
        Assert.Equal(requestCount, handler.Requests.Count);
    }

    [Fact]
    public async Task Restore_TokenBoundToDifferentCaseDeploymentPathIsDiscarded()
    {
        var handler = new AccountHandler();
        await WriteTokenAsync(
            accessToken: "path-case-access",
            refreshToken: "path-case-refresh",
            expiresAt: DateTimeOffset.UtcNow.AddHours(2),
            serverBaseUrl: "https://pim.example.test/Tenant-A/api/v1");

        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://pim.example.test/tenant-a");
        var auth = new AuthService(api, _tokenPath);

        var result = await auth.TryRestoreTokenDetailedAsync();

        Assert.Equal(Pim.Client.Core.Models.TokenRestoreResult.NoSavedToken, result);
        Assert.False(auth.IsAuthenticated);
        Assert.Null(auth.CurrentUsername);
        Assert.False(File.Exists(_tokenPath));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Restore_LegacyTokenWithoutServerIdentityIsDiscarded()
    {
        await File.WriteAllTextAsync(
            _tokenPath,
            JsonSerializer.Serialize(new
            {
                AccessToken = "legacy-access",
                RefreshToken = "legacy-refresh",
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(2),
                UserId = "legacy-user",
                Username = "legacy",
                DisplayName = "Legacy",
            }));
        var handler = new AccountHandler();
        var auth = new AuthService(new ApiClient(() => handler), _tokenPath);

        var result = await auth.TryRestoreTokenDetailedAsync();

        Assert.Equal(Pim.Client.Core.Models.TokenRestoreResult.NoSavedToken, result);
        Assert.False(auth.IsAuthenticated);
        Assert.False(File.Exists(_tokenPath));
        Assert.Empty(handler.Requests);
    }

    private async Task WriteTokenAsync(
        string accessToken,
        string refreshToken,
        DateTimeOffset expiresAt,
        string serverBaseUrl)
    {
        await File.WriteAllTextAsync(
            _tokenPath,
            JsonSerializer.Serialize(new
            {
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                ExpiresAt = expiresAt,
                ServerBaseUrl = serverBaseUrl,
                UserId = "offline-user-id",
                Username = "offline-user",
                DisplayName = "Offline User",
            }));
    }

    private async Task<AuthService> LoggedInAtAsync(string serverUrl)
    {
        var handler = new AccountHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl(serverUrl);
        var auth = new AuthService(api, _tokenPath);
        Assert.True(await auth.LoginAsync(
            "session-user",
            "synthetic-password"));
        return auth;
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private sealed class FailureLogGate : IDisposable
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Release { get; } = new(false);

        public void Log(string message)
        {
            if (!message.Contains("stage=probe", StringComparison.Ordinal)
                || !message.Contains("result=failed", StringComparison.Ordinal))
            {
                return;
            }

            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(15)))
            {
                throw new TimeoutException("synthetic probe failure-log gate timed out");
            }
        }

        public void Dispose() => Release.Dispose();
    }

    private sealed class FileBackedPreferencesStore : IAccountPreferencesStore
    {
        private readonly string _path;
        private readonly object _gate = new();
        private bool _writeRejected;

        public FileBackedPreferencesStore(string path)
        {
            _path = path;
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                var persisted = JsonSerializer.Deserialize<PersistedPreferences>(
                    File.ReadAllText(path));
                if (persisted is not null)
                {
                    ServerUrl = persisted.ServerUrl;
                    VerifiedServerUrl = persisted.VerifiedServerUrl;
                    _probeTicket = persisted.ProbeTicket;
                    _probeTicketServerUrl = persisted.ProbeTicketServerUrl;
                }
            }
            catch
            {
            }
        }

        public string? ServerUrl { get; private set; }
        public string? VerifiedServerUrl { get; private set; }
        public bool RejectServerTargetChange { get; set; }
        private string _probeTicket = string.Empty;
        private string _probeTicketServerUrl = string.Empty;

        public void Seed(string serverUrl, string verifiedServerUrl)
        {
            lock (_gate)
            {
                _writeRejected = false;
                ServerUrl = serverUrl;
                VerifiedServerUrl = verifiedServerUrl;
                PersistLocked();
            }
        }

        public string? ReadServerUrl()
        {
            lock (_gate) return ServerUrl;
        }

        public string? ReadVerifiedServerUrl()
        {
            lock (_gate) return VerifiedServerUrl;
        }

        public bool TryCommitServerTargetAndBeginProbe(
            string serverUrl,
            out string probeTicket,
            out string? error)
        {
            lock (_gate)
            {
                var targetChanged = string.IsNullOrWhiteSpace(ServerUrl)
                    || !ServerUrlPolicy.AreSameTarget(ServerUrl, serverUrl);
                if (_writeRejected
                    || (RejectServerTargetChange
                        && targetChanged))
                {
                    _writeRejected = true;
                    probeTicket = string.Empty;
                    error = "synthetic persistent write rejection";
                    return false;
                }

                if (targetChanged)
                {
                    VerifiedServerUrl = string.Empty;
                }

                ServerUrl = serverUrl;
                _probeTicket = Guid.NewGuid().ToString("N");
                _probeTicketServerUrl = serverUrl;
                PersistLocked();
                probeTicket = _probeTicket;
                error = null;
                return true;
            }
        }

        public bool TrySaveServerTarget(
            string serverUrl,
            out bool targetChanged,
            out string? error)
        {
            lock (_gate)
            {
                if (_writeRejected)
                {
                    targetChanged = false;
                    error = "synthetic persistent write rejection";
                    return false;
                }

                targetChanged = string.IsNullOrWhiteSpace(ServerUrl)
                    || !ServerUrlPolicy.AreSameTarget(ServerUrl, serverUrl);
                ServerUrl = serverUrl;
                if (targetChanged)
                {
                    VerifiedServerUrl = string.Empty;
                }

                _probeTicket = string.Empty;
                _probeTicketServerUrl = string.Empty;
                PersistLocked();
                error = null;
                return true;
            }
        }

        public ProbeCommitOutcome TryCommitProbeResult(
            string serverUrl,
            string probeTicket,
            bool verified,
            out string? error)
        {
            lock (_gate)
            {
                if (_writeRejected
                    || !ServerUrlPolicy.AreSameTarget(ServerUrl, serverUrl)
                    || !string.Equals(_probeTicket, probeTicket, StringComparison.Ordinal)
                    || !ServerUrlPolicy.AreSameTarget(_probeTicketServerUrl, serverUrl))
                {
                    error = _writeRejected
                        ? "synthetic persistent write rejection"
                        : null;
                    return _writeRejected
                        ? ProbeCommitOutcome.Failed
                        : ProbeCommitOutcome.Stale;
                }

                VerifiedServerUrl = verified ? serverUrl : string.Empty;
                _probeTicket = string.Empty;
                _probeTicketServerUrl = string.Empty;
                PersistLocked();
                error = null;
                return ProbeCommitOutcome.Committed;
            }
        }

        public bool TryRestoreServerTarget(
            string serverUrl,
            string verifiedServerUrl,
            out string? error)
        {
            lock (_gate)
            {
                if (_writeRejected)
                {
                    error = "synthetic persistent write rejection";
                    return false;
                }

                ServerUrl = serverUrl;
                VerifiedServerUrl = verifiedServerUrl;
                _probeTicket = string.Empty;
                _probeTicketServerUrl = string.Empty;
                PersistLocked();
                error = null;
                return true;
            }
        }

        public string? ReadLastUsername(string serverUrl) => null;

        public bool TryWriteLastUsername(string serverUrl, string username, out string? error)
        {
            error = null;
            return true;
        }

        private void PersistLocked()
        {
            var json = JsonSerializer.Serialize(new PersistedPreferences
            {
                ServerUrl = ServerUrl ?? string.Empty,
                VerifiedServerUrl = VerifiedServerUrl ?? string.Empty,
                ProbeTicket = _probeTicket,
                ProbeTicketServerUrl = _probeTicketServerUrl,
            });
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }

        private sealed class PersistedPreferences
        {
            public string ServerUrl { get; set; } = string.Empty;
            public string VerifiedServerUrl { get; set; } = string.Empty;
            public string ProbeTicket { get; set; } = string.Empty;
            public string ProbeTicketServerUrl { get; set; } = string.Empty;
        }
    }

    private sealed class InMemoryPreferencesStore : IAccountPreferencesStore
    {
        private readonly object _gate = new();
        private int _verifiedReadGate;
        private string _probeTicket = string.Empty;
        private string _probeTicketServerUrl = string.Empty;

        public string? ServerUrl { get; set; }
        public string? VerifiedServerUrl { get; set; }
        public bool FailSave { get; set; }
        public bool FailVerifiedWrite { get; set; }
        public int VerifiedWriteCount { get; private set; }
        public int VerifiedClearCount { get; private set; }
        public bool GateNextVerifiedRead { get; set; }
        public TaskCompletionSource VerifiedReadEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseVerifiedRead { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? LastUsername { get; private set; }
        public string? LastUsernameServerUrl { get; private set; }

        public string? ReadServerUrl()
        {
            lock (_gate) return ServerUrl;
        }

        public bool TryCommitServerTargetAndBeginProbe(
            string serverUrl,
            out string probeTicket,
            out string? error)
        {
            if (FailSave || FailVerifiedWrite)
            {
                probeTicket = string.Empty;
                error = "synthetic save failure";
                return false;
            }

            lock (_gate)
            {
                var targetChanged = string.IsNullOrWhiteSpace(ServerUrl)
                    || !ServerUrlPolicy.AreSameTarget(ServerUrl, serverUrl);
                ServerUrl = serverUrl;
                if (targetChanged)
                {
                    VerifiedServerUrl = string.Empty;
                    VerifiedClearCount++;
                }

                _probeTicket = Guid.NewGuid().ToString("N");
                _probeTicketServerUrl = serverUrl;
                probeTicket = _probeTicket;
            }
            error = null;
            return true;
        }

        public bool TrySaveServerTarget(
            string serverUrl,
            out bool targetChanged,
            out string? error)
        {
            lock (_gate)
            {
                if (FailSave || FailVerifiedWrite)
                {
                    targetChanged = false;
                    error = "synthetic save failure";
                    return false;
                }

                targetChanged = string.IsNullOrWhiteSpace(ServerUrl)
                    || !ServerUrlPolicy.AreSameTarget(ServerUrl, serverUrl);
                ServerUrl = serverUrl;
                if (targetChanged)
                {
                    VerifiedServerUrl = string.Empty;
                    VerifiedClearCount++;
                }

                _probeTicket = string.Empty;
                _probeTicketServerUrl = string.Empty;
                error = null;
                return true;
            }
        }

        public string? ReadVerifiedServerUrl()
        {
            if (GateNextVerifiedRead
                && Interlocked.Exchange(ref _verifiedReadGate, 1) == 0)
            {
                VerifiedReadEntered.TrySetResult();
                if (!ReleaseVerifiedRead.Task.Wait(TimeSpan.FromSeconds(15)))
                {
                    throw new TimeoutException("synthetic verified-read gate timed out");
                }
            }

            lock (_gate) return VerifiedServerUrl;
        }

        public ProbeCommitOutcome TryCommitProbeResult(
            string serverUrl,
            string probeTicket,
            bool verified,
            out string? error)
        {
            lock (_gate)
            {
                if (!ServerUrlPolicy.AreSameTarget(ServerUrl, serverUrl)
                    || !string.Equals(_probeTicket, probeTicket, StringComparison.Ordinal)
                    || !ServerUrlPolicy.AreSameTarget(_probeTicketServerUrl, serverUrl))
                {
                    error = null;
                    return ProbeCommitOutcome.Stale;
                }

                if (FailSave || FailVerifiedWrite)
                {
                    error = "synthetic save failure";
                    return ProbeCommitOutcome.Failed;
                }

                VerifiedServerUrl = verified ? serverUrl : string.Empty;
                if (verified)
                {
                    VerifiedWriteCount++;
                }
                else
                {
                    VerifiedClearCount++;
                }

                _probeTicket = string.Empty;
                _probeTicketServerUrl = string.Empty;
                error = null;
                return ProbeCommitOutcome.Committed;
            }
        }

        public bool TryRestoreServerTarget(
            string serverUrl,
            string verifiedServerUrl,
            out string? error)
        {
            lock (_gate)
            {
                ServerUrl = serverUrl;
                VerifiedServerUrl = verifiedServerUrl;
                _probeTicket = string.Empty;
                _probeTicketServerUrl = string.Empty;
            }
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

    private sealed class GatedProbeHandler : HttpMessageHandler
    {
        private readonly bool _fail;

        public GatedProbeHandler(bool fail)
        {
            _fail = fail;
        }

        public TaskCompletionSource RequestSeen { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/api/version")
            {
                RequestSeen.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(15));
                return _fail
                    ? Json(HttpStatusCode.InternalServerError, "{\"message\":\"a down\"}")
                    : Json(
                        HttpStatusCode.OK,
                        "{\"version\":\"26.11.1073\",\"capabilities\":[\"androidEmbedV1\"]}");
            }

            if (uri.AbsolutePath == "/api/v1/auth/login")
            {
                return Json(HttpStatusCode.OK, AuthEnvelope());
            }

            return Json(HttpStatusCode.NotFound, "{\"message\":\"not found\"}");
        }

        private static string AuthEnvelope()
        {
            return $$"""
                {
                  "code": 0,
                  "message": "ok",
                  "timestamp": "2026-12-01T00:00:00Z",
                  "data": {
                    "accessToken": "gated-probe-access",
                    "refreshToken": "gated-probe-refresh",
                    "expiresAt": "{{DateTimeOffset.UtcNow.AddHours(2):O}}",
                    "user": {
                      "id": "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee",
                      "username": "a-user",
                      "displayName": "Gated Probe User",
                      "role": "user"
                    }
                  }
                }
                """;
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json)
            => new(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
    }

    private sealed class TargetProbeHandler : HttpMessageHandler
    {
        public TaskCompletionSource ARequestSeen { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseA { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool FailA { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "a.example.test" && uri.AbsolutePath == "/api/version")
            {
                ARequestSeen.TrySetResult();
                await ReleaseA.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
                if (FailA)
                {
                    return Json(HttpStatusCode.InternalServerError, "{\"message\":\"a down\"}");
                }
            }

            if (uri.AbsolutePath == "/api/version")
            {
                return Json(
                    HttpStatusCode.OK,
                    "{\"version\":\"26.11.1073\",\"capabilities\":[\"androidEmbedV1\"]}");
            }

            if (uri.AbsolutePath == "/api/v1/auth/login")
            {
                return Json(HttpStatusCode.OK, AuthEnvelope());
            }

            return Json(HttpStatusCode.NotFound, "{\"message\":\"not found\"}");
        }

        private static string AuthEnvelope()
        {
            return $$"""
                {
                  "code": 0,
                  "message": "ok",
                  "timestamp": "2026-12-01T00:00:00Z",
                  "data": {
                    "accessToken": "target-probe-access",
                    "refreshToken": "target-probe-refresh",
                    "expiresAt": "{{DateTimeOffset.UtcNow.AddHours(2):O}}",
                    "user": {
                      "id": "cccccccc-cccc-cccc-cccc-cccccccccccc",
                      "username": "b-user",
                      "displayName": "Target Probe User",
                      "role": "user"
                    }
                  }
                }
                """;
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json)
            => new(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
    }

    private sealed class AccountHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];
        public TaskCompletionSource LoginReceived { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseLogin { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool DelayLogin { get; init; }
        public bool FailVersion { get; init; }
        public bool FailRefresh { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var uri = request.RequestUri!;
            Requests.Add(new RecordedRequest(
                request.Method,
                uri.Host,
                uri.AbsolutePath,
                body,
                request.Headers.Authorization?.Parameter));

            if (uri.AbsolutePath == "/api/version")
            {
                return FailVersion
                    ? Json(HttpStatusCode.InternalServerError, "{\"message\":\"down\"}")
                    : Json(
                        HttpStatusCode.OK,
                        "{\"version\":\"26.11.1073\",\"capabilities\":[\"androidEmbedV1\"]}");
            }

            if (uri.AbsolutePath == "/api/v1/auth/login")
            {
                LoginReceived.TrySetResult();
                if (DelayLogin)
                {
                    await ReleaseLogin.Task.WaitAsync(cancellationToken);
                }

                return Json(HttpStatusCode.OK, AuthEnvelope("login-user"));
            }

            if (uri.AbsolutePath == "/api/v1/auth/refresh")
            {
                if (FailRefresh)
                {
                    throw new HttpRequestException("synthetic network failure");
                }

                return Json(HttpStatusCode.OK, AuthEnvelope("offline-user"));
            }

            return Json(HttpStatusCode.NotFound, "{\"message\":\"not found\"}");
        }

        private string AuthEnvelope(string username)
        {
            return $$"""
                {
                  "code": 0,
                  "message": "ok",
                  "timestamp": "2026-12-01T00:00:00Z",
                  "data": {
                    "accessToken": "access-refreshed",
                    "refreshToken": "refresh-new",
                    "expiresAt": "{{DateTimeOffset.UtcNow.AddHours(2):O}}",
                    "user": {
                      "id": "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
                      "username": "{{username}}",
                      "displayName": "Account User",
                      "role": "user"
                    }
                  }
                }
                """;
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json)
            => new(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Host,
        string Path,
        string? Body,
        string? Authorization);
}
