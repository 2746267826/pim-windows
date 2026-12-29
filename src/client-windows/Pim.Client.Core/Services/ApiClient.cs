using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

/// <summary>
/// 与 <c>pim-api</c> 的 HTTP 边界。
///
/// <para>
/// 本类**只暴露显式方法签名**：每个方法对应一个契约里的 operation（方法、路径、请求体类型、
/// 响应类型全部来自 <see cref="ContractOperation"/> 与 <c>Pim.Client.Core.Contract</c> 里的生成类型）。
/// 裸字符串 endpoint / <c>object</c> 请求体的公共入口已经不存在 —— 那是「AI 随手编一个路径和
/// 对象塞进去、编译期完全发现不了」的来源。
/// </para>
///
/// <para>
/// 想加接口？按 <c>AGENTS.md</c>「接口契约与门禁」把需求交给后端：先让 <c>pim-api</c> 实现并更新
/// 契约，刷新本仓快照、在 <c>scripts/contract/client-operations.json</c> 里加一条、重新生成，
/// 再在这里加一个方法。<b>不要在本仓造路径、字段或类型。</b>
/// </para>
/// </summary>
public partial class ApiClient
{
    private readonly object _clientSync = new();
    private HttpClient _httpClient;
    private readonly Func<HttpMessageHandler> _messageHandlerFactory;
    private long _clientGeneration;
    private long _externalCredentialGeneration;
    private readonly AsyncLocal<ClientLease?> _operationLease = new();

    /// <summary>
    /// 令牌续期回调（主动到期前续期与 401 被动续期**共用**）。返回 true 表示续期成功。
    /// </summary>
    public Func<Task<bool>>? RenewTokenAsync { get; set; }

    /// <summary>
    /// 令牌是否已进入"到期前必须续期"的窗口（含已过期）。
    /// 每次发请求前先问一次：为真就先续期再发，不再依赖"先 401、再刷新、再重试"
    /// （WO-ISSUES-396-400-20261007 REQ-5 / issue #400）。
    /// </summary>
    public Func<bool>? IsTokenRenewalDue { get; set; }

    public event Action<string, long>? RequestTiming;

    /// <summary>
    /// Raised when an explicit deployment or external credential change invalidates
    /// long-running operation scopes. Natural token renewal does not raise it.
    /// </summary>
    public event Action? ExternalScopeChanged;

    /// <summary>续期串行闸门：同一时刻只允许一次真实续期，其余调用等待并复用结果。</summary>
    private readonly SemaphoreSlim _tokenRenewalGate = new(1, 1);

    /// <summary>续期请求自身发起的嵌套调用不得再触发续期（否则会无限递归）。</summary>
    private static readonly AsyncLocal<bool> InsideTokenRenewal = new();

    /// <summary>每次成功续期自增；用于判断"我这边的 401 是不是已经被别人续好了"。</summary>
    private long _tokenRenewalVersion;

    public ApiClient()
        : this(null)
    {
    }

    /// <param name="messageHandlerFactory">
    /// 传输层工厂。生产传 null（用 <see cref="HttpClientHandler"/>）；
    /// 测试注入桩 handler 以覆盖"刷新失败/401/重试"这类链路行为。
    /// 每次重建 HttpClient（<see cref="SetBaseUrl"/>）都会重新调用它。
    /// </param>
    public ApiClient(Func<HttpMessageHandler>? messageHandlerFactory)
    {
        _messageHandlerFactory = messageHandlerFactory ?? CreateDefaultHandler;
        var initialServerUrl = ServerUrlPolicy.TryNormalize(
            ClientDefaults.DefaultServerUrl,
            out var normalized,
            out _)
            ? normalized
            : ServerUrlPolicy.LocalDevelopmentUrl;
        _httpClient = new HttpClient(_messageHandlerFactory())
        {
            BaseAddress = BuildApiBaseAddress(initialServerUrl)
        };
    }

