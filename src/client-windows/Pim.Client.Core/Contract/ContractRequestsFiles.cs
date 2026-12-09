namespace Pim.Client.Core.Contract;

internal static partial class ContractRequests
{
    internal static readonly (string Method, string Path) GetFileProviders = ("GET", "/api/v1/files/providers");
    internal static readonly (string Method, string Path) GetFileItems = ("GET", "/api/v1/files/items");
    internal static readonly (string Method, string Path) GetFilePreviewUrl = ("GET", "/api/v1/files/items/{id}/preview-url");
    internal static readonly (string Method, string Path) SearchFiles = ("GET", "/api/v1/files/search");
}
