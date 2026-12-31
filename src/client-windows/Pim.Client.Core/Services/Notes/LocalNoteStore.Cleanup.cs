using System.Text.Json;

namespace Pim.Client.Core.Services.Notes;

public sealed partial class LocalNoteStore
{
    private const string CleanupLogFileName = "cleanup-log.jsonl";
    private static readonly JsonSerializerOptions CleanupLogJsonOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Deletes the local payload owned by one complete Uploaded or Conflict
    /// receipt. The note and version identity stay in place as the local
    /// index and cloud identity.
    /// </summary>
    public async Task<LocalNotePayloadCleanupResult> CleanupUploadedVersionAsync(
        LocalNotePayloadCleanupAuthorization authorization,
        Func<Guid, bool>? isNoteRecording = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        ValidateCleanupAuthorization(authorization);
        if (!IsCompleteCleanupPhase(authorization.Phase))
        {
            return new LocalNotePayloadCleanupResult(
                LocalNotePayloadCleanupOutcome.Retained,
                string.Equals(
                    authorization.Phase,
                    "Conflict",
                    StringComparison.OrdinalIgnoreCase)
                    ? "完整 Conflict 回执已确认云端双版可恢复；本机正文和材料进入安全清理。"
                    : "该版本的完整上传回执尚未取得；本机原件保留。",
                null,
                [],
                0);
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var note = await LoadNoteLockedAsync(authorization.NoteId, cancellationToken);
            var version = await LoadVersionLockedAsync(
                authorization.NoteId,
                authorization.VersionId,
                cancellationToken);
            var wasPartlyCleaned =
                version.PayloadState == LocalNotePayloadState.PartlyCleaned;
            if (version.PayloadState == LocalNotePayloadState.Cleaned
                && !CleanupReceiptHasPresentFilesLocked(version))
            {
                await RepairNoteCleanupStateLockedAsync(
                    note,
                    version,
                    cancellationToken);
                return new LocalNotePayloadCleanupResult(
                    LocalNotePayloadCleanupOutcome.AlreadyCleaned,
                    "该固定版本的本机材料副本此前已清理。",
                    version.LastCleanup,
                    version.LastCleanup?.Materials ?? [],
                    0);
            }

            var targetMaterials = ResolveVersionMaterials(note, version);
            var localDraftChanged = note.CurrentVersionId == version.VersionId
                ? !NoteMatchesVersionSnapshot(note, version)
                : await IsCurrentVersionDerivedFromLockedAsync(
                    note.NoteId,
                    note.CurrentVersionId,
                    version.VersionId,
                    cancellationToken);
            if (localDraftChanged)
            {
                return await RetainLockedAsync(
                    note,
                    version,
                    authorization,
                    LocalNoteCleanupMaterialOutcome.LocalDraftChanged,
                    "本机已有更新的草稿或固定版本，未删除任何材料。",
                    "本机固定版本或草稿已更新；请先确认要保留的本机稿。",
                    cancellationToken);
            }

            if (isNoteRecording?.Invoke(note.NoteId) == true)
            {
                return await RetainLockedAsync(
                    note,
                    version,
                    authorization,
                    LocalNoteCleanupMaterialOutcome.RecordingActive,
                    "该笔记仍在录音，未删除任何材料。",
                    "录音会话尚未安全封口。",
                    cancellationToken);
            }

            var references = await CollectMaterialReferencesLockedAsync(
                note,
                version,
                cancellationToken);
            if (references.Unreadable)
            {
                return await RetainLockedAsync(
                    note,
                    version,
                    authorization,
                    LocalNoteCleanupMaterialOutcome.ReferencesUnreadable,
                    "本机固定版本或材料引用索引不可读，已保守保留全部材料。",
                    "无法证明没有其他本机版本引用这些材料。",
                    cancellationToken);
            }

            var materialReceipts = new List<LocalNoteCleanupMaterialReceipt>();
            using var cleanupLeases = new CleanupLeaseSet();
            foreach (var material in targetMaterials
                         .GroupBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
                         .Select(group => group.First()))
            {
                if (!TryResolveMaterialPathLocked(material.RelativePath, out var path))
                {
                    materialReceipts.Add(FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.OtherFailure,
                        "材料路径无效或越出本机笔记库。"));
                    continue;
                }

                if (references.Paths.Contains(path))
                {
                    materialReceipts.Add(FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.SharedReference,
                        "仍被其他本机固定版本或本机稿引用。"));
                    continue;
                }

                if (references.ContentHashes.Contains(material.ContentSha256))
                {
                    materialReceipts.Add(FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.SharedReference,
                        "相同 SHA-256 内容仍被其他本机固定版本或本机稿引用。"));
                    continue;
                }

