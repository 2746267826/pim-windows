using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public enum NotificationReceiptKind
{
    LocalPostAccepted,
    Clicked,
    Dismissed,
}

public sealed record NotificationReceipt(Guid NotificationId, NotificationReceiptKind Kind);

public sealed record NotificationToastPayload(
    Guid NotificationId,
    string ScopeId,
    string Title,
    string Body,
    Uri DetailTarget,
    bool SilentUpdate = false);

public sealed record NotificationToastAction(
    Guid NotificationId,
    string ScopeId,
    NotificationReceiptKind Kind,
    string? DetailUrl);

public sealed record NotificationPushWake(
    string DeviceId,
    Guid NotificationId,
    bool SilentUpdate);

public static class NotificationPushWakeParser
{
    private const int MaximumPayloadLength = 8_192;

    public static bool TryParse(string? content, out NotificationPushWake? wake)
    {
        wake = null;
        if (string.IsNullOrWhiteSpace(content) || content.Length > MaximumPayloadLength)
        {
            return false;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || !HasUniqueProperties(root)
                || !root.TryGetProperty("protocolVersion", out var versionElement)
                || versionElement.ValueKind != System.Text.Json.JsonValueKind.Number
                || !versionElement.TryGetInt32(out var protocolVersion)
                || protocolVersion != 1
                || !root.TryGetProperty("deviceId", out var deviceIdElement)
                || deviceIdElement.ValueKind != System.Text.Json.JsonValueKind.String
                || !root.TryGetProperty("notificationId", out var notificationIdElement)
                || notificationIdElement.ValueKind != System.Text.Json.JsonValueKind.String
                || !Guid.TryParse(notificationIdElement.GetString(), out var notificationId)
                || notificationId == Guid.Empty
                || !root.TryGetProperty("silentUpdate", out var silentUpdateElement)
                || silentUpdateElement.ValueKind is not (System.Text.Json.JsonValueKind.True
                    or System.Text.Json.JsonValueKind.False))
            {
                return false;
            }

            var deviceId = deviceIdElement.GetString();
            if (string.IsNullOrWhiteSpace(deviceId)
                || deviceId.Length > 160
                || deviceId.Any(character => !(char.IsAsciiLetterOrDigit(character)
                    || character is '-' or '_' or '.' or ':')))
            {
                return false;
            }

            wake = new NotificationPushWake(
                deviceId,
                notificationId,
                silentUpdateElement.GetBoolean());
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static bool HasUniqueProperties(System.Text.Json.JsonElement root)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!names.Add(property.Name))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class NotificationInboxCheckpoint
{
    public int Format { get; set; } = 1;
    public bool HasBaseline { get; set; }
    public long HighestCursor { get; set; }
    public List<Guid> PresentedNotificationIds { get; set; } = [];
    public List<NotificationReceipt> PendingReceipts { get; set; } = [];
}

public sealed record NotificationInboxSyncResult(
    bool NotificationsEnabled,
    bool WnsRegistered,
    int ToastHandoffsAccepted,
    int ReceiptsPending);

public interface INotificationInboxApi
{
    IDisposable BeginScope();
    Task<NotificationCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct);
    Task<NotificationPreferenceDto?> GetPreferencesAsync(string? deviceId, CancellationToken ct);
    Task<NotificationPreferenceDto?> UpdatePreferencesAsync(
        string deviceId,
        UpdateNotificationPreferencesRequest request,
        CancellationToken ct);
    Task<NotificationListResponse?> GetInboxAsync(
        string? deviceId,
        int limit,
        long? before,
        CancellationToken ct);
    Task<NotificationDto?> GetNotificationByIdAsync(Guid notificationId, string deviceId, CancellationToken ct);
    Task<NotificationSubscriptionDto?> RegisterSubscriptionAsync(
        CreateNotificationSubscriptionRequest request,
        CancellationToken ct);
    Task<NotificationSubscriptionRevokeResponse?> RevokeCurrentSubscriptionAsync(
        RevokeCurrentNotificationSubscriptionRequest request,
        CancellationToken ct);
    Task<bool> SendReceiptAsync(NotificationReceipt receipt, string deviceId, CancellationToken ct);
}

public interface INotificationToastHost
{
    bool IsPermissionGranted { get; }
    event Action<NotificationToastAction>? Activated;
    event Action<NotificationToastAction>? UserDismissed;
    bool TryPost(NotificationToastPayload notification);
}

public interface INotificationCheckpointStore
{
    NotificationInboxCheckpoint Load(string scopeId);
    void Save(string scopeId, NotificationInboxCheckpoint checkpoint);
}

public sealed class ApiNotificationInboxClient(ApiClient apiClient) : INotificationInboxApi
{
    public IDisposable BeginScope() => apiClient.BeginOperationScope();

    public async Task<NotificationCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct)
        => (await apiClient.GetNotificationCapabilitiesAsync(ct).ConfigureAwait(false))?.Data;

    public async Task<NotificationPreferenceDto?> GetPreferencesAsync(
        string? deviceId,
        CancellationToken ct)
        => (await apiClient.GetNotificationPreferencesAsync(deviceId, ct).ConfigureAwait(false))?.Data;

    public async Task<NotificationPreferenceDto?> UpdatePreferencesAsync(
        string deviceId,
        UpdateNotificationPreferencesRequest request,
        CancellationToken ct)
        => (await apiClient.UpdateNotificationPreferencesAsync(request, deviceId, ct)
            .ConfigureAwait(false))?.Data;

    public async Task<NotificationListResponse?> GetInboxAsync(
        string? deviceId,
        int limit,
        long? before,
        CancellationToken ct)
        => (await apiClient.GetNotificationInboxAsync(deviceId, limit, before, ct)
            .ConfigureAwait(false))?.Data;

    public async Task<NotificationDto?> GetNotificationByIdAsync(
        Guid notificationId,
        string deviceId,
        CancellationToken ct)
        => (await apiClient.GetNotificationByIdAsync(notificationId, deviceId, ct)
            .ConfigureAwait(false))?.Data;

    public async Task<NotificationSubscriptionDto?> RegisterSubscriptionAsync(
        CreateNotificationSubscriptionRequest request,
        CancellationToken ct)
        => (await apiClient.RegisterNotificationSubscriptionAsync(request, ct)
            .ConfigureAwait(false))?.Data;

    public async Task<NotificationSubscriptionRevokeResponse?> RevokeCurrentSubscriptionAsync(
        RevokeCurrentNotificationSubscriptionRequest request,
        CancellationToken ct)
        => (await apiClient.RevokeCurrentNotificationSubscriptionAsync(request, ct)
            .ConfigureAwait(false))?.Data;

    public async Task<bool> SendReceiptAsync(
        NotificationReceipt receipt,
        string deviceId,
        CancellationToken ct)
    {
        return receipt.Kind switch
        {
            NotificationReceiptKind.LocalPostAccepted =>
                (await apiClient.SendNotificationLocalPostAcceptedAsync(
                    receipt.NotificationId, deviceId, ct).ConfigureAwait(false))?.Data is not null,
            NotificationReceiptKind.Clicked =>
                (await apiClient.SendNotificationClickedAsync(
                    receipt.NotificationId, deviceId, ct).ConfigureAwait(false))?.Data is not null,
            NotificationReceiptKind.Dismissed =>
                (await apiClient.SendNotificationDismissedAsync(
                    receipt.NotificationId, deviceId, ct).ConfigureAwait(false))?.Data is not null,
            _ => throw new ArgumentOutOfRangeException(nameof(receipt)),
        };
    }
}
