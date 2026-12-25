using System.Text.Json;

namespace Pim.Client.Core.Services.Notes;

public enum LocalStorageCacheKind
{
    Player,
    Thumbnails,
    PageRecovery,
}

public sealed record LocalStorageRetentionItem(
    Guid NoteId,
    Guid VersionId,
    Guid? MaterialId,
    string Name,
    string Status,
    string Reason,
    bool Retryable,
    long SizeBytes,
    string? RelativePath);

public sealed record LocalStorageCacheFailure(
    string Scope,
    string Path,
    string Reason,
    bool Retryable);

public sealed record LocalStorageCacheSnapshot(
    long TotalBytes,
    long UploadedBytes,
    long PendingUploadBytes,
    long ProtectedBytes,
    long TemporaryCacheBytes,
    bool AutomaticCleanupEnabled,
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<LocalStorageRetentionItem> RetainedItems,
    IReadOnlyList<LocalStorageCacheFailure> Failures);

public sealed record LocalStorageCacheClearResult(
    LocalStorageCacheKind Kind,
    long ReleasedBytes,
    int DeletedFiles,
    IReadOnlyList<LocalStorageCacheFailure> Failures);

public sealed record LocalStorageCacheLog(
    DateTimeOffset At,
    LocalStorageCacheKind Kind,
    long ReleasedBytes,
    int DeletedFiles,
    IReadOnlyList<LocalStorageCacheFailure> Failures);

/// <summary>
/// Read-only inspection of note payload protection plus independent temporary
/// cache cleanup. It never edits note or version metadata.
/// </summary>
public sealed class LocalStorageCacheService
{
    private const string CacheLogFileName = "storage-cache-log.jsonl";
    private static readonly JsonSerializerOptions LogOptions = new(JsonSerializerDefaults.Web);

    private readonly LocalNoteStore _store;
    private readonly LocalStorageCacheSettingsStore _settings;
    private readonly Func<CloudNoteAccountScope?>? _accountProvider;
    private readonly Func<Guid, bool>? _isNoteRecording;
    private readonly string _cacheRoot;
    private readonly bool _includeExternalPlayerCacheRoots;

    public LocalStorageCacheService(
        LocalNoteStore store,
        LocalStorageCacheSettingsStore settings,
        Func<CloudNoteAccountScope?>? accountProvider = null,
        Func<Guid, bool>? isNoteRecording = null,
        string? cacheRoot = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _accountProvider = accountProvider;
        _isNoteRecording = isNoteRecording;
        _cacheRoot = Path.GetFullPath(cacheRoot ?? CacheRoot);
        _includeExternalPlayerCacheRoots = cacheRoot is null;
    }

    public LocalStorageCacheSettingsStore Settings => _settings;

