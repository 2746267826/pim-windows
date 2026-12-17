using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

/// <summary>Streams ordinary file transfers through the API contract and short-lived provider capabilities.</summary>
public static class FileTransferClient
{
    private const long SimpleUploadLimitBytes = 4L * 1024 * 1024;
    private const long MaximumUploadBytes = 2L * 1024 * 1024 * 1024;
    private const int UploadChunkBytes = 10 * 1024 * 1024;
    private const int MaximumRedirects = 5;
    private const int MaximumNoProgressReplies = 3;

    public sealed record FileFingerprint(long Length, DateTime LastWriteTimeUtc, string Sha256);
    public sealed record UploadCheckpoint(
        string UploadUrl, DateTimeOffset? ExpirationDateTime, long ConfirmedBytes, string? UploadedItemId);

    public static async Task<FileItemDto> UploadAsync(
        ApiClient api, Guid providerId, string directoryPath, string filePath,
        IProgress<long>? uploadedBytes = null, CancellationToken ct = default,
        string? expectedSha256 = null, UploadCheckpoint? checkpoint = null,
        Func<UploadCheckpoint, Task>? checkpointChanged = null, string? targetFileName = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        if (providerId == Guid.Empty) throw new ArgumentException("文件来源标识无效。", nameof(providerId));
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        using var operationScope = api.BeginOperationScope();

        var fullPath = Path.GetFullPath(filePath);
        var file = new FileInfo(fullPath);
        if (!file.Exists) throw new FileNotFoundException("所选文件已不存在。", fullPath);

        // Keep a read-only sharing lease for the full transfer. Other processes may read the
        // file, while a write or delete cannot replace its contents between multipart attempts
        // or upload-session chunks on Windows.
        await using var snapshot = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, true);
        var fingerprint = await FingerprintAsync(snapshot, fullPath, ct).ConfigureAwait(false);
        var length = fingerprint.Length;
        if (length > MaximumUploadBytes) throw new InvalidOperationException("单个文件超过 2 GiB 上传上限。");
        if (expectedSha256 is not null
            && !string.Equals(expectedSha256, fingerprint.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("所选原文件的 SHA-256 内容指纹与队列记录不一致，已停止上传。");
        var remoteFileName = targetFileName ?? Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(remoteFileName)
            || remoteFileName.IndexOfAny(new[] { '/', (char)92 }) >= 0)
            throw new ArgumentException("上传文件名无效。", nameof(targetFileName));

        FileItemDto? result;
        if (length <= SimpleUploadLimitBytes)
        {
            if (checkpoint is not null)
                throw new InvalidOperationException("小文件任务包含无效的分片上传检查点。");
            var reply = await api.UploadFileAsync(providerId, directoryPath, fullPath, ct, remoteFileName).ConfigureAwait(false);
            api.EnsureOperationScopeCurrent();
            result = ReadData(reply?.Code, reply?.Data);
            uploadedBytes?.Report(length);
        }
        else
        {
            result = await UploadBySessionAsync(
                    api, providerId, directoryPath, fullPath, remoteFileName, snapshot, fingerprint,
                    checkpoint, checkpointChanged, uploadedBytes, ct)
                .ConfigureAwait(false);
        }

        return result;
    }

