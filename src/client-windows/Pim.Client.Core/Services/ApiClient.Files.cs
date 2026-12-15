using System.Globalization;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public partial class ApiClient
{
    public Task<FileProviderDtoIReadOnlyListApiResponse?> GetFileProvidersAsync(CancellationToken ct = default)
        => SendAsync<FileProviderDtoIReadOnlyListApiResponse>(
            ContractOperation.GetFileProviders, null, null, ct, logRouteTemplate: true);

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
