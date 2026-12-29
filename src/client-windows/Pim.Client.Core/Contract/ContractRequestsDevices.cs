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
    internal static readonly (string Method, string Path) GetNotificationCapabilities = ("GET", "/api/v1/notifications/capabilities");
    internal static readonly (string Method, string Path) GetNotificationPreferences = ("GET", "/api/v1/notifications/preferences");
    internal static readonly (string Method, string Path) UpdateNotificationPreferences = ("PUT", "/api/v1/notifications/preferences");
    internal static readonly (string Method, string Path) GetNotificationSubscriptions = ("GET", "/api/v1/notifications/subscriptions");
    internal static readonly (string Method, string Path) UpsertNotificationSubscription = ("POST", "/api/v1/notifications/subscriptions");
    internal static readonly (string Method, string Path) RevokeCurrentNotificationSubscription = ("POST", "/api/v1/notifications/subscriptions/revoke-current");
    internal static readonly (string Method, string Path) RevokeNotificationSubscription = ("DELETE", "/api/v1/notifications/subscriptions/{id}");
    internal static readonly (string Method, string Path) GetNotifications = ("GET", "/api/v1/notifications");
    internal static readonly (string Method, string Path) GetNotification = ("GET", "/api/v1/notifications/{id}");
    internal static readonly (string Method, string Path) MarkNotificationRead = ("POST", "/api/v1/notifications/{id}/read");
    internal static readonly (string Method, string Path) MarkNotificationDismissed = ("POST", "/api/v1/notifications/{id}/dismiss");
    internal static readonly (string Method, string Path) MarkNotificationClicked = ("POST", "/api/v1/notifications/{id}/clicked");
}