    public void SetBaseUrl(string baseUrl)
    {
        var normalized = ServerUrlPolicy.Normalize(baseUrl);
        var uri = BuildApiBaseAddress(normalized);
        var scopeChanged = false;
        lock (_clientSync)
        {
            var previous = _httpClient;

            // Build a fresh HttpClient so changing the deployment identity can
            // never redirect an already-started request or its auth retry.
            var newClient = new HttpClient(_messageHandlerFactory()) { BaseAddress = uri };

            // Credentials belong to one canonical API deployment, including its
            // PathBase. A host-only comparison would leak a token when the same
            // host serves another deployment under a different path.
            if (SameCanonicalApiRoot(previous.BaseAddress, uri)
                && previous.DefaultRequestHeaders.Authorization is { } auth)
            {
                newClient.DefaultRequestHeaders.Authorization = auth;
            }

            _httpClient = newClient;
            _clientGeneration++;
            scopeChanged = true;
            previous.Dispose();
        }

        if (scopeChanged)
        {
            ExternalScopeChanged?.Invoke();
        }
    }

    public string CurrentBaseUrl
    {
        get
        {
            lock (_clientSync)
            {
                return _httpClient.BaseAddress?.ToString().TrimEnd('/') ?? "";
            }
        }
    }

    internal (long Client, long Credential) CurrentScopeGeneration
    {
        get
        {
            lock (_clientSync)
            {
                return (_clientGeneration, _externalCredentialGeneration);
            }
        }
    }

    internal bool IsSameDeployment(string baseUrl)
    {
        var normalized = NormalizeServerUrl(baseUrl);
        var uri = new Uri(normalized.TrimEnd('/') + "/api/v1/");
        lock (_clientSync)
        {
            return SameCanonicalApiRoot(_httpClient.BaseAddress, uri);
        }
    }

    public static string NormalizeServerUrl(string baseUrl)
        => ServerUrlPolicy.Normalize(baseUrl);

