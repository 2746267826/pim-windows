namespace Pim.Client.Core.Contract;

internal static partial class ContractRequests
{
    internal static readonly (string Method, string Path) Login = ("POST", "/api/v1/auth/login");
    internal static readonly (string Method, string Path) RefreshToken = ("POST", "/api/v1/auth/refresh");
}
