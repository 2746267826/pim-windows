using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.Tests;

public sealed class LocalStorageCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-storage-cache-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _settingsPath;
    private readonly string _cacheRoot;

    public LocalStorageCacheTests()
    {
        _settingsPath = Path.Combine(_root, "storage-cache-settings.json");
        _cacheRoot = Path.Combine(_root, "cache");
    }

    [Fact]
    public async Task MissingSettingsDefaultToAutomaticCleanupAndSavedChoiceSurvivesReload()
    {
        var store = new LocalStorageCacheSettingsStore(_settingsPath);
        var initial = await store.LoadAsync();

        Assert.True(initial.Settings.AutomaticCleanupEnabled);
        Assert.False(initial.ResetToSafeDefaults);

        await store.SaveAsync(new LocalStorageCacheSettings(false, DateTimeOffset.MinValue));

        var reloaded = await new LocalStorageCacheSettingsStore(_settingsPath).LoadAsync();
        Assert.False(reloaded.Settings.AutomaticCleanupEnabled);
        Assert.False(reloaded.ResetToSafeDefaults);
    }

    [Fact]
    public async Task InspectionReportsPendingMaterialAndPlaybackProtectionWithoutChangingNoteSelection()
    {
        var noteStore = new LocalNoteStore(_root);
        var note = await noteStore.CreateAsync("待上传笔记");
        await using (var content = new MemoryStream([1, 2, 3, 4]))
        {
            note = await noteStore.AddMaterialsAsync(
                note.NoteId,
                [new LocalNoteMaterialInput(
                    content,
                    "录音.ogg",
                    LocalNoteMaterialKind.RecordingSegment,
                    "audio/ogg")]);
        }

        var service = new LocalStorageCacheService(
            noteStore,
            new LocalStorageCacheSettingsStore(_settingsPath),
            cacheRoot: _cacheRoot);
        var pending = await service.InspectAsync();

        Assert.Equal(note.CurrentVersionId, (await noteStore.LoadAsync(note.NoteId)).CurrentVersionId);
        Assert.True(pending.PendingUploadBytes > 0);
        Assert.Contains(
            pending.RetainedItems,
            item => item.MaterialId == note.Materials[0].MaterialId
                && item.Reason.Contains("完整回执", StringComparison.Ordinal));

        var path = Path.Combine(_root, note.Materials[0].RelativePath);
        using var playback = noteStore.MaterialUsage.Acquire(
            path,
            note.Materials[0].ContentSha256,
            LocalNoteMaterialUsageKind.Playback,
            "播放器占用");
        var protectedSnapshot = await service.CheckRetainedItemsAsync();
        Assert.Contains(
            protectedSnapshot.RetainedItems,
            item => item.MaterialId == note.Materials[0].MaterialId
                && item.Status == "占用中"
                && item.Retryable);

        playback.Dispose();
        Assert.True(noteStore.MaterialUsage.TryAcquireCleanup(
            path,
            note.Materials[0].ContentSha256,
            out var cleanupLease,
            out _));
        cleanupLease!.Dispose();
    }

    [Fact]
    public async Task ExportHoldsMaterialLeaseDuringArchiveAndReleasesItAfterCompletion()
    {
        var noteStore = new LocalNoteStore(_root);
        var note = await noteStore.CreateAsync("导出占用");
        await using (var content = new MemoryStream([1, 2, 3, 4]))
        {
            note = await noteStore.AddMaterialsAsync(
                note.NoteId,
                [new LocalNoteMaterialInput(
                    content,
                    "录音.ogg",
                    LocalNoteMaterialKind.RecordingSegment,
                    "audio/ogg")]);
        }

        var material = Assert.Single(note.Materials);
        var path = Path.Combine(_root, material.RelativePath);
        var observedDuringExport = false;
        var cleanupBlockedDuringExport = false;
        noteStore.BeforeExportMaterialCopyAsyncForTest = () =>
        {
            observedDuringExport = noteStore.MaterialUsage.TryGetActive(
                path,
                material.ContentSha256,
                out var usage)
                && usage!.Kind == LocalNoteMaterialUsageKind.Export;
            cleanupBlockedDuringExport = !noteStore.MaterialUsage.TryAcquireCleanup(
                path,
                material.ContentSha256,
                out var cleanupLease,
                out _);
            cleanupLease?.Dispose();
            return Task.CompletedTask;
        };

        var output = Path.Combine(_root, "exports", "note.zip");
        await noteStore.ExportAsync(note.NoteId, note.CurrentVersionId, output);

        Assert.True(observedDuringExport);
        Assert.True(cleanupBlockedDuringExport);
        Assert.False(noteStore.MaterialUsage.TryGetActive(
            path,
            material.ContentSha256,
            out _));
    }

    [Fact]
    public async Task PlayerThumbnailAndPageRecoveryCachesCanBeClearedIndependently()
    {
        var playerCachePath = Path.Combine(_cacheRoot, "player");
        var thumbnailCachePath = Path.Combine(_cacheRoot, "thumbnails");
        var pageRecoveryCachePath = Path.Combine(_cacheRoot, "page-recovery");
        Directory.CreateDirectory(playerCachePath);
        Directory.CreateDirectory(thumbnailCachePath);
        Directory.CreateDirectory(pageRecoveryCachePath);
        var playerFile = Path.Combine(playerCachePath, "player.tmp");
        var thumbnailFile = Path.Combine(thumbnailCachePath, "thumbnail.tmp");
        var pageFile = Path.Combine(pageRecoveryCachePath, "page.tmp");
        await File.WriteAllBytesAsync(playerFile, [1]);
        await File.WriteAllBytesAsync(thumbnailFile, [1, 2]);
        await File.WriteAllBytesAsync(pageFile, [1, 2, 3]);

        var noteStore = new LocalNoteStore(_root);
        var service = new LocalStorageCacheService(
            noteStore,
            new LocalStorageCacheSettingsStore(_settingsPath),
            cacheRoot: _cacheRoot);
        var cleared = await service.ClearCacheAsync(LocalStorageCacheKind.Thumbnails);

        Assert.Equal(2, cleared.ReleasedBytes);
        Assert.False(File.Exists(thumbnailFile));
        Assert.True(File.Exists(playerFile));
        Assert.True(File.Exists(pageFile));

        using var playback = noteStore.MaterialUsage.Acquire(
            playerFile,
            "playback-cache:test",
            LocalNoteMaterialUsageKind.Playback,
            "播放器缓存占用");
        var protectedPlayer = await service.ClearCacheAsync(LocalStorageCacheKind.Player);
        Assert.Contains(
            protectedPlayer.Failures,
            failure => failure.Path == playerFile && failure.Retryable);
        Assert.True(File.Exists(playerFile));

        playback.Dispose();
        await service.ClearCacheAsync(LocalStorageCacheKind.Player);
        Assert.False(File.Exists(playerFile));
        Assert.True(File.Exists(pageFile));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        if (File.Exists(_settingsPath))
        {
            File.Delete(_settingsPath);
        }

    }
}