    /// <summary>
    /// 生产传输层：不自动跟随重定向（避免把 Authorization 送到另一个 origin），
    /// 不保存 Cookie（API 只用 Bearer），也不读取系统代理（与原行为一致）。
    /// </summary>
    internal static HttpClientHandler CreateDefaultHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    };

    private static Uri BuildApiBaseAddress(string normalizedServerUrl) =>
        new(normalizedServerUrl.TrimEnd('/') + "/api/v1/");

    public void SetAccessToken(string token)
    {
        var scopeChanged = false;
        lock (_clientSync)
        {
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", token);
            if (!InsideTokenRenewal.Value)
            {
                _externalCredentialGeneration++;
                scopeChanged = true;
            }
        }

        if (scopeChanged)
        {
            ExternalScopeChanged?.Invoke();
        }
    }

    public void ClearAccessToken()
    {
        var scopeChanged = false;
        lock (_clientSync)
        {
            _httpClient.DefaultRequestHeaders.Authorization = null;
            if (!InsideTokenRenewal.Value)
            {
                _externalCredentialGeneration++;
                scopeChanged = true;
            }
        }

        if (scopeChanged)
        {
            ExternalScopeChanged?.Invoke();
        }
    }

    // -----------------------------------------------------------------------
    // 接口边界：每个方法 = 契约里的一个 operation
    //
    // 路径来自 ContractOperations（生成物，CI 逐字节对照契约复核），请求/响应类型来自
    // Contract 命名空间下的生成类型。方法名与 operation 的对应关系登记在
    // scripts/contract/client-operations.json，tests/ClientWindows/ContractBoundaryTests.cs 会核对。
    // -----------------------------------------------------------------------

    // -----------------------------------------------------------------------
    // 内部实现：只接受生成物里的 operation，平静态类型化的请求体
    // -----------------------------------------------------------------------

    private Task<TResponse?> SendJsonAsync<TResponse>(
        ContractOperation operation,
        object body,
        CancellationToken ct,
        bool allowTokenRenewal = true,
        (string Name, string? Value)[]? headerValues = null)
        => SendAsync<TResponse>(
            operation, null, body, ct, allowTokenRenewal, headerValues: headerValues);

    private async Task<TResponse?> SendAsync<TResponse>(
        ContractOperation operation,
        (string Name, string Value)[]? routeValues,
        object? body,
        CancellationToken ct,
        bool allowTokenRenewal = true,
        (string Name, string? Value)[]? queryValues = null,
        bool logRouteTemplate = false,
        (string Name, string? Value)[]? headerValues = null)
    {
        var relativePath = operation.Resolve(routeValues ?? [])
            + operation.ResolveQuery(queryValues ?? []);
        var requestHeaders = ValidateRequestHeaders(operation, headerValues);

        var clientLease = CaptureClientLease();
        var captureNoteError = operation == ContractOperation.Search
            || operation == ContractOperation.BeginNoteMaterialUpload
            || operation == ContractOperation.CompleteNoteMaterialUpload
            || operation == ContractOperation.CreateFileUploadSession
            || operation == ContractOperation.CompleteFileUploadSession
            || operation == ContractOperation.GetFileDownloadUrl;
        return await SendWithAuthRetryAsync<TResponse>(
            () => SendHttpAsync(clientLease.Client, operation, relativePath, body, requestHeaders, ct),
            ct,
            allowTokenRenewal,
            clientLease,
            captureNoteError,
            logRouteTemplate ? $"{operation.HttpMethod} {operation.PathTemplate}" : null);
    }

    private async Task<HttpResponseMessage> SendHttpAsync(
        HttpClient client,
        ContractOperation operation,
        string relativePath,
        object? body,
        IReadOnlyList<KeyValuePair<string, string>> requestHeaders,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod(operation.HttpMethod), relativePath);
        if (body is not null)
        {
            request.Content = System.Net.Http.Json.JsonContent.Create(body);
        }

        foreach (var header in requestHeaders)
        {
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
            {
                throw new InvalidOperationException($"Contract request header {header.Key} could not be applied");
            }
        }

        return await client.SendAsync(request, ct).ConfigureAwait(false);
    }

    private static IReadOnlyList<KeyValuePair<string, string>> ValidateRequestHeaders(
        ContractOperation operation,
        (string Name, string? Value)[]? headerValues)
    {
        if (headerValues is null || headerValues.Length == 0)
        {
            return Array.Empty<KeyValuePair<string, string>>();
        }

        var declared = operation.RequestHeaders.ToDictionary(
            header => header.Name, header => header.Kind, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<KeyValuePair<string, string>>(headerValues.Length);
        foreach (var (name, value) in headerValues)
        {
            if (!declared.TryGetValue(name, out var kind) || !seen.Add(name))
            {
                throw new ArgumentException(
                    $"Request header {name} is undeclared or repeated for {operation.PathTemplate}",
                    nameof(headerValues));
            }

            if (value is null)
            {
                continue;
            }

            if (kind != "plain-string" || value.Length is < 1 or > 160 ||
                value.Any(character => !(char.IsAsciiLetterOrDigit(character) ||
                                         character is '-' or '_' or '.' or ':')))
            {
                throw new ArgumentException(
                    $"Request header {name} has an invalid value for {operation.PathTemplate}",
                    nameof(headerValues));
            }

            result.Add(new KeyValuePair<string, string>(name, value));
        }

        return result;
    }

    private static async Task<HttpResponseMessage> SendNoteMaterialPartHttpAsync(
        HttpClient client,
        string relativePath,
        Stream content,
        long initialPosition,
        CancellationToken ct)
    {
        content.Position = initialPosition;
        using var request = new HttpRequestMessage(HttpMethod.Put, relativePath);
        var body = new StreamContent(new LeaveOpenReadStream(content));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content = body;
        return await client.SendAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<T?> SendWithAuthRetryAsync<T>(
        Func<Task<HttpResponseMessage>> request,
        CancellationToken ct,
        bool allowTokenRenewal,
        ClientLease clientLease,
        bool captureNoteError,
        string? timingLabel = null)
    {
        using var response = await SendResponseWithAuthRetryAsync(
            request,
            ct,
            allowTokenRenewal,
            clientLease,
            timingLabel).ConfigureAwait(false);

        if (captureNoteError && !response.IsSuccessStatusCode)
        {
            var failure = await NoteApiResponseException.ReadAsync(response, ct).ConfigureAwait(false);
            if (failure is not null)
            {
                throw failure;
            }
        }

        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendResponseWithAuthRetryAsync(
        Func<Task<HttpResponseMessage>> request,
        CancellationToken ct,
        bool allowTokenRenewal,
        ClientLease clientLease,
        string? timingLabel = null)
    {
        string DescribeTiming(HttpResponseMessage received) =>
            timingLabel ?? $"{received.RequestMessage?.Method} {received.RequestMessage?.RequestUri}";

        // 到期前主动续期（REQ-5）：令牌进入临期窗口就先换新，再发本次请求。
        if (allowTokenRenewal)
        {
            await EnsureTokenRenewedBeforeRequestAsync(ct);
        }

        var sw = Stopwatch.StartNew();
        // 记下**发送前**的续期代数：收到 401 时用它判断"这次 401 之后有没有别人已经换过令牌"。
        // 不能用"收到 401 时"的代数 —— 那样后来者会误判为"还没人换过"再续期一次，
        // 把前一个请求刚拿到的新令牌又轮换掉，导致它的重试撞上 401（并发下的连锁失败）。
        var versionAtSend = Interlocked.Read(ref _tokenRenewalVersion);
        HttpResponseMessage? response = null;
        try
        {
            response = await StartPinnedRequest(clientLease, request).ConfigureAwait(false);
            var firstHopMs = sw.ElapsedMilliseconds;

            if (allowTokenRenewal
                && response.StatusCode == HttpStatusCode.Unauthorized
                && RenewTokenAsync is not null)
            {
                // 被动兜底：仍然保留"401 → 续期 → 重试一次"，但并发到达的多个 401 只会产生**一次**
                // 真实续期（旧实现用 volatile bool 直接跳过后来者，被跳过的请求拿着旧令牌继续走，
                // 最终 EnsureSuccessStatusCode 抛 401 —— 上传循环把它当"客户端错误"丢掉整批数据）。
                if (await RenewTokenAfterUnauthorizedAsync(versionAtSend, ct))
                {
                    response.Dispose();
                    response = null;
                    sw.Restart();
                    response = await StartPinnedRequest(clientLease, request).ConfigureAwait(false);
                    RequestTiming?.Invoke($"{DescribeTiming(response)} (after refresh)", sw.ElapsedMilliseconds);
                }
                else
                {
                    RequestTiming?.Invoke(DescribeTiming(response), firstHopMs);
                }
            }
            else
            {
                RequestTiming?.Invoke(DescribeTiming(response), firstHopMs);
            }

            if (IsRedirectStatusCode(response.StatusCode))
            {
                // 不跟随重定向：登录/续期请求体里是密码或 refresh token，
                // Authorization 也附着在同一个 HttpClient 上。跟随到另一个 origin
                // 或从 HTTPS 降级到 HTTP 都会把凭据带出当前部署边界。
                response.Dispose();
                throw new HttpRequestException(
                    "服务器返回了重定向，客户端已中止请求；为避免登录凭据被发送到其他地址，"
                    + "不会自动跟随重定向。请把服务器地址改为最终的 HTTPS 地址。");
            }

            return response;
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }

    private ClientLease CaptureClientLease()
    {
        if (_operationLease.Value is { } operationLease)
        {
            EnsureLeaseCurrent(operationLease);
            return operationLease;
        }

        lock (_clientSync)
        {
            return new ClientLease(
                _httpClient,
                _clientGeneration,
                _externalCredentialGeneration);
        }
    }

    /// <summary>
    /// Pins all API calls in the current async flow to one deployment and external
    /// credential snapshot. A natural token refresh may update the bearer token on
    /// the pinned HttpClient; an account/server switch fails before every request.
    /// </summary>
    internal ApiOperationScope BeginOperationScope()
    {
        var lease = CaptureClientLease();
        var previous = _operationLease.Value;
        _operationLease.Value = lease;
        return new ApiOperationScope(this, lease, previous);
    }

    internal void EnsureOperationScopeCurrent()
    {
        if (_operationLease.Value is { } lease)
        {
            EnsureLeaseCurrent(lease);
        }
    }

    private void EnsureLeaseCurrent(ClientLease lease)
    {
        lock (_clientSync)
        {
            if (_clientGeneration != lease.Generation
                || !ReferenceEquals(_httpClient, lease.Client))
            {
                throw new HttpRequestException(
                    "API deployment changed while the operation was in flight; no further request was sent");
            }

            if (_externalCredentialGeneration != lease.ExternalCredentialGeneration)
            {
                throw new HttpRequestException(
                    "API credentials changed while the operation was in flight; no further request was sent");
            }
        }
    }

    private Task<HttpResponseMessage> StartPinnedRequest(
        ClientLease lease,
        Func<Task<HttpResponseMessage>> request)
    {
        lock (_clientSync)
        {
            if (_clientGeneration != lease.Generation
                || !ReferenceEquals(_httpClient, lease.Client))
            {
                throw new HttpRequestException(
                    "API deployment changed while the request was in flight; the request was not sent");
            }

            if (_externalCredentialGeneration != lease.ExternalCredentialGeneration)
            {
                throw new HttpRequestException(
                    "API credentials changed while the request was in flight; the request was not sent");
            }

            return request();
        }
    }

    internal sealed class ApiOperationScope : IDisposable
    {
        private readonly ApiClient _owner;
        private readonly ClientLease _lease;
        private readonly ClientLease? _previous;
        private bool _disposed;

        internal ApiOperationScope(ApiClient owner, ClientLease lease, ClientLease? previous)
        {
            _owner = owner;
            _lease = lease;
            _previous = previous;
        }

        internal (long Client, long Credential) Generation
            => (_lease.Generation, _lease.ExternalCredentialGeneration);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _owner._operationLease.Value = _previous;
        }
    }

    /// <summary>
    /// 发请求前的到期前续期。
    /// 续期失败时**不发**这次请求，而是抛一个不带状态码的 <see cref="HttpRequestException"/>：
    /// 拿已经过期的令牌去请求必然得到 401，而调用方把 401 视为"数据不合格"会丢掉待上报队列
    /// （REQ-5 反面行为要求不得丢队列、不得登出）。无状态码的传输层异常走的是"稍后重试"那条路。
    /// </summary>
    private async Task EnsureTokenRenewedBeforeRequestAsync(CancellationToken ct)
    {
        if (RenewTokenAsync is null || IsTokenRenewalDue?.Invoke() != true)
        {
            return;
        }

        if (InsideTokenRenewal.Value)
        {
            // 续期请求自身：不再触发续期。
            return;
        }

        var versionBefore = Interlocked.Read(ref _tokenRenewalVersion);
        await _tokenRenewalGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Interlocked.Read(ref _tokenRenewalVersion) != versionBefore)
            {
                // 排队期间别人已经续期成功，直接发请求。
                return;
            }

            bool renewed;
            InsideTokenRenewal.Value = true;
            try
            {
                renewed = await RenewTokenAsync().ConfigureAwait(false);
            }
            finally
            {
                InsideTokenRenewal.Value = false;
            }

            if (renewed)
            {
                Interlocked.Increment(ref _tokenRenewalVersion);
                return;
            }

            throw new HttpRequestException(
                "access token renewal failed before request; request was not sent so the pending queue is kept for a later retry");
        }
        finally
        {
            _tokenRenewalGate.Release();
        }
    }

    /// <summary>
    /// 收到 401 之后的续期：串行化 + 复用结果。
    /// <paramref name="versionAtSend"/> 是**发出这个请求之前**的续期代数：
    /// 只要它变了，就说明已经有人换好了令牌，直接重试即可，不再打第二次 /auth/refresh。
    /// 返回 true 表示调用方可以重试本次请求。
    /// </summary>
    private async Task<bool> RenewTokenAfterUnauthorizedAsync(long versionAtSend, CancellationToken ct)
    {
        if (InsideTokenRenewal.Value)
        {
            // 续期请求自身收到 401（refresh token 已失效）：不再递归续期。
            return false;
        }

        await _tokenRenewalGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Interlocked.Read(ref _tokenRenewalVersion) != versionAtSend)
            {
                // 本次请求发出之后已有请求续期成功：重试即可，不再打第二次 refresh。
                return true;
            }

            InsideTokenRenewal.Value = true;
            try
            {
                var renewTokenAsync = RenewTokenAsync;
                if (renewTokenAsync is null
                    || !await renewTokenAsync().ConfigureAwait(false))
                {
                    return false;
                }
            }
            finally
            {
                InsideTokenRenewal.Value = false;
            }

            Interlocked.Increment(ref _tokenRenewalVersion);
            return true;
        }
        finally
        {
            _tokenRenewalGate.Release();
        }
    }

    private static bool SameCanonicalApiRoot(Uri? previous, Uri next)
    {
        if (previous is null)
        {
            return false;
        }

        return string.Equals(previous.Scheme, next.Scheme, StringComparison.OrdinalIgnoreCase)
               && string.Equals(previous.IdnHost, next.IdnHost, StringComparison.OrdinalIgnoreCase)
               && previous.Port == next.Port
               && string.Equals(
                   ApiRootPath(previous.AbsolutePath),
                   ApiRootPath(next.AbsolutePath),
                   StringComparison.Ordinal);
    }

    private static string ApiRootPath(string absolutePath)
    {
        const string apiSuffix = "/api/v1";
        var path = (absolutePath == "/" ? string.Empty : absolutePath).TrimEnd('/');
        if (path.EndsWith(apiSuffix, StringComparison.Ordinal))
        {
            path = path[..^apiSuffix.Length];
        }

        return path.Length == 0 ? "/" : path;
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode)
        => (int)statusCode is >= 300 and < 400;

    private static NativeAsrSegmentHeaders ParseNativeAsrSegmentHeaders(
        HttpResponseMessage response)
    {
        var attemptId = ParseGuidHeader(response, "X-Pim-Attempt-Id");
        var versionId = ParseGuidHeader(response, "X-Pim-Version-Id");
        var leaseId = ParseGuidHeader(response, "X-Pim-Lease-Id");
        var nodeId = ParseGuidHeader(response, "X-Pim-Node-Id");
        var ownerId = RequireSingleHeader(response, "X-Pim-Owner-Id");
        var fencingToken = ParseInt64Header(response, "X-Pim-Fencing-Token");
        if (fencingToken <= 0)
        {
            throw new InvalidDataException("X-Pim-Fencing-Token must be positive");
        }

        var segmentIndex = ParseInt32Header(response, "X-Pim-Segment-Index");
        if (segmentIndex < 0)
        {
            throw new InvalidDataException("X-Pim-Segment-Index must be non-negative");
        }

        var sourceFileIndex = ParseInt32Header(response, "X-Pim-Source-File-Index");
        if (sourceFileIndex < 0)
        {
            throw new InvalidDataException("X-Pim-Source-File-Index must be non-negative");
        }

        var sourceOffsetSamples = ParseInt64Header(response, "X-Pim-Source-Offset-Samples");
        if (sourceOffsetSamples < 0)
        {
            throw new InvalidDataException("X-Pim-Source-Offset-Samples must be non-negative");
        }

        var samples = ParseInt64Header(response, "X-Pim-Samples");
        if (samples <= 0)
        {
            throw new InvalidDataException("X-Pim-Samples must be positive");
        }

        var sourceSha256 = ParseSha256Header(response, "X-Pim-Source-SHA256");
        var contentSha256 = ParseLowercaseSha256Header(response, "X-Content-SHA256");

        return new NativeAsrSegmentHeaders(
            attemptId,
            versionId,
            leaseId,
            nodeId,
            ownerId,
            fencingToken,
            segmentIndex,
            sourceFileIndex,
            sourceOffsetSamples,
            samples,
            sourceSha256,
            contentSha256);
    }

    private static NoteMaterialFileHeaders ParseNoteMaterialFileHeaders(
        HttpResponseMessage response)
    {
        var cacheControl = RequireSingleHeader(response, "Cache-Control");
        var cacheDirectives = cacheControl
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(directive => directive.Split('=', 2)[0].Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!cacheDirectives.Contains("private") || !cacheDirectives.Contains("no-store"))
        {
            throw new InvalidDataException(
                "note material response Cache-Control must be private, no-store");
        }

        var dispositionValue = RequireSingleHeader(response, "Content-Disposition");
        if (!ContentDispositionHeaderValue.TryParse(dispositionValue, out var disposition)
            || !string.Equals(disposition.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "note material response Content-Disposition must be an attachment");
        }

        var rawFileName = (disposition.FileNameStar ?? disposition.FileName)?.Trim().Trim('"');
        var fileName = RequireSafeDownloadFileName(rawFileName);
        var contentSha256 = ParseLowercaseSha256Header(response, "X-Content-SHA256");
        var contentTypeOptions = RequireSingleHeader(response, "X-Content-Type-Options");
        if (!string.Equals(contentTypeOptions, "nosniff", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "note material response X-Content-Type-Options must be nosniff");
        }

        return new NoteMaterialFileHeaders(
            cacheControl,
            dispositionValue,
            fileName,
            contentSha256);
    }

    private static string RequireSafeDownloadFileName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 255
            || value is "." or ".."
            || value.Contains('/')
            || value.Contains('\\')
            || value.Any(char.IsControl))
        {
            throw new InvalidDataException(
                "note material response Content-Disposition has an unsafe filename");
        }

        return value;
    }

    private static string RequireSingleHeader(HttpResponseMessage response, string name)
    {
        // NonValidated preserves the wire value. Typed parsing may split a
        // syntactically single Cache-Control field into multiple elements.
        var materialized = RawHeaderValues(response.Headers, name)
            .Concat(RawHeaderValues(response.Content.Headers, name))
            .ToArray();
        if (materialized.Length != 1 || string.IsNullOrWhiteSpace(materialized[0]))
        {
            throw new InvalidDataException(
                $"response must contain exactly one {name}");
        }

        return materialized[0].Trim();
    }

    private static IEnumerable<string> RawHeaderValues(HttpHeaders headers, string name)
    {
        if (!headers.NonValidated.TryGetValues(name, out var values))
        {
            return [];
        }

        return values.ToArray();
    }

    private static Guid ParseGuidHeader(HttpResponseMessage response, string name)
    {
        var value = RequireSingleHeader(response, name);
        if (!Guid.TryParse(value, out var parsed) || parsed == Guid.Empty)
        {
            throw new InvalidDataException($"{name} is not a non-empty UUID");
        }

        return parsed;
    }

    private static long ParseInt64Header(HttpResponseMessage response, string name)
    {
        var value = RequireSingleHeader(response, name);
        if (!long.TryParse(
                value,
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var parsed))
        {
            throw new InvalidDataException($"{name} is not a valid Int64");
        }

        return parsed;
    }

    private static int ParseInt32Header(HttpResponseMessage response, string name)
    {
        var value = RequireSingleHeader(response, name);
        if (!int.TryParse(
                value,
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var parsed))
        {
            throw new InvalidDataException($"{name} is not a valid Int32");
        }

        return parsed;
    }

    private static string ParseSha256Header(HttpResponseMessage response, string name)
    {
        var value = RequireSingleHeader(response, name);
        if (value.Length != 64
            || value.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new InvalidDataException($"{name} is not a SHA-256 digest");
        }

        return value.ToLowerInvariant();
    }

    private static string ParseLowercaseSha256Header(HttpResponseMessage response, string name)
    {
        var value = RequireSingleHeader(response, name);
        if (value.Length != 64
            || value.Any(character => character is not (>= '0' and <= '9')
                and not (>= 'a' and <= 'f')))
        {
            throw new InvalidDataException($"{name} is not a lowercase SHA-256 digest");
        }

        return value;
    }

    private static Guid RequireGuid(Guid value, string parameterName)
    {
        if (value == Guid.Empty)
        {
            throw new ArgumentException("UUID 不能为空。", parameterName);
        }

        return value;
    }

    private static string RequireSha256Digest(string value, string parameterName)
    {
        if (value is not { Length: 64 }
            || value.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new ArgumentException("SHA-256 必须是 64 位十六进制字符串。", parameterName);
        }

        return value.ToLowerInvariant();
    }

    private static string? FormatQueryDateTime(DateTimeOffset? value)
        => value?.ToString("O", CultureInfo.InvariantCulture);

    internal sealed record ClientLease(
        HttpClient Client,
        long Generation,
        long ExternalCredentialGeneration);
}

