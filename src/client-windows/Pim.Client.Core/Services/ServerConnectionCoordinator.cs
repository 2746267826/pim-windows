using System.Net;

namespace Pim.Client.Core.Services;

public enum ServerConnectFailure
{
    None,
    InvalidAddress,
    SaveFailed,
    Unreachable,
    NotPimService,
    Unexpected
}

public sealed record ServerConnectResult(
    bool Success,
    string? ServerUrl,
    string? ServerVersion,
    ServerConnectFailure Failure,
    string? ErrorMessage)
{
    public static ServerConnectResult Ok(string serverUrl, string? version)
        => new(true, serverUrl, version, ServerConnectFailure.None, null);

    public static ServerConnectResult Fail(ServerConnectFailure failure, string message)
        => new(false, null, null, failure, message);
}

public enum AccountLoginFailure
{
    None,
    ServerNotConfigured,
    MissingCredentials,
    InvalidCredentials,
    AccountDisabled,
    RateLimited,
    Network,
    Unexpected
}

public sealed record AccountLoginResult(
    bool Success,
    AccountLoginFailure Failure,
    string? ErrorMessage)
{
    public static AccountLoginResult Ok() => new(true, AccountLoginFailure.None, null);

    public static AccountLoginResult Fail(AccountLoginFailure failure, string message)
        => new(false, failure, message);
}

/// <summary>
/// L09 首启/设置共用的账号与服务器流程：
/// 规范化地址 → 保存目标 →（目标变化时清除旧会话）→ 用生成物里的匿名版本 operation 探测 PIM API → 登录。
///
/// 这里刻意不接触 WPF；真实控件只负责收集输入和展示结果。
/// </summary>
public sealed class ServerConnectionCoordinator
{
    private readonly AuthService _authService;
    private readonly IAccountPreferencesStore _preferences;
    private readonly Func<ApiClient> _probeClientFactory;
    private readonly Action<string>? _log;

    /// <summary>
    /// 串行化「目标 + 验证状态 + 授权目标」的提交，并用代次丢弃换目标后的迟到探测结果。
    /// </summary>
    private readonly object _commitLock = new();
    private int _connectionEpoch;

    public ServerConnectionCoordinator(
        AuthService authService,
        IAccountPreferencesStore preferences,
        Func<ApiClient> probeClientFactory,
        Action<string>? log = null)
    {
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _probeClientFactory = probeClientFactory ?? throw new ArgumentNullException(nameof(probeClientFactory));
        _log = log;
    }

    public string? CommittedServerUrl
    {
        get
        {
            var stored = _preferences.ReadServerUrl();
            if (string.IsNullOrWhiteSpace(stored))
            {
                return null;
            }

            return ServerUrlPolicy.TryNormalize(stored, out var normalized, out _)
                ? normalized
                : stored.Trim();
        }
    }

    public bool NeedsServerConfiguration => CommittedServerUrl is null || !IsTargetVerified;

    /// <summary>
    /// 当前目标是否已通过匿名版本探测。地址保存成功只是“已选择目标”，
    /// 不能据此打开登录页；只有在同一目标上探测成功后才会变为 true。
    /// </summary>
    public bool IsTargetVerified => CommittedServerUrl is { } committed
        && ServerUrlPolicy.AreSameTarget(
            _preferences.ReadVerifiedServerUrl(),
            committed);

    public string? LastUsername => CommittedServerUrl is { } server
        ? _preferences.ReadLastUsername(server)
        : null;

    public bool IsAuthenticated => _authService.IsAuthenticated;

    public string? CurrentUsername => _authService.CurrentUsername;

    public string SuggestedServerUrl => CommittedServerUrl ?? ClientDefaults.DefaultServerUrl;

