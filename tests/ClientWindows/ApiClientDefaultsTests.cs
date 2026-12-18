using System.Net;
using System.Net.Http.Json;
using Pim.Client.Core;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Models;
using Pim.Client.Core.Services;
using System.Reflection;
using System.Text.Json.Serialization;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

public class ApiClientDefaultsTests
{
    [Fact]
    public void ApiClient_UsesIpv4LoopbackDefaultDaemonServerUrl()
    {
        var client = new ApiClient();

        Assert.Equal("http://127.0.0.1:5858", ClientDefaults.DefaultServerUrl);
        Assert.Equal($"{ClientDefaults.DefaultServerUrl}/api/v1", client.CurrentBaseUrl);
    }

    [Fact]
    public void ApiClient_NormalizesLocalhostServerUrlToIpv4Loopback()
    {
        var client = new ApiClient();

        client.SetBaseUrl("http://localhost:5858");

        Assert.Equal("http://127.0.0.1:5858/api/v1", client.CurrentBaseUrl);
    }

    [Fact]
    public async Task ApiClient_OperationScopeBlocksOldRefreshAfterServerChange()
    {
        var oldHandler = new CountingHandler();
        var newHandler = new CountingHandler();
        var handlers = new Queue<HttpMessageHandler>([oldHandler, newHandler]);
        var client = new ApiClient(() => handlers.Dequeue());
        client.SetAccessToken("synthetic-old-access-token");

        using var scope = client.BeginOperationScope();
        client.SetBaseUrl("https://other.example.test");

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.RefreshTokenAsync(new RefreshRequest
            {
                RefreshToken = "synthetic-old-refresh-token",
            }));