public sealed class NoteApiResponseException(
    HttpStatusCode status, int? code, string? correlationId, string? reason, TimeSpan? retryAfter)
    : HttpRequestException($"HTTP {(int)status} {status}", null, status)
{
    public int? Code { get; } = code;
    public string? CorrelationId { get; } = correlationId;
    public string? Reason { get; } = reason;
    public TimeSpan? RetryAfter { get; } = retryAfter;

    internal static async Task<NoteApiResponseException?> ReadAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? correlationId = null;
        if (response.Headers.TryGetValues("X-Correlation-Id", out var values)
            && values.FirstOrDefault() is { Length: > 0 and <= 128 } id
            && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':'))
        {
            correlationId = id;
        }

        int? code = null;
        string? reason = null;
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            try
            {
                using var payload = await response.Content.ReadFromJsonAsync<JsonDocument>(
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (payload?.RootElement is { ValueKind: JsonValueKind.Object } body
                    && body.TryGetProperty("code", out var value)
                    && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var apiCode))
                {
                    code = apiCode;
                    if (body.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                    {
                        reason = message.GetString();
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException)
            {
                // Preserve the HTTP status and header even when the error payload cannot be decoded.
            }
        }

        var retryAfter = response.Headers.RetryAfter?.Delta
            ?? (response.Headers.RetryAfter?.Date is { } retryAt ? retryAt - DateTimeOffset.UtcNow : null);
        var isTemporary = response.StatusCode is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
        return !isTemporary && correlationId is null && code is null
            ? null
            : new NoteApiResponseException(response.StatusCode, code, correlationId, reason, retryAfter);
    }
}

