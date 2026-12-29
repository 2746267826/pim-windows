using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public enum WindowsNotificationOperation
{
    Display,
    SilentUpdate,
}

public enum WindowsToastAction
{
    Show,
    Update,
}

public sealed record WindowsNotificationEnvelope(
    Guid NotificationId,
    long? Cursor,
    string? DeviceId,
    WindowsNotificationOperation Operation);

public sealed record WindowsToastCopy(string Title, string Status);

public static class WindowsNotificationPolicy
{
    public const string ToastGroup = "pim-q06";
    private const int MaximumTitleLength = 120;

    public static bool TryParseEnvelope(string json, out WindowsNotificationEnvelope? envelope)
    {
        envelope = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !HasSupportedVersion(root)
                || !TryGetString(root, "notificationId", out var idText)
                || !Guid.TryParse(idText, out var notificationId))
            {
                return false;
            }

            var operation = ParseOperation(root);
            if (operation is null)
            {
                return false;
            }

            long? cursor = null;
            if (TryGetProperty(root, "cursor", out var cursorValue))
            {
                if (!cursorValue.TryGetInt64(out var parsedCursor) || parsedCursor < 0)
                {
                    return false;
                }

                cursor = parsedCursor;
            }

            TryGetString(root, "deviceId", out var deviceId);
            envelope = new WindowsNotificationEnvelope(notificationId, cursor, deviceId, operation.Value);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool IsCategoryEnabled(NotificationPreferenceDto preference, string? categoryKey)
    {
        if (string.Equals(categoryKey, "calendar.task.completed", StringComparison.Ordinal))
        {
            return false;
        }

        if (!preference.PushEnabled || !preference.SystemPermissionGranted
            || string.IsNullOrWhiteSpace(categoryKey))
        {
            return false;
        }

        if (preference.Categories?.TryGetValue(categoryKey, out var configured) == true)
        {
            return configured;
        }

        return categoryKey switch
        {
            "notes.summary_ready" => preference.NoteDerivedCompleted,
            "notes.transcription_attention" => preference.NoteTranscriptionCompleted,
            "notes.organizing_review" => preference.NoteDerivedCompleted,
            "calendar.reminder_due" => preference.CalendarReminder,
            _ => false,
        };
    }

    public static WindowsToastAction GetToastAction(WindowsNotificationOperation operation)
        => operation == WindowsNotificationOperation.SilentUpdate
            ? WindowsToastAction.Update
            : WindowsToastAction.Show;

    public static bool ShouldRemoveFromToastHistory(NotificationDto notification)
        => notification.IsRead
            || notification.IsDismissed
            || notification.IsInvalidated
            || notification.IsDeviceSuppressed;

    public static bool ShouldRemoveFromToastHistory(
        NotificationDto notification,
        NotificationPreferenceDto preference)
        => ShouldRemoveFromToastHistory(notification)
            || !IsCategoryEnabled(preference, notification.CategoryKey);

    public static bool CanApplySilentUpdateToExistingToast(
        NotificationDto notification,
        NotificationPreferenceDto preference,
        bool hasExistingToast)
        => hasExistingToast
            && !notification.IsDismissed
            && !notification.IsInvalidated
            && !notification.IsDeviceSuppressed
            && IsCategoryEnabled(preference, notification.CategoryKey);

    public static string GetToastTag(Guid notificationId)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(notificationId.ToString("D")));
        return Convert.ToHexString(digest.AsSpan(0, 8));
    }

    public static WindowsToastCopy CreateToastCopy(NotificationDto notification)
    {
        var title = SanitizeTitle(notification.Title);
        var status = notification.CategoryKey switch
        {
            "notes.summary_ready" => "总结已就绪",
            "notes.transcription_attention" => "转写需要处理",
            "notes.organizing_review" => "整理结果待确认",
            "uploads.attention_digest" => "有上传问题需要处理",
            "calendar.reminder_due" => "日历提醒到期",
            "calendar.task.completed" => "任务状态已更新",
            _ => "有一条新通知",
        };

        return new WindowsToastCopy(title, status);
    }

    private static WindowsNotificationOperation? ParseOperation(JsonElement root)
    {
        if (TryGetProperty(root, "operation", out var operationValue))
        {
            if (operationValue.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return operationValue.GetString() switch
            {
                "display" => WindowsNotificationOperation.Display,
                "silent-update" => WindowsNotificationOperation.SilentUpdate,
                _ => null,
            };
        }

        return TryGetProperty(root, "silentUpdate", out var silentUpdate)
            && (silentUpdate.ValueKind == JsonValueKind.True || silentUpdate.ValueKind == JsonValueKind.False)
                ? silentUpdate.GetBoolean()
                    ? WindowsNotificationOperation.SilentUpdate
                    : WindowsNotificationOperation.Display
                : null;
    }

    private static bool HasSupportedVersion(JsonElement root)
    {
        if (TryGetProperty(root, "schemaVersion", out var schemaVersion))
        {
            return schemaVersion.TryGetInt32(out var parsed) && parsed == 1;
        }

        if (TryGetProperty(root, "protocolVersion", out var protocolVersion))
        {
            return protocolVersion.ValueKind switch
            {
                JsonValueKind.Number => protocolVersion.TryGetInt32(out var parsed) && parsed == 1,
                JsonValueKind.String => string.Equals(protocolVersion.GetString(), "1", StringComparison.Ordinal),
                _ => false,
            };
        }

        return false;
    }

    private static bool TryGetString(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!TryGetProperty(root, name, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString();
        return !string.IsNullOrWhiteSpace(value);
    }

    private static bool TryGetProperty(JsonElement root, string name, out JsonElement value)
    {
        value = default;
        var found = false;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                if (found)
                {
                    value = default;
                    return false;
                }

                value = property.Value;
                found = true;
            }
        }

        if (!found)
        {
            value = default;
        }

        return found;
    }

    private static string SanitizeTitle(string? title)
    {
        var safeTitle = new string((title ?? string.Empty)
            .Where(character => !char.IsControl(character))
            .ToArray())
            .Trim();

        if (safeTitle.Length > MaximumTitleLength)
        {
            safeTitle = safeTitle[..MaximumTitleLength];
        }

        return string.IsNullOrWhiteSpace(safeTitle) ? "PIM 通知" : safeTitle;
    }
}
