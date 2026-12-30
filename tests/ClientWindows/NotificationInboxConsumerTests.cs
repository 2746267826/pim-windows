using System.Text;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

public sealed class NotificationInboxConsumerTests
{
    private const string ServerUrl = "http://127.0.0.1:5858";
    private const string AccountId = "account-test";
    private const string DeviceId = "PC-TEST";
    private static readonly Uri WnsEndpoint = new("https://notify.windows.com/?token=fake-channel-token");

    [Fact]
    public void PushWakeParserAcceptsOnlyCurrentUnambiguousPayloadShape()
    {
        var notificationId = Guid.NewGuid();
        var payload = $$"""{"protocolVersion":1,"notificationId":"{{notificationId:D}}","deviceId":"PC-TEST","silentUpdate":true}""";

        Assert.True(NotificationPushWakeParser.TryParse(payload, out var wake));
        Assert.Equal(new NotificationPushWake(DeviceId, notificationId, true), wake);
        Assert.False(NotificationPushWakeParser.TryParse(
            $$"""{"protocolVersion":2,"notificationId":"{{notificationId:D}}","deviceId":"PC-TEST","silentUpdate":false}""",
            out _));
        Assert.False(NotificationPushWakeParser.TryParse(
            $$"""{"protocolVersion":1,"protocolVersion":1,"notificationId":"{{notificationId:D}}","deviceId":"PC-TEST","silentUpdate":false}""",
            out _));
        Assert.False(NotificationPushWakeParser.TryParse(new string('x', 8_193), out _));
    }

    [Fact]
    public async Task FirstSyncBaselinesAndUsesAccountAndDeviceScopes()
    {
        var item = Notification(1);
        var api = new FakeNotificationInboxApi { InboxItems = [item] };
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());

        var result = await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        Assert.True(result.NotificationsEnabled);
        Assert.True(result.WnsRegistered);
        Assert.Empty(toastHost.Posts);
        Assert.Equal(new string?[] { null, DeviceId }, api.PreferenceDeviceIds);
        Assert.All(api.InboxDeviceIds, deviceId => Assert.Null(deviceId));
        var subscription = Assert.Single(api.RegisteredSubscriptions);
        Assert.Equal("WNS", subscription.Channel);
        Assert.Equal(DeviceId, subscription.DeviceId);
        Assert.Equal(WnsEndpoint.AbsoluteUri, subscription.Endpoint);
        Assert.Equal(1, api.GetCapabilitiesCount);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task ClosedAccountDeviceOrSystemGatePreventsWnsAndToast(
        bool accountPushEnabled,
        bool devicePushEnabled,
        bool systemPermissionGranted)
    {
        var api = new FakeNotificationInboxApi();
        api.AccountPreferences.PushEnabled = accountPushEnabled;
        api.DevicePreferences.PushEnabled = devicePushEnabled;
        api.DevicePreferences.SystemPermissionGranted = true;
        var toastHost = new FakeNotificationToastHost
        {
            IsPermissionGranted = systemPermissionGranted,
        };
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());