internal sealed class LeaveOpenReadStream : Stream
{
    private readonly Stream _inner;

    public LeaveOpenReadStream(Stream inner)
    {
        _inner = inner;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) =>
        _inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) =>
        _inner.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => _inner.Read(buffer);
    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) =>
        _inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default) =>
        _inner.ReadAsync(buffer, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        // The API client borrows the caller's material stream for each auth retry.
    }

    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed record NativeAsrSegmentHeaders(
    Guid AttemptId,
    Guid VersionId,
    Guid LeaseId,
    Guid NodeId,
    string OwnerIdentity,
    long FencingToken,
    int SegmentIndex,
    int SourceFileIndex,
    long SourceOffsetSamples,
    long Samples,
    string SourceSha256,
    string ContentSha256);

/// <summary>
/// Owned native ASR segment response. Disposing the stream also disposes the
/// underlying HTTP response; callers must not keep the stream after disposal.
/// </summary>
public sealed class NativeAsrSegmentDownload : IAsyncDisposable, IDisposable
{
    private int _disposed;

    internal NativeAsrSegmentDownload(NativeAsrSegmentHeaders headers, Stream content)
    {
        Headers = headers;
        Content = content;
    }

    public NativeAsrSegmentHeaders Headers { get; }

    public Stream Content { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Content.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Content.DisposeAsync().ConfigureAwait(false);
    }
}