        Assert.Contains("deployment changed", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, oldHandler.RequestCount);
        Assert.Equal(0, newHandler.RequestCount);
    }

    [Fact]
    public void ApiClient_NestedOperationScopeCannotAdoptNewCredentials()
    {
        var handler = new CountingHandler();
        var client = new ApiClient(() => handler);
        client.SetAccessToken("synthetic-original-access-token");
        using var scope = client.BeginOperationScope();
        client.SetAccessToken("synthetic-new-access-token");

        var error = Assert.Throws<HttpRequestException>(() => client.BeginOperationScope());

        Assert.Contains("credentials changed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task FileTransfer_StopsBeforeUsingUploadCapabilityAfterCredentialSwitch()
    {
        var root = Directory.CreateTempSubdirectory("pim-transfer-scope-");
        try
        {
            var filePath = Path.Combine(root.FullName, "transfer.bin");
            await using (var file = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write))
                file.SetLength(4L * 1024 * 1024 + 1);

            ApiClient? clientForHandler = null;
            var handler = new SessionScopeSwitchHandler(() =>
                clientForHandler!.SetAccessToken("synthetic-new-access-token"));
            var client = new ApiClient(() => handler);
            clientForHandler = client;
            client.SetAccessToken("synthetic-original-access-token");

            var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
                FileTransferClient.UploadAsync(client, Guid.NewGuid(), "/", filePath));

            Assert.Contains("credentials changed", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, handler.RequestCount);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void TrackerSessionManager_AppSwitchedCreatesNewSession()
    {
        var cfg = new TrackerConfig();
        var mgr = new TrackerSessionManager(cfg);
        var now = DateTimeOffset.UtcNow;
        var w1 = new TrackerWindowInfo { AppName = "chrome", ExePath = "C:\\chrome.exe", WindowTitle = "A", CapturedAt = now };
        var w2 = new TrackerWindowInfo { AppName = "code", ExePath = "C:\\code.exe", WindowTitle = "B", CapturedAt = now.AddSeconds(10) };

        mgr.HandleWindowChange(w1, now);
        Assert.Equal("chrome", mgr.Current?.AppName);
        mgr.HandleWindowChange(w2, now.AddSeconds(10));
        Assert.Equal("code", mgr.Current?.AppName);
        Assert.Equal(2, mgr.SessionsCreated);
    }

    [Fact]
    public void TrackerSessionManager_PageVisitDoesNotSplitSession()
    {
        var cfg = new TrackerConfig();
        var mgr = new TrackerSessionManager(cfg);
        var now = DateTimeOffset.UtcNow;
        var w1 = new TrackerWindowInfo { AppName = "chrome", ExePath = "C:\\chrome.exe", WindowTitle = "Tab A", CapturedAt = now };
        var w2 = new TrackerWindowInfo { AppName = "chrome", ExePath = "C:\\chrome.exe", WindowTitle = "Tab B", CapturedAt = now.AddSeconds(5) };

        mgr.HandleWindowChange(w1, now);
        var s1 = mgr.Current;
        mgr.HandleWindowChange(w2, now.AddSeconds(5));
        Assert.Same(s1, mgr.Current);
        Assert.Single(mgr.Current!.PageVisits);
    }

    [Fact]
    public void TrackerSessionManager_IdleWithGraceDeducts()
    {
        var cfg = new TrackerConfig { IdleThresholdSeconds = 300 };
        var mgr = new TrackerSessionManager(cfg);
        var now = DateTimeOffset.UtcNow;
        var w1 = new TrackerWindowInfo { AppName = "chrome", ExePath = "C:\\chrome.exe", WindowTitle = "A", CapturedAt = now };
        mgr.HandleWindowChange(w1, now);
        mgr.HandleIdleStarted(now.AddSeconds(400), TimeSpan.FromSeconds(400));
        Assert.True(mgr.IsIdle);
        Assert.Equal("__IDLE__", mgr.Current?.AppName);
    }

    [Fact]
    public void TrackerSessionManager_GapClosesSession()
    {
        var cfg = new TrackerConfig { GapThresholdSeconds = 60 };
        var mgr = new TrackerSessionManager(cfg);
        var now = DateTimeOffset.UtcNow;
        var w1 = new TrackerWindowInfo { AppName = "chrome", ExePath = "C:\\chrome.exe", WindowTitle = "A", CapturedAt = now };
        mgr.HandleWindowChange(w1, now);
        var closed = mgr.HandleGap(now, now.AddSeconds(120));
        Assert.NotNull(closed);
        Assert.Null(mgr.Current);
    }

    [Fact]
    public void KeyStatsLocalSnapshot_MapsFormattedDistanceFieldsFromApi()
    {
        // 本机 keystats 服务（不是 pim-api）返回的形状；上报给 pim-api 的请求体已改为契约生成类型。
        var type = typeof(KeyStatsCollectorService).GetNestedType("KeyStatsLocalSnapshot", BindingFlags.NonPublic);

        AssertJsonProperty(type, "FormattedMouseDistance", "formattedMouseDistance");
        AssertJsonProperty(type, "FormattedScrollDistance", "formattedScrollDistance");
    }

    [Theory]
    [InlineData(true, false, "Sample ok; legacy upload failed")]
    [InlineData(false, true, "Sample upload failed; legacy ok")]
    [InlineData(true, true, null)]
    [InlineData(false, false, "Both sample and legacy uploads returned null response")]
    public void KeyStatsCollector_BuildsPartialUploadHealthMessage(bool sampleOk, bool legacyOk, string? expected)
    {
        var method = typeof(KeyStatsCollectorService).GetMethod("BuildUploadHealthMessage", BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var actual = method.Invoke(null, [sampleOk, legacyOk]);

        Assert.Equal(expected, actual);
    }

    private static void AssertJsonProperty(Type? type, string propertyName, string expectedJsonName)
    {
        Assert.NotNull(type);
        var property = type.GetProperty(propertyName);
        Assert.NotNull(property);
        var attr = property.GetCustomAttribute<JsonPropertyNameAttribute>();
        Assert.NotNull(attr);
        Assert.Equal(expectedJsonName, attr.Name);
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class SessionScopeSwitchHandler(Action switchCredentials) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            switchCredentials();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    code = 0,
                    message = "ok",
                    timestamp = DateTimeOffset.UtcNow,
                    data = new
                    {
                        uploadUrl = "https://upload.example.test/session?ticket=synthetic",
                        expirationDateTime = DateTimeOffset.UtcNow.AddMinutes(-1),
                        path = "/",
                        fileName = "transfer.bin",
                    },
                }),
            });
        }
    }
}
