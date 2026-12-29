using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Threading;
using System.Xml.Linq;
using System.Windows;
using Microsoft.Toolkit.Uwp.Notifications;
using Microsoft.Windows.PushNotifications;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.App.Services;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Pim.Client.App;

public sealed class WindowsPushNotificationService : IDisposable
{
    private readonly AuthService _auth;
    private readonly ApiClient _api;
    private readonly string _deviceId;
    private readonly Guid? _azureAppId;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _channelGate = new(1, 1);
    private readonly ConcurrentQueue<WindowsNotificationEnvelope> _pendingNotifications = new();
    private bool _registered;
    private bool _channelReady;
    private bool _disposed;

    public WindowsPushNotificationService(AuthService auth, ApiClient api, string deviceId)
    {
        _auth = auth;
        _api = api;
        _deviceId = deviceId;
        _azureAppId = Guid.TryParse(
            Environment.GetEnvironmentVariable("PIM_WNS_AZURE_APP_ID"), out var appId)
                ? appId
                : null;

        ToastNotificationManagerCompat.OnActivated += OnToastActivated;
        _auth.SessionChanged += OnSessionChanged;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (!_auth.IsAuthenticated)
        {
            return;
        }

        await ReconcileToastHistoryAsync(ct).ConfigureAwait(false);
        await EnsureChannelAsync(ct).ConfigureAwait(false);
    }

