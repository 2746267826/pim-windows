using System.Globalization;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public partial class ApiClient
{
    public Task<NotificationCapabilitiesDtoApiResponse?> GetNotificationCapabilitiesAsync(
        CancellationToken ct = default)
        => SendAsync<NotificationCapabilitiesDtoApiResponse>(
            ContractOperation.GetNotificationCapabilities, null, null, ct);

    public Task<NotificationPreferenceDtoApiResponse?> GetNotificationPreferencesAsync(
        string? deviceId = null,
        CancellationToken ct = default)
        => SendAsync<NotificationPreferenceDtoApiResponse>(
            ContractOperation.GetNotificationPreferences,
            null,
            null,
            ct,
            requestHeaders: DeviceHeader(deviceId));

    public Task<NotificationPreferenceDtoApiResponse?> UpdateNotificationPreferencesAsync(
        UpdateNotificationPreferencesRequest request,
        string? deviceId = null,
        CancellationToken ct = default)
        => SendJsonAsync<NotificationPreferenceDtoApiResponse>(
            ContractOperation.UpdateNotificationPreferences,
            request,
            ct,
            requestHeaders: DeviceHeader(deviceId));

    public Task<NotificationSubscriptionDtoIReadOnlyListApiResponse?> GetNotificationSubscriptionsAsync(
        CancellationToken ct = default)
        => SendAsync<NotificationSubscriptionDtoIReadOnlyListApiResponse>(
            ContractOperation.GetNotificationSubscriptions, null, null, ct);

    public Task<NotificationSubscriptionDtoApiResponse?> RegisterNotificationSubscriptionAsync(
        CreateNotificationSubscriptionRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<NotificationSubscriptionDtoApiResponse>(
            ContractOperation.RegisterNotificationSubscription, request, ct);

    public Task<NotificationSubscriptionRevokeResponseApiResponse?> RevokeCurrentNotificationSubscriptionAsync(
        RevokeCurrentNotificationSubscriptionRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<NotificationSubscriptionRevokeResponseApiResponse>(
            ContractOperation.RevokeCurrentNotificationSubscription, request, ct);

    public Task<NotificationListResponseApiResponse?> GetNotificationInboxAsync(
        string? deviceId = null,
        int limit = 100,
        long? before = null,
        CancellationToken ct = default)
    {
        if (limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        return SendAsync<NotificationListResponseApiResponse>(
            ContractOperation.GetNotificationInbox,
            null,
            null,
            ct,
            queryValues:
            [
                ("limit", limit.ToString(CultureInfo.InvariantCulture)),
                ("before", before?.ToString(CultureInfo.InvariantCulture)),
            ],
            requestHeaders: DeviceHeader(deviceId));
    }

    public Task<NotificationDtoApiResponse?> GetNotificationByIdAsync(
        Guid id,
        string? deviceId = null,
        CancellationToken ct = default)
        => SendAsync<NotificationDtoApiResponse>(
            ContractOperation.GetNotificationById,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            null,
            ct,
            requestHeaders: DeviceHeader(deviceId));

    public Task<NotificationClickedResponseApiResponse?> SendNotificationClickedAsync(
        Guid id,
        string deviceId,
        CancellationToken ct = default)
        => SendAsync<NotificationClickedResponseApiResponse>(
            ContractOperation.SendNotificationClicked,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            null,
            ct,
            requestHeaders: DeviceHeader(deviceId));

    public Task<NotificationDismissResponseApiResponse?> SendNotificationDismissedAsync(
        Guid id,
        string deviceId,
        CancellationToken ct = default)
        => SendAsync<NotificationDismissResponseApiResponse>(
            ContractOperation.SendNotificationDismissed,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            null,
            ct,
            requestHeaders: DeviceHeader(deviceId));

    public Task<NotificationLocalPostAcceptedResponseApiResponse?> SendNotificationLocalPostAcceptedAsync(
        Guid id,
        string deviceId,
        CancellationToken ct = default)
        => SendAsync<NotificationLocalPostAcceptedResponseApiResponse>(
            ContractOperation.SendNotificationLocalPostAccepted,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            null,
            ct,
            requestHeaders: DeviceHeader(deviceId));

    private static (string Name, string? Value)[] DeviceHeader(string? deviceId)
    {
        if (deviceId is null)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            throw new ArgumentException("设备标识不能为空白", nameof(deviceId));
        }

        return [("X-Pim-Device-Id", deviceId)];
    }
}