        var result = await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        Assert.False(result.NotificationsEnabled);
        Assert.False(result.WnsRegistered);
        Assert.Empty(toastHost.Posts);
        Assert.Empty(api.RegisteredSubscriptions);
        Assert.Equal(1, api.RevokedSubscriptionCount);
        if (!systemPermissionGranted)
        {
            Assert.Equal(false, Assert.Single(api.UpdatedPreferences).SystemPermissionGranted);
        }
    }

    [Fact]
    public async Task WnsChannelFailureDoesNotBlockAuthenticatedInboxCompensation()
    {
        var api = new FakeNotificationInboxApi();
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        Func<CancellationToken, Task<Uri?>> unavailableChannel = _ =>
            Task.FromException<Uri?>(new InvalidOperationException("WNS unavailable in this process"));

        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, unavailableChannel);
        api.InboxItems = [Notification(1)];
        var result = await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, unavailableChannel);

        Assert.False(result.WnsRegistered);
        Assert.Equal(1, result.ToastHandoffsAccepted);
        Assert.Single(toastHost.Posts);
        Assert.Equal(NotificationReceiptKind.LocalPostAccepted, Assert.Single(api.SentReceipts).Kind);
    }

    [Fact]
    public async Task InAppPreferenceDoesNotDisableSystemPushWhenPushGateIsOpen()
    {
        var api = new FakeNotificationInboxApi();
        api.AccountPreferences.InAppEnabled = false;
        api.DevicePreferences.InAppEnabled = false;
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        var item = Notification(1);
        api.NotificationDetails = [item];
        var result = await consumer.SynchronizeAsync(
            ServerUrl,
            AccountId,
            DeviceId,
            _ => Task.FromResult<Uri?>(WnsEndpoint),
            new NotificationPushWake(DeviceId, Guid.Parse(item.Id), SilentUpdate: false));

        Assert.True(result.NotificationsEnabled);
        Assert.Equal(1, result.ToastHandoffsAccepted);
        Assert.Single(toastHost.Posts);
    }

    [Fact]
    public async Task DeviceInAppPreferenceDoesNotBlockAccountInboxCompensation()
    {
        var api = new FakeNotificationInboxApi { InboxItems = [Notification(1)] };
        api.DevicePreferences.InAppEnabled = false;
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        var item = Notification(2);
        api.InboxItems = [Notification(1), item];
        var result = await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        Assert.Equal(1, result.ToastHandoffsAccepted);
        Assert.Equal(new[] { DeviceId }, api.NotificationDetailDeviceIds);
        Assert.Equal($"{ServerUrl}/native-notes/processing?noteId={item.Id}",
            Assert.Single(toastHost.Posts).DetailTarget.AbsoluteUri);
    }

    [Fact]
    public async Task SubscriptionOwnershipConflictDoesNotBlockInboxCompensation()
    {
        var api = new FakeNotificationInboxApi
        {
            SubscriptionFailure = new HttpRequestException("WNS endpoint belongs to another account"),
        };
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        api.InboxItems = [Notification(1)];
        var result = await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        Assert.False(result.WnsRegistered);
        Assert.Equal(1, result.ToastHandoffsAccepted);
        Assert.Single(toastHost.Posts);
        Assert.Equal(NotificationReceiptKind.LocalPostAccepted, Assert.Single(api.SentReceipts).Kind);
    }

    [Fact]
    public async Task ExplicitSubscriptionRevokeClearsRegistrationCache()
    {
        var api = new FakeNotificationInboxApi();
        var consumer = CreateConsumer(api, new FakeNotificationToastHost(), new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        await consumer.RevokeDeviceSubscriptionAsync(ServerUrl, AccountId, DeviceId);
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        Assert.Equal(1, api.RevokedSubscriptionCount);
        Assert.Equal(2, api.RegisteredSubscriptions.Count);
    }

    [Fact]
    public async Task InboxCompensationPagesEveryNewItemAndQueuesReceiptOnlyAfterHandoff()
    {
        var api = new FakeNotificationInboxApi { InboxItems = [Notification(1)] };
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        api.InboxItems = Enumerable.Range(1, 205).Select(Notification).ToList();
        var result = await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        Assert.Equal(204, result.ToastHandoffsAccepted);
        Assert.Equal(204, toastHost.Posts.Count);
        Assert.Equal(204, api.SentReceipts.Count);
        Assert.All(api.SentReceipts, receipt =>
            Assert.Equal(NotificationReceiptKind.LocalPostAccepted, receipt.Kind));
        Assert.All(api.ReceiptDeviceIds, deviceId => Assert.Equal(DeviceId, deviceId));
        Assert.All(toastHost.Posts, payload => Assert.Equal("笔记总结已就绪", payload.Title));
        Assert.All(toastHost.Posts, payload => Assert.Equal("整理结果可以查看。", payload.Body));
        Assert.DoesNotContain(toastHost.Posts, payload => payload.Body.Contains("笔记已就绪", StringComparison.Ordinal));
        Assert.All(api.InboxDeviceIds, deviceId => Assert.Null(deviceId));
        Assert.Equal(204, api.NotificationDetailDeviceIds.Count);
        Assert.All(api.InboxItems, item => Assert.False(item.IsRead));
    }

    [Fact]
    public async Task FailedFrameworkHandoffDoesNotQueueLocalPostReceiptAndCanRetry()
    {
        var api = new FakeNotificationInboxApi();
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        api.InboxItems = [Notification(2)];
        toastHost.AcceptPosts = false;
        var failed = await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));
        Assert.Equal(0, failed.ToastHandoffsAccepted);
        Assert.Empty(api.SentReceipts);

        toastHost.AcceptPosts = true;
        var retried = await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));
        Assert.Equal(1, retried.ToastHandoffsAccepted);
        Assert.Equal(NotificationReceiptKind.LocalPostAccepted, Assert.Single(api.SentReceipts).Kind);
    }

    [Fact]
    public async Task CategoryGateSkipsDeviceToastWithoutChangingAccountReadState()
    {
        var api = new FakeNotificationInboxApi();
        api.DevicePreferences.Categories!["notes.summary_ready"] = false;
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        var item = Notification(2);
        api.InboxItems = [item];
        var result = await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        Assert.Equal(0, result.ToastHandoffsAccepted);
        Assert.Empty(api.SentReceipts);
        Assert.False(item.IsRead);
    }

    [Fact]
    public async Task AccountCategoryGateSkipsDeviceToast()
    {
        var api = new FakeNotificationInboxApi();
        api.AccountPreferences.Categories!["notes.summary_ready"] = false;
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        api.InboxItems = [Notification(2)];
        var result = await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        Assert.Equal(0, result.ToastHandoffsAccepted);
        Assert.Empty(toastHost.Posts);
        Assert.Empty(api.SentReceipts);
    }

    [Fact]
    public async Task DndDefersInboxCheckpointUntilWindowIsRemoved()
    {
        var api = new FakeNotificationInboxApi { InboxItems = [Notification(1)] };
        api.DevicePreferences.TimeZoneId = "UTC";
        api.DevicePreferences.DndSchedule = Enumerable.Range(0, 7)
            .Select(day => new NotificationDndWindowDto
            {
                DayOfWeek = day,
                Start = "00:00",
                End = "00:00",
            })
            .ToList();
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        api.InboxItems = [Notification(1), Notification(2)];
        var deferred = await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        Assert.Equal(0, deferred.ToastHandoffsAccepted);
        Assert.Empty(toastHost.Posts);
        Assert.Empty(api.SentReceipts);

        api.DevicePreferences.DndSchedule = [];
        var resumed = await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        Assert.Equal(1, resumed.ToastHandoffsAccepted);
        Assert.Equal(Guid.Parse(Notification(2).Id), Assert.Single(toastHost.Posts).NotificationId);
        Assert.Equal(NotificationReceiptKind.LocalPostAccepted, Assert.Single(api.SentReceipts).Kind);
    }

    [Fact]
    public async Task OldSilentWakeUsesInboxPaginationAndKeepsReadSeparate()
    {
        var api = new FakeNotificationInboxApi
        {
            InboxItems = Enumerable.Range(1, 200).Select(Notification).ToList(),
        };
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        var wokenItem = api.InboxItems.Single(item => item.Cursor == 50);
        await consumer.SynchronizeAsync(
            ServerUrl,
            AccountId,
            DeviceId,
            _ => Task.FromResult<Uri?>(WnsEndpoint),
            new NotificationPushWake(DeviceId, Guid.Parse(wokenItem.Id), SilentUpdate: true));

        var posted = Assert.Single(toastHost.Posts);
        Assert.Equal(Guid.Parse(wokenItem.Id), posted.NotificationId);
        Assert.True(posted.SilentUpdate);
        Assert.False(wokenItem.IsRead);
        Assert.Equal(new[] { DeviceId }, api.NotificationDetailDeviceIds);
    }

    [Fact]
    public async Task DuplicateOrdinaryWakeDoesNotRepeatHandoffButSilentUpdateCanReplaceToast()
    {
        var item = Notification(2);
        var api = new FakeNotificationInboxApi { InboxItems = [Notification(1)] };
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));
        api.InboxItems = [Notification(1), item];
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        var wake = new NotificationPushWake(DeviceId, Guid.Parse(item.Id), SilentUpdate: false);
        var duplicate = await consumer.SynchronizeAsync(
            ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint), wake);
        Assert.Equal(0, duplicate.ToastHandoffsAccepted);
        Assert.Single(toastHost.Posts);

        var silentUpdate = await consumer.SynchronizeAsync(
            ServerUrl,
            AccountId,
            DeviceId,
            _ => Task.FromResult<Uri?>(WnsEndpoint),
            wake with { SilentUpdate = true });
        Assert.Equal(1, silentUpdate.ToastHandoffsAccepted);
        Assert.Equal(2, toastHost.Posts.Count);
        Assert.True(toastHost.Posts[^1].SilentUpdate);
    }

    [Fact]
    public async Task WokenNotificationStateIsRecheckedBeforeToastHandoff()
    {
        var item = Notification(7);
        var api = new FakeNotificationInboxApi { InboxItems = [item] };
        var toastHost = new FakeNotificationToastHost();
        var consumer = CreateConsumer(api, toastHost, new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        item.IsRead = true;
        item.IsDeviceSuppressed = true;
        var result = await consumer.SynchronizeAsync(
            ServerUrl,
            AccountId,
            DeviceId,
            _ => Task.FromResult<Uri?>(WnsEndpoint),
            new NotificationPushWake(DeviceId, Guid.Parse(item.Id), SilentUpdate: false));

        Assert.Equal(0, result.ToastHandoffsAccepted);
        Assert.Empty(toastHost.Posts);
        Assert.Empty(api.SentReceipts);
        Assert.Equal(new[] { DeviceId }, api.NotificationDetailDeviceIds);
        Assert.True(item.IsRead);
    }

    [Fact]
    public async Task ClickAndUserDismissQueueIndependentReceiptsWithoutAccountRead()
    {
        var api = new FakeNotificationInboxApi();
        var consumer = CreateConsumer(api, new FakeNotificationToastHost(), new MemoryCheckpointStore());
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));
        var scopeId = NotificationInboxConsumer.CreateScopeId(ServerUrl, AccountId, DeviceId);
        var notificationId = Guid.NewGuid();

        await consumer.RecordActionAsync(scopeId, notificationId, NotificationReceiptKind.Clicked);
        await consumer.RecordActionAsync(scopeId, notificationId, NotificationReceiptKind.Dismissed);
        await consumer.SynchronizeAsync(ServerUrl, AccountId, DeviceId, _ => Task.FromResult<Uri?>(WnsEndpoint));

        Assert.Equal(
            new[] { NotificationReceiptKind.Clicked, NotificationReceiptKind.Dismissed },
            api.SentReceipts.Select(receipt => receipt.Kind));
        Assert.All(api.ReceiptDeviceIds, deviceId => Assert.Equal(DeviceId, deviceId));
    }

    [Fact]
    public void DetailRouterAcceptsNoteAndCalendarRoutesAndRejectsOtherOrigins()
    {
        var router = new NotificationDetailTargetRouter();
        var noteId = Guid.NewGuid();

        Assert.True(router.TryResolve(
            ServerUrl,
            $"/native-notes/processing?noteId={noteId:D}",
            out var noteTarget));
        Assert.Equal($"{ServerUrl}/native-notes/processing?noteId={noteId:D}", noteTarget!.AbsoluteUri);
        Assert.True(router.TryResolve(ServerUrl, "/calendar", out var calendarTarget));
        Assert.Equal($"{ServerUrl}/calendar", calendarTarget!.AbsoluteUri);
        Assert.True(router.TryResolve(ServerUrl, "/reminders", out var reminderTarget));
        Assert.Equal($"{ServerUrl}/reminders", reminderTarget!.AbsoluteUri);
        Assert.True(router.TryResolve(ServerUrl, "/confirmations", out var confirmationsTarget));
        Assert.Equal($"{ServerUrl}/confirmations", confirmationsTarget!.AbsoluteUri);
        var confirmationId = Guid.NewGuid();
        Assert.True(router.TryResolve(
            ServerUrl, $"/confirmations/{confirmationId:D}", out var confirmationTarget));
        Assert.Equal($"{ServerUrl}/confirmations/{confirmationId:D}", confirmationTarget!.AbsoluteUri);
        Assert.False(router.TryResolve(ServerUrl, "https://outside.invalid/calendar", out _));
        Assert.False(router.TryResolve(ServerUrl, "/calendar?token=private", out _));
        Assert.True(router.TryResolve("https://pim.example.test/tenant", "/reminders", out var tenantTarget));
        Assert.Equal("https://pim.example.test/tenant/reminders", tenantTarget!.AbsoluteUri);
        Assert.False(router.TryResolve("https://pim.example.test/tenant", "https://pim.example.test/calendar", out _));
    }

    [Fact]
    public void ProtectedCheckpointStoreRequiresProtectionAndRoundTripsEncryptedBytes()
    {
        var root = Path.Combine(Path.GetTempPath(), "pim-notification-checkpoint-" + Guid.NewGuid().ToString("N"));
        try
        {
            var scopeId = NotificationInboxConsumer.CreateScopeId(ServerUrl, AccountId, DeviceId);
            var protector = new XorTokenProtector(canProtect: true);
            var store = new ProtectedNotificationCheckpointStore(root, protector);
            var checkpoint = new NotificationInboxCheckpoint
            {
                HasBaseline = true,
                HighestCursor = 42,
                PresentedNotificationIds = [Guid.NewGuid()],
                PendingReceipts = [new NotificationReceipt(Guid.NewGuid(), NotificationReceiptKind.Clicked)],
            };

            store.Save(scopeId, checkpoint);
            var persisted = File.ReadAllBytes(Path.Combine(root, $"notification-inbox-{scopeId}.bin"));
            var restored = store.Load(scopeId);
            Assert.Equal(checkpoint.HighestCursor, restored.HighestCursor);
            Assert.Equal(checkpoint.PresentedNotificationIds, restored.PresentedNotificationIds);
            Assert.NotEqual(
                JsonCheckpoint(checkpoint),
                Encoding.UTF8.GetString(persisted));

            var unavailableRoot = root + "-unavailable";
            var unavailableStore = new ProtectedNotificationCheckpointStore(
                unavailableRoot, new XorTokenProtector(canProtect: false));
            Assert.Throws<PlatformNotSupportedException>(() => unavailableStore.Save(scopeId, checkpoint));
            Assert.False(Directory.Exists(unavailableRoot));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(root + "-unavailable")) Directory.Delete(root + "-unavailable", recursive: true);
        }
    }

    private static string JsonCheckpoint(NotificationInboxCheckpoint checkpoint)
        => System.Text.Json.JsonSerializer.Serialize(checkpoint, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        });

    private static NotificationInboxConsumer CreateConsumer(
        FakeNotificationInboxApi api,
        FakeNotificationToastHost toastHost,
        INotificationCheckpointStore checkpointStore)
        => new(api, checkpointStore, toastHost, new NotificationDetailTargetRouter());

    private static NotificationDto Notification(int cursor)
    {
        var id = new Guid(cursor, 0, 0, new byte[8]);
        return new NotificationDto
        {
            Body = "笔记已就绪",
            CategoryKey = "notes.summary_ready",
            CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(cursor),
            Cursor = cursor,
            DetailUrl = $"/native-notes/processing?noteId={id:D}",
            Id = id.ToString("D"),
            IsDeviceSuppressed = false,
            IsDismissed = false,
            IsInvalidated = false,
            IsRead = false,
            Title = "PIM 通知",
            Type = "note.derived.completed",
        };
    }

    private static NotificationPreferenceDto Preferences(bool enabled = true)
        => new()
        {
            CalendarReminder = enabled,
            Categories = new Dictionary<string, bool>
            {
                ["notes.summary_ready"] = enabled,
                ["notes.transcription_attention"] = enabled,
                ["notes.organizing_review"] = enabled,
                ["uploads.attention_digest"] = enabled,
                ["calendar.reminder_due"] = enabled,
            },
            InAppEnabled = enabled,
            NoteDerivedCompleted = enabled,
            NoteTranscriptionCompleted = enabled,
            PushEnabled = enabled,
            SystemPermissionGranted = enabled,
            TaskCompleted = enabled,
            UpdatedAt = DateTimeOffset.UnixEpoch,
        };

    private sealed class FakeNotificationInboxApi : INotificationInboxApi
    {
        public NotificationPreferenceDto AccountPreferences { get; } = Preferences();
        public NotificationPreferenceDto DevicePreferences { get; } = Preferences();
        public NotificationCapabilitiesDto Capabilities { get; } = new()
        {
            EventTypes = ["note.derived.completed"],
            FcmConfigured = false,
            SseEnabled = true,
            WebPushConfigured = false,
            WnsConfigured = true,
        };
        public List<NotificationDto> InboxItems { get; set; } = [];
        public List<NotificationDto> NotificationDetails { get; set; } = [];
        public List<string?> PreferenceDeviceIds { get; } = [];
        public List<string?> InboxDeviceIds { get; } = [];
        public List<long?> InboxBeforeValues { get; } = [];
        public List<string> NotificationDetailDeviceIds { get; } = [];
        public List<CreateNotificationSubscriptionRequest> RegisteredSubscriptions { get; } = [];
        public List<NotificationReceipt> SentReceipts { get; } = [];
        public List<string> ReceiptDeviceIds { get; } = [];
        public List<UpdateNotificationPreferencesRequest> UpdatedPreferences { get; } = [];
        public Exception? SubscriptionFailure { get; init; }
        public int GetCapabilitiesCount { get; private set; }
        public int RevokedSubscriptionCount { get; private set; }

        public IDisposable BeginScope() => new EmptyScope();

        public Task<NotificationCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct)
        {
            GetCapabilitiesCount++;
            return Task.FromResult<NotificationCapabilitiesDto?>(Capabilities);
        }

        public Task<NotificationPreferenceDto?> GetPreferencesAsync(string? deviceId, CancellationToken ct)
        {
            PreferenceDeviceIds.Add(deviceId);
            return Task.FromResult<NotificationPreferenceDto?>(deviceId is null ? AccountPreferences : DevicePreferences);
        }

        public Task<NotificationPreferenceDto?> UpdatePreferencesAsync(
            string deviceId,
            UpdateNotificationPreferencesRequest request,
            CancellationToken ct)
        {
            UpdatedPreferences.Add(request);
            if (request.PushEnabled is { } pushEnabled) DevicePreferences.PushEnabled = pushEnabled;
            if (request.InAppEnabled is { } inAppEnabled) DevicePreferences.InAppEnabled = inAppEnabled;
            if (request.SystemPermissionGranted is { } permissionGranted)
                DevicePreferences.SystemPermissionGranted = permissionGranted;
            if (request.Categories is not null)
            {
                DevicePreferences.Categories ??= new Dictionary<string, bool>(StringComparer.Ordinal);
                foreach (var (category, enabled) in request.Categories)
                    DevicePreferences.Categories[category] = enabled;
            }
            return Task.FromResult<NotificationPreferenceDto?>(DevicePreferences);
        }

        public Task<NotificationListResponse?> GetInboxAsync(
            string? deviceId,
            int limit,
            long? before,
            CancellationToken ct)
        {
            InboxDeviceIds.Add(deviceId);
            InboxBeforeValues.Add(before);
            var items = InboxItems
                .Where(item => before is null || item.Cursor < before.Value)
                .OrderByDescending(item => item.Cursor)
                .Take(limit)
                .ToList();
            return Task.FromResult<NotificationListResponse?>(new NotificationListResponse
            {
                Items = items,
                UnreadCount = items.Count(item => !item.IsRead),
            });
        }

        public Task<NotificationDto?> GetNotificationByIdAsync(
            Guid notificationId,
            string deviceId,
            CancellationToken ct)
        {
            NotificationDetailDeviceIds.Add(deviceId);
            var item = NotificationDetails.Concat(InboxItems).SingleOrDefault(notification =>
                Guid.TryParse(notification.Id, out var id) && id == notificationId);
            return Task.FromResult(item);
        }

        public Task<NotificationSubscriptionDto?> RegisterSubscriptionAsync(
            CreateNotificationSubscriptionRequest request,
            CancellationToken ct)
        {
            RegisteredSubscriptions.Add(request);
            if (SubscriptionFailure is not null)
            {
                return Task.FromException<NotificationSubscriptionDto?>(SubscriptionFailure);
            }

            return Task.FromResult<NotificationSubscriptionDto?>(new NotificationSubscriptionDto
            {
                Channel = request.Channel,
                CreatedAt = DateTimeOffset.UnixEpoch,
                DeviceId = request.DeviceId,
                EndpointHost = "notify.windows.com",
                Id = Guid.NewGuid().ToString("D"),
                Status = "Active",
            });
        }

        public Task<NotificationSubscriptionRevokeResponse?> RevokeCurrentSubscriptionAsync(
            RevokeCurrentNotificationSubscriptionRequest request,
            CancellationToken ct)
        {
            RevokedSubscriptionCount++;
            return Task.FromResult<NotificationSubscriptionRevokeResponse?>(
                new NotificationSubscriptionRevokeResponse { Revoked = 1 });
        }

        public Task<bool> SendReceiptAsync(NotificationReceipt receipt, string deviceId, CancellationToken ct)
        {
            SentReceipts.Add(receipt);
            ReceiptDeviceIds.Add(deviceId);
            return Task.FromResult(true);
        }
    }

    private sealed class FakeNotificationToastHost : INotificationToastHost
    {
        public bool IsPermissionGranted { get; set; } = true;
        public bool AcceptPosts { get; set; } = true;
        public List<NotificationToastPayload> Posts { get; } = [];
        public event Action<NotificationToastAction>? Activated { add { } remove { } }
        public event Action<NotificationToastAction>? UserDismissed { add { } remove { } }

        public bool TryPost(NotificationToastPayload notification)
        {
            if (!AcceptPosts) return false;
            Posts.Add(notification);
            return true;
        }
    }

    private sealed class MemoryCheckpointStore : INotificationCheckpointStore
    {
        private readonly Dictionary<string, NotificationInboxCheckpoint> _checkpoints = new(StringComparer.Ordinal);

        public NotificationInboxCheckpoint Load(string scopeId)
            => _checkpoints.TryGetValue(scopeId, out var checkpoint)
                ? checkpoint
                : new NotificationInboxCheckpoint();

        public void Save(string scopeId, NotificationInboxCheckpoint checkpoint)
            => _checkpoints[scopeId] = checkpoint;
    }

    private sealed class XorTokenProtector(bool canProtect) : ITokenProtector
    {
        public bool CanProtect => canProtect;
        public bool ShouldMigratePlaintext => false;
        public byte[] Protect(byte[] plaintext) => Transform(plaintext);
        public byte[] Unprotect(byte[] payload) => Transform(payload);

        private static byte[] Transform(byte[] value)
            => value.Select(item => (byte)(item ^ 0x5a)).ToArray();
    }

    private sealed class EmptyScope : IDisposable
    {
        public void Dispose() { }
    }
}
