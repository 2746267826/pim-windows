using System.Text.Json;

namespace Pim.Client.Core.Services.Notes;

public sealed partial class LocalNoteStore
{
    private const string CleanupLogFileName = "cleanup-log.jsonl";
    private static readonly JsonSerializerOptions CleanupLogJsonOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Deletes the local material payload owned by one complete Uploaded
    /// receipt. The note and version metadata stay in place as the local
    /// index and cloud identity. Conflict receipts never call this method.
    /// </summary>
    public async Task<LocalNotePayloadCleanupResult> CleanupUploadedVersionAsync(
        LocalNotePayloadCleanupAuthorization authorization,
        Func<Guid, bool>? isNoteRecording = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        ValidateCleanupAuthorization(authorization);
        if (!string.Equals(authorization.Phase, "Uploaded", StringComparison.OrdinalIgnoreCase))
        {
            return new LocalNotePayloadCleanupResult(
                LocalNotePayloadCleanupOutcome.Retained,
                string.Equals(
                    authorization.Phase,
                    "Conflict",
                    StringComparison.OrdinalIgnoreCase)
                    ? "完整 Conflict 回执只证明云端双版可恢复；本机原件保留到任一设备明确解决后再核对清理。"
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
            if (version.PayloadState == LocalNotePayloadState.Cleaned)
            {
                return new LocalNotePayloadCleanupResult(
                    LocalNotePayloadCleanupOutcome.AlreadyCleaned,
                    "该固定版本的本机材料副本此前已清理。",
                    version.LastCleanup,
                    version.LastCleanup?.Materials ?? [],
                    0);
            }

            var targetMaterials = ResolveVersionMaterials(note, version);
            if (targetMaterials.Length == 0)
            {
                return new LocalNotePayloadCleanupResult(
                    LocalNotePayloadCleanupOutcome.NotApplicable,
                    "该固定版本没有本机材料文件需要清理。",
                    null,
                    [],
                    0);
            }

            if (!NoteMatchesVersionSnapshot(note, version))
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
            long releasedBytes = 0;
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

                if (!File.Exists(path))
                {
                    materialReceipts.Add(FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.AlreadyMissing,
                        null));
                    continue;
                }

                BeforeMaterialDeleteForTest?.Invoke();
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

                    File.Delete(path);
                    releasedBytes = checked(releasedBytes + length);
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
                        "文件被占用或权限不足，未删除：" + ex.GetType().Name));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    materialReceipts.Add(FailedMaterial(
                        material,
                        LocalNoteCleanupMaterialOutcome.OtherFailure,
                        "无法校验或删除该材料文件，未删除：" + ex.GetType().Name));
                }
            }

            var deleted = materialReceipts.Count(item =>
                item.Outcome == LocalNoteCleanupMaterialOutcome.Deleted);
            var missing = materialReceipts.Count(item =>
                item.Outcome == LocalNoteCleanupMaterialOutcome.AlreadyMissing);
            var retained = materialReceipts.Count - deleted - missing;
            var wasPartlyCleaned =
                version.PayloadState == LocalNotePayloadState.PartlyCleaned;
            var outcome = retained == 0
                ? deleted == 0
                    ? LocalNotePayloadCleanupOutcome.AlreadyCleaned
                    : LocalNotePayloadCleanupOutcome.Cleaned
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
            var receipt = new LocalNotePayloadCleanupReceipt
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
                Materials = materialReceipts,
            };
            await WriteVersionLockedAsync(
                note.NoteId,
                version with
                {
                    PayloadState = state,
                    LastCleanup = receipt,
                },
                CancellationToken.None);
            if (note.CurrentVersionId == version.VersionId)
            {
                await WriteNoteLockedAsync(
                    note with
                    {
                        PayloadState = state,
                        LastCleanup = receipt,
                    },
                    CancellationToken.None);
            }

            await AppendCleanupLogLockedAsync(
                CreateCleanupLog(authorization, receipt, outcome, reason, releasedBytes),
                CancellationToken.None);
            return new LocalNotePayloadCleanupResult(
                outcome,
                reason,
                receipt,
                materialReceipts,
                releasedBytes);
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
            .Select(group => FailedMaterial(group.First(), materialOutcome, failure))
            .ToArray();
        var receipt = new LocalNotePayloadCleanupReceipt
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
        };
        await WriteVersionLockedAsync(
            note.NoteId,
            version with
            {
                PayloadState = LocalNotePayloadState.Retained,
                LastCleanup = receipt,
            },
            cancellationToken);
        if (note.CurrentVersionId == version.VersionId)
        {
            await WriteNoteLockedAsync(
                note with
                {
                    PayloadState = LocalNotePayloadState.Retained,
                    LastCleanup = receipt,
                },
                cancellationToken);
        }

        await AppendCleanupLogLockedAsync(
            CreateCleanupLog(
                authorization,
                receipt,
                LocalNotePayloadCleanupOutcome.Retained,
                reason,
                0),
            cancellationToken);
        return new LocalNotePayloadCleanupResult(
            LocalNotePayloadCleanupOutcome.Retained,
            reason,
            receipt,
            materials,
            0);
    }

    private async Task<(HashSet<string> Paths, bool Unreadable)>
        CollectMaterialReferencesLockedAsync(
            LocalNoteDocument targetNote,
            LocalNoteVersion targetVersion,
            CancellationToken cancellationToken)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unreadable = false;
        var notesRoot = NotesRootLocked();
        if (!Directory.Exists(notesRoot))
        {
            return (paths, false);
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

            if (!targetSelf && !AddMaterialPaths(otherNote.Materials, paths))
            {
                unreadable = true;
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

                if (!AddMaterialPaths(versionMaterials, paths))
                {
                    unreadable = true;
                }
            }
        }

        return (paths, unreadable);
    }

    private bool AddMaterialPaths(
        IReadOnlyList<LocalNoteMaterial> materials,
        HashSet<string> paths)
    {
        foreach (var material in materials)
        {
            if (!TryResolveMaterialPathLocked(material.RelativePath, out var path))
            {
                return false;
            }

            paths.Add(path);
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
            || !string.Equals(note.Markdown, version.Markdown, StringComparison.Ordinal))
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
        };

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
        long releasedBytes)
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
}
