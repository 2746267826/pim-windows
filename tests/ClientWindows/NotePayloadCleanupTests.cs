using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.Tests;

public sealed class NotePayloadCleanupTests : IDisposable
{
    private const string AccountId = "11111111-1111-1111-1111-111111111111";
    private const string ServerUrl = "http://127.0.0.1:5858";
    private const int PartSize = 1_048_576;
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-note-payload-cleanup-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task UploadedCompleteCleansPayloadAndKeepsLocalIndex()
    {
        var (store, note, material, bundle) = await CreatePhotoNoteAsync();
        var handler = new MaterialHandler(bundle)
        {
            Phase = "Uploaded",
            Current = true,
        };
        var service = CreateService(store, handler);

        var result = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);

        Assert.Equal("Uploaded", result.Upload.Phase);
        var cleanupResult = result.Cleanup
            ?? throw new InvalidOperationException("上传结果未返回清理回执。");
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, cleanupResult.Outcome);
        Assert.True(cleanupResult.ReleasedBytes > 0);
        Assert.False(File.Exists(Path.Combine(_root, material.RelativePath)));
        Assert.True(File.Exists(NotePath(note.NoteId)));
        Assert.True(File.Exists(VersionPath(note.NoteId, note.CurrentVersionId)));
        Assert.True(File.Exists(Path.Combine(_root, "cloud-bindings.json")));

        var reopened = new LocalNoteStore(_root);
        var loaded = await reopened.LoadAsync(note.NoteId);
        Assert.Equal(note.CurrentVersionId, loaded.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, loaded.PayloadState);
        Assert.Single(loaded.Materials);
        Assert.Equal(material.MaterialId, loaded.Materials[0].MaterialId);
        Assert.Equal(material.ContentSha256, loaded.Materials[0].ContentSha256);
        var reloadedVersion = await reopened.LoadVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, reloadedVersion.PayloadState);
        Assert.NotNull(reloadedVersion.LastCleanup);
        Assert.Equal(bundle.Files.Count, reloadedVersion.LastCleanup!.Files.Count);
        Assert.Equal(
            material.ContentSha256,
            Assert.Single(reloadedVersion.LastCleanup.Materials).ContentSha256);
        await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
            reopened.ResolveMaterialFileAsync(note.NoteId, material.MaterialId));

        var authorization = Authorization(bundle, "Uploaded");
        var retry = await reopened.CleanupUploadedVersionAsync(authorization);
        Assert.Equal(LocalNotePayloadCleanupOutcome.AlreadyCleaned, retry.Outcome);
        Assert.Equal(0, retry.ReleasedBytes);

        var log = await reopened.ReadCleanupLogAsync();
        var entry = Assert.Single(log);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, entry.Outcome);
        Assert.Matches("^[0-9a-f]{64}$", entry.AccountScopeHash);
        Assert.DoesNotContain(
            AccountId,
            await File.ReadAllTextAsync(Path.Combine(_root, "cleanup-log.jsonl")));
        Assert.DoesNotContain(
            AccountId,
            await File.ReadAllTextAsync(VersionPath(note.NoteId, note.CurrentVersionId)));
    }

    [Fact]
    public async Task ConflictCompleteCleansOriginalWithoutChangingVersionSelection()
    {
        var (store, note, material, bundle) = await CreatePhotoNoteAsync();
        var authoritativeHead = Guid.NewGuid().ToString("D");
        var handler = new MaterialHandler(bundle)
        {
            Phase = "Conflict",
            Conflict = true,
            Current = false,
            CurrentVersionId = authoritativeHead,
        };
        var service = CreateService(store, handler);

        var upload = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);

        Assert.Equal("Conflict", upload.Upload.Phase);
        Assert.True(upload.Upload.HasConflict);
        Assert.Equal(
            LocalNotePayloadCleanupOutcome.Cleaned,
            (upload.Cleanup ?? throw new InvalidOperationException("上传结果未返回清理回执。")).Outcome);
        var path = Path.Combine(_root, material.RelativePath);
        Assert.False(File.Exists(path));

        var reopened = new LocalNoteStore(_root);
        var loaded = await reopened.LoadAsync(note.NoteId);
        Assert.Equal(LocalNotePayloadState.Cleaned, loaded.PayloadState);
        Assert.Equal(note.CurrentVersionId, loaded.CurrentVersionId);
        var binding = await reopened.LoadCloudBindingAsync(note.NoteId, ServerUrl, AccountId);
        Assert.NotNull(binding);
        Assert.True(binding!.HasConflict);
        Assert.Equal(note.CurrentVersionId, binding.LastVersionId);
        Assert.Single(loaded.Materials);
    }

    [Fact]
    public async Task SharedShaStaysForPendingNoteAndIsReleasedAfterBothReceiptsAreComplete()
    {
        var sharedBytes = Photo("shared-content-addressed-payload");
        var (firstStore, firstNote, firstMaterial, firstBundle) =
            await CreatePhotoNoteAsync(sharedBytes, "共享材料第一笔记");
        var (secondStore, secondNote, secondMaterial, secondBundle) =
            await CreatePhotoNoteAsync(sharedBytes, "共享材料第二笔记");
        var sharedPath = Path.Combine(_root, firstMaterial.RelativePath);

        Assert.Equal(firstMaterial.ContentSha256, secondMaterial.ContentSha256);
        Assert.Equal(firstMaterial.RelativePath, secondMaterial.RelativePath);

        var firstHandler = new MaterialHandler(firstBundle)
        {
            Phase = "Uploaded",
            Current = true,
        };
        var firstUpload = await CreateService(firstStore, firstHandler).UploadVersionAsync(
            firstNote.NoteId,
            firstNote.CurrentVersionId,
            userConfirmedStorage: true);
        var firstCleanup = firstUpload.Cleanup
            ?? throw new InvalidOperationException("Uploaded 上传结果未返回清理回执。");

        Assert.Equal("Uploaded", firstUpload.Upload.Phase);
        Assert.Contains(
            firstCleanup.Materials,
            material => material.Outcome == LocalNoteCleanupMaterialOutcome.SharedReference);
        Assert.True(File.Exists(sharedPath));

        var secondHandler = new MaterialHandler(secondBundle)
        {
            Phase = "Uploaded",
            Current = true,
        };
        var secondUpload = await CreateService(secondStore, secondHandler).UploadVersionAsync(
            secondNote.NoteId,
            secondNote.CurrentVersionId,
            userConfirmedStorage: true);
        var secondCleanup = secondUpload.Cleanup
            ?? throw new InvalidOperationException("Uploaded 上传结果未返回清理回执。");

        Assert.Equal("Uploaded", secondUpload.Upload.Phase);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, secondCleanup.Outcome);
        Assert.False(File.Exists(sharedPath));
    }

    [Fact]
    public async Task LostWholeVersionReceiptKeepsDurablePayloadForReconciliation()
    {
        var (store, note, material, bundle) = await CreatePhotoNoteAsync();
        var handler = new MaterialHandler(bundle)
        {
            FailCompleteResponse = true,
        };

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            CreateService(store, handler).UploadVersionAsync(
                note.NoteId,
                note.CurrentVersionId,
                userConfirmedStorage: true));

        Assert.True(File.Exists(Path.Combine(_root, material.RelativePath)));
        Assert.Equal(LocalNotePayloadState.Present, (await store.LoadAsync(note.NoteId)).PayloadState);
        Assert.Null((await store.LoadVersionAsync(note.NoteId, note.CurrentVersionId)).LastCleanup);
        Assert.Empty(await store.ReadCleanupLogAsync());
    }

    [Fact]
    public async Task ReconfirmRefusesIncompleteOrMismatchedWholeVersionReceipt()
    {
        var (store, note, material, bundle) = await CreatePhotoNoteAsync();
        var handler = new MaterialHandler(bundle)
        {
            Phase = "Uploaded",
            Current = true,
        };
        var service = CreateService(store, handler);
        var path = Path.Combine(_root, material.RelativePath);
        var photoFile = bundle.Files.First(file => file.Kind == "Photo");

        handler.ManifestJsonOverride = bundle.ManifestJson.Replace(
            photoFile.Sha256,
            new string('a', 64),
            StringComparison.Ordinal);
        var mismatch = await service.ReconfirmResolvedVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Retained, mismatch.Outcome);
        Assert.Contains("未删除", mismatch.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(path));

        handler.ManifestJsonOverride = null;
        handler.Phase = "Uploading";
        var incomplete = await service.ReconfirmResolvedVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Retained, incomplete.Outcome);
        Assert.Contains("尚未完成", incomplete.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(path));

        handler.Phase = "Conflict";
        handler.Conflict = true;
        handler.Current = false;
        handler.CurrentVersionId = Guid.NewGuid().ToString("D");
        var conflict = await service.ReconfirmResolvedVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Retained, conflict.Outcome);
        Assert.Contains("冲突", conflict.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(path));

        handler.Phase = "Uploaded";
        handler.Conflict = false;
        handler.Current = true;
        handler.CurrentVersionId = bundle.VersionId.ToString("D");
        var cleaned = await service.ReconfirmResolvedVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, cleaned.Outcome);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task DisabledAutomaticCleanupKeepsCompletedPayloadUntilManualRetry()
    {
        var (store, note, material, bundle) = await CreatePhotoNoteAsync();
        var handler = new MaterialHandler(bundle)
        {
            Phase = "Uploaded",
            Current = true,
        };
        var settings = new LocalStorageCacheSettingsStore(
            Path.Combine(_root, "storage-cache-settings.json"));
        await settings.SaveAsync(new LocalStorageCacheSettings(false, DateTimeOffset.MinValue));
        var service = CreateService(store, handler, settings);

        var upload = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);

        Assert.Equal(
            LocalNotePayloadCleanupOutcome.NotApplicable,
            (upload.Cleanup ?? throw new InvalidOperationException("上传结果未返回清理状态。"))
                .Outcome);
        var path = Path.Combine(_root, material.RelativePath);
        Assert.True(File.Exists(path));

        var automaticRetry = await service.ReconcileResolvedCleanupAsync(note.NoteId);
        Assert.NotNull(automaticRetry);
        Assert.Equal(LocalNotePayloadCleanupOutcome.NotApplicable, automaticRetry!.Outcome);
        Assert.True(File.Exists(path));

        var manual = await service.ReconcileResolvedCleanupAsync(
            note.NoteId,
            allowWhenAutomaticCleanupDisabled: true);
        Assert.NotNull(manual);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, manual!.Outcome);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task CleanupProtectsSharedDraftRecordingAndFingerprintChanges()
    {
        var sharedBytes = Photo("shared-photo-bytes");
        var (store, sharedNote, sharedMaterial, sharedBundle) =
            await CreatePhotoNoteAsync(sharedBytes, "共享引用");
        _ = await CreatePhotoNoteAsync(sharedBytes, "另一笔记引用");
        var shared = await store.CleanupUploadedVersionAsync(
            Authorization(sharedBundle, "Uploaded"));
        Assert.Equal(LocalNotePayloadCleanupOutcome.Retained, shared.Outcome);
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.SharedReference,
            Assert.Single(shared.Materials).Outcome);
        Assert.True(File.Exists(Path.Combine(_root, sharedMaterial.RelativePath)));

        var (draftStore, draftNote, draftMaterial, draftBundle) =
            await CreatePhotoNoteAsync(Photo("draft-photo"));
        _ = await draftStore.SaveAsync(
            draftNote.NoteId,
            draftNote.Title,
            draftNote.Markdown + "\n新的本机稿");
        var draft = await draftStore.CleanupUploadedVersionAsync(
            Authorization(draftBundle, "Uploaded"));
        Assert.Equal(LocalNotePayloadCleanupOutcome.Retained, draft.Outcome);
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.LocalDraftChanged,
            Assert.Single(draft.Materials).Outcome);
        Assert.True(File.Exists(Path.Combine(_root, draftMaterial.RelativePath)));

        var (recordingStore, recordingNote, _, recordingBundle) =
            await CreatePhotoNoteAsync(Photo("recording-photo"));
        var recording = await recordingStore.CleanupUploadedVersionAsync(
            Authorization(recordingBundle, "Uploaded"),
            _ => true);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Retained, recording.Outcome);
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.RecordingActive,
            Assert.Single(recording.Materials).Outcome);
        var afterRecording = await recordingStore.CleanupUploadedVersionAsync(
            Authorization(recordingBundle, "Uploaded"),
            _ => false);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, afterRecording.Outcome);

        var (fingerprintStore, _, fingerprintMaterial, fingerprintBundle) =
            await CreatePhotoNoteAsync(Photo("payload-A"));
        var fingerprintPath = Path.Combine(_root, fingerprintMaterial.RelativePath);
        await File.WriteAllBytesAsync(fingerprintPath, Photo("payload-B"));
        var fingerprint = await fingerprintStore.CleanupUploadedVersionAsync(
            Authorization(fingerprintBundle, "Uploaded"));
        Assert.Equal(LocalNotePayloadCleanupOutcome.Retained, fingerprint.Outcome);
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.FingerprintMismatch,
            Assert.Single(fingerprint.Materials).Outcome);
        Assert.True(File.Exists(fingerprintPath));
    }

    [Fact]
    public async Task ActiveAndFailedMaterialsKeepSafeIdentityWhileOtherMaterialsAreDeleted()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("逐项清理");
        note = await store.SaveAsync(note.NoteId, note.Title, "正文");
        await using var activePhoto = new MemoryStream(Photo("active-photo"));
        await using var failedPhoto = new MemoryStream(Photo("failed-photo"));
        await using var safePhoto = new MemoryStream(Photo("safe-photo"));
        note = await store.AddMaterialsAsync(
            note.NoteId,
            [
                new LocalNoteMaterialInput(
                    activePhoto,
                    "active.png",
                    LocalNoteMaterialKind.Photo,
                    "image/png"),
                new LocalNoteMaterialInput(
                    failedPhoto,
                    "failed.png",
                    LocalNoteMaterialKind.Photo,
                    "image/png"),
                new LocalNoteMaterialInput(
                    safePhoto,
                    "safe.png",
                    LocalNoteMaterialKind.Photo,
                    "image/png"),
            ]);
        var active = note.Materials.Single(material => material.DisplayName == "active.png");
        var failed = note.Materials.Single(material => material.DisplayName == "failed.png");
        var safe = note.Materials.Single(material => material.DisplayName == "safe.png");
        var activePath = Path.Combine(_root, active.RelativePath);
        var failedPath = Path.Combine(_root, failed.RelativePath);
        var safePath = Path.Combine(_root, safe.RelativePath);
        var privateFailureDetail = "private-file-content-must-not-be-logged";

        using var playback = store.MaterialUsage.Acquire(
            activePath,
            active.ContentSha256,
            LocalNoteMaterialUsageKind.Playback,
            "播放器正在播放");
        store.MaterialDeleteFaultForTest = path =>
        {
            if (string.Equals(path, failedPath, StringComparison.Ordinal))
            {
                throw new IOException(privateFailureDetail);
            }
        };

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new MaterialHandler(bundle)
        {
            Phase = "Uploaded",
            Current = true,
        };
        var upload = await CreateService(store, handler).UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);
        var cleanup = upload.Cleanup
            ?? throw new InvalidOperationException("上传结果未返回清理回执。");

        Assert.Equal(LocalNotePayloadCleanupOutcome.PartlyCleaned, cleanup.Outcome);
        Assert.True(File.Exists(activePath));
        Assert.True(File.Exists(failedPath));
        Assert.False(File.Exists(safePath));
        AssertCleanupMaterial(
            cleanup,
            active,
            LocalNoteCleanupMaterialOutcome.PlaybackActive,
            0);
        AssertCleanupMaterial(
            cleanup,
            failed,
            LocalNoteCleanupMaterialOutcome.InUseOrPermission,
            0);
        AssertCleanupMaterial(
            cleanup,
            safe,
            LocalNoteCleanupMaterialOutcome.Deleted,
            safe.Length);

        var log = Assert.Single(await store.ReadCleanupLogAsync());
        Assert.Equal(note.NoteId, log.NoteId);
        Assert.Equal(note.CurrentVersionId, log.VersionId);
        Assert.Equal("Uploaded", log.Phase);
        AssertCleanupMaterial(
            log.Materials,
            active,
            LocalNoteCleanupMaterialOutcome.PlaybackActive,
            0);
        AssertCleanupMaterial(
            log.Materials,
            failed,
            LocalNoteCleanupMaterialOutcome.InUseOrPermission,
            0);
        var activeLogItem = Assert.Single(
            log.Materials,
            item => item.MaterialId == active.MaterialId);
        var failedLogItem = Assert.Single(
            log.Materials,
            item => item.MaterialId == failed.MaterialId);
        Assert.Contains(
            "播放器正在播放",
            activeLogItem.Failure ?? string.Empty,
            StringComparison.Ordinal);
        Assert.Contains(
            "文件被占用或权限不足，未删除：" + nameof(IOException),
            failedLogItem.Failure ?? string.Empty,
            StringComparison.Ordinal);

        var logText = await File.ReadAllTextAsync(Path.Combine(_root, "cleanup-log.jsonl"));
        Assert.DoesNotContain(AccountId, logText, StringComparison.Ordinal);
        Assert.DoesNotContain(privateFailureDetail, logText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PartialCleanupRetriesFromThePersistedReceiptAfterReferenceRelease()
    {
        var uniqueBytes = Photo("unique-photo");
        var sharedBytes = Photo("shared-photo");
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("部分清理");
        note = await store.SaveAsync(note.NoteId, "部分清理", "正文");
        await using (var unique = new MemoryStream(uniqueBytes))
        await using (var shared = new MemoryStream(sharedBytes))
        {
            note = await store.AddMaterialsAsync(note.NoteId,
            [
                new LocalNoteMaterialInput(
                    unique,
                    "唯一照片.png",
                    LocalNoteMaterialKind.Photo,
                    "image/png"),
                new LocalNoteMaterialInput(
                    shared,
                    "共享照片.png",
                    LocalNoteMaterialKind.Photo,
                    "image/png"),
            ]);
        }

        var uniqueMaterial = note.Materials.Single(material =>
            material.ContentSha256 == Sha(uniqueBytes));
        var sharedMaterial = note.Materials.Single(material =>
            material.ContentSha256 == Sha(sharedBytes));

        var other = await store.CreateAsync("另一笔记");
        await using (var shared = new MemoryStream(sharedBytes))
        {
            other = await store.AddMaterialsAsync(other.NoteId,
            [
                new LocalNoteMaterialInput(
                    shared,
                    "共享照片.png",
                    LocalNoteMaterialKind.Photo,
                    "image/png"),
            ]);
        }

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var partial = await store.CleanupUploadedVersionAsync(
            Authorization(bundle, "Uploaded"));
        Assert.Equal(LocalNotePayloadCleanupOutcome.PartlyCleaned, partial.Outcome);
        Assert.False(File.Exists(Path.Combine(_root, uniqueMaterial.RelativePath)));
        Assert.True(File.Exists(Path.Combine(_root, sharedMaterial.RelativePath)));
        Assert.Equal("正文", (await store.LoadAsync(note.NoteId)).Markdown);
        Assert.Equal(
            "正文",
            (await store.LoadVersionAsync(note.NoteId, note.CurrentVersionId)).Markdown);

        var handler = new MaterialHandler(bundle)
        {
            Phase = "Uploaded",
            Current = true,
            CurrentVersionId = bundle.VersionId.ToString("D"),
        };
        var service = CreateService(store, handler);
        var stillShared = await service.ReconfirmResolvedVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadCleanupOutcome.PartlyCleaned, stillShared.Outcome);
        Assert.True(File.Exists(Path.Combine(_root, sharedMaterial.RelativePath)));
        Assert.Equal("正文", (await store.LoadAsync(note.NoteId)).Markdown);

        Directory.Delete(NoteDirectory(other.NoteId), recursive: true);
        var released = await service.ReconfirmResolvedVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, released.Outcome);
        Assert.False(File.Exists(Path.Combine(_root, sharedMaterial.RelativePath)));
        var reopened = await store.LoadAsync(note.NoteId);
        Assert.Equal(LocalNotePayloadState.Cleaned, reopened.PayloadState);
        Assert.Equal(2, reopened.Materials.Count);
    }

    [Fact]
    public async Task VersionReceiptWriteFailureRetainsEveryMaterialUntilRetry()
    {
        var (store, note, material, bundle) =
            await CreatePhotoNoteAsync(Photo("version-receipt-failure"), "版本回执写入失败");
        var path = Path.Combine(_root, material.RelativePath);
        var original = await File.ReadAllBytesAsync(path);
        var (otherStore, _, otherMaterial, _) =
            await CreatePhotoNoteAsync(Photo("untouched-other-version"), "另一篇材料");
        var otherPath = Path.Combine(otherStore.Root, otherMaterial.RelativePath);

        store.MetadataWriteFaultForTest = kind =>
        {
            if (string.Equals(kind, "version", StringComparison.Ordinal))
            {
                throw new IOException("注入的版本 JSON 提交失败");
            }
        };
        await Assert.ThrowsAnyAsync<Exception>(() =>
            store.CleanupUploadedVersionAsync(Authorization(bundle, "Uploaded")));
        store.MetadataWriteFaultForTest = null;

        Assert.True(File.Exists(path));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.True(File.Exists(otherPath));

        var reopened = new LocalNoteStore(_root);
        var reloadedNote = await reopened.LoadAsync(note.NoteId);
        var reloadedVersion = await reopened.LoadVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Present, reloadedNote.PayloadState);
        Assert.Equal(LocalNotePayloadState.Present, reloadedVersion.PayloadState);
        Assert.Null(reloadedVersion.LastCleanup);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Empty(await reopened.ReadCleanupLogAsync());

        var retry = await reopened.CleanupUploadedVersionAsync(
            Authorization(bundle, "Uploaded"));
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, retry.Outcome);
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(otherPath));

        var cleanedVersion = await reopened.LoadVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, cleanedVersion.PayloadState);
        Assert.NotNull(cleanedVersion.LastCleanup);
        var repeated = await reopened.CleanupUploadedVersionAsync(
            Authorization(bundle, "Uploaded"));
        Assert.Equal(LocalNotePayloadCleanupOutcome.AlreadyCleaned, repeated.Outcome);
        Assert.Single(await reopened.ReadCleanupLogAsync());
    }

    [Fact]
    public async Task NoteIndexWriteFailureRollsBackReceiptAndRetainsEveryMaterial()
    {
        var (store, note, material, bundle) =
            await CreatePhotoNoteAsync(Photo("note-index-failure"), "笔记索引写入失败");
        var path = Path.Combine(_root, material.RelativePath);
        var original = await File.ReadAllBytesAsync(path);

        store.MetadataWriteFaultForTest = kind =>
        {
            if (string.Equals(kind, "note", StringComparison.Ordinal))
            {
                throw new IOException("注入的 note.json 提交失败");
            }
        };
        await Assert.ThrowsAnyAsync<Exception>(() =>
            store.CleanupUploadedVersionAsync(Authorization(bundle, "Uploaded")));
        store.MetadataWriteFaultForTest = null;

        Assert.True(File.Exists(path));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));

        var reopened = new LocalNoteStore(_root);
        var reloadedNote = await reopened.LoadAsync(note.NoteId);
        var reloadedVersion = await reopened.LoadVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Present, reloadedNote.PayloadState);
        Assert.Equal(LocalNotePayloadState.Present, reloadedVersion.PayloadState);
        Assert.Null(reloadedVersion.LastCleanup);
        Assert.Empty(await reopened.ReadCleanupLogAsync());

        var retry = await reopened.CleanupUploadedVersionAsync(
            Authorization(bundle, "Uploaded"));
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, retry.Outcome);
        Assert.False(File.Exists(path));
        var cleanedNote = await reopened.LoadAsync(note.NoteId);
        Assert.Equal(LocalNotePayloadState.Cleaned, cleanedNote.PayloadState);
        var cleanedVersion = await reopened.LoadVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, cleanedVersion.PayloadState);
    }

    [Fact]
    public async Task InterruptedAfterReceiptCommitResumesFromThePersistentReceiptWithoutDoubleDelete()
    {
        var (store, note, material, bundle) =
            await CreatePhotoNoteAsync(Photo("interrupted-cleanup"), "回执提交后中断");
        var path = Path.Combine(_root, material.RelativePath);
        var original = await File.ReadAllBytesAsync(path);
        var authorization = Authorization(bundle, "Uploaded");

        var interrupted = false;
        store.BeforeMaterialDeleteForTest = () =>
        {
            if (!interrupted)
            {
                interrupted = true;
                throw new IOException("模拟回执提交后、删除前进程中断");
            }
        };
        await Assert.ThrowsAnyAsync<Exception>(() =>
            store.CleanupUploadedVersionAsync(authorization));
        store.BeforeMaterialDeleteForTest = null;

        Assert.True(File.Exists(path));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));

        var reopened = new LocalNoteStore(_root);
        var committedNote = await reopened.LoadAsync(note.NoteId);
        var committedVersion = await reopened.LoadVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, committedNote.PayloadState);
        Assert.Equal(LocalNotePayloadState.Cleaned, committedVersion.PayloadState);
        Assert.NotNull(committedVersion.LastCleanup);

        var resumed = await reopened.CleanupUploadedVersionAsync(authorization);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, resumed.Outcome);
        Assert.False(File.Exists(path));
        var resumedNote = await reopened.LoadAsync(note.NoteId);
        Assert.Equal(LocalNotePayloadState.Cleaned, resumedNote.PayloadState);
        var resumedVersion = await reopened.LoadVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, resumedVersion.PayloadState);
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.Deleted,
            Assert.Single(resumedVersion.LastCleanup!.Materials).Outcome);

        var again = await reopened.CleanupUploadedVersionAsync(authorization);
        Assert.Equal(LocalNotePayloadCleanupOutcome.AlreadyCleaned, again.Outcome);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task NoteIndexWriteFailureAfterDeletionResumesFromTheVersionReceiptAndRepairsTheIndex()
    {
        var (store, note, material, bundle) =
            await CreatePhotoNoteAsync(Photo("post-delete-note-index"), "删除后索引写入失败");
        var path = Path.Combine(_root, material.RelativePath);
        var original = await File.ReadAllBytesAsync(path);
        var authorization = Authorization(bundle, "Uploaded");

        var noteWrites = 0;
        store.MetadataWriteFaultForTest = kind =>
        {
            if (string.Equals(kind, "note", StringComparison.Ordinal)
                && Interlocked.Increment(ref noteWrites) == 2)
            {
                throw new IOException("注入的最终 note.json 提交失败");
            }
        };

        store.MaterialDeleteFaultForTest = _ =>
            throw new IOException("注入的删除占用");
        await Assert.ThrowsAnyAsync<Exception>(() =>
            store.CleanupUploadedVersionAsync(authorization));
        store.MetadataWriteFaultForTest = null;
        store.MaterialDeleteFaultForTest = null;

        Assert.True(File.Exists(path));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));

        var reopened = new LocalNoteStore(_root);
        var committedVersion = await reopened.LoadVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Retained, committedVersion.PayloadState);
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.InUseOrPermission,
            Assert.Single(committedVersion.LastCleanup!.Materials).Outcome);
        var staleNote = await reopened.LoadAsync(note.NoteId);
        Assert.Equal(LocalNotePayloadState.Cleaned, staleNote.PayloadState);
        Assert.Equal(note.Markdown, staleNote.Markdown);
        Assert.True(File.Exists(path));

        var resumed = await reopened.CleanupUploadedVersionAsync(authorization);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, resumed.Outcome);
        Assert.False(File.Exists(path));
        var repairedNote = await reopened.LoadAsync(note.NoteId);
        Assert.Equal(LocalNotePayloadState.Cleaned, repairedNote.PayloadState);
        var repairedVersion = await reopened.LoadVersionAsync(
            note.NoteId,
            note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, repairedVersion.PayloadState);
        Assert.Equal(
            LocalNoteCleanupMaterialOutcome.Deleted,
            Assert.Single(repairedVersion.LastCleanup!.Materials).Outcome);

        var repeated = await reopened.CleanupUploadedVersionAsync(authorization);
        Assert.Equal(LocalNotePayloadCleanupOutcome.AlreadyCleaned, repeated.Outcome);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task PartialDeletionReportsActualFilesWhenFinalVersionWriteFails()
    {
        var (store, note, materials, bundle) =
            await CreateTwoPhotoNoteAsync("最终版本写入失败");
        var first = materials.Single(item => item.DisplayName == "first.png");
        var second = materials.Single(item => item.DisplayName == "second.png");
        var firstPath = Path.Combine(_root, first.RelativePath);
        var secondPath = Path.Combine(_root, second.RelativePath);
        var secondBytes = await File.ReadAllBytesAsync(secondPath);
        var authorization = Authorization(bundle, "Uploaded");
        var handler = new MaterialHandler(bundle)
        {
            Phase = "Uploaded",
            Current = true,
        };
        var service = CreateService(store, handler);

        var versionWrites = 0;
        store.MetadataWriteFaultForTest = kind =>
        {
            if (string.Equals(kind, "version", StringComparison.Ordinal)
                && Interlocked.Increment(ref versionWrites) == 2)
            {
                throw new IOException("注入的最终版本 JSON 提交失败");
            }
        };
        store.MaterialDeleteFaultForTest = path =>
        {
            if (string.Equals(path, secondPath, StringComparison.Ordinal))
            {
                throw new IOException("注入的删除占用");
            }
        };

        var upload = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);
        var cleanup = upload.Cleanup
            ?? throw new InvalidOperationException("上传结果未返回清理回执。");

        Assert.Equal(LocalNotePayloadCleanupOutcome.PartlyCleaned, cleanup.Outcome);
        Assert.True(cleanup.IndexRepairPending);
        Assert.Equal(first.Length, cleanup.ReleasedBytes);
        Assert.Contains("索引待修复", cleanup.Reason, StringComparison.Ordinal);
        Assert.Equal(2, cleanup.Materials.Count);
        AssertCleanupMaterial(cleanup, first, LocalNoteCleanupMaterialOutcome.Deleted, first.Length);
        AssertCleanupMaterial(cleanup, second, LocalNoteCleanupMaterialOutcome.InUseOrPermission, 0);
        Assert.False(File.Exists(firstPath));
        Assert.True(File.Exists(secondPath));
        Assert.Equal(secondBytes, await File.ReadAllBytesAsync(secondPath));

        store.MetadataWriteFaultForTest = null;
        store.MaterialDeleteFaultForTest = null;
        var staleLog = Assert.Single(await store.ReadCleanupLogAsync());
        Assert.Equal(LocalNotePayloadCleanupOutcome.PartlyCleaned, staleLog.Outcome);
        Assert.True(staleLog.IndexRepairPending);
        Assert.Equal(first.Length, staleLog.ReleasedBytes);
        Assert.Equal(2, staleLog.Materials.Count);
        var staleNote = await store.LoadAsync(note.NoteId);
        var staleVersion = await store.LoadVersionAsync(note.NoteId, note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, staleNote.PayloadState);
        Assert.Equal(LocalNotePayloadState.Cleaned, staleVersion.PayloadState);
        Assert.Equal(note.Markdown, staleNote.Markdown);
        Assert.Equal(note.Markdown, staleVersion.Markdown);

        var reopened = new LocalNoteStore(_root);
        var deleteAttempts = new List<string>();
        reopened.MaterialDeleteFaultForTest = path => deleteAttempts.Add(path);
        var resumed = await reopened.CleanupUploadedVersionAsync(authorization);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, resumed.Outcome);
        Assert.False(resumed.IndexRepairPending);
        Assert.Equal(second.Length, resumed.ReleasedBytes);
        Assert.Equal(new[] { secondPath }, deleteAttempts);
        Assert.False(File.Exists(secondPath));

        var repairedNote = await reopened.LoadAsync(note.NoteId);
        var repairedVersion = await reopened.LoadVersionAsync(note.NoteId, note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, repairedNote.PayloadState);
        Assert.Equal(LocalNotePayloadState.Cleaned, repairedVersion.PayloadState);
        AssertCleanupMaterial(
            repairedVersion.LastCleanup ?? throw new InvalidOperationException("缺少持久清理回执。"),
            first,
            LocalNoteCleanupMaterialOutcome.AlreadyMissing,
            0);
        AssertCleanupMaterial(
            repairedVersion.LastCleanup!,
            second,
            LocalNoteCleanupMaterialOutcome.Deleted,
            second.Length);

        var repeated = await reopened.CleanupUploadedVersionAsync(authorization);
        Assert.Equal(LocalNotePayloadCleanupOutcome.AlreadyCleaned, repeated.Outcome);
        Assert.Single(deleteAttempts);
        var logs = await reopened.ReadCleanupLogAsync();
        Assert.Equal(2, logs.Count);
        Assert.True(logs[0].IndexRepairPending);
        Assert.False(logs[1].IndexRepairPending);
    }

    [Fact]
    public async Task PartialDeletionReportsActualFilesWhenFinalNoteIndexWriteFails()
    {
        var (store, note, materials, bundle) =
            await CreateTwoPhotoNoteAsync("最终笔记索引写入失败");
        var first = materials.Single(item => item.DisplayName == "first.png");
        var second = materials.Single(item => item.DisplayName == "second.png");
        var firstPath = Path.Combine(_root, first.RelativePath);
        var secondPath = Path.Combine(_root, second.RelativePath);
        var secondBytes = await File.ReadAllBytesAsync(secondPath);
        var authorization = Authorization(bundle, "Uploaded");
        var handler = new MaterialHandler(bundle)
        {
            Phase = "Uploaded",
            Current = true,
        };
        var service = CreateService(store, handler);

        var noteWrites = 0;
        store.MetadataWriteFaultForTest = kind =>
        {
            if (string.Equals(kind, "note", StringComparison.Ordinal)
                && Interlocked.Increment(ref noteWrites) == 2)
            {
                throw new IOException("注入的最终 note.json 提交失败");
            }
        };
        store.MaterialDeleteFaultForTest = path =>
        {
            if (string.Equals(path, secondPath, StringComparison.Ordinal))
            {
                throw new IOException("注入的删除占用");
            }
        };

        var upload = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);
        var cleanup = upload.Cleanup
            ?? throw new InvalidOperationException("上传结果未返回清理回执。");

        Assert.Equal(LocalNotePayloadCleanupOutcome.PartlyCleaned, cleanup.Outcome);
        Assert.True(cleanup.IndexRepairPending);
        Assert.Equal(first.Length, cleanup.ReleasedBytes);
        Assert.Contains("索引待修复", cleanup.Reason, StringComparison.Ordinal);
        Assert.Equal(2, cleanup.Materials.Count);
        AssertCleanupMaterial(cleanup, first, LocalNoteCleanupMaterialOutcome.Deleted, first.Length);
        AssertCleanupMaterial(cleanup, second, LocalNoteCleanupMaterialOutcome.InUseOrPermission, 0);
        Assert.False(File.Exists(firstPath));
        Assert.True(File.Exists(secondPath));
        Assert.Equal(secondBytes, await File.ReadAllBytesAsync(secondPath));

        store.MetadataWriteFaultForTest = null;
        store.MaterialDeleteFaultForTest = null;
        var staleLog = Assert.Single(await store.ReadCleanupLogAsync());
        Assert.Equal(LocalNotePayloadCleanupOutcome.PartlyCleaned, staleLog.Outcome);
        Assert.True(staleLog.IndexRepairPending);
        Assert.Equal(first.Length, staleLog.ReleasedBytes);
        var staleNote = await store.LoadAsync(note.NoteId);
        var staleVersion = await store.LoadVersionAsync(note.NoteId, note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, staleNote.PayloadState);
        Assert.Equal(LocalNotePayloadState.PartlyCleaned, staleVersion.PayloadState);
        Assert.Equal(note.Markdown, staleNote.Markdown);
        Assert.Equal(note.Markdown, staleVersion.Markdown);

        var reopened = new LocalNoteStore(_root);
        var deleteAttempts = new List<string>();
        reopened.MaterialDeleteFaultForTest = path => deleteAttempts.Add(path);
        var resumed = await reopened.CleanupUploadedVersionAsync(authorization);
        Assert.Equal(LocalNotePayloadCleanupOutcome.Cleaned, resumed.Outcome);
        Assert.False(resumed.IndexRepairPending);
        Assert.Equal(second.Length, resumed.ReleasedBytes);
        Assert.Equal(new[] { secondPath }, deleteAttempts);
        Assert.False(File.Exists(secondPath));

        var repairedNote = await reopened.LoadAsync(note.NoteId);
        var repairedVersion = await reopened.LoadVersionAsync(note.NoteId, note.CurrentVersionId);
        Assert.Equal(LocalNotePayloadState.Cleaned, repairedNote.PayloadState);
        Assert.Equal(LocalNotePayloadState.Cleaned, repairedVersion.PayloadState);
        AssertCleanupMaterial(
            repairedVersion.LastCleanup ?? throw new InvalidOperationException("缺少持久清理回执。"),
            first,
            LocalNoteCleanupMaterialOutcome.AlreadyMissing,
            0);
        AssertCleanupMaterial(
            repairedVersion.LastCleanup!,
            second,
            LocalNoteCleanupMaterialOutcome.Deleted,
            second.Length);

        var repeated = await reopened.CleanupUploadedVersionAsync(authorization);
        Assert.Equal(LocalNotePayloadCleanupOutcome.AlreadyCleaned, repeated.Outcome);
        Assert.Single(deleteAttempts);
        var logs = await reopened.ReadCleanupLogAsync();
        Assert.Equal(2, logs.Count);
        Assert.True(logs[0].IndexRepairPending);
        Assert.False(logs[1].IndexRepairPending);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task<(
        LocalNoteStore Store,
        LocalNoteDocument Note,
        LocalNoteMaterial Material,
        ServerNoteMaterialBundle Bundle)> CreatePhotoNoteAsync(
        byte[]? bytes = null,
        string title = "清理测试")
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync(title);
        note = await store.SaveAsync(note.NoteId, title, "正文");
        await using (var photo = new MemoryStream(bytes ?? Photo("photo-payload")))
        {
            note = await store.AddMaterialsAsync(note.NoteId,
            [
                new LocalNoteMaterialInput(
                    photo,
                    "照片.png",
                    LocalNoteMaterialKind.Photo,
                    "image/png"),
            ]);
        }

        var material = Assert.Single(note.Materials);
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        return (store, note, material, bundle);
    }

    private async Task<(
        LocalNoteStore Store,
        LocalNoteDocument Note,
        IReadOnlyList<LocalNoteMaterial> Materials,
        ServerNoteMaterialBundle Bundle)> CreateTwoPhotoNoteAsync(string title)
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync(title);
        note = await store.SaveAsync(note.NoteId, title, "正文");
        await using (var first = new MemoryStream(Photo("first-photo-payload")))
        await using (var second = new MemoryStream(Photo("second-photo-payload")))
        {
            note = await store.AddMaterialsAsync(note.NoteId,
            [
                new LocalNoteMaterialInput(
                    first,
                    "first.png",
                    LocalNoteMaterialKind.Photo,
                    "image/png"),
                new LocalNoteMaterialInput(
                    second,
                    "second.png",
                    LocalNoteMaterialKind.Photo,
                    "image/png"),
            ]);
        }

        Assert.Equal(2, note.Materials.Count);
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        return (store, note, note.Materials, bundle);
    }

    private static void AssertCleanupMaterial(
        LocalNotePayloadCleanupResult cleanup,
        LocalNoteMaterial material,
        LocalNoteCleanupMaterialOutcome outcome,
        long releasedBytes)
        => AssertCleanupMaterial(cleanup.Receipt?.Materials ?? cleanup.Materials, material, outcome, releasedBytes);

    private static void AssertCleanupMaterial(
        LocalNotePayloadCleanupReceipt receipt,
        LocalNoteMaterial material,
        LocalNoteCleanupMaterialOutcome outcome,
        long releasedBytes)
        => AssertCleanupMaterial(receipt.Materials, material, outcome, releasedBytes);

    private static void AssertCleanupMaterial(
        IReadOnlyList<LocalNoteCleanupMaterialReceipt> materials,
        LocalNoteMaterial material,
        LocalNoteCleanupMaterialOutcome outcome,
        long releasedBytes)
    {
        var receipt = Assert.Single(materials, item => item.MaterialId == material.MaterialId);
        Assert.Equal(outcome, receipt.Outcome);
        Assert.Equal(releasedBytes, receipt.ReleasedBytes);
        Assert.Equal(material.RelativePath, receipt.RelativePath);
        Assert.Equal(material.ContentSha256, receipt.ContentSha256);
        Assert.Equal(material.Length, receipt.Length);
    }

    private static CloudNoteMaterialService CreateService(
        LocalNoteStore store,
        MaterialHandler handler,
        LocalStorageCacheSettingsStore? storageSettings = null)
    {
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        return new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope(ServerUrl, AccountId),
            storageSettings: storageSettings);
    }

    private static LocalNotePayloadCleanupAuthorization Authorization(
        ServerNoteMaterialBundle bundle,
        string phase)
        => LocalNotePayloadCleanupAuthorization.FromBundle(
            bundle.NoteId,
            bundle.VersionId,
            ServerUrl,
            AccountId,
            phase,
            isCurrent: string.Equals(phase, "Uploaded", StringComparison.Ordinal),
            hasConflict: string.Equals(phase, "Conflict", StringComparison.Ordinal),
            currentVersionId: bundle.VersionId,
            bundle);

    private string NoteDirectory(Guid noteId)
        => Path.Combine(_root, "notes", noteId.ToString("N"));

    private string NotePath(Guid noteId)
        => Path.Combine(NoteDirectory(noteId), "note.json");

    private string VersionPath(Guid noteId, Guid versionId)
        => Path.Combine(NoteDirectory(noteId), "versions", versionId.ToString("N") + ".json");

    private static string Sha(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static byte[] Photo(string payload)
        =>
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            .. Encoding.UTF8.GetBytes(payload),
        ];

    private sealed class MaterialHandler(ServerNoteMaterialBundle bundle) : HttpMessageHandler
    {
        public string Phase { get; set; } = "Uploaded";
        public bool Conflict { get; set; }
        public bool Current { get; set; } = true;
        public bool FailCompleteResponse { get; set; }
        public string? CurrentVersionId { get; set; }
        public string? ManifestJsonOverride { get; set; }
        public int VersionGets { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Post
                && uri.AbsolutePath == "/api/v1/native-notes/versions")
            {
                using var document = JsonDocument.Parse(
                    await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.Equal(
                    bundle.InputJson,
                    document.RootElement.GetProperty("inputJson").GetString());
                Assert.Equal(
                    bundle.ManifestJson,
                    document.RootElement.GetProperty("manifestJson").GetString());
                Assert.True(document.RootElement.GetProperty("storageConsent").GetBoolean());
                return Json(new NoteMaterialUploadDtoApiResponse
                {
                    Code = 0,
                    Data = UploadDto("Uploading"),
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            if (request.Method == HttpMethod.Put
                && uri.AbsolutePath.Contains("/parts/", StringComparison.Ordinal))
            {
                var digest = QueryValue(uri.Query, "sha256");
                var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                Assert.Equal(digest, Sha(body));
                return Json(new StringApiResponse
                {
                    Code = 0,
                    Data = digest,
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            if (request.Method == HttpMethod.Post
                && uri.AbsolutePath.EndsWith("/complete", StringComparison.Ordinal))
            {
                if (FailCompleteResponse)
                {
                    throw new HttpRequestException("完整版本回执响应丢失。");
                }

                return Json(new NoteMaterialUploadDtoApiResponse
                {
                    Code = 0,
                    Data = UploadDto(Phase),
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            if (request.Method == HttpMethod.Get
                && uri.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal))
            {
                return Json(new NoteMaterialUploadDtoIReadOnlyListApiResponse
                {
                    Code = 0,
                    Data = [UploadDto(Phase)],
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            if (request.Method == HttpMethod.Get
                && uri.AbsolutePath.StartsWith(
                    "/api/v1/native-notes/versions/",
                    StringComparison.Ordinal))
            {
                VersionGets++;
                var versionId = Guid.Parse(uri.AbsolutePath.Split('/')[^1]);
                Assert.Equal(bundle.VersionId, versionId);
                return Json(new NoteMaterialVersionDtoApiResponse
                {
                    Code = 0,
                    Data = new NoteMaterialVersionDto
                    {
                        InputJson = bundle.InputJson,
                        ManifestJson = ManifestJsonOverride ?? bundle.ManifestJson,
                        Upload = UploadDto(Phase),
                    },
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private NoteMaterialUploadDto UploadDto(string phase)
        {
            var completed = !string.Equals(phase, "Uploading", StringComparison.Ordinal);
            return new NoteMaterialUploadDto
            {
                BaseVersionId = null,
                CreatedAt = DateTimeOffset.UtcNow,
                CurrentVersionId = string.Equals(phase, "Uploaded", StringComparison.Ordinal)
                    && Current
                    ? CurrentVersionId ?? bundle.VersionId.ToString("D")
                    : phase == "Conflict"
                        ? CurrentVersionId
                        : null,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                Files = bundle.Files.Select((file, index) =>
                {
                    var partCount = file.SizeBytes == 0
                        ? 0
                        : checked((int)((file.SizeBytes + PartSize - 1) / PartSize));
                    return new NoteMaterialUploadFileDto
                    {
                        Index = index,
                        Kind = file.Kind,
                        PartCount = partCount,
                        Path = file.Path,
                        Sha256 = file.Sha256,
                        SizeBytes = file.SizeBytes,
                        UploadedParts = completed
                            ? Enumerable.Range(0, partCount).ToList()
                            : [],
                    };
                }).ToList(),
                HasConflict = string.Equals(phase, "Conflict", StringComparison.Ordinal)
                    || Conflict,
                IsCurrent = string.Equals(phase, "Uploaded", StringComparison.Ordinal)
                    && Current,
                Limits = new NoteMaterialUploadLimitsDto
                {
                    MaxFiles = 100_000,
                    MaxMetadataCharacters = 8_388_608,
                    MaxPendingVersions = 20,
                    MaxUserReservedBytes = 64L * 1024 * 1024 * 1024,
                    MaxVersionBytes = 64L * 1024 * 1024 * 1024,
                    MaxVersionsPerUser = 10_000,
                    PartSizeBytes = PartSize,
                    UploadExpiryHours = 24,
                },
                NoteId = bundle.NoteId.ToString("D"),
                Phase = phase,
                VersionId = bundle.VersionId.ToString("D"),
            };
        }

        private static string QueryValue(string query, string name)
        {
            foreach (var item in query.TrimStart('?').Split(
                         '&',
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = item.Split('=', 2);
                if (parts.Length == 2
                    && string.Equals(
                        Uri.UnescapeDataString(parts[0]),
                        name,
                        StringComparison.Ordinal))
                {
                    return Uri.UnescapeDataString(parts[1]);
                }
            }

            throw new InvalidOperationException($"缺少 query {name}");
        }

        private static HttpResponseMessage Json<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(
                        value,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    Encoding.UTF8,
                    "application/json"),
            };
    }
}
