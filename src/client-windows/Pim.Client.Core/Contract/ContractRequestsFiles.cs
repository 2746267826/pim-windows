namespace Pim.Client.Core.Contract;

internal static partial class ContractRequests
{
    internal static readonly (string Method, string Path) GetFileProviders = ("GET", "/api/v1/files/providers");
    internal static readonly (string Method, string Path) GetFileProviderStorage = ("GET", "/api/v1/files/providers/{id}/storage");
    internal static readonly (string Method, string Path) GetFileItems = ("GET", "/api/v1/files/items");
    internal static readonly (string Method, string Path) GetFilePreviewUrl = ("GET", "/api/v1/files/items/{id}/preview-url");
    internal static readonly (string Method, string Path) GetFileDownloadUrl = ("GET", "/api/v1/files/items/{id}/download-url");
    internal static readonly (string Method, string Path) SearchFiles = ("GET", "/api/v1/files/search");
    internal static readonly (string Method, string Path) UploadFile = ("POST", "/api/v1/files/items/upload");
    internal static readonly (string Method, string Path) CreateFileUploadSession = ("POST", "/api/v1/files/items/upload-session");
    internal static readonly (string Method, string Path) CompleteFileUploadSession = ("POST", "/api/v1/files/items/upload-session/complete");
}
