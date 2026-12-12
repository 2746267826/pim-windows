using System.Security.Cryptography;
using System.Text.Json;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

internal sealed record TrackerQueueOwner(string Server, string? Account, string Device);

internal sealed class TrackerExitOutbox
{
    private readonly string _root;
    private readonly ApiClient _api;
    private readonly Func<string?> _account;
    private readonly object _ownerLock = new();
    private OwnerSnapshot _published;

    private sealed record OwnerSnapshot(
        TrackerQueueOwner Owner,
        (long Client, long Credential) Generation);

    private sealed record Entry(Guid Id, TrackerEventDto? Tracker, SiteEventUploadDto? Site);
    private sealed record Checkpoint(int Format, TrackerQueueOwner Owner, List<Entry> Entries);
    private sealed class Bucket
    {
        public List<Entry> Entries { get; } = [];
        public bool Loaded { get; set; }
        public bool OnDisk { get; set; }
        public bool AckPending { get; set; }
    }

    private readonly Dictionary<TrackerQueueOwner, Bucket> _buckets = [];
    private readonly SemaphoreSlim _transfer = new(1, 1);
    private int _inFlight;

    public TrackerExitOutbox(string root, ApiClient api, Func<string?> account)
    {
        _root = root;
        _api = api;
        _account = account;
        _published = CapturePublishedSnapshot();
        api.ExternalScopeChanged += RememberOwner;
    }

    public int InFlight => Volatile.Read(ref _inFlight);
    public int Count { get { lock (_buckets) return _buckets.Values.Sum(bucket => bucket.Entries.Count); } }
    public TrackerQueueOwner Owner
    {
        get
        {
            var observed = ReadOwner();
            lock (_ownerLock)
            {
                // AuthService updates CurrentUserId just before it installs the
                // bearer token. The published snapshot still belongs to the old
                // account and credential until the matching scope event arrives.
                // Do not attach the new account to the old request identity.
                if (_api.CurrentScopeGeneration != _published.Generation
                    || !string.Equals(observed.Server, _published.Owner.Server, StringComparison.Ordinal)
                    || !string.Equals(observed.Account, _published.Owner.Account, StringComparison.Ordinal))
                    return new TrackerQueueOwner(observed.Server, null, observed.Device);
                return _published.Owner;
            }
        }
    }

    public void Add(TrackerQueueOwner owner, TrackerEventDto item)
    {
        lock (_buckets) Get(owner).Entries.Add(new(Guid.NewGuid(), item, null));
    }

    public void Add(TrackerQueueOwner owner, SiteEventUploadDto item)
    {
        lock (_buckets) Get(owner).Entries.Add(new(Guid.NewGuid(), null, item));
    }