    public static async Task<FileFingerprint> GetFingerprintAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var fullPath = Path.GetFullPath(filePath);
        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
        return await FingerprintAsync(stream, fullPath, ct).ConfigureAwait(false);
    }

    public static async Task<string> DownloadAsync(
        ApiClient api, Guid fileId, Stream destination, long? expectedSize = null,
        IProgress<long>? downloadedBytes = null, CancellationToken ct = default, string? expectedSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        if (fileId == Guid.Empty) throw new ArgumentException("文件标识无效。", nameof(fileId));
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("下载目标流不可写。", nameof(destination));
        using var operationScope = api.BeginOperationScope();

        var reply = await api.GetFileDownloadUrlAsync(fileId, ct).ConfigureAwait(false);
        api.EnsureOperationScopeCurrent();
        var capability = ReadData(reply?.Code, reply?.Data);
        var target = ResolveCapabilityUri(api.CurrentBaseUrl, capability.Url);
        using var client = new HttpClient(ApiClient.CreateDefaultHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        using var response = await SendDownloadRequestAsync(client, target, api.EnsureOperationScopeCurrent, ct)
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            if (IsTemporaryFailure(response.StatusCode))
                throw new FileTransferRetryException(response.StatusCode, ReadRetryAfter(response.Headers));
            throw new HttpRequestException("下载源未返回文件内容。请重新获取下载授权后重试。", null, response.StatusCode);
        }

        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[1024 * 1024];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        while (true)
        {
            var count = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (count == 0) break;
            api.EnsureOperationScopeCurrent();
            await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            total += count;
            downloadedBytes?.Report(total);
        }
        if (expectedSize is { } expected && total != expected)
            throw new IOException($"下载内容长度与文件记录不一致（预期 {expected} 字节，实际 {total} 字节）。");
        if (response.Content.Headers.ContentLength is { } contentLength && total != contentLength)
            throw new IOException($"下载内容长度与传输响应不一致（预期 {contentLength} 字节，实际 {total} 字节）。");
        var actualSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (TryParseSha256(expectedSha256, out var expectedHash)
            && !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actualSha256), expectedHash))
            throw new IOException("下载内容指纹与文件记录不一致，临时文件已丢弃。");
        api.EnsureOperationScopeCurrent();
        return actualSha256;
    }

    private static async Task<HttpResponseMessage> SendDownloadRequestAsync(
        HttpClient client, Uri target, Action ensureOperationScopeCurrent, CancellationToken ct)
    {
        for (var redirectCount = 0; ; redirectCount++)
        {
            ensureOperationScopeCurrent();
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!IsRedirect(response.StatusCode)) return response;

            var location = response.Headers.Location;
            response.Dispose();
            if (redirectCount >= MaximumRedirects)
                throw new HttpRequestException("下载源重定向次数超过限制。请重新获取下载授权后重试。");
            if (location is null)
                throw new HttpRequestException("下载源返回了缺少目标地址的重定向。请重新获取下载授权后重试。");
            target = ResolveRedirectUri(target, location);
        }
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static async Task<FileItemDto> UploadBySessionAsync(
        ApiClient api, Guid providerId, string directoryPath, string filePath, string fileName,
        FileStream source, FileFingerprint fingerprint,
        UploadCheckpoint? checkpoint, Func<UploadCheckpoint, Task>? checkpointChanged,
        IProgress<long>? progress, CancellationToken ct)
    {
        if (checkpoint is null)
        {
            var sessionReply = await api.CreateFileUploadSessionAsync(new CreateUploadSessionRequest
            {
                ProviderId = providerId.ToString("D"),
                Path = directoryPath,
                FileName = fileName,
            }, ct).ConfigureAwait(false);
            api.EnsureOperationScopeCurrent();
            var session = ReadData(sessionReply?.Code, sessionReply?.Data);
            if (!string.Equals(session.FileName, fileName, StringComparison.Ordinal)
                || !string.Equals(session.Path, directoryPath, StringComparison.Ordinal))
                throw new InvalidOperationException("文件服务返回的上传目标与队列目标不一致。");
            checkpoint = new UploadCheckpoint(session.UploadUrl, session.ExpirationDateTime, 0, null);
            if (checkpointChanged is not null)
                await checkpointChanged(checkpoint).ConfigureAwait(false);
        }

        var activeCheckpoint = checkpoint
            ?? throw new InvalidOperationException("文件服务没有返回上传会话。");
        if (activeCheckpoint.ConfirmedBytes < 0 || activeCheckpoint.ConfirmedBytes > fingerprint.Length)
            throw new InvalidOperationException("上传会话的已确认进度无效，已停止续传。");
        if (activeCheckpoint.ExpirationDateTime is { } expiration && expiration <= DateTimeOffset.UtcNow)
            throw new FileUploadSessionExpiredException();

        var target = ResolveCapabilityUri(api.CurrentBaseUrl, activeCheckpoint.UploadUrl);
        using var client = new HttpClient(ApiClient.CreateDefaultHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        var chunk = new byte[UploadChunkBytes];
        var offset = activeCheckpoint.ConfirmedBytes;
        var uploadedItemId = activeCheckpoint.UploadedItemId;
        var noProgressReplies = 0;

        source.Position = 0;
        while (offset < fingerprint.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (source.Length != fingerprint.Length || File.GetLastWriteTimeUtc(filePath) != fingerprint.LastWriteTimeUtc)
                throw new IOException("上传期间原文件发生变化，已停止传输。");
            var count = (int)Math.Min(chunk.Length, fingerprint.Length - offset);
            source.Position = offset;
            await source.ReadExactlyAsync(chunk.AsMemory(0, count), ct).ConfigureAwait(false);
            UploadPartReceipt part;
            try
            {
                api.EnsureOperationScopeCurrent();
                part = await SendPartAsync(client, target, chunk.AsMemory(0, count), offset,
                    offset + count - 1, fingerprint.Length, ct).ConfigureAwait(false);
                api.EnsureOperationScopeCurrent();
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                throw new FileUploadSessionExpiredException();
            }
            if (!string.IsNullOrWhiteSpace(part.Id)) uploadedItemId = part.Id;
            var previousOffset = offset;
            var nextOffset = ParseNextOffset(part.NextExpectedRanges?.FirstOrDefault()) ?? offset + count;
            if (nextOffset < 0 || nextOffset > fingerprint.Length || nextOffset > offset + count)
                throw new IOException("上传服务返回了超出本次分片范围的续传位置，已停止后续分片。");
            if (part.Incomplete && nextOffset == fingerprint.Length)
                throw new IOException("上传源仍报告会话未完成，已停止登记结果。");
            if (nextOffset <= previousOffset)
            {
                if (++noProgressReplies > MaximumNoProgressReplies)
                    throw new IOException("上传源多次未确认分片进度，已停止重试以避免重复发送。");
                await Task.Delay(RetryDelay(noProgressReplies - 1), ct).ConfigureAwait(false);
            }
            else
            {
                noProgressReplies = 0;
            }
            offset = nextOffset;
            activeCheckpoint = activeCheckpoint with { ConfirmedBytes = offset, UploadedItemId = uploadedItemId };
            if (checkpointChanged is not null)
                await checkpointChanged(activeCheckpoint).ConfigureAwait(false);
            progress?.Report(offset);
        }
        if (source.Length != fingerprint.Length || File.GetLastWriteTimeUtc(filePath) != fingerprint.LastWriteTimeUtc)
            throw new IOException("上传期间原文件发生变化，已停止传输。");

        var completed = await api.CompleteFileUploadSessionAsync(new CompleteUploadRequest
        {
            ProviderId = providerId.ToString("D"),
            Path = directoryPath,
            FileName = fileName,
            UploadedItemId = uploadedItemId,
        }, ct).ConfigureAwait(false);
        api.EnsureOperationScopeCurrent();
        return ReadData(completed?.Code, completed?.Data);
    }

    private static async Task<UploadPartReceipt> SendPartAsync(
        HttpClient client, Uri target, ReadOnlyMemory<byte> bytes, long start, long end, long total, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Put, target);
        var content = new ByteArrayContent(bytes.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, total);
        request.Content = content;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PermanentRedirect)
        {
            var range = response.Headers.TryGetValues("Range", out var values)
                ? values.FirstOrDefault()
                : null;
            var nextOffset = ParseGoogleUploadOffset(range);
            return new UploadPartReceipt(null, [$"{nextOffset.ToString(CultureInfo.InvariantCulture)}-"], Incomplete: true);
        }
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Accepted)
        {
            var receipt = await response.Content.ReadFromJsonAsync<UploadPartReceipt>(cancellationToken: ct)
                .ConfigureAwait(false) ?? new UploadPartReceipt(null, null);
            return response.StatusCode == HttpStatusCode.Accepted
                ? receipt with { Incomplete = true }
                : receipt;
        }
        if (IsTemporaryFailure(response.StatusCode))
            throw new FileTransferRetryException(response.StatusCode, ReadRetryAfter(response.Headers));
        throw new HttpRequestException(
            $"上传分片失败，上传源返回 HTTP {(int)response.StatusCode}。", null, response.StatusCode);
    }

    private static Uri ResolveCapabilityUri(string apiBaseUrl, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("文件服务没有返回传输地址。");
        var apiBase = new Uri(apiBaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        Uri target;
        var isSameOriginRelative = !Uri.TryCreate(raw, UriKind.Absolute, out var absolute);
        if (!isSameOriginRelative)
        {
            target = absolute!;
            if (!string.Equals(target.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("文件服务返回的外部传输地址必须使用 HTTPS。");
        }
        else
        {
            if (raw.Length < 2 || raw[0] != '/' || raw[1] is '/' || raw[1] == (char)92)
                throw new InvalidOperationException("文件服务返回了无效的同源传输路径。");
            target = new Uri(apiBase.GetLeftPart(UriPartial.Authority) + raw, UriKind.Absolute);
        }

        if (!target.IsAbsoluteUri || string.IsNullOrWhiteSpace(target.Host)
            || !string.IsNullOrEmpty(target.UserInfo) || !string.IsNullOrEmpty(target.Fragment))
            throw new InvalidOperationException("文件服务返回的传输地址包含不允许的凭据或片段。");
        var sameOrigin = string.Equals(target.GetLeftPart(UriPartial.Authority), apiBase.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
        if (isSameOriginRelative && !sameOrigin)
            throw new InvalidOperationException("同源传输地址解析到了其他主机。");
        if ((!string.Equals(target.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(target.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            || (!isSameOriginRelative && !string.Equals(target.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("文件服务返回了不支持的传输协议。");
        return target;
    }

    internal static Uri ResolveRedirectUri(Uri currentUri, Uri location)
    {
        var target = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
        if (!target.IsAbsoluteUri || string.IsNullOrWhiteSpace(target.Host)
            || (!string.Equals(target.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(target.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            || !string.IsNullOrEmpty(target.UserInfo) || !string.IsNullOrEmpty(target.Fragment))
            throw new InvalidOperationException("下载源返回了不安全的重定向地址。");

        var sameOrigin = string.Equals(
            target.GetLeftPart(UriPartial.Authority), currentUri.GetLeftPart(UriPartial.Authority),
            StringComparison.OrdinalIgnoreCase);
        if ((!string.Equals(target.Scheme, "https", StringComparison.OrdinalIgnoreCase) && !sameOrigin)
            || (string.Equals(currentUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(target.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("下载源重定向必须保持 HTTPS，或继续访问同源本机服务。");
        return target;
    }

    private static async Task<FileFingerprint> FingerprintAsync(FileStream source, string path, CancellationToken ct)
    {
        var length = source.Length;
        var modified = File.GetLastWriteTimeUtc(path);
        source.Position = 0;
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(source, ct).ConfigureAwait(false)).ToLowerInvariant();
        if (source.Length != length || File.GetLastWriteTimeUtc(path) != modified)
            throw new IOException("读取原文件指纹时文件发生变化，已停止上传。");
        source.Position = 0;
        return new FileFingerprint(length, modified, digest);
    }

    private static bool TryParseSha256(string? value, out byte[] hash)
    {
        hash = Array.Empty<byte>();
        if (value is null || value.Length != 64) return false;
        try
        {
            hash = Convert.FromHexString(value);
            return hash.Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static long? ParseNextOffset(string? range)
    {
        if (string.IsNullOrWhiteSpace(range)) return null;
        if (range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return ParseGoogleUploadOffset(range);
        var separator = range.IndexOf('-');
        var value = separator < 0 ? range : range[..separator];
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
            ? offset : throw new IOException("上传服务返回无效的续传位置。");
    }

    internal static long ParseGoogleUploadOffset(string? range)
    {
        if (string.IsNullOrWhiteSpace(range)) return 0;
        const string prefix = "bytes=";
        if (!range.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new IOException("上传服务返回无效的续传范围。");
        var value = range[prefix.Length..];
        var separator = value.IndexOf('-');
        if (separator <= 0
            || !long.TryParse(value[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            || !long.TryParse(value[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var end)
            || start != 0 || end < start || end == long.MaxValue)
            throw new IOException("上传服务返回无效的续传范围。");
        return end + 1;
    }

    private static TimeSpan RetryDelay(int attempt) => TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(attempt, 4)));
    private static bool IsTemporaryFailure(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    private static TimeSpan? ReadRetryAfter(HttpResponseHeaders headers) =>
        headers.RetryAfter?.Delta
        ?? (headers.RetryAfter?.Date is { } retryAt ? retryAt - DateTimeOffset.UtcNow : null);

    private static T ReadData<T>(int? code, T? data) where T : class => code == 0 && data is not null
        ? data : throw new InvalidOperationException(code is > 0 ? $"文件服务返回错误码 {code}。" : "文件服务没有返回所需数据。");

    private sealed record UploadPartReceipt(
        string? Id, IReadOnlyList<string>? NextExpectedRanges, bool Incomplete = false);
}

public sealed class FileUploadSessionExpiredException()
    : HttpRequestException("上传会话已过期，需要先核对远端结果再继续。", null, HttpStatusCode.Gone);

public sealed class FileTransferRetryException(HttpStatusCode status, TimeSpan? retryAfter)
    : HttpRequestException($"文件传输服务返回 HTTP {(int)status}。", null, status)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
