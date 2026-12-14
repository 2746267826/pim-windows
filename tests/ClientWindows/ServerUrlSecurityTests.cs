using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

public class ServerUrlPolicyTests
{
    [Theory]
    [InlineData("http://127.0.0.1:5858", "http://127.0.0.1:5858")]
    [InlineData("http://127.0.0.1:5858/", "http://127.0.0.1:5858")]
    [InlineData("http://localhost:5858", "http://127.0.0.1:5858")]
    [InlineData("localhost:5858", "http://127.0.0.1:5858")]
    [InlineData("127.0.0.1:5858", "http://127.0.0.1:5858")]
    [InlineData("http://[::1]:5858", "http://[::1]:5858")]
    [InlineData("[::1]:5858", "http://[::1]:5858")]
    [InlineData("https://pim.example.test", "https://pim.example.test")]
    [InlineData("pim.example.test", "https://pim.example.test")]
    [InlineData("https://PIM.EXAMPLE.TEST/", "https://pim.example.test")]
    [InlineData("https://pim.example.test:8443/tenant-a/", "https://pim.example.test:8443/tenant-a")]
    [InlineData("https://pim.example.test/tenant-a/api/v1", "https://pim.example.test/tenant-a")]
    [InlineData("http://127.0.0.1:5858/api/v1/", "http://127.0.0.1:5858")]
    public void AcceptsLocalHttpAndRemoteHttpsAndCanonicalizes(string input, string expected)
    {
        var result = ServerUrlPolicy.Validate(input);

        Assert.True(result.IsValid, result.MessageZh);
        Assert.Equal(expected, result.NormalizedUrl);
    }

