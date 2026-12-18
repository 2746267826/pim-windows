namespace Pim.Client.Core.Contract;

internal static partial class ContractRequests
{
    internal static readonly (string Method, string Path) SearchAppKnowledgeApps = ("GET", "/api/v1/pc/app-knowledge/apps");
    internal static readonly (string Method, string Path) GetAppKnowledgeContexts = ("GET", "/api/v1/pc/app-knowledge/apps/{appId}/contexts");
    internal static readonly (string Method, string Path) SaveAppKnowledgeContext = ("POST", "/api/v1/pc/app-knowledge/contexts");
    internal static readonly (string Method, string Path) DeleteAppKnowledgeContext = ("DELETE", "/api/v1/pc/app-knowledge/contexts/{id}");
    internal static readonly (string Method, string Path) UploadSiteEvents = ("POST", "/api/v1/pc/browser-tt/upload");
    internal static readonly (string Method, string Path) SavePcCategory = ("POST", "/api/v1/pc/categories");
    internal static readonly (string Method, string Path) GetPcCategoryTree = ("GET", "/api/v1/pc/categories/tree");
    internal static readonly (string Method, string Path) DeletePcCategory = ("DELETE", "/api/v1/pc/categories/{id}");
    internal static readonly (string Method, string Path) GetPcDetail = ("GET", "/api/v1/pc/detail");
    internal static readonly (string Method, string Path) UploadKeystatsSample = ("POST", "/api/v1/pc/keystats/samples");
    internal static readonly (string Method, string Path) UploadKeystatsSnapshot = ("POST", "/api/v1/pc/keystats/upload");
    internal static readonly (string Method, string Path) ReportTrackerHealth = ("POST", "/api/v1/pc/tracker/health");
    internal static readonly (string Method, string Path) UploadTrackerEvents = ("POST", "/api/v1/pc/tracker/upload");
}
