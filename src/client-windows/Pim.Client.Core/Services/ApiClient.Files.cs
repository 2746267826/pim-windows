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
        CancellationToken ct = default)
    {
        ValidateFilePage(page, pageSize);
        return SendAsync<FileListResponseApiResponse>(
            ContractOperation.GetFileItems, null, null, ct, logRouteTemplate: true,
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
            ]);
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
