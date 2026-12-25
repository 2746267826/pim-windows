namespace Pim.Client.Core.Services.Notes;

public enum LocalNoteMaterialUsageKind
{
    Export,
    Playback,
    Processing,
    Cleanup,
}

public sealed record LocalNoteMaterialUsage(
    Guid LeaseId,
    string AbsolutePath,
    string ContentSha256,
    LocalNoteMaterialUsageKind Kind,
    string Reason);

/// <summary>
/// Tracks local material users that can outlive a single file read. Cleanup
/// consults this registry before deleting content-addressed files.
/// </summary>
public sealed class LocalNoteMaterialUsageRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, LocalNoteMaterialUsage> _usages = [];

    public IDisposable Acquire(
        string absolutePath,
        string contentSha256,
        LocalNoteMaterialUsageKind kind,
        string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(absolutePath))
        {
            throw new ArgumentException("材料路径不能为空。", nameof(absolutePath));
        }
        if (string.IsNullOrWhiteSpace(contentSha256))
        {
            throw new ArgumentException("材料 SHA-256 不能为空。", nameof(contentSha256));
        }

        var usage = new LocalNoteMaterialUsage(
            Guid.NewGuid(),
            Path.GetFullPath(absolutePath),
            contentSha256,
            kind,
            string.IsNullOrWhiteSpace(reason) ? Describe(kind) : reason);
        lock (_gate)
        {
            if (_usages.Values.Any(item =>
                    item.Kind == LocalNoteMaterialUsageKind.Cleanup
                    && Matches(item, usage.AbsolutePath, usage.ContentSha256)))
            {
                throw new IOException("该材料正在清理，当前操作未登记占用。");
            }

            _usages.Add(usage.LeaseId, usage);
        }

        return new Lease(this, usage.LeaseId);
    }

    /// <summary>
    /// Atomically reserves a material for deletion after checking all active
    /// export, playback and processing leases. The reservation is held until
    /// the caller disposes the returned lease.
    /// </summary>
    public bool TryAcquireCleanup(
        string absolutePath,
        string contentSha256,
        out IDisposable? lease,
        out LocalNoteMaterialUsage? activeUsage)
    {
        if (string.IsNullOrWhiteSpace(absolutePath))
        {
            throw new ArgumentException("材料路径不能为空。", nameof(absolutePath));
        }
        if (string.IsNullOrWhiteSpace(contentSha256))
        {
            throw new ArgumentException("材料 SHA-256 不能为空。", nameof(contentSha256));
        }

        var fullPath = Path.GetFullPath(absolutePath);
        lock (_gate)
        {
            activeUsage = _usages.Values.FirstOrDefault(item =>
                Matches(item, fullPath, contentSha256));
            if (activeUsage is not null)
            {
                lease = null;
                return false;
            }

            var reservation = new LocalNoteMaterialUsage(
                Guid.NewGuid(),
                fullPath,
                contentSha256,
                LocalNoteMaterialUsageKind.Cleanup,
                "清理操作占用");
            _usages.Add(reservation.LeaseId, reservation);
            lease = new Lease(this, reservation.LeaseId);
            return true;
        }
    }

    public bool TryGetActive(
        string absolutePath,
        string contentSha256,
        out LocalNoteMaterialUsage? usage)
    {
        var fullPath = Path.GetFullPath(absolutePath);
        lock (_gate)
        {
            usage = _usages.Values.FirstOrDefault(item =>
                Matches(item, fullPath, contentSha256));
            return usage is not null;
        }
    }

    public IReadOnlyList<LocalNoteMaterialUsage> GetActiveSnapshot()
    {
        lock (_gate)
        {
            return _usages.Values.ToArray();
        }
    }

    private void Release(Guid leaseId)
    {
        lock (_gate)
        {
            _usages.Remove(leaseId);
        }
    }

    private static string Describe(LocalNoteMaterialUsageKind kind)
        => kind switch
        {
            LocalNoteMaterialUsageKind.Export => "导出占用",
            LocalNoteMaterialUsageKind.Playback => "播放器占用",
            LocalNoteMaterialUsageKind.Processing => "处理占用",
            LocalNoteMaterialUsageKind.Cleanup => "清理操作占用",
            _ => "材料占用",
        };

    private static bool Matches(
        LocalNoteMaterialUsage usage,
        string absolutePath,
        string contentSha256)
        => string.Equals(usage.AbsolutePath, absolutePath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(usage.ContentSha256, contentSha256, StringComparison.OrdinalIgnoreCase);

    private sealed class Lease(LocalNoteMaterialUsageRegistry owner, Guid leaseId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(leaseId);
            }
        }
    }
}

public sealed class LocalNoteMaterialProcessingScope : IDisposable
{
    private readonly IReadOnlyList<IDisposable> _leases;
    private int _disposed;

    internal LocalNoteMaterialProcessingScope(
        LocalNoteDocument note,
        LocalNoteVersion version,
        IReadOnlyList<LocalNoteMaterialFile> materials,
        IReadOnlyList<IDisposable> leases)
    {
        Note = note;
        Version = version;
        Materials = materials;
        _leases = leases;
    }

    public LocalNoteDocument Note { get; }

    public LocalNoteVersion Version { get; }

    public IReadOnlyList<LocalNoteMaterialFile> Materials { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        for (var index = _leases.Count - 1; index >= 0; index--)
        {
            _leases[index].Dispose();
        }
    }
}