    public void RegisterReceiver()
    {
        if (_disposed || _registered)
        {
            return;
        }

        try
        {
            if (!PushNotificationManager.IsSupported())
            {
                Logger.Warn("WNS background notifications are unavailable for this Windows package identity.");
                return;
            }

            PushNotificationManager.Default.PushReceived -= OnPushReceived;
            PushNotificationManager.Default.PushReceived += OnPushReceived;
            PushNotificationManager.Default.Register();
            _registered = true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"WNS receiver registration failed: {ex.GetType().Name}");
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _auth.SessionChanged -= OnSessionChanged;
            ToastNotificationManagerCompat.OnActivated -= OnToastActivated;
            UnregisterPushReceiver();
        }
    }

    private void OnSessionChanged()
    {
        if (_disposed || !_auth.IsAuthenticated)
        {
            return;
        }

        _ = StartWithLoggingAsync();
        _ = DrainPendingNotificationsAsync();
    }

    private async Task StartWithLoggingAsync()
    {
        try
        {
            await StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Windows notification setup failed: {ex.GetType().Name}");
        }
    }

    private async Task EnsureChannelAsync(CancellationToken ct)
    {
        if (!_auth.IsAuthenticated)
        {
            return;
        }

        await _channelGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var notifier = ToastNotificationManagerCompat.CreateToastNotifier();
            var systemPermissionGranted = notifier.Setting == NotificationSetting.Enabled;
            var preferences = (await _api.GetNotificationPreferencesAsync(_deviceId, ct)
                .ConfigureAwait(false))?.Data;
            if (preferences is null)
            {
                return;
            }

            if (preferences.SystemPermissionGranted != systemPermissionGranted)
            {
                preferences = (await _api.UpdateNotificationPreferencesAsync(
                    new UpdateNotificationPreferencesRequest
                    {
                        SystemPermissionGranted = systemPermissionGranted,
                    },
                    _deviceId,
                    ct).ConfigureAwait(false))?.Data ?? preferences;
            }

            if (!preferences.PushEnabled || !systemPermissionGranted)
            {
                await _api.RevokeCurrentNotificationSubscriptionAsync(
                    new RevokeCurrentNotificationSubscriptionRequest { DeviceId = _deviceId }, ct)
                    .ConfigureAwait(false);
                UnregisterPushReceiver();
                _channelReady = false;

                return;
            }

            if (_channelReady)
            {
                return;
            }

            if (_azureAppId is null)
            {
                Logger.Warn("WNS subscription is unavailable because PIM_WNS_AZURE_APP_ID is not configured.");
                return;
            }

            try
            {
                RegisterReceiver();
                if (!_registered)
                {
                    return;
                }

                var result = await PushNotificationManager.Default.CreateChannelAsync(_azureAppId.Value);
                var channelUri = result.Channel?.Uri;
                if (result.Status != PushNotificationChannelStatus.CompletedSuccess
                    || channelUri is null)
                {
                    Logger.Warn($"WNS channel request did not succeed: {result.Status}.");
                    return;
                }

                var registered = await _api.UpsertNotificationSubscriptionAsync(
                    new CreateNotificationSubscriptionRequest
                    {
                        Channel = "wns",
                        DeviceId = _deviceId,
                        Endpoint = channelUri.ToString(),
                    }, ct).ConfigureAwait(false);
                _channelReady = registered?.Data is not null;
                if (_channelReady)
                {
                    Logger.Info("WNS channel was registered with the notification service.");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"WNS channel setup failed: {ex.GetType().Name}");
            }
        }
        finally
        {
            _channelGate.Release();
        }
    }

    private void UnregisterPushReceiver()
    {
        if (!_registered)
        {
            return;
        }

        try
        {
            PushNotificationManager.Default.PushReceived -= OnPushReceived;
            PushNotificationManager.Default.Unregister();
        }
        catch (Exception ex)
        {
            Logger.Warn($"WNS receiver shutdown failed: {ex.GetType().Name}");
        }
        finally
        {
            _registered = false;
        }
    }

    private void OnPushReceived(PushNotificationManager sender, PushNotificationReceivedEventArgs args)
    {
        var deferral = args.GetDeferral();
        _ = ReceivePushAndCompleteAsync(args, deferral);
    }

    private async Task ReceivePushAndCompleteAsync(
        PushNotificationReceivedEventArgs args,
        Windows.ApplicationModel.Background.BackgroundTaskDeferral deferral)
    {
        try
        {
            var json = Encoding.UTF8.GetString(args.Payload);
            if (!WindowsNotificationPolicy.TryParseEnvelope(json, out var envelope)
                || envelope is null
                || (envelope.DeviceId is not null
                    && !string.Equals(envelope.DeviceId, _deviceId, StringComparison.OrdinalIgnoreCase)))
            {
                Logger.Warn("Ignored an invalid or differently addressed WNS notification payload.");
                return;
            }

            if (!_auth.IsAuthenticated)
            {
                _pendingNotifications.Enqueue(envelope);
                return;
            }

            await ProcessNotificationAsync(envelope, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warn($"WNS notification processing failed: {ex.GetType().Name}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task ProcessNotificationAsync(
        WindowsNotificationEnvelope envelope,
        CancellationToken ct)
    {
        if (!_auth.IsAuthenticated)
        {
            _pendingNotifications.Enqueue(envelope);
            return;
        }

        var detail = (await _api.GetNotificationAsync(envelope.NotificationId, _deviceId, ct)
            .ConfigureAwait(false))?.Data;
        if (detail is null || !Guid.TryParse(detail.Id, out var notificationId)
            || notificationId != envelope.NotificationId)
        {
            return;
        }

        var tag = WindowsNotificationPolicy.GetToastTag(notificationId);
        var preference = (await _api.GetNotificationPreferencesAsync(_deviceId, ct)
            .ConfigureAwait(false))?.Data;
        if (preference is null)
        {
            return;
        }

        if (ToastNotificationManagerCompat.CreateToastNotifier().Setting != NotificationSetting.Enabled)
        {
            await EnsureChannelAsync(ct).ConfigureAwait(false);
            ToastNotificationManagerCompat.History.Remove(tag, WindowsNotificationPolicy.ToastGroup);
            return;
        }

        var isSilentUpdate = envelope.Operation == WindowsNotificationOperation.SilentUpdate;
        var hasExistingToast = isSilentUpdate && ToastNotificationManagerCompat.History.GetHistory()
            .Any(toast => string.Equals(toast.Tag, tag, StringComparison.Ordinal)
                && string.Equals(toast.Group, WindowsNotificationPolicy.ToastGroup, StringComparison.Ordinal));
        var mayUpdateExistingToast = isSilentUpdate
            && WindowsNotificationPolicy.CanApplySilentUpdateToExistingToast(
                detail, preference, hasExistingToast);
        if (WindowsNotificationPolicy.ShouldRemoveFromToastHistory(detail, preference)
            && !mayUpdateExistingToast)
        {
            ToastNotificationManagerCompat.History.Remove(tag, WindowsNotificationPolicy.ToastGroup);
            return;
        }

        var copy = WindowsNotificationPolicy.CreateToastCopy(detail);
        if (WindowsNotificationPolicy.GetToastAction(envelope.Operation) == WindowsToastAction.Update)
        {
            var values = new NotificationData
            {
                SequenceNumber = checked((uint)Math.Clamp(detail.Cursor, 0, uint.MaxValue)),
            };
            values.Values["1"] = copy.Title;
            values.Values["2"] = copy.Status;
            var updateResult = ToastNotificationManagerCompat.CreateToastNotifier()
                .Update(values, tag, WindowsNotificationPolicy.ToastGroup);
            Logger.Info($"WNS silent toast update completed with result {updateResult}.");
            return;
        }

        var toast = CreateToast(detail, copy, tag);
        toast.Dismissed += async (_, eventArgs) =>
        {
            if (eventArgs.Reason == ToastDismissalReason.UserCanceled)
            {
                await SendDismissReceiptAsync(notificationId).ConfigureAwait(false);
            }
        };

        try
        {
            ToastNotificationManagerCompat.CreateToastNotifier().Show(toast);
            _ = SendReadReceiptAsync(notificationId);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Local toast handoff failed: {ex.GetType().Name}");
        }
    }

    private async Task DrainPendingNotificationsAsync()
    {
        while (_auth.IsAuthenticated && _pendingNotifications.TryDequeue(out var envelope))
        {
            try
            {
                await ProcessNotificationAsync(envelope, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Queued WNS notification processing failed: {ex.GetType().Name}");
            }
        }
    }

    private static ToastNotification CreateToast(
        NotificationDto detail,
        WindowsToastCopy copy,
        string tag)
    {
        var launch = JsonSerializer.Serialize(new
        {
            notificationId = detail.Id,
            cursor = detail.Cursor,
        });
        var content = new ToastContentBuilder()
            .AddText(copy.Title)
            .AddText(copy.Status)
            .AddArgument("notification", launch)
            .GetToastContent();
        var xml = XDocument.Parse(content.GetXml().GetXml());
        var textNodes = xml.Descendants("text").Take(2).ToArray();
        if (textNodes.Length != 2)
        {
            throw new InvalidOperationException("The Q06 toast template must contain two updatable text fields.");
        }

        textNodes[0].SetAttributeValue("id", "1");
        textNodes[1].SetAttributeValue("id", "2");
        var dismissArguments = "action=dismiss&notification=" + Uri.EscapeDataString(launch);
        var toastRoot = xml.Root
            ?? throw new InvalidOperationException("The Q06 toast template has no root element.");
        var toastNamespace = toastRoot.Name.Namespace;
        toastRoot.Add(new XElement(
            toastNamespace + "actions",
            new XElement(
                toastNamespace + "action",
                new XAttribute("content", "关闭通知"),
                new XAttribute("arguments", dismissArguments),
                new XAttribute("activationType", "foreground"))));
        var document = new XmlDocument();
        document.LoadXml(xml.ToString(SaveOptions.DisableFormatting));
        var toast = new ToastNotification(document)
        {
            Tag = tag,
            Group = WindowsNotificationPolicy.ToastGroup,
        };
        return toast;
    }

    private async void OnToastActivated(ToastNotificationActivatedEventArgsCompat args)
    {
        try
        {
            var arguments = ToastArguments.Parse(args.Argument);
            if (!arguments.TryGetValue("notification", out var serialized)
                || string.IsNullOrWhiteSpace(serialized))
            {
                return;
            }

            var activation = JsonSerializer.Deserialize<ToastActivation>(serialized);
            if (activation is null || !Guid.TryParse(activation.NotificationId, out var notificationId)
                || activation.Cursor < 0
                || !_auth.IsAuthenticated)
            {
                return;
            }

            var detail = (await _api.GetNotificationAsync(notificationId, _deviceId))?.Data;
            if (detail is null || activation.Cursor > detail.Cursor
                || !Guid.TryParse(detail.Id, out var currentNotificationId)
                || currentNotificationId != notificationId)
            {
                return;
            }

            if (arguments.TryGetValue("action", out var action)
                && string.Equals(action, "dismiss", StringComparison.Ordinal))
            {
                await SendDismissReceiptAsync(notificationId).ConfigureAwait(false);
                ToastNotificationManagerCompat.History.Remove(
                    WindowsNotificationPolicy.GetToastTag(notificationId),
                    WindowsNotificationPolicy.ToastGroup);
                return;
            }

            await SendClickedReceiptAsync(notificationId).ConfigureAwait(false);
            if (detail.IsDismissed || detail.IsInvalidated || detail.IsDeviceSuppressed)
            {
                ToastNotificationManagerCompat.History.Remove(
                    WindowsNotificationPolicy.GetToastTag(notificationId),
                    WindowsNotificationPolicy.ToastGroup);
                return;
            }

            await SendReadReceiptAsync(notificationId).ConfigureAwait(false);
            await Application.Current.Dispatcher.InvokeAsync(() => OpenNotification(detail));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Toast activation failed: {ex.GetType().Name}");
        }
    }

    private static void OpenNotification(NotificationDto detail)
    {
        if (detail.CategoryKey?.StartsWith("notes.", StringComparison.Ordinal) == true
            && Guid.TryParse(detail.SourceNoteId, out var noteId))
        {
            _ = App.OpenNoteAsync(noteId);
            return;
        }

        if (detail.CategoryKey == "uploads.attention_digest")
        {
            App.ShowFilesWindow();
            return;
        }

        App.ShowWorkbenchWindow();
        if (detail.CategoryKey?.StartsWith("calendar.", StringComparison.Ordinal) == true)
        {
            App.ShowPlannerWindow();
        }
    }

    private async Task SendReadReceiptAsync(Guid notificationId)
    {
        try
        {
            await _api.MarkNotificationReadAsync(notificationId);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Account notification read receipt failed: {ex.GetType().Name}");
        }
    }

    private async Task SendClickedReceiptAsync(Guid notificationId)
    {
        try
        {
            await _api.MarkNotificationClickedAsync(notificationId, _deviceId);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Device notification click receipt failed: {ex.GetType().Name}");
        }
    }

    private async Task SendDismissReceiptAsync(Guid notificationId)
    {
        try
        {
            await _api.MarkNotificationDismissedAsync(notificationId, _deviceId);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Device notification dismissal receipt failed: {ex.GetType().Name}");
        }
    }

    private async Task ReconcileToastHistoryAsync(CancellationToken ct)
    {
        try
        {
            var history = ToastNotificationManagerCompat.History.GetHistory();
            var activeToasts = history
                .Where(toast => string.Equals(
                    toast.Group, WindowsNotificationPolicy.ToastGroup, StringComparison.Ordinal))
                .ToArray();
            var activeTags = activeToasts
                .Select(toast => toast.Tag)
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .ToHashSet(StringComparer.Ordinal);
            if (activeTags.Count == 0)
            {
                return;
            }

            var preference = (await _api.GetNotificationPreferencesAsync(_deviceId, ct)
                .ConfigureAwait(false))?.Data;
            if (preference is null)
            {
                return;
            }

            if (!preference.PushEnabled
                || !preference.SystemPermissionGranted
                || ToastNotificationManagerCompat.CreateToastNotifier().Setting != NotificationSetting.Enabled)
            {
                foreach (var toast in activeToasts)
                {
                    ToastNotificationManagerCompat.History.Remove(
                        toast.Tag, WindowsNotificationPolicy.ToastGroup);
                }

                return;
            }

            const int pageSize = 100;
            long? beforeCursor = null;
            while (activeTags.Count > 0)
            {
                var response = await _api.GetNotificationsAsync(
                    pageSize, _deviceId, beforeCursor, ct).ConfigureAwait(false);
                var notifications = response?.Data?.Items ?? [];
                if (notifications.Count == 0)
                {
                    break;
                }

                foreach (var notification in notifications)
                {
                    if (!Guid.TryParse(notification.Id, out var id))
                    {
                        continue;
                    }

                    var tag = WindowsNotificationPolicy.GetToastTag(id);
                    if (!activeTags.Remove(tag))
                    {
                        continue;
                    }

                    if (WindowsNotificationPolicy.ShouldRemoveFromToastHistory(notification, preference))
                    {
                        ToastNotificationManagerCompat.History.Remove(
                            tag, WindowsNotificationPolicy.ToastGroup);
                    }
                    else
                    {
                        await SendReadReceiptAsync(id).ConfigureAwait(false);
                    }
                }

                var nextCursor = notifications.Min(notification => notification.Cursor);
                if (notifications.Count < pageSize
                    || nextCursor < 0
                    || (beforeCursor is { } previous && nextCursor >= previous))
                {
                    break;
                }

                beforeCursor = nextCursor;
            }

            foreach (var unmatchedTag in activeTags)
            {
                ToastNotificationManagerCompat.History.Remove(
                    unmatchedTag, WindowsNotificationPolicy.ToastGroup);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Windows notification history reconciliation failed: {ex.GetType().Name}");
        }
    }

    private sealed class ToastActivation
    {
        [System.Text.Json.Serialization.JsonPropertyName("notificationId")]
        public string? NotificationId { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("cursor")]
        public long Cursor { get; set; }
    }
}
