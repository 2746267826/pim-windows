using System.Security.Cryptography;
using System.Text;
using Microsoft.Toolkit.Uwp.Notifications;
using Pim.Client.App.Services;
using Pim.Client.Core.Services;
using Windows.Networking.PushNotifications;
using Windows.UI.Notifications;

namespace Pim.Client.App;

internal sealed class WindowsToastHost : INotificationToastHost
{
    public event Action<NotificationToastAction>? Activated;
    public event Action<NotificationToastAction>? UserDismissed;

    public WindowsToastHost()
    {
        try
        {
            ToastNotificationManagerCompat.OnActivated += OnToastActivated;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Logger.Warn($"Windows notification activation is unavailable: {exception.GetType().Name}");
        }
    }

    public bool IsPermissionGranted
    {
        get
        {
            try
            {
                return ToastNotificationManagerCompat.CreateToastNotifier().Setting
                    == NotificationSetting.Enabled;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return false;
            }
        }
    }

    public bool TryPost(NotificationToastPayload notification)
    {
        try
        {
            var content = new ToastContentBuilder()
                .AddArgument("action", "open")
                .AddArgument("notificationId", notification.NotificationId.ToString("D"))
                .AddArgument("scopeId", notification.ScopeId)
                .AddArgument("detailUrl", notification.DetailTarget.AbsoluteUri)
                .AddText(notification.Title)
                .AddText(notification.Body)
                .GetToastContent();
            var toast = new ToastNotification(content.GetXml())
            {
                Tag = StableToastId(notification.NotificationId.ToString("D")),
                Group = StableToastId(notification.ScopeId),
                SuppressPopup = notification.SilentUpdate,
            };
            var action = new NotificationToastAction(
                notification.NotificationId,
                notification.ScopeId,
                NotificationReceiptKind.Dismissed,
                notification.DetailTarget.AbsoluteUri);
            toast.Dismissed += (_, args) =>
            {
                if (args.Reason == ToastDismissalReason.UserCanceled)
                {
                    UserDismissed?.Invoke(action);
                }
            };

            ToastNotificationManagerCompat.CreateToastNotifier().Show(toast);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Logger.Warn($"Windows notification framework handoff failed: {exception.GetType().Name}");
            return false;
        }
    }

    private void OnToastActivated(ToastNotificationActivatedEventArgsCompat arguments)
    {
        try
        {
            var parsed = ToastArguments.Parse(arguments.Argument);
            if (!string.Equals(parsed.Get("action"), "open", StringComparison.Ordinal)
                || !Guid.TryParse(parsed.Get("notificationId"), out var notificationId)
                || notificationId == Guid.Empty
                || !TryParseScopeId(parsed.Get("scopeId"), out var scopeId)
                || !Uri.TryCreate(parsed.Get("detailUrl"), UriKind.Absolute, out var detailTarget))
            {
                return;
            }

            Activated?.Invoke(new NotificationToastAction(
                notificationId,
                scopeId,
                NotificationReceiptKind.Clicked,
                detailTarget.AbsoluteUri));
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            Logger.Warn($"Windows notification activation arguments were rejected: {exception.GetType().Name}");
        }
    }

    private static string StableToastId(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    private static bool TryParseScopeId(string? value, out string scopeId)
    {
        scopeId = string.Empty;
        if (value is null || value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character)))
        {
            return false;
        }

        scopeId = value;
        return true;
    }
}

internal sealed class WindowsWnsChannelHost : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PushNotificationChannel? _channel;
    private int _disposed;

    public event Action<NotificationPushWake>? PushReceived;

    public async Task<Uri?> GetChannelAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_channel is not null
                && _channel.ExpirationTime > DateTimeOffset.UtcNow.AddMinutes(1)
                && Uri.TryCreate(_channel.Uri, UriKind.Absolute, out var currentUri))
            {
                return currentUri;
            }

            if (_channel is not null)
            {
                _channel.PushNotificationReceived -= OnPushNotificationReceived;
                _channel.Close();
                _channel = null;
            }

            ct.ThrowIfCancellationRequested();
            var channel = await PushNotificationChannelManager
                .CreatePushNotificationChannelForApplicationAsync();
            ct.ThrowIfCancellationRequested();
            channel.PushNotificationReceived += OnPushNotificationReceived;
            _channel = channel;
            return Uri.TryCreate(channel.Uri, UriKind.Absolute, out var channelUri) ? channelUri : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _gate.Wait();
        try
        {
            if (_channel is not null)
            {
                _channel.PushNotificationReceived -= OnPushNotificationReceived;
                _channel.Close();
                _channel = null;
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private void OnPushNotificationReceived(
        PushNotificationChannel sender,
        PushNotificationReceivedEventArgs arguments)
    {
        if (arguments.NotificationType != PushNotificationType.Raw
            || !NotificationPushWakeParser.TryParse(arguments.RawNotification.Content, out var wake)
            || wake is null)
        {
            return;
        }

        arguments.Cancel = true;
        PushReceived?.Invoke(wake);
    }

}
