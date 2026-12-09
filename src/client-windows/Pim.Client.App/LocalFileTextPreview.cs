using System.IO;
using System.Net.Http;
using System.Text;

namespace Pim.Client.App;

internal static class LocalFileTextPreview
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    // The signed grant is the only credential for this hop. Never reuse the authenticated ApiClient.
    private static readonly HttpClient Reader = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    });

    internal static Uri ResolveLocalGrant(string apiBase, string link)
    {
        if (!Uri.TryCreate(apiBase, UriKind.Absolute, out var root)
            || !(root.Scheme == Uri.UriSchemeHttps || (root.Scheme == Uri.UriSchemeHttp && root.IsLoopback))
            || !string.IsNullOrEmpty(root.UserInfo) || !string.IsNullOrEmpty(root.Query) || !string.IsNullOrEmpty(root.Fragment))
            throw new FileViewException("当前服务器地址不可用于内置存储预览。");
        var contentPath = root.AbsolutePath.TrimEnd('/') + "/files/local/content";
        var prefix = contentPath + "?ticket=";
        if (string.IsNullOrEmpty(link) || !link.StartsWith(prefix, StringComparison.Ordinal)
            || link.Length == prefix.Length
            || !link[prefix.Length..].All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            || !Uri.TryCreate(root, link, out var target)
            || target.GetLeftPart(UriPartial.Authority) != root.GetLeftPart(UriPartial.Authority)
            || target.AbsolutePath != contentPath)
            throw new FileViewException("预览地址与当前服务器的内置存储不符。");
        return target;
    }

    internal static async Task<string> ReadAsync(string apiBase, string link, CancellationToken token)
    {
        var target = ResolveLocalGrant(apiBase, link);
        using var response = await Reader.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, token);
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new FileViewException("预览地址发生跳转，请重新获取预览。");
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new FileViewException("服务器没有返回完整的文本内容。");
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase))
            throw new FileViewException("返回内容的类型与纯文本不符。");
        if (response.Content.Headers.ContentLength is > MaxBytes)
            throw new FileViewException("文本超过 4 MiB 预览上限。");

        await using var source = await response.Content.ReadAsStreamAsync(token);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int length;
        while ((length = await source.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            if (bytes.Length + length > MaxBytes)
                throw new FileViewException("文本超过 4 MiB 预览上限。");
            bytes.Write(buffer, 0, length);
        }
        try
        {
            var text = Utf8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
            return text.StartsWith('\uFEFF') ? text[1..] : text;
        }
        catch (DecoderFallbackException)
        {
            throw new FileViewException("文件不是有效的 UTF-8 文本。");
        }
    }
}
