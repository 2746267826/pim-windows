using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public partial class ApiClient
{
    /// <summary>
    /// <c>GET /api/v1/search?q=&amp;scope=note&amp;match=&amp;sort=&amp;page=&amp;pageSize=&amp;noteFields=</c>。
    /// Matching, grouping, ordering and paging remain server-owned.
    /// </summary>
    public Task<GlobalSearchResultApiResponse?> SearchAsync(
        string query,
        string scope = "note",
        string? match = null,
        string? sort = null,
        int page = 1,
        int pageSize = 20,
        CancellationToken ct = default,
        string? noteFields = null)
    {
        if (page < 1)
            throw new ArgumentOutOfRangeException(nameof(page));
        if (pageSize is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        return SendAsync<GlobalSearchResultApiResponse>(
            ContractOperation.Search,
            null,
            null,
            ct,
            queryValues:
            [
                ("q", query),
                ("scope", scope),
                ("match", match),
                ("sort", sort),
                ("page", page.ToString(CultureInfo.InvariantCulture)),
                ("pageSize", pageSize.ToString(CultureInfo.InvariantCulture)),
                ("noteFields", noteFields),
            ]);
    }

    /// <summary><c>GET /api/v1/recycle-bin</c>。</summary>
    public Task<UnifiedRecycleBinPageDtoApiResponse?> GetRecycleBinAsync(
        string? domain = null,
        string? search = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        if (page < 1)
            throw new ArgumentOutOfRangeException(nameof(page));
        if (pageSize is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        return SendAsync<UnifiedRecycleBinPageDtoApiResponse>(
            ContractOperation.GetRecycleBin,
            null,
            null,
            ct,
            queryValues:
            [
                ("domain", domain),
                ("search", search),
                ("page", page.ToString(CultureInfo.InvariantCulture)),
                ("pageSize", pageSize.ToString(CultureInfo.InvariantCulture)),
            ]);
    }

    /// <summary><c>POST /api/v1/recycle-bin/purge</c>。</summary>
    public Task<RecycleBinBatchReceiptDtoApiResponse?> PurgeRecycleBinAsync(
        RecycleBinPurgeRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<RecycleBinBatchReceiptDtoApiResponse>(
            ContractOperation.PurgeRecycleBin,
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>POST /api/v1/recycle-bin/restore</c>。</summary>
    public Task<UnifiedRecycleBinRestoreResponseApiResponse?> RestoreRecycleBinAsync(
        UnifiedRecycleBinRestoreRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<UnifiedRecycleBinRestoreResponseApiResponse>(
            ContractOperation.RestoreRecycleBin,
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);
}
