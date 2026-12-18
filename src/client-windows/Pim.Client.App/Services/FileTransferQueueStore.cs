using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pim.Client.Core.Services;

namespace Pim.Client.App.Services;

internal enum NativeFileTransferKind
{
    Upload,
    Download,
}

internal enum NativeFileTransferState
{
    Queued,
    Uploading,
    Downloading,
    WaitingForNetwork,
    NeedsOriginal,
    NameConflict,
    SessionExpired,
    OutcomeUnknown,
    Failed,
    Paused,
    Completed,
    Skipped,
    Canceled,
}

internal sealed record NativeFileTransfer(
    Guid Id,
    NativeFileTransferKind Kind,
    string ServerUrl,
    string UserId,
    Guid ProviderId,
    string Provider,
    string DirectoryPath,
    string FileName,
    string? LocalPath,
    Guid? FileItemId,
    long? FileSize,
    DateTime LastWriteTimeUtc,
    string? Sha256,
    long ConfirmedBytes,
    string? UploadUrl,
    DateTimeOffset? UploadExpiration,
    string? UploadedItemId,
    NativeFileTransferState State,
    string? Error,
    int RetryCount)
{
    public bool RequiresReconciliation { get; init; }
    public DateTimeOffset? NextRetryAt { get; init; }

    [JsonIgnore]
    public string StatusText
    {
        get
        {
            var state = State switch
            {
                NativeFileTransferState.Queued => "排队中",
                NativeFileTransferState.Uploading => "上传中",
                NativeFileTransferState.Downloading => "下载中",
                NativeFileTransferState.WaitingForNetwork => "等待联网",
                NativeFileTransferState.NeedsOriginal => "待选择原文件",
                NativeFileTransferState.NameConflict => "同名冲突",
                NativeFileTransferState.SessionExpired => "会话已过期，待核对",
                NativeFileTransferState.OutcomeUnknown => "结果待核对",
                NativeFileTransferState.Failed => "失败",
                NativeFileTransferState.Paused => "已暂停",
                NativeFileTransferState.Completed => "已完成",
                NativeFileTransferState.Skipped => "已跳过",
                NativeFileTransferState.Canceled => "已取消",
                _ => "状态未知",
            };
            if (string.IsNullOrWhiteSpace(Error) || ContainsSensitiveCapability(Error)) return state;
            return state + " — " + Error;
        }
    }

    [JsonIgnore]
    public string ProgressText
    {
        get
        {
            if (State == NativeFileTransferState.Completed) return "100%";
            if (FileSize is not { } size || size <= 0) return $"{ConfirmedBytes:N0} 字节";
            return $"{Math.Min(100, ConfirmedBytes * 100 / size)}%";
        }
    }

    [JsonIgnore]
    public string TargetPath => Kind == NativeFileTransferKind.Upload
        ? DirectoryPath == "/" ? "/" + FileName : DirectoryPath.TrimEnd('/') + "/" + FileName
        : LocalPath ?? string.Empty;

    private static bool ContainsSensitiveCapability(string value) =>
        value.Contains("http://", StringComparison.OrdinalIgnoreCase)
        || value.Contains("https://", StringComparison.OrdinalIgnoreCase)
        || value.Contains("ticket=", StringComparison.OrdinalIgnoreCase)
        || value.Contains("token", StringComparison.OrdinalIgnoreCase)
        || value.Contains("authorization", StringComparison.OrdinalIgnoreCase)
        || value.Contains("bearer", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Stores transfer metadata and capability URLs encrypted for the current Windows user.</summary>
internal sealed class FileTransferQueueStore
{
    private const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _path;
    private readonly ITokenProtector _protector;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal FileTransferQueueStore(string path, ITokenProtector protector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    internal static FileTransferQueueStore CreateDefault()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PIM", "file-transfers.bin");
        return new FileTransferQueueStore(path, PlatformTokenProtector.Instance);
    }

    internal async Task<IReadOnlyList<NativeFileTransfer>> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path)) return Array.Empty<NativeFileTransfer>();
            if (!_protector.CanProtect)
                throw new PlatformNotSupportedException("文件传输队列只能在支持当前用户加密的系统上读取。");

            var protectedBytes = await File.ReadAllBytesAsync(_path, ct).ConfigureAwait(false);
            var payload = _protector.Unprotect(protectedBytes);
            var saved = JsonSerializer.Deserialize<QueueSnapshot>(payload, JsonOptions)
                ?? throw new InvalidDataException("文件传输队列内容无效。");
            if (saved.Version != CurrentVersion || saved.Items is null)
                throw new InvalidDataException("文件传输队列版本不受支持。");
            return saved.Items.Select(RestoreUploadReconciliationState).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static NativeFileTransfer RestoreUploadReconciliationState(NativeFileTransfer item)
    {
        if (item.Kind != NativeFileTransferKind.Upload
            || item.State is NativeFileTransferState.Completed or NativeFileTransferState.Skipped
            || item.RequiresReconciliation)
            return item;

        if (item.State is not (NativeFileTransferState.OutcomeUnknown or NativeFileTransferState.SessionExpired)
            && item.RetryCount <= 0 && item.ConfirmedBytes == 0
            && item.UploadUrl is null && item.UploadedItemId is null)
            return item;

        return item with { RequiresReconciliation = true };
    }

    internal async Task SaveAsync(IEnumerable<NativeFileTransfer> items, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_protector.CanProtect)
                throw new PlatformNotSupportedException("文件传输队列不会以明文形式保存。");

            var payload = JsonSerializer.SerializeToUtf8Bytes(
                new QueueSnapshot(CurrentVersion, items.ToArray()), JsonOptions);
            var protectedBytes = _protector.Protect(payload);
            var directory = Path.GetDirectoryName(_path)
                ?? throw new InvalidOperationException("文件传输队列路径无效。");
            Directory.CreateDirectory(directory);
            var temporaryPath = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await using (var stream = new FileStream(
                    temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                    FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await stream.WriteAsync(protectedBytes, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporaryPath, _path, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record QueueSnapshot(int Version, NativeFileTransfer[] Items);
}