    /// <summary>
    /// 首启“连接并继续”和设置页保存共用：先保存目标，再用候选目标做匿名 API 探测。
    /// 保存失败时不发探测、不切换当前会话；保存成功后若目标变化，旧令牌会立刻清除。
    /// </summary>
    public async Task<ServerConnectResult> ConnectAndContinueAsync(
        string? input,
        CancellationToken cancellationToken = default)
    {
        if (!ServerUrlPolicy.TryNormalize(input, out var normalized, out var formatError))
        {
            return ServerConnectResult.Fail(ServerConnectFailure.InvalidAddress, formatError);
        }

        int requestEpoch;
        lock (_commitLock)
        {
            var previousServer = CommittedServerUrl;
            var previousVerified = _preferences.ReadVerifiedServerUrl();
            var targetChanged = previousServer is null
                || !ServerUrlPolicy.AreSameTarget(previousServer, normalized);

            // 所有可能失败的写入都必须在不可逆切换之前完成：先清旧验证，再保存新目标，
            // 最后才切换 AuthService 并清旧会话。旧验证清除失败时磁盘目标、验证记录、
            // 令牌与授权目标都保持原样，也不发起新探测。
            if (targetChanged
                && !_preferences.TryWriteVerifiedServerUrl(string.Empty, out var clearError))
            {
                _log?.Invoke(
                    $"Account connect stage=clear-verification target={normalized} result=failed");
                return ServerConnectResult.Fail(
                    ServerConnectFailure.SaveFailed,
                    string.IsNullOrWhiteSpace(clearError)
                        ? "无法清除旧服务器的连接验证状态，请检查本机配置目录权限"
                        : $"无法清除旧服务器的连接验证状态：{clearError}");
            }

            if (!_preferences.TryWriteServerUrl(normalized, out var saveError))
            {
                if (targetChanged)
                {
                    _preferences.TryWriteVerifiedServerUrl(previousVerified ?? string.Empty, out _);
                }
                _log?.Invoke(
                    $"Account connect stage=save target={normalized} result=failed");
                return ServerConnectResult.Fail(
                    ServerConnectFailure.SaveFailed,
                    string.IsNullOrWhiteSpace(saveError)
                        ? "服务器地址保存失败，请检查本机配置目录权限"
                        : $"服务器地址保存失败：{saveError}");
            }

            try
            {
                _authService.ServerUrl = normalized;
            }
            catch (Exception ex)
            {
                if (targetChanged)
                {
                    // 目标已落盘但授权目标切换失败：回滚磁盘目标，避免配置与运行目标分叉。
                    _preferences.TryWriteServerUrl(previousServer ?? string.Empty, out _);
                    _preferences.TryWriteVerifiedServerUrl(previousVerified ?? string.Empty, out _);
                }
                _log?.Invoke(
                    $"Account connect stage=apply-target target={normalized} result=failed error={ex.GetType().Name}");
                return ServerConnectResult.Fail(
                    ServerConnectFailure.Unexpected,
                    "服务器地址无法应用，请检查地址格式");
            }

            requestEpoch = ++_connectionEpoch;
        }

        try
        {
            var probe = _probeClientFactory();
            probe.SetBaseUrl(normalized);
            var version = await probe.GetApiVersionAsync(cancellationToken).ConfigureAwait(false);
            if (version is null || string.IsNullOrWhiteSpace(version.Version))
            {
                if (!IsCurrentTarget(requestEpoch, normalized))
                {
                    return StaleProbeResult(normalized);
                }
                _log?.Invoke(
                    $"Account connect stage=probe target={normalized} result=invalid-payload");
                ClearVerifiedTarget(requestEpoch, normalized, "invalid-payload");
                return ServerConnectResult.Fail(
                    ServerConnectFailure.NotPimService,
                    "该地址返回的不是可用的 PIM API（版本信息缺失）");
            }

            lock (_commitLock)
            {
                if (!IsCurrentTargetLocked(requestEpoch, normalized))
                {
                    return StaleProbeResult(normalized);
                }

                if (!_preferences.TryWriteVerifiedServerUrl(normalized, out var verifyError))
                {
                    _log?.Invoke(
                        $"Account connect stage=mark-verified target={normalized} result=failed");
                    return ServerConnectResult.Fail(
                        ServerConnectFailure.SaveFailed,
                        string.IsNullOrWhiteSpace(verifyError)
                            ? "服务器已验证，但无法保存连接状态，请检查本机配置目录权限"
                            : $"服务器已验证，但无法保存连接状态：{verifyError}");
                }

                _log?.Invoke(
                    $"Account connect stage=probe target={normalized} result=ok version={version.Version}");
                return ServerConnectResult.Ok(normalized, version.Version);
            }
        }
        catch (HttpRequestException ex)
        {
            if (!IsCurrentTarget(requestEpoch, normalized))
            {
                return StaleProbeResult(normalized);
            }
            _log?.Invoke(
                $"Account connect stage=probe target={normalized} result=failed status={(int?)ex.StatusCode}");
            ClearVerifiedTarget(requestEpoch, normalized, "probe-failed");
            return ServerConnectResult.Fail(
                ServerConnectFailure.Unreachable,
                DescribeProbeFailure(ex));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (!IsCurrentTarget(requestEpoch, normalized))
            {
                return StaleProbeResult(normalized);
            }
            _log?.Invoke(
                $"Account connect stage=probe target={normalized} result=failed error={ex.GetType().Name}");
            ClearVerifiedTarget(requestEpoch, normalized, "probe-failed");
            return ServerConnectResult.Fail(
                ServerConnectFailure.Unreachable,
                "无法连接服务器，请检查地址和网络");
        }
    }