    [Theory]
    [InlineData("http://pim.example.test")]
    [InlineData("http://192.168.1.10:5858")]
    [InlineData("http://10.0.0.5:5858")]
    [InlineData("http://10.0.2.2:5858")]
    [InlineData("http://[2001:db8::1]:5858")]
    public void RejectsRemoteCleartextHttp(string input)
    {
        var result = ServerUrlPolicy.Validate(input);

        Assert.False(result.IsValid);
        Assert.Equal(ServerUrlRejection.RemoteCleartextHttp, result.Rejection);
        Assert.Contains("HTTPS", result.MessageZh, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("密码", result.MessageZh, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ftp://pim.example.test")]
    [InlineData("file:///C:/pim")]
    [InlineData("ws://pim.example.test")]
    public void RejectsNonHttpSchemes(string input)
    {
        var result = ServerUrlPolicy.Validate(input);

        Assert.False(result.IsValid);
        Assert.Equal(ServerUrlRejection.UnsupportedScheme, result.Rejection);
    }

    [Theory]
    [InlineData("https://user:password@pim.example.test")]
    [InlineData("https://user@pim.example.test")]
    public void RejectsUserInfo(string input)
    {
        var result = ServerUrlPolicy.Validate(input);

        Assert.False(result.IsValid);
        Assert.Equal(ServerUrlRejection.UserInfo, result.Rejection);
    }

    [Theory]
    [InlineData("https://pim.example.test/?tenant=other")]
    [InlineData("https://pim.example.test/path?tenant=other")]
    public void RejectsQuery(string input)
    {
        var result = ServerUrlPolicy.Validate(input);

        Assert.False(result.IsValid);
        Assert.Equal(ServerUrlRejection.Query, result.Rejection);
    }

    [Theory]
    [InlineData("https://pim.example.test/#fragment")]
    [InlineData("https://pim.example.test/path#fragment")]
    public void RejectsFragment(string input)
    {
        var result = ServerUrlPolicy.Validate(input);

        Assert.False(result.IsValid);
        Assert.Equal(ServerUrlRejection.Fragment, result.Rejection);
    }

    [Theory]
    [InlineData("https://pim.example.test/%2e%2e/secret")]
    [InlineData("https://pim.example.test/%252e%252e/secret")]
    [InlineData("https://pim.example.test/a%2fb")]
    [InlineData("https://pim.example.test/a%5cb")]
    [InlineData("https://pim.example.test/a%00b")]
    [InlineData("https://pim.example.test/a%3fb")]
    [InlineData("https://pim.example.test/a\\b")]
    public void RejectsAmbiguousPathEscapes(string input)
    {
        var result = ServerUrlPolicy.Validate(input);

        Assert.False(result.IsValid);
        Assert.Equal(ServerUrlRejection.AmbiguousPath, result.Rejection);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://")]
    [InlineData("http:/pim.example.test")]
    [InlineData("//pim.example.test")]
    [InlineData("/relative/path")]
    [InlineData("https://pim.example.test:0")]
    [InlineData("https://pim.example.test:70000")]
    [InlineData("https://pim.example.test/path with space")]
    [InlineData("https://pim.example.test/path\ninjected")]
    public void RejectsMalformedAddresses(string input)
    {
        var result = ServerUrlPolicy.Validate(input);

        Assert.False(result.IsValid);
        Assert.NotEqual(ServerUrlRejection.None, result.Rejection);
    }

    [Fact]
    public void EmptyAddressHasSpecificRejection()
    {
        Assert.Equal(ServerUrlRejection.Empty, ServerUrlPolicy.Validate("   ").Rejection);
    }

    [Fact]
    public void TryNormalizeReturnsFalseAndEmptyOutputOnRejection()
    {
        Assert.False(ServerUrlPolicy.TryNormalize(
            "http://pim.example.test",
            out var normalized,
            out var error));
        Assert.Equal(string.Empty, normalized);
        Assert.Contains("HTTPS", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LocalDevelopmentDefaultIsAccepted()
    {
        var result = ServerUrlPolicy.Validate(ServerUrlPolicy.LocalDevelopmentUrl);

        Assert.True(result.IsValid, result.MessageZh);
        Assert.True(result.IsLoopback);
        Assert.False(result.IsHttps);
    }
}

public class ServerUrlSecurityTests
{
    [Fact]
    public void NormalizeServerUrl_RejectsRemoteCleartextHttp()
    {
        var error = Assert.Throws<ArgumentException>(() =>
            ApiClient.NormalizeServerUrl("http://192.168.1.10:5858"));

        Assert.Contains("HTTPS", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("密码", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SetBaseUrl_RejectsRemoteCleartextHttpWithoutChangingCurrentDeployment()
    {
        var client = new ApiClient();
        var original = client.CurrentBaseUrl;

        Assert.Throws<ArgumentException>(() => client.SetBaseUrl("http://pim.example.test:5858"));

        Assert.Equal(original, client.CurrentBaseUrl);
    }

    [Fact]
    public void SetBaseUrl_StripsApiSuffixAndPreservesPathBase()
    {
        var client = new ApiClient();

        client.SetBaseUrl("https://api.example.test/tenant/api/v1/");

        Assert.Equal("https://api.example.test/tenant/api/v1", client.CurrentBaseUrl);
    }

    [Fact]
    public void SetBaseUrl_NoSchemeRemoteAddressUsesHttps()
    {
        var client = new ApiClient();

        client.SetBaseUrl("api.example.test:8443/tenant");

        Assert.Equal("https://api.example.test:8443/tenant/api/v1", client.CurrentBaseUrl);
    }

    [Fact]
    public void NormalizeServerUrl_RejectsUserInfoQueryAndFragment()
    {
        Assert.Throws<ArgumentException>(() =>
            ApiClient.NormalizeServerUrl("https://user:password@pim.example.test"));
        Assert.Throws<ArgumentException>(() =>
            ApiClient.NormalizeServerUrl("https://pim.example.test/?tenant=other"));
        Assert.Throws<ArgumentException>(() =>
            ApiClient.NormalizeServerUrl("https://pim.example.test/#fragment"));
    }

    [Fact]
    public async Task Login_RedirectResponseIsRejectedWithoutRetryOrSecondRequest()
    {
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("https://evil.example.test/steal") },
            });
        var client = new ApiClient(() => handler);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.LoginAsync(new LoginRequest
            {
                Username = "user",
                Password = "password",
            }));

        Assert.Contains("重定向", error.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void DefaultHandlerDisablesAutomaticRedirectsAndCookies()
    {
        using var handler = ApiClient.CreateDefaultHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
    }

    private sealed class RecordingHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(response);
        }
    }
}

// Q04 TLS 证书验收锁：临时根存储的安装/移除会改动当前用户 Root store，
// 因此整组用例必须串行执行，不能与本组之外的测试并发触碰同一存储。
[CollectionDefinition("Q04TlsCertificateAcceptance", DisableParallelization = true)]
public sealed class Q04TlsCertificateAcceptanceCollection
{
}

[Collection("Q04TlsCertificateAcceptance")]
public class ServerUrlTlsCertificateAcceptanceTests
{
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public void DefaultHandler_PreservesSystemCertificateValidationWithoutOverride()
    {
        using var handler = ApiClient.CreateDefaultHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.ServerCertificateCustomValidationCallback);
    }

    [Fact]
    public async Task ApiClient_AcceptsTrustedPrivateCaCertificate()
    {
        using var caKey = RSA.Create(2048);
        using var ca = CreateRootCa(caKey);
        using var leafKey = RSA.Create(2048);
        using var leaf = CreateLeafCertificate(
            ca,
            leafKey,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddDays(1),
            "localhost",
            includeLoopbackIdentity: true);
        using var publicCa = new X509Certificate2(ca.RawData);

        InstallTrustedRoot(publicCa);
        try
        {
            await using var server = LocalTlsServer.Start(
                leaf,
                "{\"version\":\"q04-trusted-ca\",\"capabilities\":[\"tls\"]}");
            var client = new ApiClient();
            client.SetBaseUrl($"https://127.0.0.1:{server.Port}");

            using var cts = new CancellationTokenSource(ClientTimeout);
            var version = await client.GetApiVersionAsync(cts.Token);

            Assert.NotNull(version);
            Assert.Equal("q04-trusted-ca", version.Version);
            await server.WaitForCompletionAsync();
            Assert.StartsWith("GET /api/version", server.HttpRequest, StringComparison.Ordinal);
        }
        finally
        {
            RemoveTrustedRoot(publicCa);
        }

        Assert.False(IsTrustedRootInstalled(publicCa));
    }

    [Fact]
    public async Task ApiClient_RejectsUntrustedRootBeforeHttpRequest()
    {
        using var caKey = RSA.Create(2048);
        using var ca = CreateRootCa(caKey);
        using var leafKey = RSA.Create(2048);
        using var leaf = CreateLeafCertificate(
            ca,
            leafKey,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddDays(1),
            "localhost",
            includeLoopbackIdentity: true);
        using var publicCa = new X509Certificate2(ca.RawData);

        // 清掉任何上次中断运行可能残留的一次性根，确保失败只能归因于「根未受信任」。
        RemoveTrustedRoot(publicCa);
        Assert.False(IsTrustedRootInstalled(publicCa));
        try
        {
            await using var server = LocalTlsServer.Start(leaf, responseBody: null);
            var client = new ApiClient();
            client.SetBaseUrl($"https://127.0.0.1:{server.Port}");

            using var cts = new CancellationTokenSource(ClientTimeout);
            await Assert.ThrowsAnyAsync<HttpRequestException>(
                () => client.GetApiVersionAsync(cts.Token));

            await server.WaitForCompletionAsync();
            Assert.True(server.ConnectionCount >= 1);
            Assert.NotEmpty(server.CapturedHandshakeBytes);
            Assert.True(
                string.IsNullOrEmpty(server.HttpRequest),
                $"服务端不应收到 HTTP 请求，实际收到：{server.HttpRequest}（{server.ServerError}）");
        }
        finally
        {
            RemoveTrustedRoot(publicCa);
        }
    }

    [Fact]
    public async Task ApiClient_RejectsExpiredLeafBeforeHttpRequest()
    {
        using var caKey = RSA.Create(2048);
        using var ca = CreateRootCa(caKey);
        using var leafKey = RSA.Create(2048);
        using var leaf = CreateLeafCertificate(
            ca,
            leafKey,
            DateTimeOffset.UtcNow.AddDays(-2),
            DateTimeOffset.UtcNow.AddDays(-1),
            "localhost",
            includeLoopbackIdentity: true);
        using var publicCa = new X509Certificate2(ca.RawData);

        // 根 CA 已安装，故失败只能归因于叶证书过期本身。
        InstallTrustedRoot(publicCa);
        try
        {
            Assert.True(leaf.NotAfter < DateTimeOffset.UtcNow);
            await using var server = LocalTlsServer.Start(leaf, responseBody: null);
            var client = new ApiClient();
            client.SetBaseUrl($"https://127.0.0.1:{server.Port}");

            using var cts = new CancellationTokenSource(ClientTimeout);
            await Assert.ThrowsAnyAsync<HttpRequestException>(
                () => client.GetApiVersionAsync(cts.Token));

            await server.WaitForCompletionAsync();
            Assert.True(server.ConnectionCount >= 1);
            Assert.NotEmpty(server.CapturedHandshakeBytes);
            Assert.True(
                string.IsNullOrEmpty(server.HttpRequest),
                $"服务端不应收到 HTTP 请求，实际收到：{server.HttpRequest}（{server.ServerError}）");
        }
        finally
        {
            RemoveTrustedRoot(publicCa);
        }
    }

    [Fact]
    public async Task ApiClient_RejectsHostnameMismatchBeforeHttpRequest()
    {
        using var caKey = RSA.Create(2048);
        using var ca = CreateRootCa(caKey);
        using var leafKey = RSA.Create(2048);
        using var leaf = CreateLeafCertificate(
            ca,
            leafKey,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddDays(1),
            "wrong-host.example.test",
            includeLoopbackIdentity: false);
        using var publicCa = new X509Certificate2(ca.RawData);

        // 根 CA 已安装且叶证书未过期，故失败只能归因于主机名不匹配。
        // 客户端连接 127.0.0.1，而叶证书 SAN 只有不匹配名称。
        InstallTrustedRoot(publicCa);
        try
        {
            await using var server = LocalTlsServer.Start(leaf, responseBody: null);
            var client = new ApiClient();
            client.SetBaseUrl($"https://127.0.0.1:{server.Port}");

            using var cts = new CancellationTokenSource(ClientTimeout);
            await Assert.ThrowsAnyAsync<HttpRequestException>(
                () => client.GetApiVersionAsync(cts.Token));

            await server.WaitForCompletionAsync();
            Assert.True(server.ConnectionCount >= 1);
            Assert.NotEmpty(server.CapturedHandshakeBytes);
            Assert.True(
                string.IsNullOrEmpty(server.HttpRequest),
                $"服务端不应收到 HTTP 请求，实际收到：{server.HttpRequest}（{server.ServerError}）");
        }
        finally
        {
            RemoveTrustedRoot(publicCa);
        }
    }

    [Fact]
    public async Task ApiClient_DoesNotSendCredentialsWhenTlsFails()
    {
        const string password = "q04-synthetic-password-probe";
        const string bearerToken = "q04-synthetic-bearer-token-0123456789abcdef";
        const string username = "q04-synthetic-user";

        using var caKey = RSA.Create(2048);
        using var ca = CreateRootCa(caKey);
        using var leafKey = RSA.Create(2048);
        using var leaf = CreateLeafCertificate(
            ca,
            leafKey,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddDays(1),
            "localhost",
            includeLoopbackIdentity: true);
        using var publicCa = new X509Certificate2(ca.RawData);

        // 不安装根：让 TLS 握手在系统证书校验处失败。
        RemoveTrustedRoot(publicCa);
        Assert.False(IsTrustedRootInstalled(publicCa));
        try
        {
            await using var server = LocalTlsServer.Start(leaf, responseBody: null);
            var client = new ApiClient();
            client.SetBaseUrl($"https://127.0.0.1:{server.Port}");
            client.SetAccessToken(bearerToken);
            var timingLogs = new List<string>();
            client.RequestTiming += (label, _) => timingLogs.Add(label);

            using var cts = new CancellationTokenSource(ClientTimeout);
            var error = await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
                client.LoginAsync(
                    new LoginRequest { Username = username, Password = password },
                    cts.Token));

            await server.WaitForCompletionAsync();
            Assert.NotEmpty(server.CapturedHandshakeBytes);
            var captured = Encoding.Latin1.GetString(server.CapturedHandshakeBytes);
            Assert.True(
                string.IsNullOrEmpty(server.HttpRequest),
                $"服务端不应收到 HTTP 请求，实际收到：{server.HttpRequest}（{server.ServerError}）");
            Assert.DoesNotContain(password, captured, StringComparison.Ordinal);
            Assert.DoesNotContain(bearerToken, captured, StringComparison.Ordinal);
            Assert.DoesNotContain(username, captured, StringComparison.Ordinal);
            Assert.DoesNotContain("auth/login", captured, StringComparison.Ordinal);
            Assert.DoesNotContain(password, error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(bearerToken, error.ToString(), StringComparison.Ordinal);
            var logs = string.Join("\n", timingLogs);
            Assert.DoesNotContain(password, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(bearerToken, logs, StringComparison.Ordinal);
        }
        finally
        {
            RemoveTrustedRoot(publicCa);
        }
    }

    private static X509Certificate2 CreateRootCa(RSA key)
    {
        var request = new CertificateRequest(
            "CN=Q04 TLS Acceptance Root CA",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        request.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-3),
            DateTimeOffset.UtcNow.AddDays(30));
    }

    private static X509Certificate2 CreateLeafCertificate(
        X509Certificate2 issuerCa,
        RSA leafKey,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        string dnsName,
        bool includeLoopbackIdentity)
    {
        var request = new CertificateRequest(
            $"CN={dnsName}",
            leafKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },
            false));
        request.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName(dnsName);
        if (includeLoopbackIdentity)
        {
            if (!dnsName.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                sanBuilder.AddDnsName("localhost");
            }

            sanBuilder.AddIpAddress(IPAddress.Loopback);
        }

        request.CertificateExtensions.Add(sanBuilder.Build());
        // 固定序列号（首字节高位已清零，满足 DER 正整数）；每次运行的新密钥仍使指纹唯一。
        var serialNumber = new byte[] { 0x51, 0x04, 0x54, 0x4C, 0x53, 0x01, 0x02, 0x03 };
        using var publicLeaf = request.Create(issuerCa, notBefore, notAfter, serialNumber);
        return publicLeaf.CopyWithPrivateKey(leafKey);
    }

    private static void InstallTrustedRoot(X509Certificate2 publicCa)
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        if (!ContainsCertificate(store, publicCa))
        {
            store.Add(publicCa);
        }

        store.Close();
    }

    private static void RemoveTrustedRoot(X509Certificate2 publicCa)
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        foreach (var existing in store.Certificates.Find(
            X509FindType.FindByThumbprint,
            publicCa.Thumbprint,
            false))
        {
            store.Remove(existing);
        }

        store.Close();
    }

