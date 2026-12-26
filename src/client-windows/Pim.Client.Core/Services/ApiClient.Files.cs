using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public partial class ApiClient
{
    public Task<FileProviderDtoIReadOnlyListApiResponse?> GetFileProvidersAsync(CancellationToken ct = default)
        => SendAsync<FileProviderDtoIReadOnlyListApiResponse>(
            ContractOperation.GetFileProviders, null, null, ct, logRouteTemplate: true);

    public Task<StorageSnapshotDtoApiResponse?> GetFileProviderStorageAsync(
        Guid providerId, CancellationToken ct = default)
        => SendAsync<StorageSnapshotDtoApiResponse>(
            ContractOperation.GetFileProviderStorage,
            [("id", RequireGuid(providerId, nameof(providerId)).ToString("D"))],
            null, ct, logRouteTemplate: true);

    /// <summary>List a directory's immediate children. A missing provider uses the server's list scope.</summary>
    public Task<FileListResponseApiResponse?> GetFileItemsAsync(
        Guid? providerId = null,
        string? directoryPath = null,
        int page = 1,
        int pageSize = 100,
        string? query = null,
        string? sort = null,
        string? order = null,
        string? itemType = null,
        Guid? expectedFolderId = null,
        CancellationToken ct = default)
    {
        ValidateFilePage(page, pageSize);
        return SendFileReadAsync<FileListResponseApiResponse>(
            ContractOperation.GetFileItems, ct,
            queryValues:
            [
                ("path", directoryPath),
                ("providerId", providerId?.ToString("D")),
                ("page", page.ToString(CultureInfo.InvariantCulture)),
                ("pageSize", pageSize.ToString(CultureInfo.InvariantCulture)),
                ("q", query),
                ("sort", sort),
                ("order", order),
                ("type", itemType),
                ("expectedFolderId", expectedFolderId?.ToString("D")),
            ]);
    }

    /// <summary>
    /// Directory pages keep the API's business error envelope. A same-path replacement is
    /// HTTP 409 / code 40901; losing that code would collapse a conflict into a generic
    /// status failure and leave the window without the identity-specific rejection.
    /// </summary>
    private async Task<TResponse?> SendFileReadAsync<TResponse>(
        ContractOperation operation,
        CancellationToken ct,
        (string Name, string? Value)[] queryValues)
    {
        var relativePath = operation.Resolve([]) + operation.ResolveQuery(queryValues);
        var clientLease = CaptureClientLease();
        return await SendWithAuthRetryAsync<TResponse>(
            () => SendHttpAsync(clientLease.Client, operation, relativePath, null, ct),
            ct,
            allowTokenRenewal: true,
            clientLease,
            captureNoteError: true,
            timingLabel: $"GET {operation.PathTemplate}").ConfigureAwait(false);
    }

    /// <summary>Request the preview link for the selected PIM file ID without opening it.</summary>
    public Task<FileLinkDtoApiResponse?> GetFilePreviewUrlAsync(Guid fileId, CancellationToken ct = default)
        => SendAsync<FileLinkDtoApiResponse>(
            ContractOperation.GetFilePreviewUrl, [("id", RequireGuid(fileId, nameof(fileId)).ToString("D"))],
            null, ct, logRouteTemplate: true);

    /// <summary>Request a short-lived download capability for one PIM file.</summary>
    public Task<FileLinkDtoApiResponse?> GetFileDownloadUrlAsync(Guid fileId, CancellationToken ct = default)
        => SendAsync<FileLinkDtoApiResponse>(
            ContractOperation.GetFileDownloadUrl, [("id", RequireGuid(fileId, nameof(fileId)).ToString("D"))],
            null, ct, logRouteTemplate: true);

    public Task<UploadSessionDtoApiResponse?> CreateFileUploadSessionAsync(
        CreateUploadSessionRequest request, CancellationToken ct = default)
        => SendJsonAsync<UploadSessionDtoApiResponse>(ContractOperation.CreateFileUploadSession, request, ct);

    public Task<FileItemDtoApiResponse?> CompleteFileUploadSessionAsync(
        CompleteUploadRequest request, CancellationToken ct = default)
        => SendJsonAsync<FileItemDtoApiResponse>(ContractOperation.CompleteFileUploadSession, request, ct);

    /// <summary>Upload a file through the API relay. Large-file session orchestration lives in FileTransferClient.</summary>
    public async Task<FileItemDtoApiResponse?> UploadFileAsync(
        Guid providerId, string directoryPath, string filePath, CancellationToken ct = default,
        string? targetFileName = null)
    {
        RequireGuid(providerId, nameof(providerId));
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        var fullPath = Path.GetFullPath(filePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("所选文件已不存在。", fullPath);
        if (info.Length > 4L * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(filePath), "超过 4 MiB 的文件必须使用上传会话。");
        var fileName = targetFileName ?? Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(new[] { '/', (char)92 }) >= 0)
            throw new ArgumentException("上传文件名无效。", nameof(targetFileName));

        var lease = CaptureClientLease();
        return await SendWithAuthRetryAsync<FileItemDtoApiResponse>(
            () => SendFileMultipartHttpAsync(lease.Client, providerId, directoryPath, fullPath, fileName, ct),
            ct, true, lease, captureNoteError: true,
            timingLabel: $"POST {ContractOperation.UploadFile.PathTemplate}").ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendFileMultipartHttpAsync(
        HttpClient client, Guid providerId, string directoryPath, string filePath, string fileName, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(providerId.ToString("D")), "providerId");
        var targetPath = directoryPath == "/" ? "/" + fileName : directoryPath.TrimEnd('/') + "/" + fileName;
        form.Add(new StringContent(targetPath), "path");
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        using var file = new StreamContent(stream);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", Path.GetFileName(filePath));
        using var request = new HttpRequestMessage(HttpMethod.Post, ContractOperation.UploadFile.Resolve([])) { Content = form };
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    /// <summary>Query indexed file metadata. Omit the provider to search all connected sources.</summary>
    public Task<FileSearchResultDtoApiResponse?> SearchFilesAsync(
        string query,
        Guid? providerId = null,
        int page = 1,
        int pageSize = 20,
        CancellationToken ct = default)
    {
        ValidateFilePage(page, pageSize);
        return SendAsync<FileSearchResultDtoApiResponse>(
            ContractOperation.SearchFiles, null, null, ct, logRouteTemplate: true,
            queryValues:
            [
                ("q", query),
                ("mode", "keyword"),
                ("providerId", providerId?.ToString("D")),
                ("page", page.ToString(CultureInfo.InvariantCulture)),
                ("pageSize", pageSize.ToString(CultureInfo.InvariantCulture)),
            ]);
    }

    private static void ValidateFilePage(int page, int pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        if (pageSize is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(pageSize));
    }
}
