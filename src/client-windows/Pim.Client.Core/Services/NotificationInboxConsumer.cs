using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public sealed class NotificationInboxConsumer
{
    private const int InboxPageSize = 100;
    private const int MaximumPresentedNotificationIds = 10_000;
    private static readonly IReadOnlySet<string> SupportedCategories = new HashSet<string>(StringComparer.Ordinal)
    {
        "notes.summary_ready",
        "notes.transcription_attention",
        "notes.organizing_review",
        "uploads.attention_digest",
        "calendar.reminder_due",
    };

    private readonly INotificationInboxApi _api;
    private readonly INotificationCheckpointStore _checkpointStore;
    private readonly INotificationToastHost _toastHost;
    private readonly NotificationDetailTargetRouter _targetRouter;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _scopeGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _registeredChannelHashes = new(StringComparer.Ordinal);

    public NotificationInboxConsumer(
        INotificationInboxApi api,
        INotificationCheckpointStore checkpointStore,
        INotificationToastHost toastHost,
        NotificationDetailTargetRouter targetRouter)
    {
        _api = api;
        _checkpointStore = checkpointStore;
        _toastHost = toastHost;
        _targetRouter = targetRouter;
    }

    public static string CreateScopeId(string serverUrl, string accountId, string deviceId)
        => ProtectedNotificationCheckpointStore.CreateScopeId(serverUrl, accountId, deviceId);

    public async Task<NotificationInboxSyncResult> SynchronizeAsync(
        string serverUrl,
        string accountId,
        string deviceId,
        Func<CancellationToken, Task<Uri?>> getWnsChannelAsync,
        NotificationPushWake? wake = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(getWnsChannelAsync);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        if (wake is not null
            && (!string.Equals(wake.DeviceId, deviceId, StringComparison.Ordinal)
                || wake.NotificationId == Guid.Empty))
        {
            throw new ArgumentException("通知唤醒不属于当前设备。", nameof(wake));
        }

        var scopeId = CreateScopeId(serverUrl, accountId, deviceId);
        var gate = GetGate(scopeId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var operationScope = _api.BeginScope();
            var checkpoint = _checkpointStore.Load(scopeId);
            var accountPreferences = await _api.GetPreferencesAsync(null, ct).ConfigureAwait(false);
            var devicePreferences = await _api.GetPreferencesAsync(deviceId, ct).ConfigureAwait(false);
            if (accountPreferences is null || devicePreferences is null)
            {
                throw new InvalidOperationException("通知偏好响应缺少数据。");
            }

            var systemPermissionGranted = _toastHost.IsPermissionGranted;
            if (devicePreferences.SystemPermissionGranted != systemPermissionGranted)
            {
                try
                {
                    devicePreferences = await _api.UpdatePreferencesAsync(
                        deviceId,
                        new UpdateNotificationPreferencesRequest
                        {
                            SystemPermissionGranted = systemPermissionGranted,
                        },
                        ct).ConfigureAwait(false) ?? devicePreferences;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // 本机权限仍直接门控显示，下一轮同步会重试保存系统状态。
                }
            }

            var notificationsEnabled = IsGlobalGateOpen(
                accountPreferences, devicePreferences, systemPermissionGranted);
            var wnsRegistered = await EnsureWnsRegistrationAsync(
                scopeId,
                deviceId,
                notificationsEnabled,
                getWnsChannelAsync,
                ct).ConfigureAwait(false);

            await FlushReceiptsAsync(scopeId, checkpoint, deviceId, ct).ConfigureAwait(false);
            var latestInbox = await _api.GetInboxAsync(null, InboxPageSize, null, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("通知收件箱响应缺少数据。");

            IReadOnlyList<NotificationDto> newItems;
            if (!checkpoint.HasBaseline)
            {
                checkpoint.HighestCursor = latestInbox.Items.Count == 0
                    ? 0
                    : latestInbox.Items.Max(item => item.Cursor);
                checkpoint.HasBaseline = true;
                _checkpointStore.Save(scopeId, checkpoint);
                newItems = [];
            }
            else
            {
                newItems = await ReadNewItemsAsync(
                    checkpoint.HighestCursor, ct).ConfigureAwait(false);
            }

            var candidates = new Dictionary<string, NotificationDto>(StringComparer.Ordinal);
            NotificationDto? wokenNotification = null;
            foreach (var notification in newItems)
            {
                candidates.TryAdd(notification.Id, notification);
            }

            if (wake is not null)
            {
                try
                {
                    wokenNotification = await _api.GetNotificationByIdAsync(
                        wake.NotificationId, deviceId, ct).ConfigureAwait(false);
                    if (wokenNotification is not null
                        && Guid.TryParse(wokenNotification.Id, out var returnedId)
                        && returnedId == wake.NotificationId)
                    {
                        candidates[wokenNotification.Id] = wokenNotification;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // WNS is only a wake hint. The inbox compensation remains active for this sync.
                }
            }

            var acceptedCount = 0;
            foreach (var notification in candidates.Values.OrderBy(item => item.Cursor))
            {
                var explicitlyWoken = wake is not null
                    && string.Equals(
                        notification.Id,
                        wake.NotificationId.ToString("D"),
                        StringComparison.OrdinalIgnoreCase);
                if (!explicitlyWoken && notification.Cursor <= checkpoint.HighestCursor)
                {
                    continue;
                }

                if (!Guid.TryParse(notification.Id, out var notificationId)
                    || (explicitlyWoken
                        && !wake!.SilentUpdate
                        && checkpoint.PresentedNotificationIds.Contains(notificationId))
                    || !ShouldPresent(
                        notification, accountPreferences, devicePreferences, systemPermissionGranted))
                {
                    AdvanceCheckpoint(scopeId, checkpoint, notification.Cursor);
                    continue;
                }

                NotificationDto? currentNotification;
                if (explicitlyWoken
                    && wokenNotification is not null
                    && Guid.TryParse(wokenNotification.Id, out var wokenId)
                    && wokenId == notificationId)
                {
                    currentNotification = wokenNotification;
                }
                else
                {
                    try
                    {
                        currentNotification = await _api.GetNotificationByIdAsync(
                            notificationId, deviceId, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        break;
                    }
                }

                if (currentNotification is null
                    || !ShouldPresent(
                        currentNotification, accountPreferences, devicePreferences, systemPermissionGranted))
                {
                    AdvanceCheckpoint(scopeId, checkpoint, notification.Cursor);
                    continue;
                }

                if (!_targetRouter.TryResolve(serverUrl, currentNotification.DetailUrl, out var target)
                    || target is null)
                {
                    AdvanceCheckpoint(scopeId, checkpoint, notification.Cursor);
                    continue;
                }

                if (IsInDnd(devicePreferences, DateTimeOffset.UtcNow))
                {
                    break;
                }

                var payload = CreateToastPayload(
                    currentNotification, notificationId, scopeId, target, explicitlyWoken && wake!.SilentUpdate);
                if (!_toastHost.TryPost(payload))
                {
                    break;
                }

                if (notification.Cursor > checkpoint.HighestCursor)
                {
                    checkpoint.HighestCursor = notification.Cursor;
                }

                RememberPresentedNotification(checkpoint, notificationId);
                AddReceipt(checkpoint, new NotificationReceipt(
                    notificationId, NotificationReceiptKind.LocalPostAccepted));
                _checkpointStore.Save(scopeId, checkpoint);
                acceptedCount++;
            }

            await FlushReceiptsAsync(scopeId, checkpoint, deviceId, ct).ConfigureAwait(false);
            return new NotificationInboxSyncResult(
                notificationsEnabled, wnsRegistered, acceptedCount, checkpoint.PendingReceipts.Count);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<NotificationPreferenceDto> UpdateDevicePreferencesAsync(
        string serverUrl,
        string accountId,
        string deviceId,
        UpdateNotificationPreferencesRequest request,
        CancellationToken ct = default)
    {
        var scopeId = CreateScopeId(serverUrl, accountId, deviceId);
        var gate = GetGate(scopeId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var operationScope = _api.BeginScope();
            return await _api.UpdatePreferencesAsync(deviceId, request, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("通知偏好更新响应缺少数据。");
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RevokeDeviceSubscriptionAsync(
        string serverUrl,
        string accountId,
        string deviceId,
        CancellationToken ct = default)
    {
        var scopeId = CreateScopeId(serverUrl, accountId, deviceId);
        var gate = GetGate(scopeId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var operationScope = _api.BeginScope();
            _ = await _api.RevokeCurrentSubscriptionAsync(
                    new RevokeCurrentNotificationSubscriptionRequest { DeviceId = deviceId }, ct)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("通知订阅撤销响应缺少数据。");
            _registeredChannelHashes.TryRemove(scopeId, out _);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RecordActionAsync(
        string scopeId,
        Guid notificationId,
        NotificationReceiptKind kind,
        CancellationToken ct = default)
    {
        if (notificationId == Guid.Empty
            || kind is not (NotificationReceiptKind.Clicked or NotificationReceiptKind.Dismissed))
        {
            throw new ArgumentException("通知动作无效。");
        }

        var gate = GetGate(scopeId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var checkpoint = _checkpointStore.Load(scopeId);
            AddReceipt(checkpoint, new NotificationReceipt(notificationId, kind));
            _checkpointStore.Save(scopeId, checkpoint);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> EnsureWnsRegistrationAsync(
        string scopeId,
        string deviceId,
        bool notificationsEnabled,
        Func<CancellationToken, Task<Uri?>> getWnsChannelAsync,
        CancellationToken ct)
    {
        if (!notificationsEnabled)
        {
            try
            {
                await _api.RevokeCurrentSubscriptionAsync(
                    new RevokeCurrentNotificationSubscriptionRequest { DeviceId = deviceId }, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // 下一轮同步会重试撤销，认证收件箱仍可继续补偿。
            }

            _registeredChannelHashes.TryRemove(scopeId, out _);
            return false;
        }

        try
        {
            var capabilities = await _api.GetCapabilitiesAsync(ct).ConfigureAwait(false);
            if (capabilities?.WnsConfigured != true)
            {
                return false;
            }

            var endpoint = await getWnsChannelAsync(ct).ConfigureAwait(false);
            if (!IsValidWnsEndpoint(endpoint))
            {
                _registeredChannelHashes.TryRemove(scopeId, out _);
                return false;
            }

            var endpointHash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(endpoint!.AbsoluteUri)));
            if (_registeredChannelHashes.TryGetValue(scopeId, out var registeredHash)
                && string.Equals(registeredHash, endpointHash, StringComparison.Ordinal))
            {
                return true;
            }

            var subscription = await _api.RegisterSubscriptionAsync(
                new CreateNotificationSubscriptionRequest
                {
                    DeviceId = deviceId,
                    Channel = "WNS",
                    Endpoint = endpoint.AbsoluteUri,
                },
                ct).ConfigureAwait(false);
            if (subscription is null
                || !string.Equals(subscription.Channel, "WNS", StringComparison.Ordinal)
                || !string.Equals(subscription.DeviceId, deviceId, StringComparison.Ordinal)
                || !string.Equals(subscription.Status, "Active", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            _registeredChannelHashes[scopeId] = endpointHash;
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<NotificationDto>> ReadNewItemsAsync(
        long highestCursor,
        CancellationToken ct)
    {
        var items = new Dictionary<long, NotificationDto>();
        long? before = null;
        while (true)
        {
            var page = await _api.GetInboxAsync(null, InboxPageSize, before, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("通知收件箱响应缺少数据。");
            if (page.Items.Count == 0)
            {
                break;
            }

            foreach (var notification in page.Items)
            {
                if (notification.Cursor > highestCursor)
                {
                    items.TryAdd(notification.Cursor, notification);
                }
            }

            var oldestCursor = page.Items.Min(item => item.Cursor);
            if (oldestCursor <= highestCursor || page.Items.Count < InboxPageSize)
            {
                break;
            }

            before = oldestCursor;
        }

        return items.Values.OrderBy(item => item.Cursor).ToArray();
    }

    private async Task FlushReceiptsAsync(
        string scopeId,
        NotificationInboxCheckpoint checkpoint,
        string deviceId,
        CancellationToken ct)
    {
        foreach (var receipt in checkpoint.PendingReceipts.ToArray())
        {
            bool accepted;
            try
            {
                accepted = await _api.SendReceiptAsync(receipt, deviceId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                break;
            }

            if (!accepted)
            {
                break;
            }

            checkpoint.PendingReceipts.Remove(receipt);
            _checkpointStore.Save(scopeId, checkpoint);
        }
    }

    private static bool IsGlobalGateOpen(
        NotificationPreferenceDto account,
        NotificationPreferenceDto device,
        bool systemPermissionGranted)
        => account.PushEnabled
           && device.PushEnabled
           && device.SystemPermissionGranted
           && systemPermissionGranted;

    private static bool ShouldPresent(
        NotificationDto notification,
        NotificationPreferenceDto account,
        NotificationPreferenceDto device,
        bool systemPermissionGranted)
    {
        if (notification.IsRead
            || notification.IsDismissed
            || notification.IsInvalidated
            || notification.ResolvedAt is not null
            || notification.IsDeviceSuppressed
            || !IsGlobalGateOpen(account, device, systemPermissionGranted))
        {
            return false;
        }

        var categoryKey = notification.CategoryKey;
        return categoryKey is not null
               && SupportedCategories.Contains(categoryKey)
               && IsCategoryEnabled(account, categoryKey)
               && IsCategoryEnabled(device, categoryKey);
    }

    private static bool IsCategoryEnabled(NotificationPreferenceDto preferences, string categoryKey)
    {
        if (preferences.Categories?.TryGetValue(categoryKey, out var enabled) == true)
        {
            return enabled;
        }

        return categoryKey switch
        {
            "notes.summary_ready" or "notes.organizing_review" => preferences.NoteDerivedCompleted,
            "notes.transcription_attention" => preferences.NoteTranscriptionCompleted,
            "calendar.reminder_due" => preferences.CalendarReminder,
            _ => false,
        };
    }

    private static bool IsInDnd(
        NotificationPreferenceDto preferences,
        DateTimeOffset utcNow)
    {
        var schedule = preferences.DndSchedule;
        if (schedule is null || schedule.Count == 0)
        {
            return false;
        }

        TimeZoneInfo timeZone;
        try
        {
            var timeZoneId = preferences.TimeZoneId;
            if (string.IsNullOrWhiteSpace(timeZoneId))
            {
                timeZoneId = "UTC";
            }

            timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            timeZone = TimeZoneInfo.Utc;
        }
        catch (InvalidTimeZoneException)
        {
            timeZone = TimeZoneInfo.Utc;
        }

        var localNow = TimeZoneInfo.ConvertTime(utcNow, timeZone);
        var localTime = TimeOnly.FromDateTime(localNow.DateTime);
        var today = (int)localNow.DayOfWeek;
        var yesterday = (today + 6) % 7;
        foreach (var window in schedule)
        {
            if (window.DayOfWeek is < 0 or > 6
                || !TimeOnly.TryParseExact(
                    window.Start, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var start)
                || !TimeOnly.TryParseExact(
                    window.End, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var end))
            {
                continue;
            }

            if (window.DayOfWeek == today
                && (end > start ? localTime >= start && localTime < end : localTime >= start))
            {
                return true;
            }

            if (end <= start && window.DayOfWeek == yesterday && localTime < end)
            {
                return true;
            }
        }

        return false;
    }

    private static NotificationToastPayload CreateToastPayload(
        NotificationDto notification,
        Guid notificationId,
        string scopeId,
        Uri target,
        bool silentUpdate)
    {
        var (title, body) = notification.CategoryKey switch
        {
            "notes.summary_ready" => ("笔记总结已就绪", "整理结果可以查看。"),
            "notes.transcription_attention" => ("笔记转写需要处理", "有转写内容需要检查。"),
            "notes.organizing_review" => ("笔记整理需要复核", "整理结果需要人工复核。"),
            "uploads.attention_digest" => ("笔记上传需要处理", "有笔记材料需要处理。"),
            "calendar.reminder_due" => ("日历提醒", "提醒时间已到。"),
            _ => ("PIM 通知", "有一条新通知。"),
        };
        return new NotificationToastPayload(
            notificationId,
            scopeId,
            title,
            body,
            target,
            silentUpdate);
    }

    private void AdvanceCheckpoint(
        string scopeId,
        NotificationInboxCheckpoint checkpoint,
        long cursor)
    {
        if (cursor > checkpoint.HighestCursor)
        {
            checkpoint.HighestCursor = cursor;
        }

        _checkpointStore.Save(scopeId, checkpoint);
    }

    private SemaphoreSlim GetGate(string scopeId)
        => _scopeGates.GetOrAdd(scopeId, _ => new SemaphoreSlim(1, 1));

    private static bool IsValidWnsEndpoint(Uri? endpoint)
        => endpoint is { IsAbsoluteUri: true }
           && endpoint.Scheme == Uri.UriSchemeHttps
           && string.IsNullOrEmpty(endpoint.UserInfo)
           && (endpoint.IdnHost.Equals("notify.windows.com", StringComparison.OrdinalIgnoreCase)
               || endpoint.IdnHost.EndsWith(".notify.windows.com", StringComparison.OrdinalIgnoreCase));

    private static void AddReceipt(
        NotificationInboxCheckpoint checkpoint,
        NotificationReceipt receipt)
    {
        if (!checkpoint.PendingReceipts.Contains(receipt))
        {
            checkpoint.PendingReceipts.Add(receipt);
        }
    }

    private static void RememberPresentedNotification(
        NotificationInboxCheckpoint checkpoint,
        Guid notificationId)
    {
        if (checkpoint.PresentedNotificationIds.Contains(notificationId))
        {
            return;
        }

        checkpoint.PresentedNotificationIds.Add(notificationId);
        if (checkpoint.PresentedNotificationIds.Count > MaximumPresentedNotificationIds)
        {
            checkpoint.PresentedNotificationIds.RemoveAt(0);
        }
    }

}