                if (!_materialUsage.TryAcquireCleanup(
                        path,
                        material.ContentSha256,
                        out var cleanupLease,
                        out var usage))
                {
                    materialReceipts.Add(FailedMaterial(
                        material,
                        usage is null
                            ? LocalNoteCleanupMaterialOutcome.InUseOrPermission
                            : UsageOutcome(usage.Kind),
                        usage is null
                            ? "材料正在被其他本机操作占用，未删除。"
                            : usage.Reason + "，未删除。"));
                    continue;
                }

                cleanupLeases.Add(cleanupLease!);

                if (!File.Exists(path))
                {
                    materialReceipts.Add(FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.AlreadyMissing,
                        null));
                    continue;
                }

                try
                {
                    var length = new FileInfo(path).Length;
                    if (length != material.Length)
                    {
                        materialReceipts.Add(FailedMaterial(
                            material,
                            LocalNoteCleanupMaterialOutcome.FingerprintMismatch,
                            "文件长度与固定版本指纹不一致。"));
                        continue;
                    }

                    var actualSha = await ComputeSha256Async(path, CancellationToken.None);
                    if (!string.Equals(
                            actualSha,
                            material.ContentSha256,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        materialReceipts.Add(FailedMaterial(
                            material,
                            LocalNoteCleanupMaterialOutcome.FingerprintMismatch,
                            "文件 SHA-256 与固定版本指纹不一致。"));
                        continue;
                    }

                    materialReceipts.Add(new LocalNoteCleanupMaterialReceipt
                    {
                        MaterialId = material.MaterialId,
                        RelativePath = material.RelativePath,
                        ContentSha256 = material.ContentSha256,
                        Length = material.Length,
                        Outcome = LocalNoteCleanupMaterialOutcome.Deleted,
                        ReleasedBytes = length,
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    materialReceipts.Add(FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.InUseOrPermission,
                        "无法读取或校验该材料文件，未删除：" + ex.GetType().Name));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    materialReceipts.Add(FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.OtherFailure,
                        "无法校验该材料文件，未删除：" + ex.GetType().Name));
                }
            }

            var documentReceipt = CreateDocumentReceipt(
                version,
                CanClearDocument(materialReceipts),
                DocumentRetentionFailure(materialReceipts));
            var planned = SummarizeCleanup(
                materialReceipts,
                documentReceipt,
                wasPartlyCleaned);
            var plannedReceipt = CreateCleanupReceipt(
                authorization,
                materialReceipts,
                documentReceipt);
            await PersistCleanupMetadataLockedAsync(
                note,
                version,
                planned.State,
                plannedReceipt,
                rollbackVersionOnNoteFailure: true,
                materialsDeleted: false,
                cancellationToken: cancellationToken);

            long releasedBytes = 0;
            var deletionChanged = false;
            for (var index = 0; index < materialReceipts.Count; index++)
            {
                var receipt = materialReceipts[index];
                if (receipt.Outcome != LocalNoteCleanupMaterialOutcome.Deleted)
                {
                    continue;
                }

                var material = targetMaterials.First(item =>
                    item.MaterialId == receipt.MaterialId
                    && string.Equals(
                        item.RelativePath,
                        receipt.RelativePath,
                        StringComparison.OrdinalIgnoreCase));
                if (!TryResolveMaterialPathLocked(receipt.RelativePath, out var path)
                    || !File.Exists(path))
                {
                    materialReceipts[index] = FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.AlreadyMissing,
                        null);
                    deletionChanged = true;
                    continue;
                }

                BeforeMaterialDeleteForTest?.Invoke();
                try
                {
                    MaterialDeleteFaultForTest?.Invoke(path);
                    File.Delete(path);
                    releasedBytes = checked(releasedBytes + receipt.Length);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    materialReceipts[index] = FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.InUseOrPermission,
                        "文件被占用或权限不足，未删除：" + ex.GetType().Name);
                    deletionChanged = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    materialReceipts[index] = FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.OtherFailure,
                        "无法删除该材料文件，未删除：" + ex.GetType().Name);
                    deletionChanged = true;
                }
            }

            var finalDocumentReceipt = CreateDocumentReceipt(
                version,
                CanClearDocument(materialReceipts),
                DocumentRetentionFailure(materialReceipts));
            var final = planned;
            var finalReceipt = plannedReceipt;
            var indexRepairPending = false;
            var shouldPersistFinal = deletionChanged
                || releasedBytes > 0
                || documentReceipt.Outcome == LocalNoteCleanupDocumentOutcome.Cleared;
            if (shouldPersistFinal)
            {
                final = SummarizeCleanup(
                    materialReceipts,
                    finalDocumentReceipt,
                    wasPartlyCleaned);
                finalReceipt = CreateCleanupReceipt(
                    authorization,
                    materialReceipts,
                    finalDocumentReceipt);
                var finalVersion = finalDocumentReceipt.Outcome
                    == LocalNoteCleanupDocumentOutcome.Cleared
                    ? version with
                    {
                        Markdown = string.Empty,
                        DocumentSha256 = ComputeDocumentSha256(version.Title, string.Empty),
                    }
                    : version with { };
                var finalNote = note.CurrentVersionId == version.VersionId
                    && finalDocumentReceipt.Outcome
                        == LocalNoteCleanupDocumentOutcome.Cleared
                    ? note with { Markdown = string.Empty }
                    : note;
                try
                {
                    await PersistCleanupMetadataLockedAsync(
                        note,
                        version,
                        final.State,
                        finalReceipt,
                        rollbackVersionOnNoteFailure: false,
                        materialsDeleted: true,
                        payloadNote: finalNote,
                        payloadVersion: finalVersion,
                        cancellationToken: cancellationToken);
                }
                catch (LocalNoteStoreException ex)
                {
                    if (releasedBytes == 0
                        && !materialReceipts.Any(item =>
                            item.Outcome == LocalNoteCleanupMaterialOutcome.Deleted))
                    {
                        throw;
                    }

                    indexRepairPending = true;
                    final = (
                        final.Outcome,
                        final.State,
                        final.Reason + " " + ex.Message);
                }
            }

            await AppendCleanupLogLockedAsync(
                CreateCleanupLog(
                    authorization,
                    finalReceipt,
                    final.Outcome,
                    final.Reason,
                    releasedBytes,
                    indexRepairPending),
                CancellationToken.None);
            return new LocalNotePayloadCleanupResult(
                final.Outcome,
                final.Reason,
                finalReceipt,
                materialReceipts,
                releasedBytes)
            {
                IndexRepairPending = indexRepairPending,
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<LocalNotePayloadCleanupLog>> ReadCleanupLogAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var path = CleanupLogPathLocked();
            if (!File.Exists(path))
            {
                return [];
            }

            var result = new List<LocalNotePayloadCleanupLog>();
            foreach (var line in await File.ReadAllLinesAsync(path, cancellationToken))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                LocalNotePayloadCleanupLog? entry;
                try
                {
                    entry = JsonSerializer.Deserialize<LocalNotePayloadCleanupLog>(
                        line,
                        CleanupLogJsonOptions);
                }
                catch (JsonException ex)
                {
                    throw new LocalNoteStoreException("本机清理日志损坏；没有静默覆盖。", ex);
                }

                if (entry is not null)
                {
                    result.Add(entry);
                }
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LocalNotePayloadCleanupResult> RetainLockedAsync(
        LocalNoteDocument note,
        LocalNoteVersion version,
        LocalNotePayloadCleanupAuthorization authorization,
        LocalNoteCleanupMaterialOutcome materialOutcome,
        string reason,
        string failure,
        CancellationToken cancellationToken)
    {
        var materials = ResolveVersionMaterials(note, version)
            .GroupBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var material = group.First();
                if (!TryResolveMaterialPathLocked(material.RelativePath, out var path)
                    || !File.Exists(path))
                {
                    return FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.AlreadyMissing,
                        null);
                }

                return FailedMaterial(material, materialOutcome, failure);
            })
            .ToArray();
        var wasPartlyCleaned =
            version.PayloadState == LocalNotePayloadState.PartlyCleaned;
        var document = CreateDocumentRetentionReceipt(version, failure);
        var summary = SummarizeCleanup(materials, document, wasPartlyCleaned);
        var effectiveReason =
            summary.Outcome == LocalNotePayloadCleanupOutcome.Retained
                ? reason
                : reason + " " + summary.Reason;
        var receipt = CreateCleanupReceipt(authorization, materials, document);
        await WriteVersionLockedAsync(
            note.NoteId,
            version with
            {
                PayloadState = summary.State,
                LastCleanup = receipt,
            },
            cancellationToken);
        if (note.CurrentVersionId == version.VersionId)
        {
            await WriteNoteLockedAsync(
                note with
                {
                    PayloadState = summary.State,
                    LastCleanup = receipt,
                },
                cancellationToken);
        }

        await AppendCleanupLogLockedAsync(
            CreateCleanupLog(
                authorization,
                receipt,
                summary.Outcome,
                effectiveReason,
                0),
            cancellationToken);
        return new LocalNotePayloadCleanupResult(
            summary.Outcome,
            effectiveReason,
            receipt,
            materials,
            0);
    }

    internal async Task<bool> HasPresentCleanupReceiptFilesAsync(
        Guid noteId,
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            var version = await LoadVersionLockedAsync(
                noteId,
                versionId,
                cancellationToken);
            if (CleanupReceiptHasPresentFilesLocked(version))
            {
                return true;
            }

            return note.CurrentVersionId == versionId
                && version.LastCleanup?.Document?.Outcome
                    == LocalNoteCleanupDocumentOutcome.Cleared
                && !string.IsNullOrEmpty(note.Markdown);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool CleanupReceiptHasPresentFilesLocked(LocalNoteVersion version)
    {
        var receipt = version.LastCleanup;
        if (receipt is null)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(version.Markdown))
        {
            return true;
        }

        foreach (var material in receipt.Materials)
        {
            if (material.Outcome != LocalNoteCleanupMaterialOutcome.Deleted)
            {
                continue;
            }

            if (!TryResolveMaterialPathLocked(material.RelativePath, out var path))
            {
                return true;
            }

            if (File.Exists(path))
            {
                return true;
            }
        }

        return false;
    }

    private async Task RepairNoteCleanupStateLockedAsync(
        LocalNoteDocument note,
        LocalNoteVersion version,
        CancellationToken cancellationToken)
    {
        var documentNeedsRepair =
            version.LastCleanup?.Document?.Outcome
                == LocalNoteCleanupDocumentOutcome.Cleared
            && !string.IsNullOrEmpty(note.Markdown);
        if (note.CurrentVersionId != version.VersionId
            || note.PayloadState == version.PayloadState
                && string.Equals(
                    note.LastCleanup?.ReceiptSha256,
                    version.LastCleanup?.ReceiptSha256,
                    StringComparison.Ordinal)
                && !documentNeedsRepair)
        {
            return;
        }

        await WriteNoteLockedAsync(
            note with
            {
                PayloadState = version.PayloadState,
                LastCleanup = version.LastCleanup,
                Markdown = version.LastCleanup?.Document?.Outcome
                    == LocalNoteCleanupDocumentOutcome.Cleared
                    ? string.Empty
                    : note.Markdown,
            },
            cancellationToken);
    }

    private async Task PersistCleanupMetadataLockedAsync(
        LocalNoteDocument note,
        LocalNoteVersion version,
        LocalNotePayloadState state,
        LocalNotePayloadCleanupReceipt receipt,
        bool rollbackVersionOnNoteFailure,
        bool materialsDeleted,
        CancellationToken cancellationToken,
        LocalNoteDocument? payloadNote = null,
        LocalNoteVersion? payloadVersion = null)
    {
        var versionToWrite = (payloadVersion ?? version) with
        {
            PayloadState = state,
            LastCleanup = receipt,
        };
        var noteToWrite = (payloadNote ?? note) with
        {
            PayloadState = state,
            LastCleanup = receipt,
        };
        try
        {
            await WriteVersionLockedAsync(
                note.NoteId,
                versionToWrite,
                CancellationToken.None);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or LocalNoteStoreException)
        {
            throw new LocalNoteStoreException(
                materialsDeleted
                    ? "无法持久化整版本机清理回执；材料已按实际删除结果处理，清理索引待修复。"
                    : "无法持久化整版本机清理回执；未删除任何材料。",
                ex);
        }

        if (note.CurrentVersionId != version.VersionId)
        {
            return;
        }

        try
        {
            await WriteNoteLockedAsync(
                noteToWrite,
                CancellationToken.None);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or LocalNoteStoreException)
        {
            if (rollbackVersionOnNoteFailure)
            {
                try
                {
                    await WriteVersionLockedAsync(
                        note.NoteId,
                        version,
                        CancellationToken.None);
                }
                catch
                {
                }
            }

            throw new LocalNoteStoreException(
                rollbackVersionOnNoteFailure
                    ? "无法更新笔记清理索引；已回滚版本回执，未删除任何材料。"
                    : "无法更新笔记清理索引；材料已按实际删除结果处理，版本回执已保留，清理索引待修复。",
                ex);
        }
    }

    private static LocalNotePayloadCleanupReceipt CreateCleanupReceipt(
        LocalNotePayloadCleanupAuthorization authorization,
        IReadOnlyList<LocalNoteCleanupMaterialReceipt> materials,
        LocalNoteCleanupDocumentReceipt? document = null)
        => new()
        {
            NoteId = authorization.NoteId,
            VersionId = authorization.VersionId,
            AccountScopeHash = authorization.ComputeAccountScopeHash(),
            Phase = authorization.Phase,
            IsCurrent = authorization.IsCurrent,
            HasConflict = authorization.HasConflict,
            CurrentVersionId = authorization.CurrentVersionId,
            ManifestSha256 = authorization.ManifestSha256,
            ReceiptSha256 = authorization.ComputeReceiptSha256(),
            ConfirmedAt = DateTimeOffset.UtcNow,
            Files = authorization.Files,
            Materials = materials,
            Document = document,
        };

    private static (
        LocalNotePayloadCleanupOutcome Outcome,
        LocalNotePayloadState State,
        string Reason) SummarizeCleanup(
        IReadOnlyList<LocalNoteCleanupMaterialReceipt> materials,
        LocalNoteCleanupDocumentReceipt? document,
        bool wasPartlyCleaned)
    {
        var deleted = materials.Count(item =>
            item.Outcome == LocalNoteCleanupMaterialOutcome.Deleted);
        var missing = materials.Count(item =>
            item.Outcome == LocalNoteCleanupMaterialOutcome.AlreadyMissing);
        var retained = materials.Count - deleted - missing;
        var documentRetained = document is not null
            && document.Outcome is not LocalNoteCleanupDocumentOutcome.Cleared
                and not LocalNoteCleanupDocumentOutcome.AlreadyCleared;
        var documentCleared = document?.Outcome
            == LocalNoteCleanupDocumentOutcome.Cleared;
        var outcome = retained == 0 && !documentRetained
            ? deleted > 0 || documentCleared
                ? LocalNotePayloadCleanupOutcome.Cleaned
                : LocalNotePayloadCleanupOutcome.AlreadyCleaned
            : deleted == 0 && missing == 0 && !wasPartlyCleaned
                ? LocalNotePayloadCleanupOutcome.Retained
                : LocalNotePayloadCleanupOutcome.PartlyCleaned;
        var state = outcome switch
        {
            LocalNotePayloadCleanupOutcome.Cleaned
                or LocalNotePayloadCleanupOutcome.AlreadyCleaned =>
                LocalNotePayloadState.Cleaned,
            LocalNotePayloadCleanupOutcome.PartlyCleaned =>
                LocalNotePayloadState.PartlyCleaned,
            _ => LocalNotePayloadState.Retained,
        };
        var reason = outcome switch
        {
            LocalNotePayloadCleanupOutcome.Cleaned =>
                "本次固定版本对应的本机材料副本已安全清理。",
            LocalNotePayloadCleanupOutcome.AlreadyCleaned =>
                "本次固定版本的候选材料文件均已不在本机。",
            LocalNotePayloadCleanupOutcome.PartlyCleaned =>
                "部分材料已清理，仍被引用、占用或校验不一致的材料继续保留。",
            _ => "没有材料可以安全删除，本机原件全部保留。",
        };
        return (outcome, state, reason);
    }

    private async Task<(
        HashSet<string> Paths,
        HashSet<string> ContentHashes,
        bool Unreadable)>
        CollectMaterialReferencesLockedAsync(
            LocalNoteDocument targetNote,
            LocalNoteVersion targetVersion,
            CancellationToken cancellationToken)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var contentHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unreadable = false;
        var notesRoot = NotesRootLocked();
        if (!Directory.Exists(notesRoot))
        {
            return (paths, contentHashes, false);
        }

        foreach (var notePath in Directory.EnumerateFiles(
                     notesRoot,
                     "note.json",
                     SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            LocalNoteDocument otherNote;
            try
            {
                otherNote = await ReadJsonAsync<LocalNoteDocument>(notePath, cancellationToken);
            }
            catch (Exception ex) when (
                ex is IOException or JsonException or LocalNoteStoreException)
            {
                unreadable = true;
                continue;
            }

            if (otherNote.SchemaVersion != SchemaVersion
                || otherNote.NoteId == Guid.Empty
                || otherNote.Materials is null)
            {
                unreadable = true;
                continue;
            }

            var isTargetNote = otherNote.NoteId == targetNote.NoteId;
            var targetSelf = false;
            if (isTargetNote && otherNote.CurrentVersionId == targetVersion.VersionId)
            {
                try
                {
                    targetSelf = NoteMatchesVersionSnapshot(otherNote, targetVersion);
                }
                catch (LocalNoteStoreException)
                {
                    targetSelf = false;
                }
            }

            if (!targetSelf)
            {
                if (!TryGetOutstandingMaterialReferences(
                        otherNote.Materials,
                        otherNote.PayloadState,
                        otherNote.LastCleanup,
                        otherNote.NoteId,
                        otherNote.CurrentVersionId,
                        out var noteReferences)
                    || !AddMaterialPaths(noteReferences, paths, contentHashes))
                {
                    unreadable = true;
                }
            }

            var versionsDirectory = Path.Combine(Path.GetDirectoryName(notePath)!, "versions");
            if (!Directory.Exists(versionsDirectory))
            {
                continue;
            }

            foreach (var versionPath in Directory.EnumerateFiles(
                         versionsDirectory,
                         "*.json",
                         SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                LocalNoteVersion otherVersion;
                try
                {
                    otherVersion = await ReadJsonAsync<LocalNoteVersion>(
                        versionPath,
                        cancellationToken);
                }
                catch (Exception ex) when (
                    ex is IOException or JsonException or LocalNoteStoreException)
                {
                    unreadable = true;
                    continue;
                }

                if (otherVersion.NoteId != otherNote.NoteId
                    || otherVersion.VersionId == Guid.Empty)
                {
                    unreadable = true;
                    continue;
                }

                if (isTargetNote && otherVersion.VersionId == targetVersion.VersionId)
                {
                    continue;
                }

                LocalNoteMaterial[] versionMaterials;
                try
                {
                    versionMaterials = ResolveVersionMaterials(otherNote, otherVersion);
                }
                catch (LocalNoteStoreException)
                {
                    unreadable = true;
                    continue;
                }

                if (!TryGetOutstandingMaterialReferences(
                        versionMaterials,
                        otherVersion.PayloadState,
                        otherVersion.LastCleanup,
                        otherVersion.NoteId,
                        otherVersion.VersionId,
                        out var versionReferences)
                    || !AddMaterialPaths(versionReferences, paths, contentHashes))
                {
                    unreadable = true;
                }
            }
        }

        return (paths, contentHashes, unreadable);
    }

    private static bool TryGetOutstandingMaterialReferences(
        IReadOnlyList<LocalNoteMaterial> materials,
        LocalNotePayloadState payloadState,
        LocalNotePayloadCleanupReceipt? cleanup,
        Guid noteId,
        Guid versionId,
        out LocalNoteMaterial[] references)
    {
        references = materials.ToArray();
        if (payloadState == LocalNotePayloadState.Present)
        {
            return true;
        }

        if (cleanup is null
            || cleanup.NoteId != noteId
            || cleanup.VersionId != versionId
            || !IsCompleteCleanupPhase(cleanup.Phase)
            || cleanup.Materials is null)
        {
            return false;
        }

        var materialGroups = materials
            .GroupBy(material => material.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var receiptGroups = cleanup.Materials
            .GroupBy(material => material.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        if (receiptGroups.Count != materialGroups.Length)
        {
            return false;
        }

        var outstanding = new List<LocalNoteMaterial>();
        foreach (var group in materialGroups)
        {
            if (!receiptGroups.TryGetValue(group.Key, out var receipts)
                || receipts.Length != 1)
            {
                return false;
            }

            var representative = group.First();
            var receipt = receipts[0];
            if (!group.Any(material => material.MaterialId == receipt.MaterialId)
                || group.Any(material =>
                    !string.Equals(
                        material.ContentSha256,
                        representative.ContentSha256,
                        StringComparison.OrdinalIgnoreCase)
                    || material.Length != representative.Length)
                || !string.Equals(
                    receipt.ContentSha256,
                    representative.ContentSha256,
                    StringComparison.OrdinalIgnoreCase)
                || receipt.Length != representative.Length)
            {
                return false;
            }

            // SharedReference records why this cleanup attempt retained the
            // file. Its live owners are counted from their own note/version
            // records, so keeping this receipt as another owner would leave
            // the blob permanently referenced after those owners complete.
            if (receipt.Outcome is not LocalNoteCleanupMaterialOutcome.Deleted
                and not LocalNoteCleanupMaterialOutcome.AlreadyMissing
                and not LocalNoteCleanupMaterialOutcome.SharedReference)
            {
                outstanding.AddRange(group);
            }
        }

        references = outstanding.ToArray();
        return true;
    }

    private bool AddMaterialPaths(
        IReadOnlyList<LocalNoteMaterial> materials,
        HashSet<string> paths,
        HashSet<string> contentHashes)
    {
        foreach (var material in materials)
        {
            if (!TryResolveMaterialPathLocked(material.RelativePath, out var path))
            {
                return false;
            }

            paths.Add(path);
            if (string.IsNullOrWhiteSpace(material.ContentSha256))
            {
                return false;
            }

            contentHashes.Add(material.ContentSha256);
        }

        return true;
    }

    private bool TryResolveMaterialPathLocked(string relativePath, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        try
        {
            path = Path.GetFullPath(Path.Combine(_root, relativePath));
            EnsureUnderRootLocked(path);
            return true;
        }
        catch (Exception ex) when (
            ex is ArgumentException
                or NotSupportedException
                or PathTooLongException
                or LocalNoteStoreException)
        {
            return false;
        }
    }

    private static bool NoteMatchesVersionSnapshot(
        LocalNoteDocument note,
        LocalNoteVersion version)
    {
        if (note.CurrentVersionId != version.VersionId
            || !string.Equals(note.Title, version.Title, StringComparison.Ordinal)
            || !DocumentSnapshotMatches(note, version))
        {
            return false;
        }

        var versionMaterials = ResolveVersionMaterials(note, version);
        if (note.Materials.Count != versionMaterials.Length)
        {
            return false;
        }

        var currentById = note.Materials
            .GroupBy(material => material.MaterialId)
            .ToDictionary(group => group.Key, group => group.First());
        if (currentById.Count != note.Materials.Count)
        {
            return false;
        }

        foreach (var fixedVersion in versionMaterials)
        {
            if (!currentById.TryGetValue(fixedVersion.MaterialId, out var current))
            {
                return false;
            }

            if (current.MaterialId != fixedVersion.MaterialId
                || !string.Equals(
                    current.RelativePath,
                    fixedVersion.RelativePath,
                    StringComparison.Ordinal)
                || !string.Equals(
                    current.ContentSha256,
                    fixedVersion.ContentSha256,
                    StringComparison.Ordinal)
                || current.Length != fixedVersion.Length)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<bool> IsCurrentVersionDerivedFromLockedAsync(
        Guid noteId,
        Guid currentVersionId,
        Guid targetVersionId,
        CancellationToken cancellationToken)
    {
        var visited = new HashSet<Guid>();
        var versionId = currentVersionId;
        while (versionId != Guid.Empty && visited.Add(versionId))
        {
            if (versionId == targetVersionId)
            {
                return true;
            }

            var version = await LoadVersionLockedAsync(
                noteId,
                versionId,
                cancellationToken);
            versionId = version.ParentVersionId ?? Guid.Empty;
        }

        return false;
    }

    private static bool DocumentSnapshotMatches(
        LocalNoteDocument note,
        LocalNoteVersion version)
    {
        if (string.Equals(note.Markdown, version.Markdown, StringComparison.Ordinal))
        {
            return true;
        }

        return note.LastCleanup is { } noteCleanup
            && version.LastCleanup is { } versionCleanup
            && string.Equals(
                noteCleanup.ReceiptSha256,
                versionCleanup.ReceiptSha256,
                StringComparison.Ordinal)
            && noteCleanup.Document?.Outcome
                == LocalNoteCleanupDocumentOutcome.Cleared
            && versionCleanup.Document?.Outcome
                == LocalNoteCleanupDocumentOutcome.Cleared
            && noteCleanup.NoteId == note.NoteId
            && noteCleanup.VersionId == version.VersionId;
    }

    private static LocalNoteCleanupMaterialReceipt FailedMaterial(
        LocalNoteMaterial material,
        LocalNoteCleanupMaterialOutcome outcome,
        string? failure)
        => new()
        {
            MaterialId = material.MaterialId,
            RelativePath = material.RelativePath,
            ContentSha256 = material.ContentSha256,
            Length = material.Length,
            Outcome = outcome,
            Failure = failure,
            ReleasedBytes = 0,
            Retryable = outcome != LocalNoteCleanupMaterialOutcome.AlreadyMissing,
        };

    public IDisposable AcquireMaterialUsage(
        LocalNoteMaterial material,
        LocalNoteMaterialUsageKind kind,
        string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(material);
        if (!TryResolveMaterialPathLocked(material.RelativePath, out var path))
        {
            throw new LocalNoteStoreException("材料路径无效或越出本机笔记库。未登记占用。");
        }

        return _materialUsage.Acquire(
            path,
            material.ContentSha256,
            kind,
            reason);
    }

    private static bool IsCompleteCleanupPhase(string phase)
        => string.Equals(phase, "Uploaded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(phase, "Conflict", StringComparison.OrdinalIgnoreCase);

    private static LocalNoteCleanupMaterialOutcome UsageOutcome(
        LocalNoteMaterialUsageKind kind)
        => kind switch
        {
            LocalNoteMaterialUsageKind.Export => LocalNoteCleanupMaterialOutcome.ExportActive,
            LocalNoteMaterialUsageKind.Playback => LocalNoteCleanupMaterialOutcome.PlaybackActive,
            LocalNoteMaterialUsageKind.Processing => LocalNoteCleanupMaterialOutcome.ProcessingActive,
            _ => LocalNoteCleanupMaterialOutcome.InUseOrPermission,
        };

    private static LocalNoteCleanupDocumentReceipt CreateDocumentReceipt(
        LocalNoteVersion version,
        bool allowClear = true,
        string? retainedFailure = null)
    {
        var originalSha = version.DocumentSha256 ?? string.Empty;
        var expectedSha = ComputeDocumentSha256(version.Title, version.Markdown ?? string.Empty);
        if (!string.Equals(originalSha, expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            return new LocalNoteCleanupDocumentReceipt
            {
                Outcome = LocalNoteCleanupDocumentOutcome.FingerprintMismatch,
                OriginalDocumentSha256 = originalSha,
                Failure = "固定版本正文 SHA-256 与本机正文不一致，正文继续保留。",
                Retryable = true,
            };
        }

        if (string.IsNullOrEmpty(version.Markdown))
        {
            return new LocalNoteCleanupDocumentReceipt
            {
                Outcome = LocalNoteCleanupDocumentOutcome.AlreadyCleared,
                OriginalDocumentSha256 = originalSha,
                Retryable = false,
            };
        }

        if (!allowClear)
        {
            return new LocalNoteCleanupDocumentReceipt
            {
                Outcome = LocalNoteCleanupDocumentOutcome.OtherFailure,
                OriginalDocumentSha256 = originalSha,
                Failure = retainedFailure ?? "仍有材料没有安全清理，正文继续保留。",
                Retryable = true,
            };
        }

        return new LocalNoteCleanupDocumentReceipt
        {
            Outcome = LocalNoteCleanupDocumentOutcome.Cleared,
            OriginalDocumentSha256 = originalSha,
            Retryable = false,
        };
    }

    private static LocalNoteCleanupDocumentReceipt CreateDocumentRetentionReceipt(
        LocalNoteVersion version,
        string failure)
    {
        var document = CreateDocumentReceipt(version);
        return document with
        {
            Outcome = document.Outcome == LocalNoteCleanupDocumentOutcome.AlreadyCleared
                ? document.Outcome
                : LocalNoteCleanupDocumentOutcome.OtherFailure,
            Failure = failure,
            Retryable = document.Outcome != LocalNoteCleanupDocumentOutcome.AlreadyCleared,
        };
    }

    private static bool CanClearDocument(
        IReadOnlyList<LocalNoteCleanupMaterialReceipt> materials)
        => materials.All(material =>
            material.Outcome is LocalNoteCleanupMaterialOutcome.Deleted
                or LocalNoteCleanupMaterialOutcome.AlreadyMissing);

    private static string DocumentRetentionFailure(
        IReadOnlyList<LocalNoteCleanupMaterialReceipt> materials)
    {
        var retained = materials.FirstOrDefault(material =>
            material.Outcome is not LocalNoteCleanupMaterialOutcome.Deleted
                and not LocalNoteCleanupMaterialOutcome.AlreadyMissing);
        return retained?.Failure is { Length: > 0 } failure
            ? "本机材料未全部安全清理，正文继续保留：" + failure
            : "本机材料未全部安全清理，正文继续保留。";
    }

    private static void ValidateCleanupAuthorization(
        LocalNotePayloadCleanupAuthorization authorization)
    {
        if (authorization.NoteId == Guid.Empty
            || authorization.VersionId == Guid.Empty
            || string.IsNullOrWhiteSpace(authorization.ServerUrl)
            || string.IsNullOrWhiteSpace(authorization.AccountId)
            || string.IsNullOrWhiteSpace(authorization.Phase)
            || string.IsNullOrWhiteSpace(authorization.ManifestSha256)
            || authorization.Files.Count == 0
            || authorization.Files.Select(file => file.Index).Distinct().Count()
                != authorization.Files.Count
            || authorization.Files.Any(file =>
                file.Index < 0
                || string.IsNullOrWhiteSpace(file.Path)
                || string.IsNullOrWhiteSpace(file.Kind)
                || file.SizeBytes < 0))
        {
            throw new InvalidDataException("本机清理授权缺少完整版本、账号或固定文件清单。");
        }
    }

    private static void RequireLocalPayloadEditable(LocalNoteDocument note)
    {
        if (note.IsLocalPayloadCleaned)
        {
            throw new LocalNoteStoreException(
                "本机材料副本已清理；请先从服务器目录恢复副本后再编辑。");
        }
    }

    private LocalNotePayloadCleanupLog CreateCleanupLog(
        LocalNotePayloadCleanupAuthorization authorization,
        LocalNotePayloadCleanupReceipt receipt,
        LocalNotePayloadCleanupOutcome outcome,
        string reason,
        long releasedBytes,
        bool indexRepairPending = false)
        => new()
        {
            At = DateTimeOffset.UtcNow,
            NoteId = authorization.NoteId,
            VersionId = authorization.VersionId,
            AccountScopeHash = authorization.ComputeAccountScopeHash(),
            ReceiptSha256 = receipt.ReceiptSha256,
            Phase = authorization.Phase,
            Outcome = outcome,
            Reason = reason,
            ReleasedBytes = releasedBytes,
            Materials = receipt.Materials,
            Document = receipt.Document,
            IndexRepairPending = indexRepairPending,
        };

    private async Task AppendCleanupLogLockedAsync(
        LocalNotePayloadCleanupLog entry,
        CancellationToken cancellationToken)
    {
        try
        {
            await File.AppendAllTextAsync(
                CleanupLogPathLocked(),
                JsonSerializer.Serialize(entry, CleanupLogJsonOptions)
                    + Environment.NewLine,
                cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = ex;
        }
    }

    private string CleanupLogPathLocked()
    {
        var path = Path.Combine(_root, CleanupLogFileName);
        EnsureUnderRootLocked(path);
        return path;
    }

    private sealed class CleanupLeaseSet : IDisposable
    {
        private readonly List<IDisposable> _leases = [];

        public void Add(IDisposable lease)
        {
            _leases.Add(lease);
        }

        public void Dispose()
        {
            for (var index = _leases.Count - 1; index >= 0; index--)
            {
                _leases[index].Dispose();
            }

            _leases.Clear();
        }
    }
}
