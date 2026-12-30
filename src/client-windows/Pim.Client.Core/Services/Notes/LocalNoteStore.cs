using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pim.Client.Core.Services.Notes;

internal enum LocalNoteStoreWriteStage
{
    Version,
    Note,
    Publish,
}

public sealed partial class LocalNoteStore
{
    internal Action<string>? MetadataWriteFaultForTest { get; set; }

    internal Action? BeforeMaterialDeleteForTest { get; set; }

    internal Action<string>? MaterialDeleteFaultForTest { get; set; }

    internal Func<Task>? BeforeExportMaterialCopyAsyncForTest { get; set; }

    private const int SchemaVersion = 1;
    private readonly string _root;
    private readonly LocalNoteImportLimits _importLimits;
    private readonly Func<DateTimeOffset> _clock;
    private readonly LocalNoteMaterialUsageRegistry _materialUsage;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    internal Action<LocalNoteStoreWriteStage>? BeforeWriteForTest { get; set; }
    internal Func<LocalNoteMaterialKind, Task>? BeforeMaterialWriteAsyncForTest { get; set; }

    public LocalNoteStore(
        string root,
        LocalNoteImportLimits? importLimits = null,
        Func<DateTimeOffset>? clock = null,
        LocalNoteMaterialUsageRegistry? materialUsage = null)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("笔记库路径不能为空。", nameof(root));
        }

        _root = Path.GetFullPath(root);
        _importLimits = importLimits ?? LocalNoteImportLimits.Default;
        _importLimits.Validate();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _materialUsage = materialUsage ?? new LocalNoteMaterialUsageRegistry();
    }

    public string Root => _root;

    public LocalNoteMaterialUsageRegistry MaterialUsage => _materialUsage;

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteDocument> CreateAsync(
        string? title = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var now = _clock();
            var noteId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var normalizedTitle = NormalizeTitle(title);
            var note = new LocalNoteDocument
            {
                NoteId = noteId,
                CreatedAt = now,
                UpdatedAt = now,
                CurrentVersionId = versionId,
                Title = normalizedTitle,
                Markdown = string.Empty,
                Materials = [],
            };

            var version = CreateVersion(
                note,
                versionId,
                parentVersionId: null,
                now,
                LocalNoteCheckpointReason.Initial,
                note.Materials);
            await CommitVersionAndNoteLockedAsync(
                noteId,
                version,
                note,
                cancellationToken);
            return note;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<LocalNoteSummary>> ListAsync(
        string? query = null,
        CancellationToken cancellationToken = default)
        => await ListAsync(query, LocalNoteSort.UpdatedAtDescending, cancellationToken);

    public async Task<IReadOnlyList<LocalNoteSummary>> ListAsync(
        string? query,
        LocalNoteSort sort,
        CancellationToken cancellationToken = default)
        => (await ListWithFailuresAsync(query, sort, cancellationToken)).Notes;

    public async Task<LocalNoteListResult> ListWithFailuresAsync(
        string? query,
        LocalNoteSort sort,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var result = new List<LocalNoteSummary>();
            var failures = new List<LocalNoteReadFailure>();
            // The note directory name carries the local identity, so a note whose
            // metadata file is missing or unreadable must stay visible instead of
            // silently disappearing from the list.
            foreach (var notePath in EnumerateNoteMetadataPathsLocked())
            {
                cancellationToken.ThrowIfCancellationRequested();
                LocalNoteDocument note;
                try
                {
                    note = await ReadJsonAsync<LocalNoteDocument>(notePath, cancellationToken);
                    var pathNoteId = TryReadNoteIdFromPath(notePath);
                    if (note.NoteId == Guid.Empty
                        || pathNoteId != note.NoteId
                        || note.SchemaVersion != SchemaVersion
                        || note.CurrentVersionId == Guid.Empty
                        || string.IsNullOrWhiteSpace(note.Title)
                        || note.Markdown is null
                        || note.Materials is null)
                    {
                        throw new LocalNoteStoreException("笔记元数据不完整或标识不匹配。");
                    }

                    var versionPath = VersionPathLocked(note.NoteId, note.CurrentVersionId);
                    if (!File.Exists(versionPath))
                    {
                        throw new LocalNoteStoreException("当前固定版本缺失。");
                    }

                    var version = await ReadJsonAsync<LocalNoteVersion>(versionPath, cancellationToken);
                    if (version.NoteId != note.NoteId
                        || version.VersionId != note.CurrentVersionId
                        || version.SchemaVersion != SchemaVersion)
                    {
                        throw new LocalNoteStoreException("当前固定版本与笔记元数据不匹配。");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var noteId = TryReadNoteIdFromPath(notePath);
                    var timestamp = TryReadLastWriteTime(notePath);
                    failures.Add(new LocalNoteReadFailure(
                        noteId,
                        ex is LocalNoteStoreException
                            ? ex.Message
                            : "笔记文件损坏或无法读取。"));
                    result.Add(new LocalNoteSummary(
                        noteId ?? Guid.Empty,
                        noteId is null ? "无法读取的笔记" : $"无法读取的笔记 {noteId.Value.ToString("N")[..8]}",
                        "本机笔记读取失败，可重试。",
                        timestamp,
                        timestamp,
                        0,
                        0,
                        Guid.Empty,
                        null,
                        false,
                        null,
                        null,
                        ex is LocalNoteStoreException
                            ? ex.Message
                            : "笔记文件损坏或无法读取。"));
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(query)
                    && !note.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && !note.Markdown.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var recordingMaterials = note.Materials
                    .Where(material => material.Kind is LocalNoteMaterialKind.Recording or LocalNoteMaterialKind.RecordingSegment)
                    .ToArray();
                result.Add(new LocalNoteSummary(
                    note.NoteId,
                    note.Title,
                    BuildPreview(note.Markdown),
                    note.CreatedAt,
                    note.UpdatedAt,
                    note.Materials.Count,
                    NoteRecordingMetrics.CountRecordings(recordingMaterials),
                    note.CurrentVersionId,
                    NoteRecordingMetrics.GetTotalDurationMilliseconds(recordingMaterials),
                    note.ServerSource is not null,
                    note.ServerSource?.SourceNoteId,
                    note.ServerSource?.SourceVersionId)
                {
                    InterruptedRecordingId =
                        note.EffectiveInterruptedRecordings.FirstOrDefault()?.RecordingId,
                    InterruptedRecordingIds = note.EffectiveInterruptedRecordings
                        .Select(recording => recording.RecordingId)
                        .ToArray(),
                });
            }

            var ordered = sort == LocalNoteSort.CreatedAtDescending
                ? result
                    .OrderByDescending(note => note.CreatedAt)
                    .ThenByDescending(note => note.UpdatedAt)
                : result
                    .OrderByDescending(CompareEditTime)
                    .ThenByDescending(note => note.CreatedAt);
            return new LocalNoteListResult(
                ordered
                    .ThenBy(note => note.NoteId)
                    .ToArray(),
                failures);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteDocument> LoadAsync(
        Guid noteId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await LoadNoteLockedAsync(noteId, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Finds the newest local projection for a server note. Uploaded notes keep
    /// their server identity; restored copies keep it in <see cref="LocalNoteDocument.ServerSource"/>.
    /// </summary>
    public async Task<Guid?> FindLocalNoteIdByServerNoteIdAsync(
        Guid serverNoteId,
        CancellationToken cancellationToken = default)
    {
        if (serverNoteId == Guid.Empty)
        {
            throw new ArgumentException("服务器笔记身份不能为空。", nameof(serverNoteId));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            Guid? result = null;
            DateTimeOffset? newest = null;
            foreach (var notePath in Directory.EnumerateFiles(
                         NotesRootLocked(),
                         "note.json",
                         SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                LocalNoteDocument note;
                try
                {
                    note = await ReadJsonAsync<LocalNoteDocument>(notePath, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or JsonException or LocalNoteStoreException)
                {
                    continue;
                }

                if (note.NoteId != serverNoteId
                    && note.ServerSource?.SourceNoteId != serverNoteId)
                {
                    continue;
                }
                var editTime = note.UpdatedAt ?? note.CreatedAt;
                if (newest is null || editTime > newest)
                {
                    newest = editTime;
                    result = note.NoteId;
                }
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteDocument> SaveAsync(
        Guid noteId,
        string title,
        string markdown,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            RequireLocalPayloadEditable(note);
            var normalizedTitle = NormalizeTitle(title);
            var normalizedMarkdown = markdown ?? string.Empty;
            if (note.IsServerSourceReadOnly
                && (!string.Equals(note.Title, normalizedTitle, StringComparison.Ordinal)
                    || !string.Equals(note.Markdown, normalizedMarkdown, StringComparison.Ordinal)))
            {
                throw new LocalNoteStoreException("该服务器混合材料版本在当前编辑器中只读；修改纯文本会丢失原始块顺序和身份。");
            }

            var normalizedMaterials = OrderMaterialsForNote(
                note,
                normalizedMarkdown,
                note.Materials);
            if (string.Equals(note.Title, normalizedTitle, StringComparison.Ordinal)
                && string.Equals(note.Markdown, normalizedMarkdown, StringComparison.Ordinal)
                && note.Materials.Select(material => material.MaterialId)
                    .SequenceEqual(normalizedMaterials.Select(material => material.MaterialId)))
            {
                return note;
            }

            return await CreateCheckpointLockedAsync(
                note,
                normalizedTitle,
                normalizedMarkdown,
                normalizedMaterials,
                LocalNoteCheckpointReason.ManualSave,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Updates the editable note without creating a fixed version. Used while a recording
    /// session only needs a durable local draft anchor; the whole-note version is created
    /// later by <see cref="FinalizeAsync"/>.
    /// </summary>
    public async Task<LocalNoteDocument> SaveDraftAsync(
        Guid noteId,
        string title,
        string markdown,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            RequireLocalPayloadEditable(note);
            var normalizedTitle = NormalizeTitle(title);
            var normalizedMarkdown = markdown ?? string.Empty;
            if (note.IsServerSourceReadOnly
                && (!string.Equals(note.Title, normalizedTitle, StringComparison.Ordinal)
                    || !string.Equals(note.Markdown, normalizedMarkdown, StringComparison.Ordinal)))
            {
                throw new LocalNoteStoreException("该服务器混合材料版本在当前编辑器中只读；修改纯文本会丢失原始块顺序和身份。");
            }

            var normalizedMaterials = OrderMaterialsForNote(
                note,
                normalizedMarkdown,
                note.Materials);
            if (string.Equals(note.Title, normalizedTitle, StringComparison.Ordinal)
                && string.Equals(note.Markdown, normalizedMarkdown, StringComparison.Ordinal)
                && note.Materials.Select(material => material.MaterialId)
                    .SequenceEqual(normalizedMaterials.Select(material => material.MaterialId)))
            {
                return note;
            }

            var updated = note with
            {
                UpdatedAt = _clock(),
                Title = normalizedTitle,
                Markdown = normalizedMarkdown,
                Materials = normalizedMaterials.ToList(),
            };
            await WriteNoteLockedAsync(updated, cancellationToken);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteDocument> SetInterruptedRecordingAsync(
        Guid noteId,
        LocalNoteInterruptedRecording? interrupted,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            if (interrupted is null
                && note.InterruptedRecording is null
                && note.InterruptedRecordings.Count == 0)
            {
                return note;
            }

            if (interrupted is not null
                && note.InterruptedRecordings.Count == 1
                && Equals(note.InterruptedRecording, interrupted)
                && Equals(note.InterruptedRecordings[0], interrupted))
            {
                return note;
            }

            var updated = SetInterruptedRecordings(
                note,
                interrupted is null ? [] : [interrupted]);
            await WriteNoteLockedAsync(updated, cancellationToken);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteDocument> ClearInterruptedRecordingIfMatchesAsync(
        Guid noteId,
        Guid recordingId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            var interrupted = note.EffectiveInterruptedRecordings
                .Where(recording => recording.RecordingId != recordingId)
                .ToList();
            if (interrupted.Count == note.EffectiveInterruptedRecordings.Count)
            {
                return note;
            }

            var updated = SetInterruptedRecordings(note, interrupted);
            await WriteNoteLockedAsync(updated, cancellationToken);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteDocument> UpsertInterruptedRecordingAsync(
        Guid noteId,
        LocalNoteInterruptedRecording interrupted,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(interrupted);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            var recordings = note.EffectiveInterruptedRecordings.ToList();
            var index = recordings.FindIndex(
                recording => recording.RecordingId == interrupted.RecordingId);
            if (index >= 0)
            {
                recordings[index] = interrupted;
            }
            else
            {
                recordings.Add(interrupted);
            }

            var updated = SetInterruptedRecordings(note, recordings);
            await WriteNoteLockedAsync(updated, cancellationToken);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static LocalNoteDocument SetInterruptedRecordings(
        LocalNoteDocument note,
        IReadOnlyList<LocalNoteInterruptedRecording> recordings)
        => note with
        {
            InterruptedRecording = recordings.FirstOrDefault(),
            InterruptedRecordings = recordings.ToList(),
        };

    public async Task<LocalNoteDocument> FinalizeAsync(
        Guid noteId,
        string title,
        string markdown,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            RequireLocalPayloadEditable(note);
            var normalizedTitle = NormalizeTitle(title);
            var normalizedMarkdown = markdown ?? string.Empty;
            if (note.IsServerSourceReadOnly
                && (!string.Equals(note.Title, normalizedTitle, StringComparison.Ordinal)
                    || !string.Equals(note.Markdown, normalizedMarkdown, StringComparison.Ordinal)))
            {
                throw new LocalNoteStoreException("该服务器混合材料版本在当前编辑器中只读；修改纯文本会丢失原始块顺序和身份。");
            }

            var normalizedMaterials = OrderMaterialsForNote(
                note,
                normalizedMarkdown,
                note.Materials);
            return await CreateCheckpointLockedAsync(
                note,
                normalizedTitle,
                normalizedMarkdown,
                normalizedMaterials,
                LocalNoteCheckpointReason.Finished,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteDocument> AddMaterialsAsync(
        Guid noteId,
        IReadOnlyList<LocalNoteMaterialInput> inputs,
        CancellationToken cancellationToken = default,
        Guid? expectedCurrentVersionId = null)
        => await AddMaterialsWithCheckpointAsync(
            noteId,
            inputs,
            LocalNoteCheckpointReason.MaterialAdded,
            cancellationToken,
            expectedCurrentVersionId);

    public async Task<LocalNoteDocument> AddMaterialsAsync(
        Guid noteId,
        IReadOnlyList<LocalNoteMaterialInput> inputs,
        LocalNoteCheckpointReason checkpointReason,
        CancellationToken cancellationToken = default,
        Guid? expectedCurrentVersionId = null)
        => await AddMaterialsWithCheckpointAsync(
            noteId,
            inputs,
            checkpointReason,
            cancellationToken,
            expectedCurrentVersionId);

    /// <summary>
    /// Appends materials to the editable note without freezing a whole-note version.
    /// The next explicit save or finalize carries these materials into a version.
    /// </summary>
    public async Task<LocalNoteDocument> AddMaterialsWithoutCheckpointAsync(
        Guid noteId,
        IReadOnlyList<LocalNoteMaterialInput> inputs,
        CancellationToken cancellationToken = default,
        Guid? expectedCurrentVersionId = null)
    {
        if (inputs.Count == 0)
        {
            return await LoadAsync(noteId, cancellationToken);
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            RequireLocalPayloadEditable(note);
            if (expectedCurrentVersionId is { } expectedVersionId
                && note.CurrentVersionId != expectedVersionId)
            {
                throw new LocalNoteStoreException("笔记固定版本已变化；录音材料未写入，请重新打开后再编辑。");
            }

            if (note.IsServerSourceReadOnly)
            {
                throw new LocalNoteStoreException("该服务器混合材料版本在当前编辑器中只读；添加材料会丢失原始块结构。");
            }

            var materials = new List<LocalNoteMaterial>(note.Materials);
            foreach (var input in inputs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                materials.Add(await AddMaterialLockedAsync(input, cancellationToken));
            }

            var updated = note with
            {
                UpdatedAt = _clock(),
                Materials = OrderMaterialsForNote(note, note.Markdown, materials).ToList(),
            };
            await WriteNoteLockedAsync(updated, cancellationToken);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LocalNoteDocument> AddMaterialsWithCheckpointAsync(
        Guid noteId,
        IReadOnlyList<LocalNoteMaterialInput> inputs,
        LocalNoteCheckpointReason checkpointReason,
        CancellationToken cancellationToken,
        Guid? expectedCurrentVersionId)
    {
        if (inputs.Count == 0)
        {
            return await LoadAsync(noteId, cancellationToken);
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            RequireLocalPayloadEditable(note);
            if (expectedCurrentVersionId is { } expectedVersionId
                && note.CurrentVersionId != expectedVersionId)
            {
                throw new LocalNoteStoreException("笔记固定版本已变化；手写材料未写入，请重新打开后再编辑。");
            }

            var materials = new List<LocalNoteMaterial>(note.Materials);
            if (note.IsServerSourceReadOnly)
            {
                throw new LocalNoteStoreException("该服务器混合材料版本在当前编辑器中只读；添加材料会丢失原始块结构。");
            }

            foreach (var input in inputs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                materials.Add(await AddMaterialLockedAsync(input, cancellationToken));
            }

            var reason = checkpointReason == LocalNoteCheckpointReason.MaterialAdded
                && inputs.Any(input => input.Kind is LocalNoteMaterialKind.Recording or LocalNoteMaterialKind.RecordingSegment)
                    ? LocalNoteCheckpointReason.RecordingAdded
                    : checkpointReason;
            return await CreateCheckpointLockedAsync(
                note,
                note.Title,
                note.Markdown,
                materials,
                reason,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteDocument> AddHandwritingAsync(
        Guid noteId,
        Stream png,
        string vectorJson,
        string displayName,
        int width,
        int height,
        CancellationToken cancellationToken = default,
        Guid? expectedCurrentVersionId = null,
        Guid? replaceHandwritingMaterialId = null,
        int? insertMarkerAtIndex = null,
        int? markerWidth = null,
        int? markerHeight = null)
    {
        if (string.IsNullOrWhiteSpace(vectorJson))
        {
            throw new ArgumentException("手写源数据不能为空。", nameof(vectorJson));
        }

        if (replaceHandwritingMaterialId is not null
            && insertMarkerAtIndex is not null)
        {
            throw new ArgumentException(
                "手写材料不能同时原位替换并插入正文。",
                nameof(replaceHandwritingMaterialId));
        }

        if ((markerWidth is null) != (markerHeight is null))
        {
            throw new ArgumentException(
                "手写卡片尺寸必须成对提供。",
                nameof(markerWidth));
        }

        NativeNoteBlockSize? markerSize = null;
        if (markerWidth is { } displayWidth
            && markerHeight is { } displayHeight)
        {
            if (!NativeNoteBlockLayout.TryNormalizeMarkerSize(
                    displayWidth,
                    displayHeight,
                    out var normalized))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(markerWidth),
                    "手写显示尺寸超出允许范围。");
            }

            if (displayWidth != width || displayHeight != height)
            {
                throw new ArgumentException(
                    "手写卡片尺寸必须与手写原稿画布尺寸一致。",
                    nameof(markerWidth));
            }

            markerSize = normalized;
        }

        var ink = LocalInkDocumentCodec.Parse(vectorJson);
        if (ink.Width != width || ink.Height != height)
        {
            throw new InvalidDataException("手写源画布尺寸与材料尺寸不一致。");
        }

        var vectorBytes = Encoding.UTF8.GetBytes(vectorJson);
        using var vectorStream = new MemoryStream(vectorBytes, writable: false);
        var inputs = new[]
        {
            new LocalNoteMaterialInput(
                png,
                displayName + ".png",
                LocalNoteMaterialKind.Handwriting,
                "image/png",
                width,
                height),
            new LocalNoteMaterialInput(
                vectorStream,
                displayName + ".ink.json",
                LocalNoteMaterialKind.HandwritingSource,
                "application/vnd.pim.ink+json",
                width,
                height),
        };
        if (replaceHandwritingMaterialId is not null
            || insertMarkerAtIndex is not null)
        {
            return await AddHandwritingAtPositionLockedAsync(
                noteId,
                inputs,
                expectedCurrentVersionId,
                replaceHandwritingMaterialId,
                insertMarkerAtIndex,
                markerSize,
                cancellationToken);
        }

        return await AddMaterialsAsync(noteId, inputs, cancellationToken, expectedCurrentVersionId);
    }

    private async Task<LocalNoteDocument> AddHandwritingAtPositionLockedAsync(
        Guid noteId,
        IReadOnlyList<LocalNoteMaterialInput> inputs,
        Guid? expectedCurrentVersionId,
        Guid? replaceHandwritingMaterialId,
        int? insertMarkerAtIndex,
        NativeNoteBlockSize? markerSize,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            RequireLocalPayloadEditable(note);
            if (expectedCurrentVersionId is { } expectedVersionId
                && note.CurrentVersionId != expectedVersionId)
            {
                throw new LocalNoteStoreException(
                    "笔记固定版本已变化；手写材料未写入，请重新打开后再编辑。");
            }

            if (note.IsServerSourceReadOnly)
            {
                throw new LocalNoteStoreException(
                    "该服务器混合材料版本在当前编辑器中只读；不能写入正文手写。");
            }

            var version = await LoadVersionLockedAsync(
                noteId,
                note.CurrentVersionId,
                cancellationToken);
            var currentMaterials = ResolveVersionMaterials(note, version);
            LocalNoteMaterial? replacedPreview = null;
            if (replaceHandwritingMaterialId is { } replaceId)
            {
                replacedPreview = currentMaterials.FirstOrDefault(
                    material => material.MaterialId == replaceId)
                    ?? throw new LocalNoteStoreException(
                        "所选手写预览不在当前固定版本中。");
                if (replacedPreview.Kind != LocalNoteMaterialKind.Handwriting)
                {
                    throw new LocalNoteStoreException(
                        "原位编辑只接受当前固定版本中的手写预览。");
                }

                if (!NativeNoteDocumentLayout
                        .ReferencedMaterialIds(note.Markdown)
                        .Contains(replaceId))
                {
                    throw new LocalNoteStoreException(
                        "所选手写未定位到当前正文；已拒绝原位替换。");
                }

                try
                {
                    _ = LocalInkMaterialPairing.ResolveSource(
                        replaceId,
                        currentMaterials);
                }
                catch (InvalidDataException ex)
                {
                    throw new LocalNoteStoreException(
                        "所选手写预览缺少唯一配对的笔迹源，已拒绝原位替换。",
                        ex);
                }
            }
            else
            {
                if (insertMarkerAtIndex is not { } insertion
                    || insertion < 0
                    || insertion > note.Markdown.Length)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(insertMarkerAtIndex),
                        "手写插入位置不在当前正文范围内。");
                }
            }

            var newPreview = await AddMaterialLockedAsync(
                inputs[0],
                cancellationToken);
            var newSource = await AddMaterialLockedAsync(
                inputs[1],
                cancellationToken);

            string markdown;
            IReadOnlyList<LocalNoteMaterial> candidateMaterials;
            if (replacedPreview is not null)
            {
                var oldSource = LocalInkMaterialPairing.ResolveSource(
                    replacedPreview.MaterialId,
                    currentMaterials);
                var insertIndex = -1;
                for (var index = 0; index < currentMaterials.Length; index++)
                {
                    if (currentMaterials[index].MaterialId
                        == replacedPreview.MaterialId)
                    {
                        insertIndex = index;
                        break;
                    }
                }

                var materials = currentMaterials
                    .Where(material => material.MaterialId
                        != replacedPreview.MaterialId
                        && material.MaterialId != oldSource.MaterialId)
                    .ToList();
                insertIndex = Math.Clamp(insertIndex, 0, materials.Count);
                materials.Insert(insertIndex, newPreview);
                materials.Insert(insertIndex + 1, newSource);
                candidateMaterials = materials;
                markdown = NativeNoteDocumentLayout.ReplaceMarker(
                    note.Markdown,
                    replacedPreview.MaterialId,
                    newPreview.MaterialId);
                if (markerSize is { } size)
                {
                    markdown = NativeNoteDocumentLayout.SetMarkerSize(
                        markdown,
                        newPreview.MaterialId,
                        size.Width,
                        size.Height);
                }
            }
            else
            {
                candidateMaterials = currentMaterials
                    .Concat([newPreview, newSource])
                    .ToArray();
                var insertion = NativeNoteDocumentLayout.InsertMarkers(
                    note.Markdown,
                    insertMarkerAtIndex!.Value,
                    candidateMaterials,
                    [newPreview.MaterialId]);
                markdown = markerSize is { } size
                    ? NativeNoteDocumentLayout.SetMarkerSize(
                        insertion.Markdown,
                        newPreview.MaterialId,
                        size.Width,
                        size.Height)
                    : insertion.Markdown;
            }

            var orderedMaterials = OrderMaterialsForNote(
                note,
                markdown,
                candidateMaterials);
            return await CreateCheckpointLockedAsync(
                note,
                note.Title,
                markdown,
                orderedMaterials,
                LocalNoteCheckpointReason.MaterialAdded,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Replaces the current handwriting pair with a new authored canvas size.
    /// The preview PNG, ink source JSON, material dimensions and body marker
    /// are written into one new fixed version; older versions stay immutable.
    /// </summary>
    public async Task<LocalNoteDocument> ResizeHandwritingAsync(
        Guid noteId,
        Guid previewMaterialId,
        Stream png,
        string vectorJson,
        int width,
        int height,
        CancellationToken cancellationToken = default,
        Guid? expectedCurrentVersionId = null,
        int? markerWidth = null,
        int? markerHeight = null,
        bool allowRestoringAuthoredSize = false)
    {
        if (string.IsNullOrWhiteSpace(vectorJson))
        {
            throw new ArgumentException("手写源数据不能为空。", nameof(vectorJson));
        }

        if (!NativeNoteBlockLayout.TryNormalizeMarkerSize(
                width,
                height,
                out _))
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                "手写块尺寸超出允许范围。");
        }

        var displayWidth = markerWidth ?? width;
        var displayHeight = markerHeight ?? height;
        if (!NativeNoteBlockLayout.TryNormalizeMarkerSize(
                displayWidth,
                displayHeight,
                out _))
        {
            throw new ArgumentOutOfRangeException(
                nameof(markerWidth),
                "手写块显示尺寸超出允许范围。");
        }

        var ink = LocalInkDocumentCodec.Parse(vectorJson);
        if (ink.Width != width || ink.Height != height)
        {
            throw new InvalidDataException("手写源画布尺寸与目标尺寸不一致。");
        }

        var vectorBytes = Encoding.UTF8.GetBytes(vectorJson);
        using var vectorStream = new MemoryStream(vectorBytes, writable: false);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            RequireLocalPayloadEditable(note);
            if (expectedCurrentVersionId is { } expectedVersionId
                && note.CurrentVersionId != expectedVersionId)
            {
                throw new LocalNoteStoreException(
                    "笔记固定版本已变化；手写尺寸未保存，请重新打开后再调整。");
            }

            if (note.IsServerSourceReadOnly)
            {
                throw new LocalNoteStoreException(
                    "该服务器混合材料版本在当前编辑器中只读；不能修改手写尺寸。");
            }

            var version = await LoadVersionLockedAsync(
                noteId,
                note.CurrentVersionId,
                cancellationToken);
            var materials = ResolveVersionMaterials(note, version);
            var preview = materials.FirstOrDefault(
                material => material.MaterialId == previewMaterialId)
                ?? throw new LocalNoteStoreException(
                    "所选手写预览不在当前固定版本中。");
            if (preview.Kind != LocalNoteMaterialKind.Handwriting)
            {
                throw new LocalNoteStoreException(
                    "尺寸调整只接受当前固定版本中的手写预览。");
            }

            if (!NativeNoteDocumentLayout
                    .ReferencedMaterialIds(note.Markdown)
                    .Contains(previewMaterialId))
            {
                throw new LocalNoteStoreException(
                    "所选手写未定位到当前正文；已拒绝修改尺寸。");
            }

            LocalNoteMaterial source;
            try
            {
                source = LocalInkMaterialPairing.ResolveSource(
                    previewMaterialId,
                    materials);
            }
            catch (InvalidDataException ex)
            {
                throw new LocalNoteStoreException(
                    "所选手写预览缺少唯一配对的笔迹源，已拒绝调整尺寸。",
                    ex);
            }

            if (!allowRestoringAuthoredSize)
            {
                var minimum = NativeNoteBlockLayout.MinimumContentSize(ink.Strokes);
                if ((width < source.Width && width < minimum.Width)
                    || (height < source.Height && height < minimum.Height))
                {
                    throw new LocalNoteStoreException(
                        "缩小后的手写卡片会裁切既有笔迹、完整线宽或留白。");
                }
            }

            var newPreview = await AddMaterialLockedAsync(
                new LocalNoteMaterialInput(
                    png,
                    preview.DisplayName,
                    LocalNoteMaterialKind.Handwriting,
                    "image/png",
                    width,
                    height),
                cancellationToken);
            var newSource = await AddMaterialLockedAsync(
                new LocalNoteMaterialInput(
                    vectorStream,
                    source.DisplayName,
                    LocalNoteMaterialKind.HandwritingSource,
                    "application/vnd.pim.ink+json",
                    width,
                    height),
                cancellationToken);

            var replacedMaterials = materials
                .Select(material => material.MaterialId == previewMaterialId
                    ? newPreview
                    : material.MaterialId == source.MaterialId
                        ? newSource
                        : material)
                .ToArray();
            var markdown = NativeNoteDocumentLayout.SetMarkerSize(
                NativeNoteDocumentLayout.ReplaceMarker(
                    note.Markdown,
                    previewMaterialId,
                    newPreview.MaterialId),
                newPreview.MaterialId,
                displayWidth,
                displayHeight);
            var orderedMaterials = OrderMaterialsForNote(
                note,
                markdown,
                replacedMaterials);
            return await CreateCheckpointLockedAsync(
                note,
                note.Title,
                markdown,
                orderedMaterials,
                LocalNoteCheckpointReason.ManualSave,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteDocument> RemoveHandwritingAsync(
        Guid noteId,
        Guid previewMaterialId,
        CancellationToken cancellationToken = default,
        Guid? expectedCurrentVersionId = null)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            if (expectedCurrentVersionId is { } expectedVersionId
                && note.CurrentVersionId != expectedVersionId)
            {
                throw new LocalNoteStoreException("笔记固定版本已变化；手写材料未删除，请重新打开后再编辑。");
            }

            if (note.IsServerSourceReadOnly)
            {
                throw new LocalNoteStoreException("该服务器混合材料版本在当前编辑器中只读；不能删除手写材料。");
            }

            var version = await LoadVersionLockedAsync(noteId, note.CurrentVersionId, cancellationToken);
            var materials = ResolveVersionMaterials(note, version);
            var preview = materials.FirstOrDefault(material => material.MaterialId == previewMaterialId)
                ?? throw new LocalNoteStoreException("所选手写预览不在当前固定版本中。");
            if (preview.Kind != LocalNoteMaterialKind.Handwriting)
            {
                throw new LocalNoteStoreException("只能删除当前固定版本中的手写预览及其笔迹源。");
            }

            LocalNoteMaterial source;
            try
            {
                source = LocalInkMaterialPairing.ResolveSource(previewMaterialId, materials);
            }
            catch (InvalidDataException ex)
            {
                throw new LocalNoteStoreException("所选手写预览缺少唯一配对的笔迹源，已拒绝删除。", ex);
            }

            var remaining = materials
                .Where(material => material.MaterialId != preview.MaterialId
                    && material.MaterialId != source.MaterialId)
                .ToArray();
            return await CreateCheckpointLockedAsync(
                note,
                note.Title,
                note.Markdown,
                remaining,
                LocalNoteCheckpointReason.ManualSave,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteVersion> LoadVersionAsync(
        Guid noteId,
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await LoadVersionLockedAsync(noteId, versionId, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteDocument> RestoreVersionAsync(
        Guid noteId,
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            RequireLocalPayloadEditable(note);
            var source = await LoadVersionLockedAsync(noteId, versionId, cancellationToken);
            var restoredMaterials = ResolveVersionMaterials(note, source);
            if (source.ServerSource is not null)
            {
                // Restoring a read-only server-backed note copies the saved
                // source rather than creating a new editable projection.
                var orderedMaterials = NativeNoteDocumentLayout.OrderServerSourceMaterials(
                    source.ServerSource,
                    restoredMaterials);
                var restored = note with
                {
                    UpdatedAt = _clock(),
                    CurrentVersionId = source.VersionId,
                    Title = source.Title,
                    Markdown = source.Markdown,
                    Materials = orderedMaterials.ToList(),
                    ServerSource = source.ServerSource,
                };
                await WriteNoteLockedAsync(restored, cancellationToken);
                return restored;
            }

            return await CreateCheckpointLockedAsync(
                note,
                NormalizeTitle(source.Title),
                source.Markdown,
                restoredMaterials,
                LocalNoteCheckpointReason.ManualSave,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<LocalNoteVersion>> ListVersionsAsync(
        Guid noteId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureSafeIdentifier(noteId);
            await RecoverCurrentVersionLockedAsync(noteId, cancellationToken);
            var versionDirectory = VersionDirectoryLocked(noteId);
            if (!Directory.Exists(versionDirectory))
            {
                return [];
            }

            var versions = new List<LocalNoteVersion>();
            foreach (var path in Directory.EnumerateFiles(versionDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var version = await ReadJsonAsync<LocalNoteVersion>(path, cancellationToken);
                    if (version.NoteId != noteId
                        || version.SchemaVersion != SchemaVersion
                        || version.VersionId == Guid.Empty
                        || !string.Equals(
                            Path.GetFileNameWithoutExtension(path),
                            version.VersionId.ToString("N"),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    versions.Add(version);
                }
                catch (Exception ex) when (ex is IOException or JsonException or LocalNoteStoreException)
                {
                }
            }

            return versions.OrderByDescending(version => version.CreatedAt).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteMaterialFile> ResolveMaterialFileAsync(
        Guid noteId,
        Guid materialId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            if (note.PayloadState == LocalNotePayloadState.Cleaned)
            {
                throw new LocalNoteStoreException(
                    "该笔记的本机材料副本已清理；请先从服务器目录恢复副本后再读取材料。");
            }
            var material = note.Materials.SingleOrDefault(item => item.MaterialId == materialId)
                ?? throw new LocalNoteStoreException("笔记材料不存在。");
            var path = Path.GetFullPath(Path.Combine(_root, material.RelativePath));
            EnsureUnderRootLocked(path);
            if (!File.Exists(path))
            {
                throw new LocalNoteStoreException($"笔记材料文件缺失：{material.DisplayName}");
            }

            return new LocalNoteMaterialFile(material, path);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<LocalNoteMaterialFile>> ResolveVersionMaterialsAsync(
        Guid noteId,
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            var version = await LoadVersionLockedAsync(noteId, versionId, cancellationToken);
            return await ResolveVersionMaterialsLockedAsync(note, version, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteMaterialProcessingScope> AcquireVersionMaterialProcessingAsync(
        Guid noteId,
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            var version = await LoadVersionLockedAsync(noteId, versionId, cancellationToken);
            var materials = await ResolveVersionMaterialsLockedAsync(
                note,
                version,
                cancellationToken);
            var leases = new List<IDisposable>(materials.Count);
            try
            {
                foreach (var material in materials)
                {
                    leases.Add(AcquireMaterialUsage(
                        material.Material,
                        LocalNoteMaterialUsageKind.Processing,
                        "固定版本材料处理占用"));
                }

                return new LocalNoteMaterialProcessingScope(note, version, materials, leases);
            }
            catch
            {
                for (var index = leases.Count - 1; index >= 0; index--)
                {
                    leases[index].Dispose();
                }

                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<LocalNoteMaterialFile>> ResolveVersionMaterialsLockedAsync(
        LocalNoteDocument note,
        LocalNoteVersion version,
        CancellationToken cancellationToken)
    {
        if (version.PayloadState == LocalNotePayloadState.Cleaned
            || note.PayloadState == LocalNotePayloadState.Cleaned
            && note.CurrentVersionId == version.VersionId)
        {
            throw new LocalNoteStoreException(
                "该固定版本的本机材料副本已清理；请先从服务器目录恢复后再读取材料。");
        }

        var versionMaterials = ResolveVersionMaterials(note, version);
        if (version.ServerSource is { } serverSource)
        {
            if (note.CurrentVersionId == version.VersionId)
            {
                ServerNoteSourceIntegrity.RequireCurrentSnapshot(note, version);
            }

            ServerNoteSourceIntegrity.Validate(
                serverSource,
                version.Title,
                version.Markdown,
                versionMaterials);
        }

        var result = new List<LocalNoteMaterialFile>();
        foreach (var material in versionMaterials)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(Path.Combine(_root, material.RelativePath));
            EnsureUnderRootLocked(path);
            if (!File.Exists(path))
            {
                throw new LocalNoteStoreException($"固定版本材料文件缺失：{material.DisplayName}");
            }

            result.Add(new LocalNoteMaterialFile(material, path));
        }

        return result;
    }

    public async Task<LocalNoteCloudBinding?> LoadCloudBindingAsync(
        Guid noteId,
        string serverUrl,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureSafeIdentifier(noteId);
            var bindings = await ReadCloudBindingsLockedAsync(cancellationToken);
            return bindings.SingleOrDefault(binding =>
                binding.NoteId == noteId
                && string.Equals(binding.ServerUrl, serverUrl, StringComparison.Ordinal)
                && string.Equals(binding.AccountId, accountId, StringComparison.Ordinal));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<LocalNoteCloudBinding>> ListCloudBindingsAsync(
        string serverUrl,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            throw new ArgumentException("服务器地址不能为空。", nameof(serverUrl));
        }
        if (string.IsNullOrWhiteSpace(accountId))
        {
            throw new ArgumentException("账号标识不能为空。", nameof(accountId));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var bindings = await ReadCloudBindingsLockedAsync(cancellationToken);
            return bindings
                .Where(binding =>
                    string.Equals(binding.ServerUrl, serverUrl, StringComparison.Ordinal)
                    && string.Equals(binding.AccountId, accountId, StringComparison.Ordinal))
                .OrderBy(binding => binding.NoteId)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveCloudBindingAsync(
        LocalNoteCloudBinding binding,
        CancellationToken cancellationToken = default)
    {
        ValidateCloudBinding(binding);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var bindings = await ReadCloudBindingsLockedAsync(cancellationToken);
            bindings.RemoveAll(item =>
                item.NoteId == binding.NoteId
                && string.Equals(item.ServerUrl, binding.ServerUrl, StringComparison.Ordinal)
                && string.Equals(item.AccountId, binding.AccountId, StringComparison.Ordinal));
            bindings.Add(binding);
            await AtomicWriteJsonAsync(
                CloudBindingsPathLocked(),
                bindings.OrderBy(item => item.NoteId)
                    .ThenBy(item => item.ServerUrl, StringComparer.Ordinal)
                    .ThenBy(item => item.AccountId, StringComparer.Ordinal)
                    .ToArray(),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<LocalNoteAutomaticUploadAuthorization?> LoadAutomaticUploadAuthorizationAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var path = AutomaticUploadAuthorizationPathLocked();
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                var authorization = await ReadJsonAsync<LocalNoteAutomaticUploadAuthorization>(
                    path,
                    cancellationToken);
                if (authorization is null)
                {
                    throw new JsonException("自动上传授权文件为空。");
                }

                ValidateAutomaticUploadAuthorization(authorization);
                return authorization;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or JsonException or LocalNoteStoreException)
            {
                throw new LocalNoteStoreException("本机自动上传授权数据损坏；没有静默覆盖。", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task SaveAutomaticUploadAuthorizationAsync(
        LocalNoteAutomaticUploadAuthorization authorization,
        CancellationToken cancellationToken = default)
    {
        ValidateAutomaticUploadAuthorization(authorization);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            await AtomicWriteJsonAsync(
                AutomaticUploadAuthorizationPathLocked(),
                authorization,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<LocalNoteAutomaticUploadTask> AddAutomaticUploadTaskAsync(
        LocalNoteAutomaticUploadTask task,
        CancellationToken cancellationToken = default)
    {
        ValidateAutomaticUploadTask(task);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var tasks = await ReadAutomaticUploadTasksLockedAsync(cancellationToken);
            var existing = tasks.SingleOrDefault(item =>
                item.ServerUrl == task.ServerUrl
                && item.AccountId == task.AccountId
                && item.NoteId == task.NoteId
                && item.VersionId == task.VersionId);
            if (existing is not null)
            {
                return existing;
            }
            if (tasks.Any(item => item.TaskId == task.TaskId))
            {
                throw new LocalNoteStoreException("自动上传任务标识已被其他任务占用。");
            }

            tasks.Add(task);
            await WriteAutomaticUploadTasksLockedAsync(tasks, cancellationToken);
            return task;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<IReadOnlyList<LocalNoteAutomaticUploadTask>> ListAutomaticUploadTasksAsync(
        string serverUrl,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var tasks = await ReadAutomaticUploadTasksLockedAsync(cancellationToken);
            return tasks
                .Where(task => task.ServerUrl == serverUrl && task.AccountId == accountId)
                .OrderBy(task => task.CreatedAt)
                .ThenBy(task => task.TaskId)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<bool> SaveAutomaticUploadTaskIfUnchangedAsync(
        LocalNoteAutomaticUploadTask task,
        LocalNoteAutomaticUploadTask expected,
        CancellationToken cancellationToken = default)
    {
        ValidateAutomaticUploadTask(task);
        if (task.TaskId != expected.TaskId
            || task.NoteId != expected.NoteId
            || task.VersionId != expected.VersionId
            || task.ServerUrl != expected.ServerUrl
            || task.AccountId != expected.AccountId)
        {
            throw new LocalNoteStoreException("自动上传任务身份不能在状态更新中变化。");
        }
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var tasks = await ReadAutomaticUploadTasksLockedAsync(cancellationToken);
            var index = tasks.FindIndex(item => item.TaskId == expected.TaskId);
            if (index < 0 || tasks[index].UpdatedAt != expected.UpdatedAt
                || tasks[index].Phase != expected.Phase
                || tasks[index].VersionId != expected.VersionId)
            {
                return false;
            }

            tasks[index] = task;
            await WriteAutomaticUploadTasksLockedAsync(tasks, cancellationToken);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task RemoveAutomaticUploadTaskAsync(
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var tasks = await ReadAutomaticUploadTasksLockedAsync(cancellationToken);
            if (tasks.RemoveAll(task => task.TaskId == taskId) == 0)
            {
                return;
            }

            await WriteAutomaticUploadTasksLockedAsync(tasks, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task RemoveAutomaticUploadTasksForVersionAsync(
        Guid noteId,
        Guid versionId,
        string serverUrl,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var tasks = await ReadAutomaticUploadTasksLockedAsync(cancellationToken);
            if (tasks.RemoveAll(task => task.NoteId == noteId && task.VersionId == versionId
                && task.ServerUrl == serverUrl && task.AccountId == accountId) == 0)
            {
                return;
            }

            await WriteAutomaticUploadTasksLockedAsync(tasks, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Replaces a binding only when the stored row still belongs to the same
    /// upload attempt. A late failure from an old attempt can never overwrite a
    /// newer attempt for the same note/account/server.
    /// </summary>
    internal Task<bool> SaveCloudBindingIfAttemptAsync(
        LocalNoteCloudBinding binding,
        Guid attemptId,
        CancellationToken cancellationToken = default)
    {
        if (attemptId == Guid.Empty)
        {
            throw new ArgumentException("上传尝试标识不能为空。", nameof(attemptId));
        }
        return UpdateCloudBindingAsync(binding, row => row?.UploadAttemptId == attemptId
            && row.LastVersionId == binding.LastVersionId, cancellationToken);
    }

    internal Task<bool> SaveCloudBindingIfUnchangedAsync(LocalNoteCloudBinding binding,
        LocalNoteCloudBinding? expected, CancellationToken cancellationToken)
        => UpdateCloudBindingAsync(binding, row => row is null ? expected is null
            : expected is not null && row.LastVersionId == expected.LastVersionId
                && row.UploadAttemptId == expected.UploadAttemptId && row.UploadTaskId == expected.UploadTaskId
                && row.UpdatedAt == expected.UpdatedAt && row.Phase == expected.Phase, cancellationToken);

    private async Task<bool> UpdateCloudBindingAsync(LocalNoteCloudBinding binding,
        Func<LocalNoteCloudBinding?, bool> accepts, CancellationToken cancellationToken)
    {
        ValidateCloudBinding(binding);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var bindings = await ReadCloudBindingsLockedAsync(cancellationToken);
            var index = bindings.FindIndex(item =>
                item.NoteId == binding.NoteId
                && string.Equals(item.ServerUrl, binding.ServerUrl, StringComparison.Ordinal)
                && string.Equals(item.AccountId, binding.AccountId, StringComparison.Ordinal));
            if (!accepts(index < 0 ? null : bindings[index]))
            {
                return false;
            }

            if (index < 0) bindings.Add(binding);
            else bindings[index] = binding;
            await AtomicWriteJsonAsync(
                CloudBindingsPathLocked(),
                bindings.OrderBy(item => item.NoteId)
                    .ThenBy(item => item.ServerUrl, StringComparer.Ordinal)
                    .ThenBy(item => item.AccountId, StringComparer.Ordinal)
                    .ToArray(),
                cancellationToken);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task RemoveCloudBindingAsync(
        LocalNoteCloudBinding expected,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var bindings = await ReadCloudBindingsLockedAsync(cancellationToken);
            var removed = bindings.RemoveAll(item =>
                item.NoteId == expected.NoteId
                && string.Equals(item.ServerUrl, expected.ServerUrl, StringComparison.Ordinal)
                && string.Equals(item.AccountId, expected.AccountId, StringComparison.Ordinal)
                && item.LastVersionId == expected.LastVersionId
                && item.UpdatedAt == expected.UpdatedAt);
            if (removed == 0)
            {
                return;
            }

            await AtomicWriteJsonAsync(
                CloudBindingsPathLocked(),
                bindings.OrderBy(item => item.NoteId)
                    .ThenBy(item => item.ServerUrl, StringComparer.Ordinal)
                    .ThenBy(item => item.AccountId, StringComparer.Ordinal)
                    .ToArray(),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalNoteBundleExport> ExportAsync(
        Guid noteId,
        Guid? versionId,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("导出路径不能为空。", nameof(outputPath));
        }

        await _gate.WaitAsync(cancellationToken);
        string? temporaryPath = null;
        try
        {
            var note = await LoadNoteLockedAsync(noteId, cancellationToken);
            var selectedVersionId = versionId ?? note.CurrentVersionId;
            var version = await LoadVersionLockedAsync(noteId, selectedVersionId, cancellationToken);
            var selectedMaterials = ResolveVersionMaterials(note, version);
            if (version.ServerSource is { } serverSource)
            {
                if (note.CurrentVersionId == selectedVersionId)
                {
                    ServerNoteSourceIntegrity.RequireCurrentSnapshot(note, version);
                }

                ServerNoteSourceIntegrity.Validate(
                    serverSource,
                    version.Title,
                    version.Markdown,
                    selectedMaterials);
            }

            var fullOutputPath = Path.GetFullPath(outputPath);
            var outputDirectory = Path.GetDirectoryName(fullOutputPath)
                ?? throw new ArgumentException("导出路径缺少目录。", nameof(outputPath));
            Directory.CreateDirectory(outputDirectory);
            temporaryPath = fullOutputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using var exportLeases = new CleanupLeaseSet();
            foreach (var material in selectedMaterials
                         .GroupBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
                         .Select(group => group.First()))
            {
                exportLeases.Add(AcquireMaterialUsage(
                    material,
                    LocalNoteMaterialUsageKind.Export,
                    "导出占用"));
            }

            if (BeforeExportMaterialCopyAsyncForTest is { } beforeMaterialCopy)
            {
                await beforeMaterialCopy().ConfigureAwait(false);
            }

            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var archiveMaterials = selectedMaterials
                .Select(material => new ExportMaterial(
                    material.MaterialId,
                    material.Kind,
                    material.DisplayName,
                    material.ContentSha256,
                    material.MediaType,
                    material.Length,
                    material.DurationMilliseconds,
                    material.Width,
                    material.Height,
                    material.RecordingId,
                    material.RecordingSegment,
                    material.RecordingChunkIndex,
                    material.RecordingSamples,
                    UniqueMaterialEntryName(material, usedNames)))
                .ToArray();
            var manifest = new ExportManifest(
                4,
                note.NoteId,
                version.VersionId,
                note.CreatedAt,
                version.CreatedAt,
                version.Reason,
                version.Title,
                version.DocumentSha256,
                archiveMaterials);

            await using (var file = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
                await WriteZipTextAsync(archive, "note.md", version.Markdown, cancellationToken);
                await WriteZipJsonAsync(archive, "version.json", version, cancellationToken);
                await WriteZipJsonAsync(archive, "bundle-manifest.json", manifest, cancellationToken);
                await WriteZipTextAsync(
                    archive,
                    "README.txt",
                    "PIM 笔记导出包\r\n\r\nnote.md 是正文，version.json 是固定版本，materials/ 保存该版本引用的原始材料。\r\n所有材料均以 SHA-256 内容寻址；bundle-manifest.json 记录文件摘要与对应关系。\r\n",
                    cancellationToken);

                var exportMaterialsById = selectedMaterials.ToDictionary(material => material.MaterialId);
                foreach (var archiveMaterial in archiveMaterials)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var material = exportMaterialsById[archiveMaterial.MaterialId];
                    var sourcePath = Path.GetFullPath(Path.Combine(_root, material.RelativePath));
                    EnsureUnderRootLocked(sourcePath);
                    if (!File.Exists(sourcePath))
                    {
                        throw new LocalNoteStoreException($"导出失败，材料文件缺失：{material.DisplayName}");
                    }

                    var actualSha = await ComputeSha256Async(sourcePath, cancellationToken);
                    if (!string.Equals(actualSha, material.ContentSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new LocalNoteStoreException($"导出失败，材料摘要不一致：{material.DisplayName}");
                    }

                    var entry = archive.CreateEntry(archiveMaterial.ArchivePath!, CompressionLevel.Optimal);
                    await using var target = entry.Open();
                    await using var source = new FileStream(
                        sourcePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        64 * 1024,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await source.CopyToAsync(target, cancellationToken);
                }
            }

            var length = new FileInfo(temporaryPath).Length;
            var archiveSha = await ComputeSha256Async(temporaryPath, cancellationToken);
            File.Move(temporaryPath, fullOutputPath, overwrite: true);
            temporaryPath = null;
            return new LocalNoteBundleExport(
                note.NoteId,
                version.VersionId,
                fullOutputPath,
                archiveSha,
                length,
                selectedMaterials);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            throw new LocalNoteStoreException("导出笔记包失败。", ex);
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                }
            }

            _gate.Release();
        }
    }

    public async Task<LocalNotePackageImport> ImportAsync(
        string packagePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(packagePath))
        {
            throw new ArgumentException("笔记包路径不能为空。", nameof(packagePath));
        }

        await _gate.WaitAsync(cancellationToken);
        var importedTemporaryFiles = new List<string>();
        var importedTargetFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Guid? importingNoteId = null;
        var importCommitted = false;
        try
        {
            EnsureDirectoriesLocked();
            var fullPackagePath = Path.GetFullPath(packagePath);
            if (!File.Exists(fullPackagePath))
            {
                throw new LocalNoteStoreException("笔记包不存在。");
            }

            var packageLength = new FileInfo(fullPackagePath).Length;
            var packageSha = await ComputeSha256Async(fullPackagePath, cancellationToken);
            await using var package = new FileStream(
                fullPackagePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: false);
            ValidateArchiveEntries(archive);

            long totalUncompressedBytes = 0;
            var versionResult = await ReadRequiredZipJsonAsync<LocalNoteVersion>(
                archive,
                "version.json",
                _importLimits.MaxMetadataEntryBytes,
                _importLimits.MaxTotalUncompressedBytes - totalUncompressedBytes,
                cancellationToken);
            var version = versionResult.Value;
            totalUncompressedBytes = checked(totalUncompressedBytes + versionResult.Length);
            var manifestResult = await ReadRequiredZipJsonAsync<ExportManifest>(
                archive,
                "bundle-manifest.json",
                _importLimits.MaxMetadataEntryBytes,
                _importLimits.MaxTotalUncompressedBytes - totalUncompressedBytes,
                cancellationToken);
            var manifest = manifestResult.Value;
            totalUncompressedBytes = checked(totalUncompressedBytes + manifestResult.Length);
            var markdownResult = await ReadRequiredZipTextAsync(
                archive,
                "note.md",
                _importLimits.MaxDocumentEntryBytes,
                _importLimits.MaxTotalUncompressedBytes - totalUncompressedBytes,
                cancellationToken);
            var noteMarkdown = markdownResult.Value;
            totalUncompressedBytes = checked(totalUncompressedBytes + markdownResult.Length);
            ValidateImportedPackage(version, manifest, noteMarkdown);

            var importedMaterials = new List<LocalNoteMaterial>(manifest.Materials.Count);
            foreach (var materialId in version.MaterialIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var manifestMaterial = manifest.Materials.SingleOrDefault(
                    material => material.MaterialId == materialId)
                    ?? throw new LocalNoteStoreException($"笔记包缺少材料清单：{materialId:N}");
                var entry = ResolveMaterialEntry(archive, manifestMaterial);
                var temporaryPath = Path.Combine(
                    TemporaryRootLocked(),
                    Guid.NewGuid().ToString("N") + ".import");
                importedTemporaryFiles.Add(temporaryPath);

                var imported = await CopyImportedMaterialAsync(
                    entry,
                    temporaryPath,
                    manifestMaterial.Length,
                    _importLimits.MaxMaterialEntryBytes,
                    _importLimits.MaxTotalUncompressedBytes - totalUncompressedBytes,
                    cancellationToken);
                totalUncompressedBytes = checked(totalUncompressedBytes + imported.Length);
                if (!string.Equals(imported.Sha256, manifestMaterial.ContentSha256, StringComparison.OrdinalIgnoreCase)
                    || imported.Length != manifestMaterial.Length)
                {
                    throw new LocalNoteStoreException($"笔记包材料摘要或长度不一致：{manifestMaterial.DisplayName}");
                }

                var displayName = NormalizeDisplayName(manifestMaterial.DisplayName);
                var extension = ResolveExtension(displayName, manifestMaterial.MediaType);
                var relativePath = MaterialRelativePath(imported.Sha256, extension);
                var targetPath = Path.Combine(_root, relativePath);
                EnsureUnderRootLocked(Path.GetFullPath(targetPath));
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                if (File.Exists(targetPath))
                {
                    var existingSha = await ComputeSha256Async(targetPath, cancellationToken);
                    if (!string.Equals(existingSha, imported.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new LocalNoteStoreException(
                            $"本机内容寻址材料已损坏，已拒绝复用：{manifestMaterial.DisplayName}");
                    }
                }
                else
                {
                    File.Move(temporaryPath, targetPath);
                    importedTemporaryFiles.Remove(temporaryPath);
                    importedTargetFiles.Add(targetPath);
                }

                importedMaterials.Add(new LocalNoteMaterial
                {
                    MaterialId = manifestMaterial.MaterialId,
                    Kind = manifestMaterial.Kind,
                    DisplayName = displayName,
                    ContentSha256 = imported.Sha256,
                    RelativePath = relativePath,
                    MediaType = string.IsNullOrWhiteSpace(manifestMaterial.MediaType)
                        ? InferMediaType(extension)
                        : manifestMaterial.MediaType,
                    Length = imported.Length,
                    AddedAt = _clock(),
                    Width = manifestMaterial.Width,
                    Height = manifestMaterial.Height,
                    DurationMilliseconds = manifestMaterial.DurationMilliseconds,
                    RecordingId = manifestMaterial.RecordingId,
                    RecordingSegment = manifestMaterial.RecordingSegment,
                    RecordingChunkIndex = manifestMaterial.RecordingChunkIndex,
                    RecordingSamples = manifestMaterial.RecordingSamples,
                });
            }

            var now = _clock();
            var noteId = Guid.NewGuid();
            importingNoteId = noteId;
            var versionId = Guid.NewGuid();
            var orderedMaterials = version.ServerSource is { } importSource
                ? NativeNoteDocumentLayout.OrderServerSourceMaterials(
                    importSource,
                    importedMaterials)
                : importedMaterials;
            var note = new LocalNoteDocument
            {
                NoteId = noteId,
                CreatedAt = now,
                UpdatedAt = now,
                CurrentVersionId = versionId,
                Title = NormalizeTitle(version.Title),
                Markdown = version.Markdown ?? string.Empty,
                Materials = orderedMaterials.ToList(),
                ServerSource = version.ServerSource,
            };
            if (note.ServerSource is { } serverSource)
            {
                ServerNoteSourceIntegrity.Validate(serverSource, note.Title, note.Markdown, importedMaterials);
            }

            var importedVersion = CreateVersion(
                note,
                versionId,
                parentVersionId: null,
                now,
                LocalNoteCheckpointReason.ImportedPackage,
                orderedMaterials);
            await CommitVersionAndNoteLockedAsync(
                noteId,
                importedVersion,
                note,
                cancellationToken);
            importCommitted = true;
            return new LocalNotePackageImport(
                noteId,
                versionId,
                version.VersionId,
                note.Title,
                packageSha,
                packageLength,
                importedMaterials);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
        {
            throw new LocalNoteStoreException("导入笔记包失败；原笔记库未切换。", ex);
        }
        finally
        {
            foreach (var temporaryPath in importedTemporaryFiles)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                }
            }

            if (!importCommitted)
            {
                foreach (var targetPath in importedTargetFiles)
                {
                    try
                    {
                        File.Delete(targetPath);
                    }
                    catch
                    {
                    }
                }

                if (importingNoteId is { } noteId)
                {
                    try
                    {
                        var noteDirectory = NoteDirectoryLocked(noteId);
                        if (Directory.Exists(noteDirectory))
                        {
                            Directory.Delete(noteDirectory, recursive: true);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            _gate.Release();
        }
    }

    /// <summary>
    /// Imports already-downloaded schema-v1 server materials as one new local
    /// note. Files are independently rehashed and the note/version JSON is
    /// written only after the caller's account/server fence succeeds.
    /// </summary>
    public async Task<LocalNoteServerImport> ImportServerRestoreAsync(
        LocalNoteServerRestorePackage package,
        Func<Task>? beforeCommit = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (package.SourceNoteId == Guid.Empty
            || package.SourceVersionId == Guid.Empty
            || package.Materials is null
            || package.Materials.Count > _importLimits.MaxArchiveEntries
            || package.Materials.Select(material => material.MaterialId).Distinct().Count()
                != package.Materials.Count)
        {
            throw new LocalNoteStoreException("服务器笔记恢复元数据无效。");
        }

        await _gate.WaitAsync(cancellationToken);
        var importedTemporaryFiles = new List<string>();
        var importedTargetFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Guid? importingNoteId = null;
        var importCommitted = false;
        try
        {
            EnsureDirectoriesLocked();
            var title = NormalizeTitle(package.Title);
            var markdown = package.Markdown ?? string.Empty;
            ServerNoteSourceIntegrity.Validate(
                package.ServerSource,
                title,
                markdown,
                package.Materials.Select(input => new LocalNoteMaterial
                {
                    MaterialId = input.MaterialId,
                    Kind = input.Kind,
                    DisplayName = input.DisplayName,
                    ContentSha256 = input.ContentSha256,
                    RelativePath = string.Empty,
                    MediaType = input.MediaType ?? string.Empty,
                    Length = input.Length,
                    AddedAt = DateTimeOffset.UnixEpoch,
                    Width = input.Width,
                    Height = input.Height,
                    DurationMilliseconds = input.DurationMilliseconds,
                    RecordingId = input.RecordingId,
                    RecordingSegment = input.RecordingSegment,
                    RecordingChunkIndex = input.RecordingChunkIndex,
                    RecordingSamples = input.ExpectedSamples,
                }).ToArray());
            long totalBytes = Encoding.UTF8.GetByteCount(title) + Encoding.UTF8.GetByteCount(markdown);
            var materials = new List<LocalNoteMaterial>(package.Materials.Count);
            foreach (var input in package.Materials)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (input.MaterialId == Guid.Empty
                    || input.Length <= 0
                    || !IsSha256Hex(input.ContentSha256)
                    || string.IsNullOrWhiteSpace(input.SourcePath)
                    || !File.Exists(input.SourcePath))
                {
                    throw new LocalNoteStoreException("服务器笔记恢复材料清单无效。");
                }

                totalBytes = checked(totalBytes + input.Length);
                if (totalBytes > _importLimits.MaxTotalUncompressedBytes)
                {
                    throw new LocalNoteStoreException("服务器笔记恢复总量超过安全上限。");
                }

                var temporaryPath = Path.Combine(
                    TemporaryRootLocked(),
                    Guid.NewGuid().ToString("N") + ".server-import");
                importedTemporaryFiles.Add(temporaryPath);
                var copied = await CopyServerRestoreMaterialAsync(
                    input.SourcePath,
                    temporaryPath,
                    input.Length,
                    _importLimits.MaxMaterialEntryBytes,
                    _importLimits.MaxTotalUncompressedBytes - totalBytes + input.Length,
                    cancellationToken);
                if (copied.Length != input.Length
                    || !string.Equals(
                        copied.Sha256,
                        input.ContentSha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new LocalNoteStoreException(
                        $"服务器笔记恢复材料摘要或长度不一致：{input.DisplayName}");
                }

                var displayName = NormalizeDisplayName(input.DisplayName);
                var extension = ResolveExtension(displayName, input.MediaType);
                var relativePath = MaterialRelativePath(copied.Sha256, extension);
                var targetPath = Path.Combine(_root, relativePath);
                EnsureUnderRootLocked(Path.GetFullPath(targetPath));
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                if (File.Exists(targetPath))
                {
                    var existingSha = await ComputeSha256Async(targetPath, cancellationToken);
                    if (!string.Equals(existingSha, copied.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new LocalNoteStoreException(
                            $"本机内容寻址材料已损坏，已拒绝复用：{displayName}");
                    }
                }
                else
                {
                    File.Move(temporaryPath, targetPath);
                    importedTemporaryFiles.Remove(temporaryPath);
                    importedTargetFiles.Add(targetPath);
                }

                if (input.Kind is LocalNoteMaterialKind.Photo or LocalNoteMaterialKind.Handwriting)
                {
                    await using var image = new FileStream(
                        targetPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        64,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await ServerNoteMaterialBundleBuilder.ValidateImageSignatureAsync(
                        image,
                        targetPath,
                        input.MediaType,
                        cancellationToken);
                }
                else if (input.Kind is LocalNoteMaterialKind.Recording or LocalNoteMaterialKind.RecordingSegment)
                {
                    if (string.Equals(input.MediaType, "audio/wav", StringComparison.OrdinalIgnoreCase))
                    {
                        var samples = await ServerNoteMaterialBundleBuilder.ValidatePcm16WaveAsync(
                            targetPath,
                            cancellationToken);
                        if (input.ExpectedSamples is { } expectedSamples && samples != expectedSamples)
                        {
                            throw new LocalNoteStoreException("服务器录音 WAV 样本数与 manifest 不一致。");
                        }
                    }
                    else if (!string.Equals(
                            input.MediaType,
                            "audio/ogg",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new LocalNoteStoreException("服务器录音分片格式不受支持。");
                    }
                }

                materials.Add(new LocalNoteMaterial
                {
                    MaterialId = input.MaterialId,
                    Kind = input.Kind,
                    DisplayName = displayName,
                    ContentSha256 = copied.Sha256,
                    RelativePath = relativePath,
                    MediaType = string.IsNullOrWhiteSpace(input.MediaType)
                        ? InferMediaType(extension)
                        : input.MediaType,
                    Length = copied.Length,
                    AddedAt = _clock(),
                    Width = input.Width,
                    Height = input.Height,
                    DurationMilliseconds = input.DurationMilliseconds,
                    RecordingId = input.RecordingId,
                    RecordingSegment = input.RecordingSegment,
                    RecordingChunkIndex = input.RecordingChunkIndex,
                    RecordingSamples = input.ExpectedSamples,
                });
            }

            if (beforeCommit is not null)
            {
                await beforeCommit();
            }

            cancellationToken.ThrowIfCancellationRequested();
            var orderedMaterials = NativeNoteDocumentLayout.OrderServerSourceMaterials(
                package.ServerSource,
                materials);
            var now = _clock();
            var noteId = Guid.NewGuid();
            importingNoteId = noteId;
            var versionId = Guid.NewGuid();
            var note = new LocalNoteDocument
            {
                NoteId = noteId,
                CreatedAt = package.CreatedAt ?? now,
                UpdatedAt = package.ContentUpdatedAt,
                CurrentVersionId = versionId,
                Title = title,
                Markdown = markdown,
                Materials = orderedMaterials.ToList(),
                ServerSource = package.ServerSource,
            };
            ServerNoteSourceIntegrity.Validate(package.ServerSource, note.Title, note.Markdown, materials);

            var version = CreateVersion(
                note,
                versionId,
                parentVersionId: null,
                now,
                LocalNoteCheckpointReason.ImportedPackage,
                orderedMaterials);
            await CommitVersionAndNoteLockedAsync(
                noteId,
                version,
                note,
                cancellationToken);
            importCommitted = true;
            return new LocalNoteServerImport(
                noteId,
                versionId,
                package.SourceNoteId,
                package.SourceVersionId,
                title,
                materials);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
        {
            throw new LocalNoteStoreException("恢复服务器笔记失败；本机笔记库未切换。", ex);
        }
        finally
        {
            foreach (var temporaryPath in importedTemporaryFiles)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                }
            }

            if (!importCommitted)
            {
                foreach (var targetPath in importedTargetFiles)
                {
                    try
                    {
                        File.Delete(targetPath);
                    }
                    catch
                    {
                    }
                }

                if (importingNoteId is { } noteId)
                {
                    try
                    {
                        var noteDirectory = NoteDirectoryLocked(noteId);
                        if (Directory.Exists(noteDirectory))
                        {
                            Directory.Delete(noteDirectory, recursive: true);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            _gate.Release();
        }
    }

    private async Task<LocalNoteDocument> CreateCheckpointLockedAsync(
        LocalNoteDocument note,
        string title,
        string markdown,
        IReadOnlyList<LocalNoteMaterial> materials,
        LocalNoteCheckpointReason reason,
        CancellationToken cancellationToken)
    {
        var now = _clock();
        var versionId = Guid.NewGuid();
        // A checkpoint only advances the content edit clock when the editable
        // content actually changes. Finalizing a recording without new text or
        // materials therefore keeps the draft's edit time, while a finish that
        // saves new content advances it. A legacy unknown note stays unknown.
        var contentChanged =
            !string.Equals(note.Title, title, StringComparison.Ordinal)
            || !string.Equals(note.Markdown, markdown, StringComparison.Ordinal)
            || !note.Materials.Select(material => material.MaterialId)
                .SequenceEqual(materials.Select(material => material.MaterialId));
        var updated = note with
        {
            UpdatedAt = contentChanged ? now : note.UpdatedAt,
            CurrentVersionId = versionId,
            Title = title,
            Markdown = markdown,
            Materials = materials.ToList(),
        };
        var version = CreateVersion(
            updated,
            versionId,
            note.CurrentVersionId == Guid.Empty ? null : note.CurrentVersionId,
            now,
            reason,
            materials);
        await CommitVersionAndNoteLockedAsync(
            note.NoteId,
            version,
            updated,
            cancellationToken);
        return updated;
    }

    private LocalNoteVersion CreateVersion(
        LocalNoteDocument note,
        Guid versionId,
        Guid? parentVersionId,
        DateTimeOffset createdAt,
        LocalNoteCheckpointReason reason,
        IReadOnlyList<LocalNoteMaterial> materials) =>
        new()
        {
            NoteId = note.NoteId,
            VersionId = versionId,
            ParentVersionId = parentVersionId,
            ContentUpdatedAt = note.UpdatedAt,
            CreatedAt = createdAt,
            Reason = reason,
            Title = note.Title,
            Markdown = note.Markdown,
            DocumentSha256 = ComputeDocumentSha256(note.Title, note.Markdown),
            MaterialIds = materials.Select(material => material.MaterialId).ToList(),
            Materials = materials.ToArray(),
            ServerSource = note.ServerSource,
        };

    private static LocalNoteMaterial[] ResolveVersionMaterials(
        LocalNoteDocument note,
        LocalNoteVersion version)
    {
        var availableMaterials = version.Materials.Count > 0 ? version.Materials : note.Materials;
        var materialsById = availableMaterials
            .GroupBy(material => material.MaterialId)
            .ToDictionary(group => group.Key, group => group.First());
        return version.MaterialIds
            .Select(materialId => materialsById.TryGetValue(materialId, out var material)
                ? material
                : throw new LocalNoteStoreException($"固定版本引用的材料缺失：{materialId:N}"))
            .ToArray();
    }

    private async Task<LocalNoteMaterial> AddMaterialLockedAsync(
        LocalNoteMaterialInput input,
        CancellationToken cancellationToken)
    {
        if (input.Content is null)
        {
            throw new ArgumentException("材料内容不能为空。", nameof(input));
        }

        if (BeforeMaterialWriteAsyncForTest is { } beforeMaterialWrite)
        {
            await beforeMaterialWrite(input.Kind);
        }

        var displayName = NormalizeDisplayName(input.DisplayName);
        var temporaryPath = Path.Combine(
            TemporaryRootLocked(),
            Guid.NewGuid().ToString("N") + ".part");
        Directory.CreateDirectory(TemporaryRootLocked());

        string sha;
        long length;
        try
        {
            await using (var target = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[64 * 1024];
                length = 0;
                while (true)
                {
                    var read = await input.Content.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }

                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    hash.AppendData(buffer, 0, read);
                    length += read;
                }

                sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }

            if (length == 0)
            {
                throw new LocalNoteStoreException($"材料为空，未保存：{displayName}");
            }

            var extension = ResolveExtension(displayName, input.MediaType);
            var relativePath = MaterialRelativePath(sha, extension);
            var targetPath = Path.Combine(_root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            if (!File.Exists(targetPath))
            {
                File.Move(temporaryPath, targetPath);
                temporaryPath = string.Empty;
            }

            return new LocalNoteMaterial
            {
                MaterialId = Guid.NewGuid(),
                Kind = input.Kind,
                DisplayName = displayName,
                ContentSha256 = sha,
                RelativePath = relativePath,
                MediaType = string.IsNullOrWhiteSpace(input.MediaType)
                    ? InferMediaType(extension)
                    : input.MediaType,
                Length = length,
                AddedAt = _clock(),
                Width = input.Width,
                Height = input.Height,
                DurationMilliseconds = input.DurationMilliseconds,
                RecordingId = input.RecordingId,
                RecordingSegment = input.RecordingSegment,
                RecordingChunkIndex = input.RecordingChunkIndex,
                RecordingSamples = input.RecordingSamples,
            };
        }
        finally
        {
            if (!string.IsNullOrEmpty(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                }
            }
        }
    }

    private async Task<LocalNoteDocument> LoadNoteLockedAsync(
        Guid noteId,
        CancellationToken cancellationToken)
    {
        EnsureSafeIdentifier(noteId);
        var notePath = NotePathLocked(noteId);
        if (!File.Exists(notePath))
        {
            throw new LocalNoteStoreException("笔记不存在。");
        }

        var note = await ReadJsonAsync<LocalNoteDocument>(notePath, cancellationToken);
        if (note.SchemaVersion != SchemaVersion || note.NoteId != noteId)
        {
            throw new LocalNoteStoreException("笔记元数据版本或标识不匹配。");
        }
        if (note.LastCleanup is { } cleanup
            && (cleanup.NoteId != note.NoteId || cleanup.VersionId == Guid.Empty))
        {
            throw new LocalNoteStoreException("笔记本机清理回执与笔记身份不匹配。");
        }

        var versionPath = VersionPathLocked(noteId, note.CurrentVersionId);
        await RecoverCurrentVersionLockedAsync(noteId, cancellationToken);
        if (!File.Exists(versionPath))
        {
            throw new LocalNoteStoreException("笔记当前固定版本缺失，已拒绝静默加载。");
        }

        await LoadVersionLockedAsync(noteId, note.CurrentVersionId, cancellationToken);

        var materials = note.Materials ?? [];
        var orderedMaterials = OrderMaterialsForNote(
            note,
            note.Markdown ?? string.Empty,
            materials)
            .ToList();
        return note with
        {
            Title = note.Title ?? string.Empty,
            Markdown = note.Markdown ?? string.Empty,
            Materials = orderedMaterials,
        };
    }

    private static IReadOnlyList<LocalNoteMaterial> OrderMaterialsForNote(
        LocalNoteDocument note,
        string markdown,
        IReadOnlyList<LocalNoteMaterial> materials)
        => note.ServerSource is { } serverSource
            ? NativeNoteDocumentLayout.OrderServerSourceMaterials(serverSource, materials)
            : NativeNoteDocumentLayout.OrderMaterials(markdown, materials);

    private async Task<List<LocalNoteCloudBinding>> ReadCloudBindingsLockedAsync(
        CancellationToken cancellationToken)
    {
        var path = CloudBindingsPathLocked();
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return await ReadJsonAsync<List<LocalNoteCloudBinding>>(path, cancellationToken) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or LocalNoteStoreException)
        {
            throw new LocalNoteStoreException("本机云端笔记绑定数据损坏；没有静默覆盖。", ex);
        }
    }

    private string CloudBindingsPathLocked()
    {
        var path = Path.Combine(_root, "cloud-bindings.json");
        EnsureUnderRootLocked(path);
        return path;
    }

    private string AutomaticUploadTasksPathLocked()
    {
        var path = Path.Combine(_root, "automatic-upload-queue.json");
        EnsureUnderRootLocked(path);
        return path;
    }

    private string AutomaticUploadAuthorizationPathLocked()
    {
        var path = Path.Combine(_root, "automatic-upload-authorization.json");
        EnsureUnderRootLocked(path);
        return path;
    }

    private async Task<List<LocalNoteAutomaticUploadTask>> ReadAutomaticUploadTasksLockedAsync(
        CancellationToken cancellationToken)
    {
        var path = AutomaticUploadTasksPathLocked();
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return await ReadJsonAsync<List<LocalNoteAutomaticUploadTask>>(path, cancellationToken)
                ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or LocalNoteStoreException)
        {
            throw new LocalNoteStoreException("本机自动上传队列数据损坏；没有静默覆盖。", ex);
        }
    }

    private Task WriteAutomaticUploadTasksLockedAsync(
        IReadOnlyCollection<LocalNoteAutomaticUploadTask> tasks,
        CancellationToken cancellationToken)
        => AtomicWriteJsonAsync(
            AutomaticUploadTasksPathLocked(),
            tasks.OrderBy(task => task.CreatedAt).ThenBy(task => task.TaskId).ToArray(),
            cancellationToken);

    private static void ValidateAutomaticUploadTask(LocalNoteAutomaticUploadTask task)
    {
        if (task.TaskId == Guid.Empty
            || task.NoteId == Guid.Empty
            || task.VersionId == Guid.Empty
            || string.IsNullOrWhiteSpace(task.ServerUrl)
            || string.IsNullOrWhiteSpace(task.AccountId)
            || string.IsNullOrWhiteSpace(task.Phase)
            || task.RetryCount < 0)
        {
            throw new LocalNoteStoreException("本机自动上传任务数据无效。");
        }
    }

    private static void ValidateAutomaticUploadAuthorization(
        LocalNoteAutomaticUploadAuthorization authorization)
    {
        if (string.IsNullOrWhiteSpace(authorization.ServerUrl)
            || string.IsNullOrWhiteSpace(authorization.AccountId)
            || authorization.UpdatedAt == default)
        {
            throw new LocalNoteStoreException("本机自动上传授权数据无效。");
        }
    }

    private static void ValidateCloudBinding(LocalNoteCloudBinding binding)
    {
        if (binding.SchemaVersion != 1
            || binding.NoteId == Guid.Empty
            || binding.LastVersionId == Guid.Empty
            || string.IsNullOrWhiteSpace(binding.ServerUrl)
            || string.IsNullOrWhiteSpace(binding.AccountId)
            || string.IsNullOrWhiteSpace(binding.Phase))
        {
            throw new LocalNoteStoreException("云端笔记绑定数据无效。");
        }
    }

    /// <summary>
    /// Comparison-only fallback for 最近编辑: a readable legacy note without
    /// <c>updatedAt</c> is compared by its trustworthy creation time. The value
    /// is never written back to <c>note.json</c>, the list row's edit state, or
    /// the upload package.
    /// </summary>
    private static DateTimeOffset CompareEditTime(LocalNoteSummary note)
        => note.UpdatedAt ?? note.CreatedAt;

    private static Guid? TryReadNoteIdFromPath(string notePath)
    {
        var folder = Path.GetFileName(Path.GetDirectoryName(notePath));
        return Guid.TryParseExact(folder, "N", out var noteId) && noteId != Guid.Empty
            ? noteId
            : null;
    }

    private static DateTimeOffset TryReadLastWriteTime(string path)
    {
        try
        {
            return new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private async Task WriteNoteLockedAsync(
        LocalNoteDocument note,
        CancellationToken cancellationToken)
    {
        BeforeWriteForTest?.Invoke(LocalNoteStoreWriteStage.Note);
        MetadataWriteFaultForTest?.Invoke("note");
        var directory = NoteDirectoryLocked(note.NoteId);
        Directory.CreateDirectory(directory);
        await AtomicWriteJsonAsync(NotePathLocked(note.NoteId), note, cancellationToken);
    }

    private async Task<LocalNoteVersion> LoadVersionLockedAsync(
        Guid noteId,
        Guid versionId,
        CancellationToken cancellationToken)
    {
        EnsureSafeIdentifier(noteId);
        EnsureSafeIdentifier(versionId);
        var path = VersionPathLocked(noteId, versionId);
        if (!File.Exists(path))
        {
            var pendingPath = PendingVersionPathLocked(noteId, versionId);
            if (File.Exists(pendingPath))
            {
                var notePath = NotePathLocked(noteId);
                if (File.Exists(notePath))
                {
                    var note = await ReadJsonAsync<LocalNoteDocument>(
                        notePath,
                        cancellationToken);
                    if (note.NoteId == noteId
                        && note.CurrentVersionId == versionId)
                    {
                        File.Move(pendingPath, path);
                    }
                }
            }
        }

        if (!File.Exists(path))
        {
            throw new LocalNoteStoreException("固定版本不存在或尚未发布。");
        }

        var version = await ReadJsonAsync<LocalNoteVersion>(path, cancellationToken);
        if (version.NoteId != noteId
            || version.VersionId != versionId
            || version.SchemaVersion != SchemaVersion)
        {
            throw new LocalNoteStoreException("固定版本不属于当前笔记或版本不受支持。");
        }
        if (version.LastCleanup is { } cleanup
            && (cleanup.NoteId != noteId || cleanup.VersionId != versionId))
        {
            throw new LocalNoteStoreException("固定版本本机清理回执与版本身份不匹配。");
        }

        if (!string.Equals(
                version.DocumentSha256,
                ComputeDocumentSha256(version.Title, version.Markdown),
                StringComparison.OrdinalIgnoreCase)
            || version.MaterialIds is null
            || version.MaterialIds.Distinct().Count() != version.MaterialIds.Count
            || version.Materials is null
                || version.ServerSource is not null && version.ServerSource.Blocks is null
                || version.ServerSource is not null && version.ServerSource.Files is null
                || (version.Materials.Count > 0
                && (version.Materials.Select(material => material.MaterialId).Distinct().Count() != version.Materials.Count
                    || version.Materials.Count != version.MaterialIds.Count
                    || !version.MaterialIds.All(id => version.Materials.Any(material => material.MaterialId == id)))))
        {
            throw new LocalNoteStoreException("固定版本正文摘要或材料快照无效。");
        }

        if (version.ServerSource is { } serverSource)
        {
            ServerNoteSourceIntegrity.Validate(
                serverSource,
                version.Title,
                version.Markdown,
                version.Materials);
        }

        return version;
    }

    private async Task WriteVersionLockedAsync(
        Guid noteId,
        LocalNoteVersion version,
        CancellationToken cancellationToken)
    {
        BeforeWriteForTest?.Invoke(LocalNoteStoreWriteStage.Version);
        MetadataWriteFaultForTest?.Invoke("version");
        var directory = VersionDirectoryLocked(noteId);
        Directory.CreateDirectory(directory);
        var versionPath = VersionPathLocked(noteId, version.VersionId);
        await AtomicWriteJsonAsync(
            File.Exists(versionPath)
                ? versionPath
                : PendingVersionPathLocked(noteId, version.VersionId),
            version,
            cancellationToken);
    }

    private async Task CommitVersionAndNoteLockedAsync(
        Guid noteId,
        LocalNoteVersion version,
        LocalNoteDocument note,
        CancellationToken cancellationToken)
    {
        var notePath = NotePathLocked(noteId);
        var previousNoteBytes = File.Exists(notePath)
            ? await File.ReadAllBytesAsync(notePath, cancellationToken)
            : null;
        await WriteVersionLockedAsync(noteId, version, cancellationToken);
        await WriteNoteLockedAsync(note, cancellationToken);
        try
        {
            await PublishVersionLockedAsync(
                noteId,
                version.VersionId,
                cancellationToken);
        }
        catch
        {
            await RestoreNoteAfterFailedPublishLockedAsync(
                notePath,
                previousNoteBytes);
            throw;
        }
    }

    private Task PublishVersionLockedAsync(
        Guid noteId,
        Guid versionId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BeforeWriteForTest?.Invoke(LocalNoteStoreWriteStage.Publish);
        var pendingPath = PendingVersionPathLocked(noteId, versionId);
        var versionPath = VersionPathLocked(noteId, versionId);
        if (File.Exists(pendingPath))
        {
            File.Move(pendingPath, versionPath);
        }
        else if (!File.Exists(versionPath))
        {
            throw new LocalNoteStoreException(
                "固定版本发布文件缺失，已拒绝静默继续。");
        }

        return Task.CompletedTask;
    }

    private static async Task RestoreNoteAfterFailedPublishLockedAsync(
        string notePath,
        byte[]? previousNoteBytes)
    {
        if (previousNoteBytes is null)
        {
            if (File.Exists(notePath))
            {
                File.Delete(notePath);
            }

            return;
        }

        var temporaryPath = notePath + "." + Guid.NewGuid().ToString("N") + ".rollback.tmp";
        try
        {
            await File.WriteAllBytesAsync(
                temporaryPath,
                previousNoteBytes,
                CancellationToken.None);
            File.Move(temporaryPath, notePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private async Task RecoverCurrentVersionLockedAsync(
        Guid noteId,
        CancellationToken cancellationToken)
    {
        var notePath = NotePathLocked(noteId);
        if (!File.Exists(notePath))
        {
            return;
        }

        LocalNoteDocument note;
        try
        {
            note = await ReadJsonAsync<LocalNoteDocument>(
                notePath,
                cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or JsonException or LocalNoteStoreException)
        {
            return;
        }

        if (note.NoteId != noteId)
        {
            return;
        }

        var versionPath = VersionPathLocked(noteId, note.CurrentVersionId);
        var pendingPath = PendingVersionPathLocked(noteId, note.CurrentVersionId);
        if (!File.Exists(versionPath) && File.Exists(pendingPath))
        {
            File.Move(pendingPath, versionPath);
        }
    }

    private async Task AtomicWriteJsonAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, value, _jsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                }
            }
        }
    }

    private async Task<T> ReadJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                16 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await JsonSerializer.DeserializeAsync<T>(stream, _jsonOptions, cancellationToken)
                ?? throw new LocalNoteStoreException($"文件内容为空：{Path.GetFileName(path)}");
        }
        catch (JsonException ex)
        {
            throw new LocalNoteStoreException($"笔记数据损坏：{Path.GetFileName(path)}", ex);
        }
    }

    private async Task<(T Value, long Length)> ReadRequiredZipJsonAsync<T>(
        ZipArchive archive,
        string entryName,
        long entryLimit,
        long remainingPackageBudget,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedZipEntryAsync(
            archive,
            entryName,
            entryLimit,
            remainingPackageBudget,
            cancellationToken);
        var value = JsonSerializer.Deserialize<T>(bytes, _jsonOptions)
            ?? throw new LocalNoteStoreException($"笔记包 {entryName} 内容为空。");
        return (value, bytes.LongLength);
    }

    private async Task<(string Value, long Length)> ReadRequiredZipTextAsync(
        ZipArchive archive,
        string entryName,
        long entryLimit,
        long remainingPackageBudget,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedZipEntryAsync(
            archive,
            entryName,
            entryLimit,
            remainingPackageBudget,
            cancellationToken);
        try
        {
            var value = new UTF8Encoding(
                encoderShouldEmitUTF8Identifier: false,
                throwOnInvalidBytes: true).GetString(bytes);
            return (value, bytes.LongLength);
        }
        catch (DecoderFallbackException ex)
        {
            throw new LocalNoteStoreException($"笔记包 {entryName} 不是有效的 UTF-8 文本。", ex);
        }
    }

    private void ValidateArchiveEntries(ZipArchive archive)
    {
        if (archive.Entries.Count > _importLimits.MaxArchiveEntries)
        {
            throw new LocalNoteStoreException(
                $"笔记包文件项过多：{archive.Entries.Count}，上限 {_importLimits.MaxArchiveEntries}。");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (!IsSafeArchivePath(name))
            {
                throw new LocalNoteStoreException($"笔记包包含无效文件路径：{name}");
            }

            if (!names.Add(name))
            {
                throw new LocalNoteStoreException($"笔记包包含重复文件项：{name}");
            }
        }
    }

    private async Task<byte[]> ReadBoundedZipEntryAsync(
        ZipArchive archive,
        string entryName,
        long entryLimit,
        long remainingPackageBudget,
        CancellationToken cancellationToken)
    {
        var entry = GetRequiredEntry(archive, entryName);
        var maxBytes = Math.Min(entryLimit, remainingPackageBudget);
        if (maxBytes <= 0)
        {
            throw new LocalNoteStoreException("笔记包解压总量超过安全上限。");
        }

        if (entry.Length > maxBytes)
        {
            throw new LocalNoteStoreException($"笔记包文件项超过读取上限：{entryName}");
        }

        await using var stream = entry.Open();
        using var output = new MemoryStream(
            capacity: (int)Math.Clamp(entry.Length, 0, 64 * 1024));
        var buffer = new byte[64 * 1024];
        long length = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            length = checked(length + read);
            if (length > maxBytes)
            {
                throw new LocalNoteStoreException($"笔记包文件项读取超过上限：{entryName}");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static ZipArchiveEntry GetRequiredEntry(ZipArchive archive, string entryName) =>
        archive.Entries.SingleOrDefault(entry =>
            string.Equals(entry.FullName, entryName, StringComparison.Ordinal))
        ?? throw new LocalNoteStoreException($"笔记包缺少 {entryName}。");

    private static ZipArchiveEntry ResolveMaterialEntry(
        ZipArchive archive,
        ExportMaterial material)
    {
        if (!string.IsNullOrWhiteSpace(material.ArchivePath))
        {
            if (material.ArchivePath.StartsWith("materials/", StringComparison.Ordinal)
                && IsSafeArchivePath(material.ArchivePath)
                && archive.Entries.SingleOrDefault(entry =>
                    string.Equals(entry.FullName, material.ArchivePath, StringComparison.Ordinal)) is { } exactEntry)
            {
                return exactEntry;
            }

            throw new LocalNoteStoreException($"笔记包材料路径无效：{material.DisplayName}");
        }

        var hashPrefix = material.ContentSha256[..12];
        var candidates = archive.Entries
            .Where(entry => entry.FullName.StartsWith("materials/", StringComparison.Ordinal)
                && entry.FullName.Contains(hashPrefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return candidates.Length == 1
            ? candidates[0]
            : throw new LocalNoteStoreException($"无法唯一定位笔记包材料：{material.DisplayName}");
    }

    private static async Task<(string Sha256, long Length)> CopyImportedMaterialAsync(
        ZipArchiveEntry entry,
        string temporaryPath,
        long expectedLength,
        long materialEntryLimit,
        long remainingPackageBudget,
        CancellationToken cancellationToken)
    {
        if (expectedLength <= 0)
        {
            throw new LocalNoteStoreException($"笔记包材料长度无效：{entry.FullName}");
        }

        var maxBytes = Math.Min(materialEntryLimit, remainingPackageBudget);
        if (expectedLength > maxBytes)
        {
            throw new LocalNoteStoreException($"笔记包材料超过安全上限：{entry.FullName}");
        }

        if (entry.Length > maxBytes)
        {
            throw new LocalNoteStoreException($"笔记包材料声明长度超过安全上限：{entry.FullName}");
        }

        await using var source = entry.Open();
        await using var target = new FileStream(
            temporaryPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long length = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            length = checked(length + read);
            if (length > expectedLength || length > maxBytes)
            {
                throw new LocalNoteStoreException($"笔记包材料读取超过清单或安全上限：{entry.FullName}");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            hash.AppendData(buffer, 0, read);
        }

        await target.FlushAsync(cancellationToken);
        return (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), length);
    }

    private static async Task<(string Sha256, long Length)> CopyServerRestoreMaterialAsync(
        string sourcePath,
        string temporaryPath,
        long expectedLength,
        long materialEntryLimit,
        long remainingPackageBudget,
        CancellationToken cancellationToken)
    {
        var maxBytes = Math.Min(materialEntryLimit, remainingPackageBudget);
        if (expectedLength <= 0 || expectedLength > maxBytes)
        {
            throw new LocalNoteStoreException("服务器笔记恢复材料超过安全上限。");
        }

        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var target = new FileStream(
            temporaryPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long length = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            length = checked(length + read);
            if (length > expectedLength || length > maxBytes)
            {
                throw new LocalNoteStoreException("服务器笔记恢复材料读取超过清单或安全上限。");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            hash.AppendData(buffer, 0, read);
        }

        await target.FlushAsync(cancellationToken);
        return (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), length);
    }

    private static void ValidateImportedPackage(
        LocalNoteVersion version,
        ExportManifest manifest,
        string noteMarkdown)
    {
        if (manifest.SchemaVersion is not (1 or 2 or 3 or 4)
            || version.SchemaVersion != SchemaVersion
            || manifest.NoteId != version.NoteId
            || manifest.VersionId != version.VersionId
            || manifest.Materials is null
            || version.MaterialIds is null
            || !IsSha256Hex(version.DocumentSha256)
            || !IsSha256Hex(manifest.DocumentSha256)
            || manifest.Materials.Any(material => material is null || !IsSha256Hex(material.ContentSha256)))
        {
            throw new LocalNoteStoreException("笔记包版本或清单结构不受支持，或摘要格式无效。");
        }

        if (!string.Equals(noteMarkdown, version.Markdown ?? string.Empty, StringComparison.Ordinal))
        {
            throw new LocalNoteStoreException("笔记包 note.md 与 version.json 正文不一致。");
        }

        var computedDocumentSha = ComputeDocumentSha256(version.Title, version.Markdown ?? string.Empty);
        if (!string.Equals(computedDocumentSha, version.DocumentSha256, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(version.DocumentSha256, manifest.DocumentSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new LocalNoteStoreException("笔记包正文摘要不一致。");
        }

        if (version.ServerSource is { } serverSource)
        {
            ServerNoteSourceIntegrity.Validate(
                serverSource,
                version.Title,
                version.Markdown ?? string.Empty,
                version.Materials);
        }

        var manifestIds = manifest.Materials.Select(material => material.MaterialId).ToArray();
        if (version.MaterialIds.Count != manifestIds.Length
            || version.MaterialIds.Distinct().Count() != version.MaterialIds.Count
            || manifestIds.Distinct().Count() != manifestIds.Length
            || manifestIds.Any(materialId => materialId == Guid.Empty)
            || !version.MaterialIds.All(materialId => manifestIds.Contains(materialId)))
        {
            throw new LocalNoteStoreException("笔记包固定版本与材料清单不一致。");
        }
    }

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 }
        && value.All(character =>
            character is >= '0' and <= '9'
                or >= 'a' and <= 'f'
                or >= 'A' and <= 'F');

    private static bool IsSafeArchivePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value[0] == '/'
            || value.Contains('\\')
            || value.Contains('\0')
            || value.EndsWith("/", StringComparison.Ordinal))
        {
            return false;
        }

        return !value.Split('/').Any(segment => segment is "" or "." or "..");
    }

    private async Task WriteZipTextAsync(
        ZipArchive archive,
        string entryName,
        string content,
        CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync(content.AsMemory(), cancellationToken);
    }

    private async Task WriteZipJsonAsync<T>(
        ZipArchive archive,
        string entryName,
        T value,
        CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await JsonSerializer.SerializeAsync(stream, value, _jsonOptions, cancellationToken);
    }

    private void EnsureDirectoriesLocked()
    {
        Directory.CreateDirectory(NotesRootLocked());
        Directory.CreateDirectory(MaterialsRootLocked());
        Directory.CreateDirectory(TemporaryRootLocked());
    }

    private void EnsureUnderRootLocked(string path)
    {
        var rootWithSeparator = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new LocalNoteStoreException("路径越出本地笔记库。");
        }
    }

    private string NotesRootLocked() => Path.Combine(_root, "notes");
    private string MaterialsRootLocked() => Path.Combine(_root, "materials");
    private string TemporaryRootLocked() => Path.Combine(_root, "tmp");
    private string NoteDirectoryLocked(Guid noteId) => Path.Combine(NotesRootLocked(), noteId.ToString("N"));
    private string NotePathLocked(Guid noteId) => Path.Combine(NoteDirectoryLocked(noteId), "note.json");
    private string VersionDirectoryLocked(Guid noteId) => Path.Combine(NoteDirectoryLocked(noteId), "versions");
    private string VersionPathLocked(Guid noteId, Guid versionId) =>
        Path.Combine(VersionDirectoryLocked(noteId), versionId.ToString("N") + ".json");

    private string PendingVersionPathLocked(Guid noteId, Guid versionId) =>
        Path.Combine(VersionDirectoryLocked(noteId), versionId.ToString("N") + ".json.pending");

    private IEnumerable<string> EnumerateNoteMetadataPathsLocked()
    {
        var root = NotesRootLocked();
        if (!Directory.Exists(root))
        {
            yield break;
        }

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(directory);
            if (!Guid.TryParseExact(name, "N", out var noteId) || noteId == Guid.Empty)
            {
                continue;
            }

            yield return Path.Combine(directory, "note.json");
        }
    }

    private static string MaterialRelativePath(string sha, string extension) =>
        Path.Combine("materials", sha[..2], sha + extension);

    private static void EnsureSafeIdentifier(Guid id)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("标识不能为空。", nameof(id));
        }
    }

    private static string ComputeDocumentSha256(string title, string markdown)
    {
        var bytes = Encoding.UTF8.GetBytes((title ?? string.Empty) + "\n" + (markdown ?? string.Empty));
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }

    private static string UniqueMaterialEntryName(
        LocalNoteMaterial material,
        HashSet<string> usedNames)
    {
        var extension = Path.GetExtension(material.DisplayName);
        var baseName = Path.GetFileNameWithoutExtension(material.DisplayName);
        var safeBase = SanitizeFileName(string.IsNullOrWhiteSpace(baseName) ? material.MaterialId.ToString("N") : baseName);
        var candidate = $"materials/{material.Kind}/{safeBase}__{material.ContentSha256[..12]}{extension}";
        var suffix = 2;
        while (!usedNames.Add(candidate))
        {
            candidate = $"materials/{material.Kind}/{safeBase}__{material.ContentSha256[..12]}_{suffix++}{extension}";
        }

        return candidate;
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(invalid.Contains(character) ? '_' : character);
        }

        var result = builder.ToString().Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(result) ? "material" : result;
    }

    private static string NormalizeTitle(string? title)
    {
        var normalized = string.IsNullOrWhiteSpace(title) ? "未命名笔记" : title.Trim();
        return normalized.Length <= 200 ? normalized : normalized[..200];
    }

    private static string NormalizeDisplayName(string displayName)
    {
        var normalized = string.IsNullOrWhiteSpace(displayName) ? "material" : Path.GetFileName(displayName.Trim());
        normalized = SanitizeFileName(normalized);
        return normalized.Length <= 180 ? normalized : normalized[..180];
    }

    private static string BuildPreview(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return "空白笔记";
        }

        var line = markdown
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?.Trim() ?? "空白笔记";
        return line.Length <= 80 ? line : line[..80] + "...";
    }

    private static string ResolveExtension(string displayName, string? mediaType)
    {
        var extension = Path.GetExtension(displayName).ToLowerInvariant();
        if (extension.Length is > 0 and <= 12 && extension.Skip(1).All(char.IsLetterOrDigit))
        {
            return extension;
        }

        return mediaType?.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "audio/wav" or "audio/x-wav" => ".wav",
            "audio/ogg" => ".opus",
            "application/vnd.pim.ink+json" => ".ink.json",
            _ => ".bin",
        };
    }

    private static string InferMediaType(string extension) => extension switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".wav" => "audio/wav",
        ".opus" => "audio/ogg",
        ".json" or ".ink.json" => "application/json",
        _ => "application/octet-stream",
    };

    private sealed record ExportManifest(
        int SchemaVersion,
        Guid NoteId,
        Guid VersionId,
        DateTimeOffset NoteCreatedAt,
        DateTimeOffset VersionCreatedAt,
        LocalNoteCheckpointReason Reason,
        string Title,
        string DocumentSha256,
        IReadOnlyList<ExportMaterial> Materials);

    private sealed record ExportMaterial(
        Guid MaterialId,
        LocalNoteMaterialKind Kind,
        string DisplayName,
        string ContentSha256,
        string MediaType,
        long Length,
        long? DurationMilliseconds,
        int? Width,
        int? Height,
        Guid? RecordingId,
        int? RecordingSegment,
        int? RecordingChunkIndex,
        long? RecordingSamples,
        string? ArchivePath);
}