    public async Task SaveAsync(CancellationToken token)
    {
        await _transfer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                lock (_buckets)
                {
                    foreach (var (owner, bucket) in _buckets)
                    {
                        token.ThrowIfCancellationRequested();
                        Load(owner, bucket);
                        Write(owner, bucket);
                    }
                }
            }, token).ConfigureAwait(false);
        }
        finally { _transfer.Release(); }
    }

    public async Task<int> SendAsync(bool site, int limit, CancellationToken token)
    {
        await _transfer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var lease = _api.BeginOperationScope();
            var snapshot = CaptureSettledSnapshot(lease.Generation);
            if (snapshot is null) return 0;
            var owner = snapshot.Owner;
            if (string.IsNullOrWhiteSpace(owner.Account)) return 0;
            Bucket bucket;
            List<Entry> batch;
            lock (_buckets)
            {
                bucket = Get(owner);
                Load(owner, bucket);
                if (bucket.AckPending) Write(owner, bucket);
                batch = bucket.Entries.Where(item => site == (item.Site is not null)).Take(limit).ToList();
            }
            if (batch.Count == 0) return 0;
            _api.EnsureOperationScopeCurrent();
            if (!IsSnapshotCurrent(snapshot))
                throw new InvalidOperationException("采集身份已变化，未发送原批次。");
            Volatile.Write(ref _inFlight, batch.Count);
            var receipt = site
                ? await _api.UploadSiteEventsAsync(new() { DeviceId = owner.Device, Events = batch.ConvertAll(item => item.Site!) }, token).ConfigureAwait(false)
                : await _api.UploadTrackerEventsAsync(new() { DeviceId = owner.Device, Events = batch.ConvertAll(item => item.Tracker!) }, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _api.EnsureOperationScopeCurrent();
            if (!IsSnapshotCurrent(snapshot) || receipt is not { Code: 0 })
                throw new IOException("采集批次未取得原身份成功回执，保留待传。");
            var ids = batch.Select(item => item.Id).ToHashSet();
            lock (_buckets)
            {
                bucket.Entries.RemoveAll(item => ids.Contains(item.Id));
                if (bucket.OnDisk)
                {
                    bucket.AckPending = true;
                    Write(owner, bucket);
                }
            }
            return batch.Count;
        }
        finally
        {
            Volatile.Write(ref _inFlight, 0);
            _transfer.Release();
        }
    }

    private Bucket Get(TrackerQueueOwner owner)
    {
        if (!_buckets.TryGetValue(owner, out var bucket)) _buckets.Add(owner, bucket = new());
        return bucket;
    }

    private string Location(TrackerQueueOwner owner) => Path.Combine(_root,
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(owner))) + ".queue");

    private TrackerQueueOwner ReadOwner()
        => new(_api.CurrentBaseUrl, _account(), Environment.MachineName);

    private OwnerSnapshot? CaptureSettledSnapshot((long Client, long Credential) generation)
    {
        var observed = ReadOwner();
        lock (_ownerLock)
        {
            if (_published.Generation != generation
                || !string.Equals(observed.Server, _published.Owner.Server, StringComparison.Ordinal)
                || !string.Equals(observed.Account, _published.Owner.Account, StringComparison.Ordinal))
                return null;
            return _published;
        }
    }

    private bool IsSnapshotCurrent(OwnerSnapshot snapshot)
    {
        var observed = ReadOwner();
        lock (_ownerLock)
        {
            return _api.CurrentScopeGeneration == snapshot.Generation
                && string.Equals(observed.Server, snapshot.Owner.Server, StringComparison.Ordinal)
                && string.Equals(observed.Account, snapshot.Owner.Account, StringComparison.Ordinal);
        }
    }

    private OwnerSnapshot CapturePublishedSnapshot()
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var before = _api.CurrentScopeGeneration;
            var observed = ReadOwner();
            var after = _api.CurrentScopeGeneration;
            if (before == after) return new OwnerSnapshot(observed, after);
        }

        return new OwnerSnapshot(
            new TrackerQueueOwner(_api.CurrentBaseUrl, null, Environment.MachineName),
            _api.CurrentScopeGeneration);
    }

    private void RememberOwner()
    {
        lock (_ownerLock)
        {
            var current = _api.CurrentScopeGeneration;
            // A spurious event that did not change the deployment or credential
            // generation must not move the queue to a newly published account.
            if (current == _published.Generation) return;
            _published = CapturePublishedSnapshot();
        }
    }

    private void Load(TrackerQueueOwner owner, Bucket bucket)
    {
        if (bucket.Loaded) return;
        byte[] protectedBytes;
        try { protectedBytes = File.ReadAllBytes(Location(owner)); }
        catch (FileNotFoundException) { bucket.Loaded = true; return; }
        catch (DirectoryNotFoundException) { bucket.Loaded = true; return; }
        var saved = JsonSerializer.Deserialize<Checkpoint>(PlatformTokenProtector.Instance.Unprotect(protectedBytes));
        if (saved is not { Format: 1, Entries: not null } || saved.Owner != owner
            || saved.Entries.Any(item => item is null || item.Id == Guid.Empty || (item.Site is null) == (item.Tracker is null))
            || saved.Entries.Select(item => item.Id).Distinct().Count() != saved.Entries.Count)
            throw new InvalidDataException("原采集检查点无效，没有覆盖或发送。");
        bucket.Entries.InsertRange(0, saved.Entries);
        bucket.OnDisk = bucket.Loaded = true;
    }

    private void Write(TrackerQueueOwner owner, Bucket bucket)
    {
        var path = Location(owner);
        if (bucket.Entries.Count == 0)
        {
            if (bucket.OnDisk) File.Delete(path);
            bucket.OnDisk = bucket.AckPending = false;
            return;
        }
        Directory.CreateDirectory(_root);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Checkpoint(1, owner, bucket.Entries));
        var protectedBytes = PlatformTokenProtector.Instance.Protect(bytes);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(protectedBytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            bucket.OnDisk = true;
            if (!PlatformTokenProtector.Instance.Unprotect(File.ReadAllBytes(path)).AsSpan().SequenceEqual(bytes))
                throw new IOException("本机采集检查点读回与原批次不符。");
            bucket.AckPending = false;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