    private static bool IsTrustedRootInstalled(X509Certificate2 publicCa)
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        return ContainsCertificate(store, publicCa);
    }

    private static bool ContainsCertificate(X509Store store, X509Certificate2 publicCa)
        => store.Certificates.Find(
            X509FindType.FindByThumbprint,
            publicCa.Thumbprint,
            false).Count > 0;

    /// <summary>
    /// 一次性本地回环 TLS 服务：接受一条连接，窥视 ClientHello 原始字节，
    /// 完成（或见证失败的）TLS 握手，再记录明文 HTTP 请求（如有）。
    /// 只监听 127.0.0.1 的系统分配空闲端口，用完即停。
    /// </summary>
    private sealed class LocalTlsServer : IAsyncDisposable
    {
        private readonly X509Certificate2 _serverCertificate;
        private readonly string? _responseBody;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _shutdown = new();
        private Task _acceptLoop = Task.CompletedTask;

        private LocalTlsServer(X509Certificate2 serverCertificate, string? responseBody)
        {
            _serverCertificate = serverCertificate;
            _responseBody = responseBody;
        }

        public int Port { get; private set; }

        public int ConnectionCount { get; private set; }

        public byte[] CapturedHandshakeBytes { get; private set; } = [];

        public string? HttpRequest { get; private set; }

        public string? ServerError { get; private set; }

        public static LocalTlsServer Start(X509Certificate2 serverCertificate, string? responseBody)
        {
            var server = new LocalTlsServer(serverCertificate, responseBody);
            server._listener.Start();
            server.Port = ((IPEndPoint)server._listener.LocalEndpoint).Port;
            server._acceptLoop = Task.Run(server.AcceptOneConnectionAsync);
            return server;
        }

        public async Task WaitForCompletionAsync()
        {
            await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            _shutdown.Cancel();
            _listener.Stop();
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 测试服务器拆除失败不应掩盖用例本身的结论。
            }

            _shutdown.Dispose();
        }

        private async Task AcceptOneConnectionAsync()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var token = timeout.Token;
            try
            {
                using var tcpClient = await _listener
                    .AcceptTcpClientAsync(token)
                    .ConfigureAwait(false);
                ConnectionCount++;
                tcpClient.Client.ReceiveTimeout = 5000;
                CapturedHandshakeBytes = CaptureClientHello(tcpClient.Client);
                using var sslStream = new SslStream(tcpClient.GetStream(), leaveInnerStreamOpen: false);
                try
                {
                    await sslStream.AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _serverCertificate,
                            ClientCertificateRequired = false,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        },
                        token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 客户端在系统证书校验处拒绝证书并中止握手时，服务端没有进入 HTTP 层；
                    // HttpRequest 保持为空正是失败用例要锁住的证据。
                    return;
                }

                var requestBytes = await ReadHttpRequestAsync(sslStream, token).ConfigureAwait(false);
                HttpRequest = Encoding.Latin1.GetString(requestBytes);
                if (_responseBody is not null)
                {
                    var bodyBytes = Encoding.UTF8.GetBytes(_responseBody);
                    var headerBytes = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n"
                        + $"Content-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                    await sslStream.WriteAsync(headerBytes, token).ConfigureAwait(false);
                    await sslStream.WriteAsync(bodyBytes, token).ConfigureAwait(false);
                    await sslStream.FlushAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                ServerError = $"{ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                _listener.Stop();
            }
        }

        private static byte[] CaptureClientHello(Socket socket)
        {
            var buffer = new byte[8192];
            try
            {
                var received = socket.Receive(buffer, 0, buffer.Length, SocketFlags.Peek);
                return received > 0 ? buffer.Take(received).ToArray() : [];
            }
            catch (SocketException)
            {
                return [];
            }
        }

        private static async Task<byte[]> ReadHttpRequestAsync(
            SslStream sslStream,
            CancellationToken token)
        {
            using var stream = new MemoryStream();
            var buffer = new byte[4096];
            while (stream.Length < 65_536)
            {
                if (GetExpectedRequestLength(stream.ToArray()) is { } expected
                    && stream.Length >= expected)
                {
                    break;
                }

                var read = await sslStream.ReadAsync(buffer, 0, buffer.Length, token)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                stream.Write(buffer, 0, read);
            }

            return stream.ToArray();
        }

        private static int? GetExpectedRequestLength(byte[] bytes)
        {
            var headerEnd = FindHeaderEnd(bytes);
            if (headerEnd < 0)
            {
                return null;
            }

            var headers = Encoding.Latin1.GetString(bytes, 0, headerEnd);
            var contentLength = 0;
            foreach (var line in headers.Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line["Content-Length:".Length..].Trim(), out var parsed))
                {
                    contentLength = parsed;
                }
            }

            return headerEnd + 4 + contentLength;
        }

        private static int FindHeaderEnd(byte[] bytes)
        {
            for (var i = 0; i + 3 < bytes.Length; i++)
            {
                if (bytes[i] == (byte)'\r'
                    && bytes[i + 1] == (byte)'\n'
                    && bytes[i + 2] == (byte)'\r'
                    && bytes[i + 3] == (byte)'\n')
                {
                    return i;
                }
            }

            return -1;
        }
    }
}