public sealed record NoteMaterialFileHeaders(
    string CacheControl,
    string ContentDisposition,
    string FileName,
    string Sha256);

/// <summary>
/// Owned note material response. Disposing the stream also disposes the
/// underlying HTTP response; callers must not keep the stream after disposal.
/// </summary>
public sealed class NoteMaterialFileDownload : IAsyncDisposable, IDisposable
{
    private int _disposed;

    internal NoteMaterialFileDownload(NoteMaterialFileHeaders headers, Stream content)
    {
        Headers = headers;
        Content = content;
    }

    public NoteMaterialFileHeaders Headers { get; }

    public Stream Content { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Content.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Content.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class BoundedHttpResponseStream : Stream
{
    private readonly Stream _inner;
    private HttpResponseMessage? _response;
    private readonly long _maxBytes;
    private readonly string _scope;
    private long _bytesRead;
    private int _disposed;

    public BoundedHttpResponseStream(
        Stream inner,
        HttpResponseMessage response,
        long maxBytes,
        bool ownsResponse,
        string scope = "native ASR segment")
    {
        _inner = inner;
        _response = ownsResponse ? response : null;
        _maxBytes = maxBytes;
        _scope = scope;
    }

    public override bool CanRead => !IsDisposed && _inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _bytesRead;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ThrowIfDisposed();
        var read = _inner.Read(buffer, offset, count);
        Account(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Account(read);
        return read;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeCoreAsync(disposing: true).AsTask().GetAwaiter().GetResult();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await DisposeCoreAsync(disposing: true).ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private async ValueTask DisposeCoreAsync(bool disposing)
    {
        if (!disposing || Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _response, null)?.Dispose();
        }
    }

    private void Account(int bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        _bytesRead = checked(_bytesRead + bytes);
        if (_bytesRead > _maxBytes)
        {
            throw new InvalidDataException(
                $"{_scope} response exceeded the configured content limit");
        }
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
    }
}