    public async Task<AccountLoginResult> LoginAsync(
        string? username,
        string? password,
        CancellationToken cancellationToken = default)
    {
        var server = CommittedServerUrl;
        if (server is null)
        {
            return AccountLoginResult.Fail(
                AccountLoginFailure.ServerNotConfigured,
                "请先连接 PIM 服务器");
        }

        if (!IsTargetVerified)
        {
            return AccountLoginResult.Fail(
                AccountLoginFailure.ServerNotConfigured,
                "请先连接并验证 PIM 服务器");
        }

        var trimmedUsername = username?.Trim() ?? string.Empty;
        if (trimmedUsername.Length == 0 || string.IsNullOrEmpty(password))
        {
            return AccountLoginResult.Fail(
                AccountLoginFailure.MissingCredentials,
                "请填写用户名或邮箱和密码");
        }

        if (!ServerUrlPolicy.AreSameTarget(_authService.ServerUrl, server))
        {
            try
            {
                _authService.ServerUrl = server;
            }
            catch (Exception ex)
            {
                _log?.Invoke(
                    $"Account login stage=apply-target result=failed error={ex.GetType().Name}");
                return AccountLoginResult.Fail(
                    AccountLoginFailure.Unexpected,
                    "服务器地址无法应用，请重新连接服务器");
            }
        }

        try
        {
            var ok = await _authService.LoginAsync(
                    trimmedUsername,
                    password,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!ok)
            {
                _log?.Invoke("Account login stage=login result=rejected");
                return AccountLoginResult.Fail(
                    AccountLoginFailure.Unexpected,
                    "登录失败，请检查服务器返回");
            }

            cancellationToken.ThrowIfCancellationRequested();
            _preferences.TryWriteLastUsername(server, trimmedUsername, out _);
            _log?.Invoke(
                $"Account login stage=login target={server} result=ok");
            return AccountLoginResult.Ok();
        }
        catch (HttpRequestException ex)
        {
            _log?.Invoke(
                $"Account login stage=login target={server} result=failed status={(int?)ex.StatusCode}");
            return ex.StatusCode switch
            {
                HttpStatusCode.Unauthorized => AccountLoginResult.Fail(
                    AccountLoginFailure.InvalidCredentials,
                    "用户名或邮箱或密码错误"),
                HttpStatusCode.Forbidden => AccountLoginResult.Fail(
                    AccountLoginFailure.AccountDisabled,
                    "账号已停用，请联系管理员"),
                HttpStatusCode.TooManyRequests => AccountLoginResult.Fail(
                    AccountLoginFailure.RateLimited,
                    "登录尝试过于频繁，请稍后再试"),
                _ => AccountLoginResult.Fail(
                    AccountLoginFailure.Network,
                    "无法连接服务器，请检查地址和网络"),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke(
                $"Account login stage=login target={server} result=failed error={ex.GetType().Name}");
            return AccountLoginResult.Fail(
                AccountLoginFailure.Unexpected,
                "登录失败，请稍后重试");
        }
    }

    public void Logout()
    {
        _authService.Logout();
        _log?.Invoke("Account login stage=logout result=ok");
    }

    private bool IsCurrentTarget(int epoch, string target)
    {
        lock (_commitLock)
        {
            return IsCurrentTargetLocked(epoch, target);
        }
    }

    private bool IsCurrentTargetLocked(int epoch, string target)
        => epoch == _connectionEpoch
           && ServerUrlPolicy.AreSameTarget(CommittedServerUrl, target);

    private ServerConnectResult StaleProbeResult(string target)
    {
        _log?.Invoke(
            $"Account connect stage=probe target={target} result=stale-discarded");
        return ServerConnectResult.Fail(
            ServerConnectFailure.Unexpected,
            "服务器目标已更改，本次探测结果已丢弃");
    }

    private void ClearVerifiedTarget(int epoch, string target, string stage)
    {
        lock (_commitLock)
        {
            if (!IsCurrentTargetLocked(epoch, target))
            {
                _log?.Invoke(
                    $"Account connect stage=clear-verification target={target} result=stale-discarded reason={stage}");
                return;
            }

            if (_preferences.TryWriteVerifiedServerUrl(string.Empty, out _))
            {
                return;
            }
        }

        _log?.Invoke(
            $"Account connect stage=clear-verification target={target} result=failed reason={stage}");
    }

    private static string DescribeProbeFailure(HttpRequestException ex)
    {
        var status = (int?)ex.StatusCode;
        if (status is null)
        {
            return "无法连接服务器，请检查地址和网络";
        }

        return status.Value switch
        {
            404 => "该地址不是可用的 PIM 服务（未找到版本接口）",
            403 => "服务器拒绝了连接请求（HTTP 403）",
            429 => "服务器请求过于频繁，请稍后再试（HTTP 429）",
            >= 500 => $"服务器暂时不可用（HTTP {status.Value}）",
            _ => $"服务器返回异常（HTTP {status.Value}）",
        };
    }
}
