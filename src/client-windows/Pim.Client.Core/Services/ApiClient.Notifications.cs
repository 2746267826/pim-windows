using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public partial class ApiClient
{
    public Task<NotificationCapabilitiesDtoApiResponse?> GetNotificationCapabilitiesAsync(
        CancellationToken ct = default)
        => SendAsync<NotificationCapabilitiesDtoApiResponse>(
            ContractOperation.GetNotificationCapabilities, null, null, ct);

    public Task<NotificationPreferenceDtoApiResponse?> GetNotificationPreferencesAsync(
        string deviceId,
        CancellationToken ct = default)
        => SendAsync<NotificationPreferenceDtoApiResponse>(
            ContractOperation.GetNotificationPreferences, null, null, ct,
            headerValues: [("X-Pim-Device-Id", deviceId)]);

    public Task<NotificationPreferenceDtoApiResponse?> UpdateNotificationPreferencesAsync(
        UpdateNotificationPreferencesRequest request,
        string deviceId,
        CancellationToken ct = default)
        => SendJsonAsync<NotificationPreferenceDtoApiResponse>(
            ContractOperation.UpdateNotificationPreferences, request, ct,
            headerValues: [("X-Pim-Device-Id", deviceId)]);

    public Task<NotificationSubscriptionDtoIReadOnlyListApiResponse?> GetNotificationSubscriptionsAsync(
        CancellationToken ct = default)
        => SendAsync<NotificationSubscriptionDtoIReadOnlyListApiResponse>(
            ContractOperation.GetNotificationSubscriptions, null, null, ct);

    public Task<NotificationSubscriptionDtoApiResponse?> UpsertNotificationSubscriptionAsync(
        CreateNotificationSubscriptionRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<NotificationSubscriptionDtoApiResponse>(
            ContractOperation.UpsertNotificationSubscription, request, ct);

    public Task<NotificationSubscriptionRevokeResponseApiResponse?> RevokeCurrentNotificationSubscriptionAsync(
        RevokeCurrentNotificationSubscriptionRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<NotificationSubscriptionRevokeResponseApiResponse>(
            ContractOperation.RevokeCurrentNotificationSubscription, request, ct);

    public Task<NotificationSubscriptionDtoApiResponse?> RevokeNotificationSubscriptionAsync(
        Guid subscriptionId,
        CancellationToken ct = default)
        => SendAsync<NotificationSubscriptionDtoApiResponse>(
            ContractOperation.RevokeNotificationSubscription,
            [("id", RequireGuid(subscriptionId, nameof(subscriptionId)).ToString("D"))],
            null, ct);

    public Task<NotificationListResponseApiResponse?> GetNotificationsAsync(
        int limit,
        string deviceId,
        long? beforeCursor = null,
        CancellationToken ct = default)
        => SendAsync<NotificationListResponseApiResponse>(
            ContractOperation.GetNotifications, null, null, ct,
            queryValues:
            [
                ("limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("before", beforeCursor?.ToString(System.Globalization.CultureInfo.InvariantCulture))
            ],
            headerValues: [("X-Pim-Device-Id", deviceId)]);

    public Task<NotificationDtoApiResponse?> GetNotificationAsync(
        Guid notificationId,
        string deviceId,
        CancellationToken ct = default)
        => SendAsync<NotificationDtoApiResponse>(
            ContractOperation.GetNotification,
            [("id", RequireGuid(notificationId, nameof(notificationId)).ToString("D"))],
            null, ct, headerValues: [("X-Pim-Device-Id", deviceId)]);

    public Task<NotificationReadResponseApiResponse?> MarkNotificationReadAsync(
        Guid notificationId,
        CancellationToken ct = default)
        => SendAsync<NotificationReadResponseApiResponse>(
            ContractOperation.MarkNotificationRead,
            [("id", RequireGuid(notificationId, nameof(notificationId)).ToString("D"))],
            null, ct);

    public Task<NotificationDismissResponseApiResponse?> MarkNotificationDismissedAsync(
        Guid notificationId,
        string deviceId,
        CancellationToken ct = default)
        => SendAsync<NotificationDismissResponseApiResponse>(
            ContractOperation.MarkNotificationDismissed,
            [("id", RequireGuid(notificationId, nameof(notificationId)).ToString("D"))],
            null, ct, headerValues: [("X-Pim-Device-Id", deviceId)]);

    public Task<NotificationClickedResponseApiResponse?> MarkNotificationClickedAsync(
        Guid notificationId,
        string deviceId,
        CancellationToken ct = default)
        => SendAsync<NotificationClickedResponseApiResponse>(
            ContractOperation.MarkNotificationClicked,
            [("id", RequireGuid(notificationId, nameof(notificationId)).ToString("D"))],
            null, ct, headerValues: [("X-Pim-Device-Id", deviceId)]);
}
