namespace Pim.Client.Core.Contract;

internal static partial class ContractRequests
{
    internal static readonly (string Method, string Path) Search = ("GET", "/api/v1/search");
    internal static readonly (string Method, string Path) GetRecycleBin = ("GET", "/api/v1/recycle-bin");
    internal static readonly (string Method, string Path) PurgeRecycleBin = ("POST", "/api/v1/recycle-bin/purge");
    internal static readonly (string Method, string Path) RestoreRecycleBin = ("POST", "/api/v1/recycle-bin/restore");
}
