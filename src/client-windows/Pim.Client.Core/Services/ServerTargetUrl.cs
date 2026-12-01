namespace Pim.Client.Core.Services;

/// <summary>
/// 服务器目标地址的唯一规范化入口（L09）。
///
/// Windows 保存的是服务器根地址，请求时由 <see cref="ApiClient"/> 追加 <c>/api/v1/</c>。
/// 用户从 Web 或旧配置里粘贴完整 API 地址时，必须先把 <c>/api/v1</c> 后缀去掉，
/// 否则会得到 <c>/api/v1/api/v1/...</c> 的重复后缀。
/// </summary>
public static class ServerTargetUrl
{
    private const string ApiSuffix = "/api/v1";

    public static bool TryNormalize(
        string? input,
        out string normalized,
        out string error)
    {
        normalized = string.Empty;
        error = string.Empty;

        var trimmed = input?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            error = "请输入服务器地址";
            return false;
        }

        if (trimmed.Contains('\\'))
        {
            error = "服务器地址不能包含反斜杠";
            return false;
        }

        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "http://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "请输入有效的 HTTP 或 HTTPS 服务器地址";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "服务器地址不能包含用户名或密码";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Query))
        {
            error = "服务器地址不能包含查询参数";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            error = "服务器地址不能包含片段";
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(ApiSuffix, StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^ApiSuffix.Length];
        }

        path = path.TrimEnd('/');

        UriBuilder builder;
        try
        {
            builder = new UriBuilder(uri.Scheme, uri.Host, uri.Port);
            if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                builder.Host = "127.0.0.1";
            }
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            error = "请输入有效的 HTTP 或 HTTPS 服务器地址";
            return false;
        }

        var authority = builder.Uri.GetLeftPart(UriPartial.Authority);
        normalized = path.Length == 0 ? authority : authority + path;
        return true;
    }

    /// <summary>
    /// 两个地址是否指向同一个 API 部署（协议、主机、端口与部署子路径都相同）。
    /// </summary>
    public static bool AreSameTarget(string? left, string? right)
    {
        if (!TryNormalize(left, out var normalizedLeft, out _)
            || !TryNormalize(right, out var normalizedRight, out _))
        {
            return false;
        }

        return string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase);
    }
}