    public static string CacheRoot
    {
        get
        {
            var root = Environment.GetEnvironmentVariable("PIM_CONFIG_DIR");
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PIM");
            }

            return Path.Combine(root, "cache");
        }
    }

    public static string PlayerCachePath => Path.Combine(CacheRoot, "player");

    public static string ThumbnailCachePath => Path.Combine(CacheRoot, "thumbnails");

    public static string PageRecoveryCachePath => Path.Combine(CacheRoot, "page-recovery");

    public async Task<LocalStorageCacheSnapshot> InspectAsync(
        CancellationToken cancellationToken = default)
    {
        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        var retained = new List<LocalStorageRetentionItem>();
        var failures = new List<LocalStorageCacheFailure>();
        var uploaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var protectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allFiles = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        var completeBindings = await LoadCompleteBindingsAsync(cancellationToken).ConfigureAwait(false);
        LocalNoteListResult notes;
        try
        {
            notes = await _store.ListWithFailuresAsync(
                null,
                LocalNoteSort.UpdatedAtDescending,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LocalNoteStoreException)
        {
            failures.Add(new LocalStorageCacheFailure(
                "notes",
                _store.Root,
                "读取本机笔记库失败：" + ex.GetType().Name,
                true));
            notes = new LocalNoteListResult([], []);
        }

        foreach (var readFailure in notes.Failures)
        {
            failures.Add(new LocalStorageCacheFailure(
                "notes",
                readFailure.NoteId?.ToString("D") ?? _store.Root,
                readFailure.Message,
                true));
        }

        foreach (var summary in notes.Notes.Where(item => item.NoteId != Guid.Empty))
        {
            cancellationToken.ThrowIfCancellationRequested();
            LocalNoteDocument note;
            try
            {
                note = await _store.LoadAsync(summary.NoteId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LocalNoteStoreException)
            {
                failures.Add(new LocalStorageCacheFailure(
                    "note",
                    summary.NoteId.ToString("D"),
                    "读取笔记存储状态失败：" + ex.GetType().Name,
                    true));
                continue;
            }

            IReadOnlyList<LocalNoteVersion> versions;
            try
            {
                versions = await _store.ListVersionsAsync(summary.NoteId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LocalNoteStoreException)
            {
                failures.Add(new LocalStorageCacheFailure(
                    "versions",
                    summary.NoteId.ToString("D"),
                    "读取固定版本状态失败：" + ex.GetType().Name,
                    true));
                continue;
            }

            foreach (var version in versions)
            {
                var recordingActive = _isNoteRecording?.Invoke(summary.NoteId) == true;
                var completeReceipt = version.LastCleanup is { } cleanup
                    && IsCompletePhase(cleanup.Phase);
                var completeBinding = completeBindings.Contains((summary.NoteId, version.VersionId));
                var isPending = !completeReceipt && !completeBinding;
                var materials = ResolveMetadata(note, version);
                foreach (var material in materials)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!TryResolvePath(material.RelativePath, out var path))
                    {
                        failures.Add(new LocalStorageCacheFailure(
                            "material",
                            material.RelativePath,
                            "材料路径无效或越出本机笔记库。",
                            false));
                        continue;
                    }

                    var exists = File.Exists(path);
                    var size = exists ? SafeLength(path, material.Length) : 0;
                    if (exists)
                    {
                        allFiles[path] = Math.Max(allFiles.GetValueOrDefault(path), size);
                        if (completeReceipt || completeBinding)
                        {
                            uploaded.Add(path);
                        }
                        else if (isPending)
                        {
                            pending.Add(path);
                        }
                    }

                    var usage = _store.MaterialUsage.GetActiveSnapshot()
                        .FirstOrDefault(item =>
                            string.Equals(item.AbsolutePath, path, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(item.ContentSha256, material.ContentSha256, StringComparison.OrdinalIgnoreCase));
                    var cleanupReceipt = version.LastCleanup?.Materials.FirstOrDefault(item =>
                        item.MaterialId == material.MaterialId
                        || string.Equals(item.RelativePath, material.RelativePath, StringComparison.OrdinalIgnoreCase));
                    var retainedOutcome = cleanupReceipt is { Outcome: LocalNoteCleanupMaterialOutcome.Deleted
                            or LocalNoteCleanupMaterialOutcome.AlreadyMissing } ? null : cleanupReceipt;
                    var reason = usage is not null
                        ? usage.Reason
                        : recordingActive
                            ? "录音仍在进行，原件保留。"
                        : retainedOutcome is not null
                            ? retainedOutcome.Failure ?? retainedOutcome.Outcome.ToString()
                            : isPending
                                ? "尚未收到 Uploaded 或 Conflict 完整回执，原件保留。"
                                : completeReceipt || completeBinding
                                    ? "完整回执已确认，但本机材料仍待清理。"
                                    : "本机材料受保护。";
                    var retryable = usage is not null
                        || cleanupReceipt?.Retryable == true
                        || isPending
                        || completeReceipt
                        || completeBinding;
                    if (exists && (usage is not null || isPending || retainedOutcome is not null
                        || completeReceipt || completeBinding))
                    {
                        protectedFiles.Add(path);
                        AddRetained(
                            retained,
                            summary.NoteId,
                            version.VersionId,
                            material,
                            status: usage is null && !recordingActive ? "保留" : "占用中",
                            reason,
                            retryable,
                            size);
                    }
                }

                if (!string.IsNullOrEmpty(version.Markdown))
                {
                    var bodyKey = $"document:{note.NoteId:D}:{version.VersionId:D}";
                    var bodySize = System.Text.Encoding.UTF8.GetByteCount(version.Markdown);
                    var bodyReason = recordingActive
                        ? "录音仍在进行，正文和材料继续保留。"
                        : version.LastCleanup?.Document?.Failure
                            ?? (version.PayloadState is LocalNotePayloadState.Present
                                ? isPending
                                    ? "正文对应版本尚未收到完整回执，正文保留。"
                                    : "正文仍在本机索引中，清理状态待核对。"
                                : "正文清理受保护。");
                    allFiles[bodyKey] = bodySize;
                    if (completeReceipt || completeBinding)
                    {
                        uploaded.Add(bodyKey);
                    }
                    else if (isPending)
                    {
                        pending.Add(bodyKey);
                    }
                    AddRetained(
                        retained,
                        note.NoteId,
                        version.VersionId,
                        null,
                        "正文",
                        bodyReason,
                        retryable: isPending
                            || completeReceipt
                            || completeBinding
                            || version.LastCleanup?.Document?.Retryable == true,
                        bodySize);
                    protectedFiles.Add(bodyKey);
                }
            }
        }

        var temporaryBytes = GetCacheFiles(failures).Sum(file => file.Length);
        var totalBytes = allFiles.Values.Sum() + temporaryBytes;
        var uploadedBytes = uploaded.Sum(path => allFiles.GetValueOrDefault(path));
        var pendingBytes = pending.Sum(path => allFiles.GetValueOrDefault(path));
        var protectedBytes = protectedFiles.Sum(path => allFiles.GetValueOrDefault(path));
        return new LocalStorageCacheSnapshot(
            totalBytes,
            uploadedBytes,
            pendingBytes,
            protectedBytes,
            temporaryBytes,
            settings.Settings.AutomaticCleanupEnabled,
            DateTimeOffset.UtcNow,
            retained,
            failures);
    }

    public async Task<LocalStorageCacheSnapshot> CheckRetainedItemsAsync(
        CancellationToken cancellationToken = default)
        => await InspectAsync(cancellationToken).ConfigureAwait(false);

    public async Task SetAutomaticCleanupAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
        => await _settings.SaveAsync(
            new LocalStorageCacheSettings(enabled, DateTimeOffset.UtcNow),
            cancellationToken).ConfigureAwait(false);

    public async Task<LocalStorageCacheClearResult> ClearCacheAsync(
        LocalStorageCacheKind kind,
        CancellationToken cancellationToken = default)
    {
        var failures = new List<LocalStorageCacheFailure>();
        long releasedBytes = 0;
        var deletedFiles = 0;
        foreach (var root in CacheRoots(kind))
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var file in EnumerateFilesSafely(root, failures, kind.ToString()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullPath = Path.GetFullPath(file);
                if (!_store.MaterialUsage.TryAcquireCleanup(
                        fullPath,
                        "cache:" + fullPath,
                        out var cleanupLease,
                        out var activeUsage))
                {
                    failures.Add(new LocalStorageCacheFailure(
                        kind.ToString(),
                        file,
                        (activeUsage?.Reason ?? "缓存文件正在被其他本机操作占用") + "，未清理。",
                        true));
                    continue;
                }

                using var reservation = cleanupLease!;
                try
                {
                    var length = new FileInfo(file).Length;
                    File.Delete(file);
                    releasedBytes = checked(releasedBytes + length);
                    deletedFiles++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures.Add(new LocalStorageCacheFailure(
                        kind.ToString(),
                        file,
                        "缓存文件被占用或权限不足：" + ex.GetType().Name,
                        true));
                }
            }

            string[] directories;
            try
            {
                directories = Directory.GetDirectories(root, "*", SearchOption.AllDirectories);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add(new LocalStorageCacheFailure(
                    kind.ToString(),
                    root,
                    "读取缓存子目录失败：" + ex.GetType().Name,
                    true));
                continue;
            }

            foreach (var directory in directories.OrderByDescending(path => path.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(directory).Any())
                    {
                        Directory.Delete(directory);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures.Add(new LocalStorageCacheFailure(
                        kind.ToString(),
                        directory,
                        "缓存目录无法清理：" + ex.GetType().Name,
                        true));
                }
            }
        }

        var logFailure = await AppendCacheLogAsync(
            new LocalStorageCacheLog(
                DateTimeOffset.UtcNow,
                kind,
                releasedBytes,
                deletedFiles,
                failures),
            cancellationToken).ConfigureAwait(false);
        if (logFailure is not null)
        {
            failures.Add(logFailure);
        }

        return new LocalStorageCacheClearResult(kind, releasedBytes, deletedFiles, failures);
    }

    private async Task<HashSet<(Guid NoteId, Guid VersionId)>> LoadCompleteBindingsAsync(
        CancellationToken cancellationToken)
    {
        var result = new HashSet<(Guid, Guid)>();
        var scope = _accountProvider?.Invoke();
        if (scope is null)
        {
            return result;
        }

        try
        {
            var bindings = await _store.ListCloudBindingsAsync(
                scope.ServerUrl,
                scope.AccountId,
                cancellationToken).ConfigureAwait(false);
            foreach (var binding in bindings.Where(item => IsCompletePhase(item.Phase)))
            {
                result.Add((binding.NoteId, binding.LastVersionId));
            }
        }
        catch (Exception)
        {
            // Local cleanup inspection remains available while the account is offline.
        }

        return result;
    }

    private IEnumerable<string> CacheRoots(LocalStorageCacheKind kind)
    {
        yield return kind switch
        {
            LocalStorageCacheKind.Player => Path.Combine(_cacheRoot, "player"),
            LocalStorageCacheKind.Thumbnails => Path.Combine(_cacheRoot, "thumbnails"),
            LocalStorageCacheKind.PageRecovery => Path.Combine(_cacheRoot, "page-recovery"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        if (kind == LocalStorageCacheKind.Player && _includeExternalPlayerCacheRoots)
        {
            yield return Path.Combine(Path.GetTempPath(), "pim-recording-playback");
            foreach (var source in EnumeratePlayerSourceDirectories())
            {
                yield return source;
            }
        }
    }

    private static IEnumerable<string> EnumeratePlayerSourceDirectories()
    {
        if (!Directory.Exists(Path.GetTempPath()))
        {
            yield break;
        }

        IEnumerable<string> sources;
        try
        {
            sources = Directory.EnumerateDirectories(
                Path.GetTempPath(),
                "pim-recording-source-*",
                SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var source in sources)
        {
            yield return source;
        }
    }

    private IEnumerable<FileInfo> GetCacheFiles(
        List<LocalStorageCacheFailure> failures)
    {
        foreach (var root in EnumCacheRoots())
        {
            foreach (var path in EnumerateFilesSafely(root, failures, "inspect"))
            {
                FileInfo? info = null;
                try
                {
                    info = new FileInfo(path);
                }
                catch (IOException ex)
                {
                    failures.Add(new LocalStorageCacheFailure(
                        "inspect",
                        path,
                        "读取缓存文件信息失败：" + ex.GetType().Name,
                        true));
                }
                catch (UnauthorizedAccessException ex)
                {
                    failures.Add(new LocalStorageCacheFailure(
                        "inspect",
                        path,
                        "读取缓存文件信息失败：" + ex.GetType().Name,
                        true));
                }

                if (info?.Exists == true)
                {
                    yield return info;
                }
            }
        }
    }

    private IEnumerable<string> EnumCacheRoots()
    {
        foreach (var kind in Enum.GetValues<LocalStorageCacheKind>())
        {
            foreach (var root in CacheRoots(kind))
            {
                yield return root;
            }
        }
    }

    private static IEnumerable<string> EnumerateFilesSafely(
        string root,
        List<LocalStorageCacheFailure> failures,
        string scope)
    {
        if (!Directory.Exists(root))
        {
            yield break;
        }

        IEnumerator<string>? enumerator = null;
        try
        {
            enumerator = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).GetEnumerator();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add(new LocalStorageCacheFailure(scope, root, "读取缓存目录失败：" + ex.GetType().Name, true));
            yield break;
        }

        using (enumerator)
        {
            while (true)
            {
                string path;
                try
                {
                    if (!enumerator.MoveNext())
                    {
                        yield break;
                    }

                    path = enumerator.Current;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures.Add(new LocalStorageCacheFailure(scope, root, "读取缓存文件列表失败：" + ex.GetType().Name, true));
                    yield break;
                }

                yield return path;
            }
        }
    }

    private async Task<LocalStorageCacheFailure?> AppendCacheLogAsync(
        LocalStorageCacheLog entry,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(_store.Root, CacheLogFileName);
        try
        {
            await File.AppendAllTextAsync(
                path,
                JsonSerializer.Serialize(entry, LogOptions) + Environment.NewLine,
                cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (IOException ex)
        {
            return new LocalStorageCacheFailure(
                "log",
                path,
                "无法写入缓存清理日志：" + ex.GetType().Name,
                true);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new LocalStorageCacheFailure(
                "log",
                path,
                "无法写入缓存清理日志：" + ex.GetType().Name,
                true);
        }
    }

    private bool TryResolvePath(string relativePath, out string path)
    {
        path = string.Empty;
        try
        {
            path = Path.GetFullPath(Path.Combine(_store.Root, relativePath));
            var relative = Path.GetRelativePath(_store.Root, path);
            return relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !Path.IsPathRooted(relative);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static LocalNoteMaterial[] ResolveMetadata(
        LocalNoteDocument note,
        LocalNoteVersion version)
    {
        var available = version.Materials.Count > 0 ? version.Materials : note.Materials;
        var byId = available.GroupBy(item => item.MaterialId).ToDictionary(group => group.Key, group => group.First());
        return version.MaterialIds
            .Where(byId.ContainsKey)
            .Select(materialId => byId[materialId])
            .ToArray();
    }

    private static long SafeLength(string path, long fallback)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return fallback;
        }
        catch (UnauthorizedAccessException)
        {
            return fallback;
        }
    }

    private static void AddRetained(
        List<LocalStorageRetentionItem> retained,
        Guid noteId,
        Guid versionId,
        LocalNoteMaterial? material,
        string status,
        string reason,
        bool retryable,
        long sizeBytes)
    {
        var key = $"{noteId:D}|{versionId:D}|{material?.MaterialId:D}|{material?.RelativePath}";
        if (retained.Any(item =>
                $"{item.NoteId:D}|{item.VersionId:D}|{item.MaterialId:D}|{item.RelativePath}"
                == key))
        {
            return;
        }

        retained.Add(new LocalStorageRetentionItem(
            noteId,
            versionId,
            material?.MaterialId,
            material?.DisplayName ?? "正文",
            status,
            reason,
            retryable,
            sizeBytes,
            material?.RelativePath));
    }

    private static bool IsCompletePhase(string? phase)
        => string.Equals(phase, "Uploaded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(phase, "Conflict", StringComparison.OrdinalIgnoreCase);
}
