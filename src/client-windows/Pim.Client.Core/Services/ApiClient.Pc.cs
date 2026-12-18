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
    /// <summary><c>POST /api/v1/pc/tracker/upload</c>。</summary>
    public Task<Int32ApiResponse?> UploadTrackerEventsAsync(TrackerEventsUploadRequest request, CancellationToken ct = default)
        => SendJsonAsync<Int32ApiResponse>(ContractOperation.UploadTrackerEvents, request, ct);

    /// <summary><c>GET /api/v1/pc/detail</c>.</summary>
    public Task<TypedDetailQueryResponseApiResponse?> GetPcDetailAsync(
        string? dateFrom = null,
        string? dateTo = null,
        string? dimension = null,
        string? deviceId = null,
        string? appName = null,
        string? categoryName = null,
        string? keyName = null,
        string? eventType = null,
        string? sortBy = null,
        string? sortDir = null,
        string? domain = null,
        string? title = null,
        string? urlFilter = null,
        string? view = null,
        int page = 1,
        int pageSize = 100,
        CancellationToken ct = default)
    {
        if (page < 1)
            throw new ArgumentOutOfRangeException(nameof(page));
        if (pageSize is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        return SendAsync<TypedDetailQueryResponseApiResponse>(
            ContractOperation.GetPcDetail,
            null,
            null,
            ct,
            queryValues:
            [
                ("dateFrom", dateFrom),
                ("dateTo", dateTo),
                ("dimension", dimension),
                ("deviceId", deviceId),
                ("appName", appName),
                ("categoryName", categoryName),
                ("keyName", keyName),
                ("eventType", eventType),
                ("sortBy", sortBy),
                ("sortDir", sortDir),
                ("domain", domain),
                ("title", title),
                ("url", urlFilter),
                ("view", view),
                ("page", page.ToString(CultureInfo.InvariantCulture)),
                ("pageSize", pageSize.ToString(CultureInfo.InvariantCulture)),
            ]);
    }

    /// <summary><c>POST /api/v1/pc/browser-tt/upload</c>。</summary>
    public Task<Int32ApiResponse?> UploadSiteEventsAsync(SiteEventsUploadRequest request, CancellationToken ct = default)
        => SendJsonAsync<Int32ApiResponse>(ContractOperation.UploadSiteEvents, request, ct);

    /// <summary><c>POST /api/v1/pc/tracker/health</c>。</summary>
    public Task<StringApiResponse?> ReportTrackerHealthAsync(TrackerHealthRequest request, CancellationToken ct = default)
        => SendJsonAsync<StringApiResponse>(ContractOperation.ReportTrackerHealth, request, ct);

    /// <summary><c>POST /api/v1/pc/keystats/samples</c>。</summary>
    public Task<StringApiResponse?> UploadKeystatsSampleAsync(KeystatsSampleUploadRequest request, CancellationToken ct = default)
        => SendJsonAsync<StringApiResponse>(ContractOperation.UploadKeystatsSample, request, ct);

    /// <summary><c>POST /api/v1/pc/keystats/upload</c>。</summary>
    public Task<StringApiResponse?> UploadKeystatsSnapshotAsync(KeystatsUploadRequest request, CancellationToken ct = default)
        => SendJsonAsync<StringApiResponse>(ContractOperation.UploadKeystatsSnapshot, request, ct);

    /// <summary><c>GET /api/v1/pc/categories/tree</c>。</summary>
    public Task<CategoryTreeNodeListApiResponse?> GetPcCategoryTreeAsync(CancellationToken ct = default)
        => SendAsync<CategoryTreeNodeListApiResponse>(
            ContractOperation.GetPcCategoryTree,
            null,
            null,
            ct);

    /// <summary><c>POST /api/v1/pc/categories</c>：新增或更新分类树节点。</summary>
    public Task<CategoryTreeNodeApiResponse?> SavePcCategoryAsync(
        CategorySaveRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<CategoryTreeNodeApiResponse>(
            ContractOperation.SavePcCategory,
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>DELETE /api/v1/pc/categories/{id}</c>。</summary>
    public Task<StringApiResponse?> DeletePcCategoryAsync(Guid id, CancellationToken ct = default)
        => SendAsync<StringApiResponse>(
            ContractOperation.DeletePcCategory,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            null,
            ct);

    /// <summary><c>GET /api/v1/pc/app-knowledge/apps?search=...</c>。</summary>
    public Task<AppKnowledgeAppDtoListApiResponse?> SearchAppKnowledgeAppsAsync(
        string? search = null,
        CancellationToken ct = default)
        => SendAsync<AppKnowledgeAppDtoListApiResponse>(
            ContractOperation.SearchAppKnowledgeApps,
            null,
            null,
            ct,
            queryValues: [("search", search)]);

    /// <summary><c>GET /api/v1/pc/app-knowledge/apps/{appId}/contexts</c>。</summary>
    public Task<AppKnowledgeContextDtoListApiResponse?> GetAppKnowledgeContextsAsync(
        Guid appId,
        CancellationToken ct = default)
        => SendAsync<AppKnowledgeContextDtoListApiResponse>(
            ContractOperation.GetAppKnowledgeContexts,
            [("appId", RequireGuid(appId, nameof(appId)).ToString("D"))],
            null,
            ct);

    /// <summary><c>POST /api/v1/pc/app-knowledge/contexts</c>。</summary>
    public Task<AppKnowledgeContextDtoApiResponse?> SaveAppKnowledgeContextAsync(
        SaveAppKnowledgeContextRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<AppKnowledgeContextDtoApiResponse>(
            ContractOperation.SaveAppKnowledgeContext,
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>DELETE /api/v1/pc/app-knowledge/contexts/{id}</c>。</summary>
    public Task<StringApiResponse?> DeleteAppKnowledgeContextAsync(Guid id, CancellationToken ct = default)
        => SendAsync<StringApiResponse>(
            ContractOperation.DeleteAppKnowledgeContext,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            null,
            ct);
}
