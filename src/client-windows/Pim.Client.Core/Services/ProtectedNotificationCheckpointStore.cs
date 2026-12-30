using System.Security.Cryptography;
using System.Text.Json;

namespace Pim.Client.Core.Services;

public sealed class ProtectedNotificationCheckpointStore : INotificationCheckpointStore
{
    private const int MaximumPresentedNotificationIds = 10_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _rootDirectory;
    private readonly ITokenProtector _protector;
    private readonly object _sync = new();

    public ProtectedNotificationCheckpointStore(string rootDirectory, ITokenProtector protector)
    {
        _rootDirectory = rootDirectory;
        _protector = protector;
    }

    public static string CreateScopeId(string serverUrl, string accountId, string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var normalizedServerUrl = ServerUrlPolicy.Normalize(serverUrl);
        var identity = $"{normalizedServerUrl}\n{accountId.Trim()}\n{deviceId.Trim()}";
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))
            .ToLowerInvariant();
    }

    public NotificationInboxCheckpoint Load(string scopeId)
    {
        var path = GetPath(scopeId);
        lock (_sync)
        {
            byte[] protectedBytes;
            try
            {
                protectedBytes = File.ReadAllBytes(path);
            }
            catch (FileNotFoundException)
            {
                return new NotificationInboxCheckpoint();
            }
            catch (DirectoryNotFoundException)
            {
                return new NotificationInboxCheckpoint();
            }

            try
            {
                var plaintext = _protector.Unprotect(protectedBytes);
                var checkpoint = JsonSerializer.Deserialize<NotificationInboxCheckpoint>(plaintext, Json);
                Validate(checkpoint);
                return checkpoint!;
            }
            catch (Exception exception) when (exception is CryptographicException or JsonException or InvalidDataException)
            {
                throw new InvalidDataException("通知检查点无法读取，未发送或覆盖通知状态。", exception);
            }
        }
    }

    public void Save(string scopeId, NotificationInboxCheckpoint checkpoint)
    {
        Validate(checkpoint);
        if (!_protector.CanProtect)
        {
            throw new PlatformNotSupportedException("通知状态只能保存在受保护存储中。");
        }

        var path = GetPath(scopeId);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(checkpoint, Json);
        var protectedBytes = _protector.Protect(plaintext);
        lock (_sync)
        {
            Directory.CreateDirectory(_rootDirectory);
            var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(
                    temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(protectedBytes);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temporaryPath, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }
    }

    private string GetPath(string scopeId)
    {
        if (scopeId.Length != 64 || scopeId.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new ArgumentException("通知范围标识无效", nameof(scopeId));
        }

        return Path.Combine(_rootDirectory, $"notification-inbox-{scopeId}.bin");
    }

    private static void Validate(NotificationInboxCheckpoint? checkpoint)
    {
        if (checkpoint is null
            || checkpoint.Format != 1
            || checkpoint.HighestCursor < 0
            || checkpoint.PresentedNotificationIds is null
            || checkpoint.PresentedNotificationIds.Count > MaximumPresentedNotificationIds
            || checkpoint.PresentedNotificationIds.Any(id => id == Guid.Empty)
            || checkpoint.PresentedNotificationIds.Distinct().Count() != checkpoint.PresentedNotificationIds.Count
            || checkpoint.PendingReceipts is null
            || checkpoint.PendingReceipts.Count > 10_000
            || checkpoint.PendingReceipts.Any(receipt => receipt.NotificationId == Guid.Empty)
            || checkpoint.PendingReceipts.Distinct().Count() != checkpoint.PendingReceipts.Count)
        {
            throw new InvalidDataException("通知检查点格式无效。");
        }
    }
}
