using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.Client.Tests;

public sealed class WindowsNotificationPolicyTests
{
    [Fact]
    public void TryParseEnvelope_UsesExplicitSilentUpdateOperation()
    {
        const string payload = """{"schemaVersion":1,"notificationId":"a1fa13ba-1c2a-4b8e-b1a7-999cb4d317b8","cursor":42,"operation":"silent-update"}""";

        var parsed = WindowsNotificationPolicy.TryParseEnvelope(payload, out var envelope);

        Assert.True(parsed);
        Assert.Equal(WindowsNotificationOperation.SilentUpdate, envelope!.Operation);
        Assert.Equal(42, envelope.Cursor);
    }

    [Fact]
    public void TryParseEnvelope_AcceptsCurrentApiProtocolAndBoolean()
    {
        const string payload = """{"protocolVersion":1,"notificationId":"a1fa13ba-1c2a-4b8e-b1a7-999cb4d317b8","deviceId":"WORKSTATION","silentUpdate":true,"title":"ignored","body":"ignored"}""";

        var parsed = WindowsNotificationPolicy.TryParseEnvelope(payload, out var envelope);

        Assert.True(parsed);
        Assert.Equal(WindowsNotificationOperation.SilentUpdate, envelope!.Operation);
        Assert.Equal("WORKSTATION", envelope.DeviceId);
        Assert.Null(envelope.Cursor);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\":2,\"notificationId\":\"a1fa13ba-1c2a-4b8e-b1a7-999cb4d317b8\",\"operation\":\"display\"}")]
    [InlineData("{\"schemaVersion\":1,\"notificationId\":\"a1fa13ba-1c2a-4b8e-b1a7-999cb4d317b8\"}")]
    [InlineData("{\"schemaVersion\":1,\"notificationId\":\"not-a-guid\",\"operation\":\"display\"}")]
    public void TryParseEnvelope_RejectsUnsupportedOrAmbiguousPayload(string payload)
    {
        Assert.False(WindowsNotificationPolicy.TryParseEnvelope(payload, out _));
    }

    [Fact]
    public void GetToastTag_IsStableBoundedAndDoesNotExposeNotificationId()
    {
        var notificationId = Guid.Parse("a1fa13ba-1c2a-4b8e-b1a7-999cb4d317b8");

        var first = WindowsNotificationPolicy.GetToastTag(notificationId);
        var second = WindowsNotificationPolicy.GetToastTag(notificationId);

        Assert.Equal(first, second);
        Assert.Equal(16, first.Length);
        Assert.DoesNotContain(notificationId.ToString("N"), first, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IsCategoryEnabled_RequiresDevicePushAndPermissionAndDefaultsUnknownOff()
    {
        var preference = CreatePreference(pushEnabled: true, permissionGranted: true);

        Assert.True(WindowsNotificationPolicy.IsCategoryEnabled(preference, "notes.summary_ready"));
        Assert.False(WindowsNotificationPolicy.IsCategoryEnabled(preference, "future.category"));
        Assert.False(WindowsNotificationPolicy.IsCategoryEnabled(
            CreatePreference(pushEnabled: false, permissionGranted: true), "notes.summary_ready"));
        Assert.False(WindowsNotificationPolicy.IsCategoryEnabled(
            CreatePreference(pushEnabled: true, permissionGranted: false), "notes.summary_ready"));
    }

    [Fact]
    public void IsCategoryEnabled_UsesExplicitCategoriesBeforeCompatibilityFields()
    {
        var preference = CreatePreference(pushEnabled: true, permissionGranted: true);
        preference.Categories = new Dictionary<string, bool>
        {
            ["notes.summary_ready"] = false,
            ["uploads.attention_digest"] = true,
        };

        Assert.False(WindowsNotificationPolicy.IsCategoryEnabled(preference, "notes.summary_ready"));
        Assert.True(WindowsNotificationPolicy.IsCategoryEnabled(preference, "uploads.attention_digest"));
    }

    [Fact]
    public void IsCategoryEnabled_AlwaysSuppressesUnconfirmedCompletedTaskPush()
    {
        var preference = CreatePreference(pushEnabled: true, permissionGranted: true);
        preference.Categories = new Dictionary<string, bool>
        {
            ["calendar.task.completed"] = true,
        };

        Assert.False(WindowsNotificationPolicy.IsCategoryEnabled(preference, "calendar.task.completed"));
    }

    [Fact]
    public void ShouldRemoveFromToastHistory_RemovesToastWhenDeviceCategoryIsDisabled()
    {
        var notification = new NotificationDto
        {
            Body = "",
            CategoryKey = "notes.summary_ready",
            CreatedAt = DateTimeOffset.UnixEpoch,
            Cursor = 4,
            Id = "a1fa13ba-1c2a-4b8e-b1a7-999cb4d317b8",
            IsRead = false,
            Title = "会议纪要",
            Type = "note.derived.completed",
        };
        var preference = CreatePreference(pushEnabled: true, permissionGranted: true);
        preference.Categories = new Dictionary<string, bool>
        {
            ["notes.summary_ready"] = false,
        };

        Assert.True(WindowsNotificationPolicy.ShouldRemoveFromToastHistory(notification, preference));
    }

    [Fact]
    public void SilentUpdate_SelectsUpdateOnlyAction()
    {
        Assert.Equal(
            WindowsToastAction.Update,
            WindowsNotificationPolicy.GetToastAction(WindowsNotificationOperation.SilentUpdate));
        Assert.Equal(
            WindowsToastAction.Show,
            WindowsNotificationPolicy.GetToastAction(WindowsNotificationOperation.Display));
    }

    [Fact]
    public void SilentUpdate_CanRefreshReadNotificationOnlyWhileItsLocalToastExists()
    {
        var notification = new NotificationDto
        {
            Body = string.Empty,
            CategoryKey = "notes.summary_ready",
            CreatedAt = DateTimeOffset.UnixEpoch,
            Cursor = 5,
            Id = "a1fa13ba-1c2a-4b8e-b1a7-999cb4d317b8",
            IsRead = true,
            Title = "会议纪要",
            Type = "note.derived.completed",
        };
        var preference = CreatePreference(pushEnabled: true, permissionGranted: true);

        Assert.True(WindowsNotificationPolicy.CanApplySilentUpdateToExistingToast(
            notification, preference, hasExistingToast: true));
        Assert.False(WindowsNotificationPolicy.CanApplySilentUpdateToExistingToast(
            notification, preference, hasExistingToast: false));

        notification.IsDismissed = true;
        Assert.False(WindowsNotificationPolicy.CanApplySilentUpdateToExistingToast(
            notification, preference, hasExistingToast: true));
    }

    [Fact]
    public void ToastCopy_UsesSafeStatusInsteadOfNotificationBody()
    {
        var notification = new NotificationDto
        {
            Body = "private full transcript must not be displayed",
            CategoryKey = "notes.summary_ready",
            CreatedAt = DateTimeOffset.UnixEpoch,
            Cursor = 4,
            Id = "a1fa13ba-1c2a-4b8e-b1a7-999cb4d317b8",
            IsRead = false,
            Title = "会议纪要\n未经审核",
            Type = "note.derived.completed",
        };

        var copy = WindowsNotificationPolicy.CreateToastCopy(notification);

        Assert.Equal("会议纪要未经审核", copy.Title);
        Assert.Equal("总结已就绪", copy.Status);
        Assert.DoesNotContain("private full transcript", copy.Title + copy.Status);
    }

    private static NotificationPreferenceDto CreatePreference(bool pushEnabled, bool permissionGranted)
        => new()
        {
            CalendarReminder = true,
            InAppEnabled = true,
            NoteDerivedCompleted = true,
            NoteTranscriptionCompleted = true,
            PushEnabled = pushEnabled,
            SystemPermissionGranted = permissionGranted,
            TaskCompleted = true,
            UpdatedAt = DateTimeOffset.UnixEpoch,
        };
}
