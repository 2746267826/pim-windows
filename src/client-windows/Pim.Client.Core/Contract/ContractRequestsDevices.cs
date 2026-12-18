namespace Pim.Client.Core.Contract;

internal static partial class ContractRequests
{
    internal static readonly (string Method, string Path) GetClientShellLatest = ("GET", "/api/client/shell/latest");
    internal static readonly (string Method, string Path) ReportDaemonHeartbeat = ("POST", "/api/v1/daemon/heartbeat");
    internal static readonly (string Method, string Path) ReportPlannedOffline = ("POST", "/api/v1/daemon/planned-offline");
    internal static readonly (string Method, string Path) GetEndpointStatuses = ("GET", "/api/v1/endpoints");
    internal static readonly (string Method, string Path) GetEndpointCollectionQuality = ("GET", "/api/v1/endpoints/{deviceId}/collection-quality");
    internal static readonly (string Method, string Path) ReportEndpointHeartbeat = ("POST", "/api/v1/endpoints/{deviceId}/heartbeat");
    internal static readonly (string Method, string Path) SendEndpointNotificationAction = ("POST", "/api/v1/endpoints/{deviceId}/notification-actions");
}
