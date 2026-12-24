using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.Tests;

public sealed class LocalNoteStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-local-note-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task CreateSaveSearchAndImmutableVersionsRoundTrip()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("课堂记录");
        var saved = await store.SaveAsync(
            note.NoteId,
            "课堂记录",
            "# 第一课\n真实信号与材料。");

        var photoBytes = Encoding.UTF8.GetBytes("synthetic-photo-bytes");
        var withPhoto = await store.AddMaterialsAsync(note.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(photoBytes),
                "board.png",
                LocalNoteMaterialKind.Photo,
                "image/png"),
        ]);
        var final = await store.SaveAsync(note.NoteId, "课堂记录（修订）", "# 第一课\n正文已修订。");

        var results = await store.ListAsync("修订");
        Assert.Single(results);
        Assert.Equal(final.NoteId, results[0].NoteId);
        Assert.Equal(1, results[0].MaterialCount);
        Assert.Empty(await store.ListAsync("不存在"));

        var firstVersion = await store.LoadVersionAsync(note.NoteId, saved.CurrentVersionId);
        Assert.Equal("# 第一课\n真实信号与材料。", firstVersion.Markdown);
        Assert.Empty(firstVersion.MaterialIds);

        var photoVersion = await store.LoadVersionAsync(note.NoteId, withPhoto.CurrentVersionId);
        Assert.Single(photoVersion.MaterialIds);
        Assert.Equal("# 第一课\n真实信号与材料。", photoVersion.Markdown);

        var loaded = await store.LoadAsync(note.NoteId);
        Assert.Equal("课堂记录（修订）", loaded.Title);
        Assert.Equal(final.CurrentVersionId, loaded.CurrentVersionId);
        Assert.Single(loaded.Materials);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(photoBytes)).ToLowerInvariant(),
            loaded.Materials[0].ContentSha256);
    }

    [Fact]
    public async Task CloudCacheSearchRestrictsMatchesToSelectedLocalFields()
    {
        const string serverUrl = "http://127.0.0.1:5858";
        const string accountId = "11111111-1111-4111-8111-111111111111";
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("标题词");
        note = await store.SaveAsync(note.NoteId, note.Title, "正文词");
        await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
        {
            NoteId = note.NoteId,
            ServerUrl = serverUrl,
            AccountId = accountId,
            CurrentVersionId = note.CurrentVersionId,
            LastVersionId = note.CurrentVersionId,
            Phase = "Uploaded",
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        var titleMatch = await store.SearchCloudCacheAsync(
            serverUrl,
            accountId,
            "标题词",
            "all",
            "relevance",
            page: 1,
            pageSize: 20,
            noteFields: [NoteSearchFields.Title]);
        var bodyMatch = await store.SearchCloudCacheAsync(
            serverUrl,
            accountId,
            "正文词",
            "all",
            "relevance",
            page: 1,
            pageSize: 20,
            noteFields: [NoteSearchFields.Body]);
        var titleExcluded = await store.SearchCloudCacheAsync(
            serverUrl,
            accountId,
            "标题词",
            "all",
            "relevance",
            page: 1,
            pageSize: 20,
            noteFields: [NoteSearchFields.Body]);
        var bodyExcluded = await store.SearchCloudCacheAsync(
            serverUrl,
            accountId,
            "正文词",
            "all",
            "relevance",
            page: 1,
            pageSize: 20,
            noteFields: [NoteSearchFields.Title]);
        var serverOnlyField = await store.SearchCloudCacheAsync(
            serverUrl,
            accountId,
            "标题词",
            "all",
            "relevance",
            page: 1,
            pageSize: 20,
            noteFields: [NoteSearchFields.Summary]);

        var titleHit = Assert.Single(titleMatch.Hits);
        Assert.Equal(NoteSearchFields.Title, titleHit.MatchedFields[0]);
        Assert.Empty(titleHit.Snippet);
        var bodyHit = Assert.Single(bodyMatch.Hits);
        Assert.Equal(NoteSearchFields.Body, bodyHit.MatchedFields[0]);
        Assert.Contains("正文词", bodyHit.Snippet, StringComparison.Ordinal);
        Assert.Empty(titleExcluded.Hits);
        Assert.Empty(bodyExcluded.Hits);
        Assert.Empty(serverOnlyField.Hits);
    }

    [Fact]
    public async Task FinalizeCreatesDurableCheckpointEvenWhenContentIsUnchanged()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("课堂记录");
        var saved = await store.SaveAsync(note.NoteId, "课堂记录", "# 连续正文\n第一段。");

        var finished = await store.FinalizeAsync(note.NoteId, "课堂记录", saved.Markdown);

        Assert.NotEqual(saved.CurrentVersionId, finished.CurrentVersionId);
        Assert.Equal(saved.Title, finished.Title);
        Assert.Equal(saved.Markdown, finished.Markdown);
        var finishedVersion = await store.LoadVersionAsync(note.NoteId, finished.CurrentVersionId);
        Assert.Equal(LocalNoteCheckpointReason.Finished, finishedVersion.Reason);
        Assert.Equal(saved.CurrentVersionId, finishedVersion.ParentVersionId);
        Assert.Equal(saved.Markdown, finishedVersion.Markdown);

        var previous = await store.LoadVersionAsync(note.NoteId, saved.CurrentVersionId);
        Assert.Equal("# 连续正文\n第一段。", previous.Markdown);
        var reloaded = await store.LoadAsync(note.NoteId);
        Assert.Equal(finished.CurrentVersionId, reloaded.CurrentVersionId);

        var unchangedSave = await store.SaveAsync(note.NoteId, finished.Title, finished.Markdown);
        Assert.Equal(finished.CurrentVersionId, unchangedSave.CurrentVersionId);
    }

    [Fact]
    public async Task FinalizeSavesLatestTextAsTheFinishedVersion()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("草稿");

        var finished = await store.FinalizeAsync(note.NoteId, "最终标题", "结束前最后一段");

        var version = await store.LoadVersionAsync(note.NoteId, finished.CurrentVersionId);
        Assert.Equal(LocalNoteCheckpointReason.Finished, version.Reason);
        Assert.Equal("最终标题", version.Title);
        Assert.Equal("结束前最后一段", version.Markdown);
        Assert.Equal(note.CurrentVersionId, version.ParentVersionId);
    }

    [Fact]
    public async Task MarkerOrderIsPersistedThroughSaveExportImportAndFinish()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("混排顺序");
        var first = await store.AddMaterialsAsync(note.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(Encoding.UTF8.GetBytes("first")),
                "第一张.png",
                LocalNoteMaterialKind.Photo,
                "image/png"),
            new LocalNoteMaterialInput(
                new MemoryStream(Encoding.UTF8.GetBytes("second")),
                "第二张.png",
                LocalNoteMaterialKind.Photo,
                "image/png"),
        ]);
        var firstPhoto = first.Materials[0];
        var secondPhoto = first.Materials[1];
        var markdown = string.Join(
            "\n\n",
            "开头",
            NativeNoteDocumentLayout.CreateMarker(secondPhoto.MaterialId),
            "中间",
            NativeNoteDocumentLayout.CreateMarker(firstPhoto.MaterialId),
            "结尾");

        var saved = await store.SaveAsync(note.NoteId, "混排顺序", markdown);
        Assert.Equal(
            [secondPhoto.MaterialId, firstPhoto.MaterialId],
            saved.Materials.Select(material => material.MaterialId));

        var exportPath = Path.Combine(_root, "exports", "ordered.pimnote.zip");
        await store.ExportAsync(note.NoteId, saved.CurrentVersionId, exportPath);
        using (var archive = ZipFile.OpenRead(exportPath))
        {
            var noteEntry = archive.GetEntry("note.md")
                ?? throw new InvalidDataException("missing note.md");
            await using var noteStream = noteEntry.Open();
            using var reader = new StreamReader(noteStream, Encoding.UTF8);
            Assert.Equal(markdown, await reader.ReadToEndAsync());
        }

        var imported = await store.ImportAsync(exportPath);
        var importedNote = await store.LoadAsync(imported.NoteId);
        Assert.Equal(
            [secondPhoto.DisplayName, firstPhoto.DisplayName],
            importedNote.Materials.Select(material => material.DisplayName));
        Assert.Equal(
            [secondPhoto.MaterialId, firstPhoto.MaterialId],
            NativeNoteDocumentLayout.Parse(importedNote.Markdown, importedNote.Materials)
                .Segments
                .Where(segment => segment.Kind == NativeNoteDocumentSegmentKind.Material)
                .Select(segment => segment.MaterialId!.Value));

        var finished = await store.FinalizeAsync(note.NoteId, "最终混排", importedNote.Markdown);
        Assert.Equal(
            [secondPhoto.MaterialId, firstPhoto.MaterialId],
            finished.Materials.Select(material => material.MaterialId));
        var finishedVersion = await store.LoadVersionAsync(note.NoteId, finished.CurrentVersionId);
        Assert.Equal(LocalNoteCheckpointReason.Finished, finishedVersion.Reason);
        Assert.Equal(
            [secondPhoto.MaterialId, firstPhoto.MaterialId],
            finishedVersion.MaterialIds);
    }

    [Fact]
    public async Task ContentAddressedMaterialIsSharedWithoutChangingOldSnapshot()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync();
        var bytes = Encoding.UTF8.GetBytes("same-photo");

        var first = await store.AddMaterialsAsync(note.NoteId,
        [
            new LocalNoteMaterialInput(new MemoryStream(bytes), "a.png", LocalNoteMaterialKind.Photo),
            new LocalNoteMaterialInput(new MemoryStream(bytes), "b.png", LocalNoteMaterialKind.Photo),
        ]);

        Assert.Equal(2, first.Materials.Count);
        Assert.Equal(first.Materials[0].ContentSha256, first.Materials[1].ContentSha256);
        Assert.Equal(first.Materials[0].RelativePath, first.Materials[1].RelativePath);
        var version = await store.LoadVersionAsync(note.NoteId, first.CurrentVersionId);
        Assert.Equal(2, version.MaterialIds.Count);
    }

    [Fact]
    public async Task HandwritingAndRecordingPreserveOriginalBytesAndPackagedManifest()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("混合材料");
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        var ink = """{"schemaVersion":1,"width":320,"height":180,"strokes":[{"points":[[1,2,0.5],[3,4,0.7]]}]}""";
        var withInk = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream(pngBytes),
            ink,
            "手写 1",
            320,
            180);

        var wavBytes = CreateSyntheticWave(sampleCount: 1600);
        var withRecording = await store.AddMaterialsAsync(note.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(wavBytes),
                "录音 1.wav",
                LocalNoteMaterialKind.Recording,
                "audio/wav",
                DurationMilliseconds: 100),
        ]);

        Assert.Equal(3, withRecording.Materials.Count);
        var handwritingPng = withInk.Materials.Single(material => material.Kind == LocalNoteMaterialKind.Handwriting);
        var handwritingSource = withInk.Materials.Single(material => material.Kind == LocalNoteMaterialKind.HandwritingSource);
        Assert.Equal(pngBytes.Length, handwritingPng.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(pngBytes)).ToLowerInvariant(), handwritingPng.ContentSha256);
        Assert.Equal("application/vnd.pim.ink+json", handwritingSource.MediaType);

        var exportPath = Path.Combine(_root, "exports", "bundle.zip");
        var exported = await store.ExportAsync(note.NoteId, withRecording.CurrentVersionId, exportPath);
        Assert.True(File.Exists(exportPath));
        Assert.Equal(3, exported.Materials.Count);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(exportPath))).ToLowerInvariant(), exported.Sha256);

        using var archive = ZipFile.OpenRead(exportPath);
        Assert.NotNull(archive.GetEntry("note.md"));
        Assert.NotNull(archive.GetEntry("version.json"));
        Assert.NotNull(archive.GetEntry("bundle-manifest.json"));
        Assert.Equal(3, archive.Entries.Count(entry => entry.FullName.StartsWith("materials/", StringComparison.Ordinal)));
        var recordingEntry = archive.Entries.Single(entry => entry.FullName.Contains("录音 1", StringComparison.Ordinal));
        await using var recordingStream = recordingEntry.Open();
        using var memory = new MemoryStream();
        await recordingStream.CopyToAsync(memory);
        Assert.Equal(wavBytes, memory.ToArray());
    }

    [Fact]
    public async Task RecordingCheckpointKeepsOneRecordingIdentityAcrossSameNoteSegments()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("补录");
        var recordingId = Guid.NewGuid();

        var first = await store.AddMaterialsAsync(
            note.NoteId,
            [
                new LocalNoteMaterialInput(
                    new MemoryStream(CreateSyntheticWave(sampleCount: 1600)),
                    "补录 1.wav",
                    LocalNoteMaterialKind.Recording,
                    "audio/wav",
                    DurationMilliseconds: 100,
                    RecordingId: recordingId,
                    RecordingSegment: 1,
                    RecordingChunkIndex: 1),
            ],
            LocalNoteCheckpointReason.RecordingAdded);
        var second = await store.AddMaterialsAsync(
            note.NoteId,
            [
                new LocalNoteMaterialInput(
                    new MemoryStream(CreateSyntheticWave(sampleCount: 3200)),
                    "补录 2.wav",
                    LocalNoteMaterialKind.Recording,
                    "audio/wav",
                    DurationMilliseconds: 200,
                    RecordingId: recordingId,
                    RecordingSegment: 2,
                    RecordingChunkIndex: 1),
            ],
            LocalNoteCheckpointReason.RecordingAdded);

        Assert.Equal(recordingId, Assert.Single(first.Materials).RecordingId);
        Assert.Equal(2, second.Materials.Count);
        Assert.Equal([recordingId, recordingId], second.Materials.Select(material => material.RecordingId));
        Assert.Equal([1, 2], second.Materials.Select(material => material.RecordingSegment));
        var version = await store.LoadVersionAsync(note.NoteId, second.CurrentVersionId);
        Assert.Equal(LocalNoteCheckpointReason.RecordingAdded, version.Reason);
    }

    [Fact]
    public async Task RecordingDraftAndMaterialsWaitForWholeNoteFinalize()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("整篇结束");
        var initialVersionId = note.CurrentVersionId;
        var recordingId = Guid.NewGuid();

        var draft = await store.SaveDraftAsync(note.NoteId, note.Title, "录音期间的正文");
        var withRecording = await store.AddMaterialsWithoutCheckpointAsync(
            note.NoteId,
            [
                new LocalNoteMaterialInput(
                    new MemoryStream(CreateSyntheticWave(sampleCount: 1600)),
                    "录音 1.wav",
                    LocalNoteMaterialKind.Recording,
                    "audio/wav",
                    DurationMilliseconds: 100,
                    RecordingId: recordingId,
                    RecordingSegment: 1,
                    RecordingChunkIndex: 1),
            ]);

        Assert.Equal(initialVersionId, draft.CurrentVersionId);
        Assert.Equal(initialVersionId, withRecording.CurrentVersionId);
        Assert.Equal("录音期间的正文", withRecording.Markdown);
        Assert.Equal(recordingId, Assert.Single(withRecording.Materials).RecordingId);
        Assert.Equal(
            [initialVersionId],
            (await store.ListVersionsAsync(note.NoteId)).Select(version => version.VersionId));

        var finished = await store.FinalizeAsync(
            note.NoteId,
            withRecording.Title,
            withRecording.Markdown);
        var finishedVersion = await store.LoadVersionAsync(note.NoteId, finished.CurrentVersionId);

        Assert.NotEqual(initialVersionId, finished.CurrentVersionId);
        Assert.Equal(LocalNoteCheckpointReason.Finished, finishedVersion.Reason);
        Assert.Equal("录音期间的正文", finishedVersion.Markdown);
        Assert.Equal(
            withRecording.Materials.Select(material => material.MaterialId),
            finishedVersion.MaterialIds);
        Assert.Equal(2, (await store.ListVersionsAsync(note.NoteId)).Count);
    }

    [Fact]
    public async Task HandwritingStylesSurviveLocalSaveExportAndPackageImport()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("手写样式");
        var redId = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var blueId = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var ink = $$"""
            {
              "schemaVersion": 1,
              "width": 320,
              "height": 180,
              "futureRoot": {"owner": "windows-ink-v1"},
              "strokeIds": ["{{redId:D}}", "{{blueId:D}}"],
              "strokeStyles": [
                {"color": "#b8373c", "width": 1.8, "futureStyle": "red-thin"},
                {"color": "#245fba", "width": 6, "futureStyle": "blue-thick"}
              ],
              "strokes": [
                {
                  "color": "#b8373c",
                  "width": 1.8,
                  "futureStroke": 1,
                  "points": [
                    {"x": 10, "y": 20, "pressure": 0.2, "futurePoint": [1, 1]},
                    {"x": 30, "y": 40, "pressure": 0.8, "futurePoint": [1, 2]}
                  ]
                },
                {
                  "color": "#245fba",
                  "width": 6,
                  "futureStroke": 2,
                  "points": [
                    {"x": 50, "y": 60, "pressure": 0.5, "futurePoint": [2, 1]},
                    {"x": 90, "y": 100, "pressure": 0.5, "futurePoint": [2, 2]}
                  ]
                }
              ]
            }
            """;
        var withInk = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 9]),
            ink,
            "样式手写",
            320,
            180);
        var localSource = withInk.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.HandwritingSource);
        var localSourceJson = await File.ReadAllTextAsync(
            Path.Combine(_root, localSource.RelativePath));
        var localParsed = LocalInkDocumentCodec.Parse(localSourceJson);
        AssertInkUnknownFields(localSourceJson);
        Assert.Equal(new[] { redId, blueId }, localParsed.Strokes.Select(stroke => stroke.Id));
        Assert.Equal(
            new[] { LocalInkPalette.RedColor, LocalInkPalette.BlueColor },
            localParsed.Strokes.Select(stroke => stroke.Color));
        Assert.Equal(
            new[] { LocalInkPalette.ThinWidth, LocalInkPalette.ThickWidth },
            localParsed.Strokes.Select(stroke => stroke.Width));

        var exportPath = Path.Combine(_root, "exports", "handwriting-styles.pimnote.zip");
        await store.ExportAsync(note.NoteId, withInk.CurrentVersionId, exportPath);
        var importRoot = Path.Combine(_root, "imported-handwriting-styles");
        var imported = await new LocalNoteStore(importRoot).ImportAsync(exportPath);
        var importedStore = new LocalNoteStore(importRoot);
        var importedFiles = await importedStore.ResolveVersionMaterialsAsync(
            imported.NoteId,
            imported.VersionId);
        var importedSource = importedFiles.Single(file =>
            file.Material.Kind == LocalNoteMaterialKind.HandwritingSource);
        var importedSourceJson = await File.ReadAllTextAsync(importedSource.AbsolutePath);
        var importedParsed = LocalInkDocumentCodec.Parse(importedSourceJson);
        AssertInkUnknownFields(importedSourceJson);

        Assert.Equal(new[] { redId, blueId }, importedParsed.Strokes.Select(stroke => stroke.Id));
        Assert.Equal(
            new[] { LocalInkPalette.RedColor, LocalInkPalette.BlueColor },
            importedParsed.Strokes.Select(stroke => stroke.Color));
        Assert.Equal(
            new[] { LocalInkPalette.ThinWidth, LocalInkPalette.ThickWidth },
            importedParsed.Strokes.Select(stroke => stroke.Width));
    }

    [Fact]
    public async Task HandwritingEditWithStaleVersionDoesNotAppendMaterials()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("固定笔迹");
        using var originalPng = new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1]);
        var edited = await store.AddHandwritingAsync(
            note.NoteId, originalPng,
            "{\"SchemaVersion\":1,\"Width\":320,\"Height\":180,\"Strokes\":[[{\"X\":12,\"Y\":24,\"Pressure\":0.5}]]}",
            "手写稿", 320, 180, expectedCurrentVersionId: note.CurrentVersionId);

        using var stalePng = new MemoryStream([0x89, 0x50, 0x4E, 0x47, 2]);
        await Assert.ThrowsAsync<LocalNoteStoreException>(() => store.AddHandwritingAsync(
            note.NoteId, stalePng,
            "{\"schemaVersion\":1,\"width\":320,\"height\":180,\"strokes\":[[[1,2,0.5]]]}",
            "被拒绝的编辑", 320, 180,
            expectedCurrentVersionId: note.CurrentVersionId));

        var reloaded = await store.LoadAsync(note.NoteId);
        Assert.Equal(edited.CurrentVersionId, reloaded.CurrentVersionId);
        Assert.Equal(edited.Materials.Select(material => material.MaterialId), reloaded.Materials.Select(material => material.MaterialId));
        Assert.Equal(2, reloaded.Materials.Count);
    }

    [Fact]
    public async Task CorruptOrMismatchedInkIsRejectedBeforeWritingAnyMaterial()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("保持原稿");
        var corruptPng = new MemoryStream([0x89, 0x50, 0x4E, 0x47]);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.AddHandwritingAsync(
            note.NoteId, corruptPng, "{\"schemaVersion\":1}", "坏笔迹", 320, 180));
        Assert.Equal(0, corruptPng.Position);

        var mismatchedPng = new MemoryStream([0x89, 0x50, 0x4E, 0x47]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.AddHandwritingAsync(
            note.NoteId, mismatchedPng,
            "{\"schemaVersion\":1,\"width\":321,\"height\":180,\"strokes\":[[[1,2,0.5]]]}",
            "尺寸不符", 320, 180));
        Assert.Equal(0, mismatchedPng.Position);

        var unchanged = await store.LoadAsync(note.NoteId);
        Assert.Equal(note.CurrentVersionId, unchanged.CurrentVersionId);
        Assert.Empty(unchanged.Materials);
    }

    [Fact]
    public async Task EditingHandwritingAppendsNewSnapshotAndKeepsOriginalSourceBytes()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("原始笔迹");
        const string originalInk = "{\"SchemaVersion\":1,\"Width\":320,\"Height\":180,\"Strokes\":[[{\"X\":12,\"Y\":24,\"Pressure\":0.25}]]}";
        var originalPngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1 };
        var original = await store.AddHandwritingAsync(
            note.NoteId, new MemoryStream(originalPngBytes), originalInk, "笔迹", 320, 180);
        var originalVersionId = original.CurrentVersionId;
        var originalSource = original.Materials.Single(material => material.Kind == LocalNoteMaterialKind.HandwritingSource);
        var originalSourcePath = Path.Combine(_root, originalSource.RelativePath);
        var originalSourceBytes = await File.ReadAllBytesAsync(originalSourcePath);
        var originalMaterialIds = original.Materials.Select(material => material.MaterialId).ToArray();

        var reopenedInk = LocalInkDocumentCodec.Parse(originalInk);
        var editedInk = LocalInkDocumentCodec.Serialize(reopenedInk with
        {
            Strokes = reopenedInk.Strokes.Select(stroke => stroke with
            {
                Points = stroke.Points.Select(point => point with { X = point.X + 5 }).ToArray(),
            }).ToArray(),
        });
        var edited = await store.AddHandwritingAsync(
            note.NoteId, new MemoryStream([0x89, 0x50, 0x4E, 0x47, 2]), editedInk, "笔迹（编辑）", 320, 180,
            expectedCurrentVersionId: originalVersionId);

        Assert.NotEqual(originalVersionId, edited.CurrentVersionId);
        Assert.All(originalMaterialIds, id => Assert.Contains(edited.Materials, material => material.MaterialId == id));
        Assert.Equal(originalSourceBytes, await File.ReadAllBytesAsync(originalSourcePath));
        var oldVersion = await store.LoadVersionAsync(note.NoteId, originalVersionId);
        Assert.Equal(originalMaterialIds, oldVersion.MaterialIds);
        Assert.Equal(4, edited.Materials.Count);
        var savedVector = edited.Materials.Single(material => material.DisplayName == "笔迹（编辑）.ink.json");
        var savedVectorPath = Path.Combine(_root, savedVector.RelativePath);
        var saved = LocalInkDocumentCodec.Parse(await File.ReadAllTextAsync(savedVectorPath));
        Assert.Equal(reopenedInk.Strokes.Select(stroke => stroke.Id), saved.Strokes.Select(stroke => stroke.Id));
        Assert.Equal(17d, saved.Strokes[0].Points[0].X);
        Assert.Equal(0.25d, saved.Strokes[0].Points[0].Pressure);
    }

    [Fact]
    public async Task HandwritingInsertionKeepsTheCapturedBodyPositionAndDisplaySize()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("定位手写");
        var seeded = await store.SaveAsync(
            note.NoteId,
            "定位手写",
            "开头正文\n\n结尾正文");
        const string ink =
            """{"SchemaVersion":1,"Width":320,"Height":180,"Strokes":[[{"X":12,"Y":24,"Pressure":0.25}]]}""";

        var inserted = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1]),
            ink,
            "板书",
            320,
            180,
            expectedCurrentVersionId: seeded.CurrentVersionId,
            insertMarkerAtIndex: "开头正文".Length,
            markerWidth: 320,
            markerHeight: 180);

        var preview = inserted.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        Assert.True(
            inserted.Markdown.IndexOf("开头正文", StringComparison.Ordinal)
            < inserted.Markdown.IndexOf(
                NativeNoteDocumentLayout.CreateMarker(
                    preview.MaterialId,
                    320,
                    180),
                StringComparison.Ordinal));
        Assert.True(
            inserted.Markdown.IndexOf(
                NativeNoteDocumentLayout.CreateMarker(
                    preview.MaterialId,
                    320,
                    180),
                StringComparison.Ordinal)
            < inserted.Markdown.IndexOf("结尾正文", StringComparison.Ordinal));
        Assert.Equal(
            [preview.MaterialId],
            NativeNoteDocumentLayout.ReferencedMaterialIds(inserted.Markdown));
        var orderedIds = NativeNoteDocumentLayout.OrderMaterials(
                inserted.Markdown,
                inserted.Materials)
            .Select(material => material.MaterialId);
        Assert.Equal([preview.MaterialId], orderedIds.Take(1));
        Assert.Equal(
            LocalNoteMaterialKind.HandwritingSource,
            LocalInkMaterialPairing.ResolveSource(
                preview.MaterialId,
                inserted.Materials).Kind);
    }

    [Fact]
    public async Task ReplacingHandwritingSnapshotIsAtomicAndKeepsHistoryAndSize()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("重开原始笔迹");
        var seeded = await store.SaveAsync(
            note.NoteId,
            "重开原始笔迹",
            "开头正文\n\n结尾正文");
        const string originalInk =
            """{"SchemaVersion":1,"Width":320,"Height":180,"Strokes":[[{"X":12,"Y":24,"Pressure":0.25}]]}""";
        var initial = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1]),
            originalInk,
            "板书",
            320,
            180,
            expectedCurrentVersionId: seeded.CurrentVersionId,
            insertMarkerAtIndex: "开头正文".Length,
            markerWidth: 320,
            markerHeight: 180);
        var oldPreview = initial.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        var oldSource = LocalInkMaterialPairing.ResolveSource(
            oldPreview.MaterialId,
            initial.Materials);
        var oldSourcePath = Path.Combine(_root, oldSource.RelativePath);
        var oldSourceBytes = await File.ReadAllBytesAsync(oldSourcePath);
        var oldVersionId = initial.CurrentVersionId;
        var oldMaterialIds = initial.Materials
            .Select(material => material.MaterialId)
            .ToArray();
        var reopened = LocalInkDocumentCodec.Parse(originalInk);
        var editedInk = LocalInkDocumentCodec.Serialize(reopened with
        {
            Strokes = reopened.Strokes.Select(stroke => stroke with
            {
                Points = stroke.Points.Select(point => point with
                {
                    X = point.X + 9,
                }).ToArray(),
            }).ToArray(),
        });

        var edited = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 2]),
            editedInk,
            "板书",
            320,
            180,
            expectedCurrentVersionId: oldVersionId,
            replaceHandwritingMaterialId: oldPreview.MaterialId);

        Assert.NotEqual(oldVersionId, edited.CurrentVersionId);
        Assert.Equal(2, edited.Materials.Count);
        var newPreview = edited.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        var newSource = LocalInkMaterialPairing.ResolveSource(
            newPreview.MaterialId,
            edited.Materials);
        Assert.NotEqual(oldPreview.MaterialId, newPreview.MaterialId);
        Assert.DoesNotContain(
            edited.Materials,
            material => oldMaterialIds.Contains(material.MaterialId));
        Assert.Equal(
            [newPreview.MaterialId],
            NativeNoteDocumentLayout.ReferencedMaterialIds(edited.Markdown));
        Assert.Contains(
            NativeNoteDocumentLayout.CreateMarker(
                newPreview.MaterialId,
                320,
                180),
            edited.Markdown,
            StringComparison.Ordinal);
        Assert.True(
            edited.Markdown.IndexOf("开头正文", StringComparison.Ordinal)
            < edited.Markdown.IndexOf(
                NativeNoteDocumentLayout.CreateMarker(
                    newPreview.MaterialId,
                    320,
                    180),
                StringComparison.Ordinal));
        Assert.True(
            edited.Markdown.IndexOf(
                NativeNoteDocumentLayout.CreateMarker(
                    newPreview.MaterialId,
                    320,
                    180),
                StringComparison.Ordinal)
            < edited.Markdown.IndexOf("结尾正文", StringComparison.Ordinal));

        var historical = await store.LoadVersionAsync(note.NoteId, oldVersionId);
        Assert.Equal(oldMaterialIds, historical.MaterialIds);
        Assert.Equal(oldSourceBytes, await File.ReadAllBytesAsync(oldSourcePath));

        var currentFiles = await store.ResolveVersionMaterialsAsync(
            note.NoteId,
            edited.CurrentVersionId);
        var currentSourceFile = currentFiles.Single(file =>
            file.Material.MaterialId == newSource.MaterialId);
        var readBack = LocalInkDocumentCodec.Parse(
            await File.ReadAllTextAsync(currentSourceFile.AbsolutePath));
        Assert.Equal(
            reopened.Strokes.Select(stroke => stroke.Id),
            readBack.Strokes.Select(stroke => stroke.Id));
        Assert.Equal(21d, readBack.Strokes[0].Points[0].X);
        Assert.Equal(0.25d, readBack.Strokes[0].Points[0].Pressure);

        var reloaded = await store.LoadAsync(note.NoteId);
        Assert.Equal(edited.CurrentVersionId, reloaded.CurrentVersionId);
        Assert.Equal(
            [newPreview.MaterialId],
            NativeNoteDocumentLayout.ReferencedMaterialIds(reloaded.Markdown));
    }

    [Fact]
    public async Task StaleHandwritingReplacementDoesNotMutateTheCurrentVersion()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("过期替换");
        var seeded = await store.SaveAsync(
            note.NoteId,
            "过期替换",
            "唯一正文");
        const string ink =
            """{"SchemaVersion":1,"Width":320,"Height":180,"Strokes":[[{"X":10,"Y":20,"Pressure":0.5}]]}""";
        var current = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1]),
            ink,
            "手写",
            320,
            180,
            expectedCurrentVersionId: seeded.CurrentVersionId,
            insertMarkerAtIndex: 0);
        var preview = current.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);

        await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
            store.AddHandwritingAsync(
                note.NoteId,
                new MemoryStream([0x89, 0x50, 0x4E, 0x47, 2]),
                ink,
                "手写",
                320,
                180,
                expectedCurrentVersionId: seeded.CurrentVersionId,
                replaceHandwritingMaterialId: preview.MaterialId));

        var unchanged = await store.LoadAsync(note.NoteId);
        Assert.Equal(current.CurrentVersionId, unchanged.CurrentVersionId);
        Assert.Equal(
            current.Materials.Select(material => material.MaterialId),
            unchanged.Materials.Select(material => material.MaterialId));
        Assert.Equal(current.Markdown, unchanged.Markdown);
    }

    [Fact]
    public async Task ResizingHandwritingRewritesPreviewSourceMarkerAndVersionTogether()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("尺寸调整");
        var seeded = await store.SaveAsync(
            note.NoteId,
            "尺寸调整",
            "开头正文\n\n结尾正文");
        const string ink =
            """{"SchemaVersion":1,"Width":320,"Height":180,"Strokes":[[{"X":12,"Y":24,"Pressure":0.25}]]}""";
        var inserted = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1]),
            ink,
            "板书",
            320,
            180,
            expectedCurrentVersionId: seeded.CurrentVersionId,
            insertMarkerAtIndex: "开头正文".Length,
            markerWidth: 320,
            markerHeight: 180);
        var oldPreview = inserted.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        var oldSource = LocalInkMaterialPairing.ResolveSource(
            oldPreview.MaterialId,
            inserted.Materials);
        var oldVersionId = inserted.CurrentVersionId;
        var oldMaterialIds = inserted.Materials
            .Select(material => material.MaterialId)
            .ToArray();
        var oldPreviewBytes = await File.ReadAllBytesAsync(
            Path.Combine(_root, oldPreview.RelativePath));
        var oldSourceBytes = await File.ReadAllBytesAsync(
            Path.Combine(_root, oldSource.RelativePath));
        var versionsBefore = (await store.ListVersionsAsync(note.NoteId)).Count;
        var resizedPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 8, 9, 10 };
        var resizedInk = LocalInkDocumentCodec.Serialize(
            LocalInkDocumentCodec.Parse(ink) with
            {
                Width = 480,
                Height = 270,
            });

        var resized = await store.ResizeHandwritingAsync(
            note.NoteId,
            oldPreview.MaterialId,
            new MemoryStream(resizedPng),
            resizedInk,
            480,
            270,
            expectedCurrentVersionId: inserted.CurrentVersionId);

        Assert.NotEqual(inserted.CurrentVersionId, resized.CurrentVersionId);
        Assert.Equal(
            versionsBefore + 1,
            (await store.ListVersionsAsync(note.NoteId)).Count);
        Assert.Equal(2, resized.Materials.Count);
        var newPreview = resized.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        var newSource = LocalInkMaterialPairing.ResolveSource(
            newPreview.MaterialId,
            resized.Materials);
        Assert.NotEqual(oldPreview.MaterialId, newPreview.MaterialId);
        Assert.NotEqual(oldSource.MaterialId, newSource.MaterialId);
        Assert.Equal(480, newPreview.Width);
        Assert.Equal(270, newPreview.Height);
        Assert.Equal(480, newSource.Width);
        Assert.Equal(270, newSource.Height);
        Assert.Equal([newPreview.MaterialId], NativeNoteDocumentLayout.ReferencedMaterialIds(resized.Markdown));
        Assert.Contains(
            NativeNoteDocumentLayout.CreateMarker(
                newPreview.MaterialId,
                480,
                270),
            resized.Markdown,
            StringComparison.Ordinal);
        Assert.True(
            resized.Markdown.IndexOf("开头正文", StringComparison.Ordinal)
            < resized.Markdown.IndexOf(
                NativeNoteDocumentLayout.CreateMarker(
                    newPreview.MaterialId,
                    480,
                    270),
                StringComparison.Ordinal));
        Assert.True(
            resized.Markdown.IndexOf(
                NativeNoteDocumentLayout.CreateMarker(
                    newPreview.MaterialId,
                    480,
                    270),
                StringComparison.Ordinal)
            < resized.Markdown.IndexOf("结尾正文", StringComparison.Ordinal));

        var historical = await store.LoadVersionAsync(note.NoteId, oldVersionId);
        Assert.Equal(oldMaterialIds, historical.MaterialIds);
        var historicalSegment = NativeNoteDocumentLayout.Parse(
                historical.Markdown,
                historical.Materials)
            .Segments
            .Single(item => item.MaterialId == oldPreview.MaterialId);
        Assert.Equal(320, historicalSegment.DisplayWidth.GetValueOrDefault());
        Assert.Equal(180, historicalSegment.DisplayHeight.GetValueOrDefault());
        Assert.Equal(
            oldPreviewBytes,
            await File.ReadAllBytesAsync(Path.Combine(_root, oldPreview.RelativePath)));
        Assert.Equal(
            oldSourceBytes,
            await File.ReadAllBytesAsync(Path.Combine(_root, oldSource.RelativePath)));

        var currentFiles = await store.ResolveVersionMaterialsAsync(
            note.NoteId,
            resized.CurrentVersionId);
        var currentPreviewBytes = await File.ReadAllBytesAsync(
            currentFiles.Single(file =>
                file.Material.MaterialId == newPreview.MaterialId).AbsolutePath);
        Assert.Equal(resizedPng, currentPreviewBytes);
        var currentSourceJson = await File.ReadAllTextAsync(
            currentFiles.Single(file =>
                file.Material.MaterialId == newSource.MaterialId).AbsolutePath);
        var currentInk = LocalInkDocumentCodec.Parse(currentSourceJson);
        Assert.Equal(480, currentInk.Width);
        Assert.Equal(270, currentInk.Height);
        Assert.Equal(
            LocalInkDocumentCodec.Parse(ink).Strokes.Select(stroke => stroke.Id),
            currentInk.Strokes.Select(stroke => stroke.Id));

        var segment = NativeNoteDocumentLayout.Parse(
                resized.Markdown,
                resized.Materials)
            .Segments
            .Single(item => item.MaterialId == newPreview.MaterialId);
        Assert.Equal(480, segment.DisplayWidth.GetValueOrDefault());
        Assert.Equal(270, segment.DisplayHeight.GetValueOrDefault());

        var reloaded = await new LocalNoteStore(_root).LoadAsync(note.NoteId);
        Assert.Equal(resized.CurrentVersionId, reloaded.CurrentVersionId);
        Assert.Contains(
            NativeNoteDocumentLayout.CreateMarker(
                newPreview.MaterialId,
                480,
                270),
            reloaded.Markdown,
            StringComparison.Ordinal);

        var restored = await store.RestoreVersionAsync(note.NoteId, oldVersionId);
        var restoredPreview = restored.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        Assert.Equal(320, restoredPreview.Width);
        Assert.Equal(180, restoredPreview.Height);
        var restoredSegment = NativeNoteDocumentLayout.Parse(
                restored.Markdown,
                restored.Materials)
            .Segments
            .Single(item => item.MaterialId == restoredPreview.MaterialId);
        Assert.Equal(320, restoredSegment.DisplayWidth.GetValueOrDefault());
        Assert.Equal(180, restoredSegment.DisplayHeight.GetValueOrDefault());
    }

    [Fact]
    public async Task HandwritingResizeRejectsStaleDetachedAndClippingTargets()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("尺寸边界");
        var seeded = await store.SaveAsync(note.NoteId, "尺寸边界", "正文");
        const string ink =
            """{"SchemaVersion":1,"Width":320,"Height":180,"Strokes":[[{"X":90,"Y":90,"Pressure":0.25}]]}""";
        var inserted = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1]),
            ink,
            "板书",
            320,
            180,
            expectedCurrentVersionId: seeded.CurrentVersionId,
            insertMarkerAtIndex: 0);
        var preview = inserted.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        var resizedInk = LocalInkDocumentCodec.Serialize(
            LocalInkDocumentCodec.Parse(ink) with
            {
                Width = 480,
                Height = 270,
            });

        await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
            store.ResizeHandwritingAsync(
                note.NoteId,
                preview.MaterialId,
                new MemoryStream([0x89, 0x50, 0x4E, 0x47, 2]),
                resizedInk,
                480,
                270,
                expectedCurrentVersionId: seeded.CurrentVersionId));

        var clippingInk = LocalInkDocumentCodec.Serialize(
            LocalInkDocumentCodec.Parse(ink) with
            {
                Width = 100,
                Height = 100,
            });
        await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
            store.ResizeHandwritingAsync(
                note.NoteId,
                preview.MaterialId,
                new MemoryStream([0x89, 0x50, 0x4E, 0x47, 3]),
                clippingInk,
                100,
                100,
                expectedCurrentVersionId: inserted.CurrentVersionId));

        var detached = await store.SaveAsync(
            note.NoteId,
            "尺寸边界",
            "正文已移除材料锚点");
        await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
            store.ResizeHandwritingAsync(
                note.NoteId,
                preview.MaterialId,
                new MemoryStream([0x89, 0x50, 0x4E, 0x47, 4]),
                resizedInk,
                480,
                270,
                expectedCurrentVersionId: detached.CurrentVersionId));

        var unchanged = await store.LoadAsync(note.NoteId);
        Assert.Equal(detached.CurrentVersionId, unchanged.CurrentVersionId);
        Assert.Equal(detached.Markdown, unchanged.Markdown);
        Assert.Empty(NativeNoteDocumentLayout.ReferencedMaterialIds(unchanged.Markdown));
        Assert.Contains(
            unchanged.Materials,
            material => material.MaterialId == preview.MaterialId);
    }

    [Fact]
    public async Task HandwritingResizeKeepsAxesIndependentAtTheContentBoundary()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("尺寸单轴");
        var seeded = await store.SaveAsync(note.NoteId, "尺寸单轴", "正文");
        const string ink =
            """{"SchemaVersion":1,"Width":320,"Height":180,"Strokes":[[{"X":290,"Y":40,"Pressure":0.5}]]}""";
        var inserted = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1]),
            ink,
            "板书",
            320,
            180,
            expectedCurrentVersionId: seeded.CurrentVersionId,
            insertMarkerAtIndex: 0);
        var preview = inserted.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        var tallerInk = LocalInkDocumentCodec.Serialize(
            LocalInkDocumentCodec.Parse(ink) with
            {
                Height = 300,
            });

        var taller = await store.ResizeHandwritingAsync(
            note.NoteId,
            preview.MaterialId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 2]),
            tallerInk,
            320,
            300,
            expectedCurrentVersionId: inserted.CurrentVersionId);
        var tallerPreview = taller.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        Assert.Equal(320, tallerPreview.Width);
        Assert.Equal(300, tallerPreview.Height);

        var narrowerInk = LocalInkDocumentCodec.Serialize(
            LocalInkDocumentCodec.Parse(ink) with
            {
                Width = 300,
                Height = 300,
            });
        await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
            store.ResizeHandwritingAsync(
                note.NoteId,
                tallerPreview.MaterialId,
                new MemoryStream([0x89, 0x50, 0x4E, 0x47, 3]),
                narrowerInk,
                300,
                300,
                expectedCurrentVersionId: taller.CurrentVersionId));
    }

    [Fact]
    public async Task HandwritingResizeWriteFailureKeepsCurrentVersionLoadableAndRetrySucceeds()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("尺寸失败重试");
        var seeded = await store.SaveAsync(
            note.NoteId,
            "尺寸失败重试",
            "开头正文\n\n结尾正文");
        const string ink =
            """{"SchemaVersion":1,"Width":320,"Height":180,"Strokes":[[{"X":12,"Y":24,"Pressure":0.25}]]}""";
        var inserted = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1]),
            ink,
            "板书",
            320,
            180,
            expectedCurrentVersionId: seeded.CurrentVersionId,
            insertMarkerAtIndex: "开头正文".Length,
            markerWidth: 320,
            markerHeight: 180);
        var preview = inserted.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        var source = LocalInkMaterialPairing.ResolveSource(
            preview.MaterialId,
            inserted.Materials);
        var oldMaterialIds = inserted.Materials
            .Select(material => material.MaterialId)
            .ToArray();
        var oldPreviewBytes = await File.ReadAllBytesAsync(
            Path.Combine(_root, preview.RelativePath));
        var oldSourceBytes = await File.ReadAllBytesAsync(
            Path.Combine(_root, source.RelativePath));
        var versionDirectory = Path.Combine(
            _root,
            "notes",
            note.NoteId.ToString("N"),
            "versions");
        var versionsBefore = (await store.ListVersionsAsync(note.NoteId)).Count;
        var resizedPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 5, 6, 7 };
        var resizedInk = LocalInkDocumentCodec.Serialize(
            LocalInkDocumentCodec.Parse(ink) with
            {
                Width = 480,
                Height = 270,
            });

        store.BeforeWriteForTest = stage =>
        {
            if (stage == LocalNoteStoreWriteStage.Version)
            {
                throw new IOException("模拟固定版本写入失败");
            }
        };
        await Assert.ThrowsAsync<IOException>(() =>
            store.ResizeHandwritingAsync(
                note.NoteId,
                preview.MaterialId,
                new MemoryStream(resizedPng),
                resizedInk,
                480,
                270,
                expectedCurrentVersionId: inserted.CurrentVersionId));
        store.BeforeWriteForTest = null;

        var afterVersionFailure = await store.LoadAsync(note.NoteId);
        Assert.Equal(inserted.CurrentVersionId, afterVersionFailure.CurrentVersionId);
        Assert.Equal(inserted.Markdown, afterVersionFailure.Markdown);
        Assert.Equal(
            oldMaterialIds,
            afterVersionFailure.Materials.Select(material => material.MaterialId));
        Assert.Equal(
            versionsBefore,
            (await store.ListVersionsAsync(note.NoteId)).Count);
        Assert.Empty(Directory.EnumerateFiles(
            versionDirectory,
            "*.json.pending",
            SearchOption.TopDirectoryOnly));

        store.BeforeWriteForTest = stage =>
        {
            if (stage == LocalNoteStoreWriteStage.Note)
            {
                throw new IOException("模拟当前笔记指针写入失败");
            }
        };
        await Assert.ThrowsAsync<IOException>(() =>
            store.ResizeHandwritingAsync(
                note.NoteId,
                preview.MaterialId,
                new MemoryStream(resizedPng),
                resizedInk,
                480,
                270,
                expectedCurrentVersionId: inserted.CurrentVersionId));
        store.BeforeWriteForTest = null;

        var afterNoteFailure = await store.LoadAsync(note.NoteId);
        Assert.Equal(inserted.CurrentVersionId, afterNoteFailure.CurrentVersionId);
        Assert.Equal(inserted.Markdown, afterNoteFailure.Markdown);
        Assert.Equal(
            oldMaterialIds,
            afterNoteFailure.Materials.Select(material => material.MaterialId));
        var oldVersion = await store.LoadVersionAsync(
            note.NoteId,
            afterNoteFailure.CurrentVersionId);
        Assert.Equal(oldMaterialIds, oldVersion.MaterialIds);
        Assert.Equal(
            oldPreviewBytes,
            await File.ReadAllBytesAsync(Path.Combine(_root, preview.RelativePath)));
        Assert.Equal(
            oldSourceBytes,
            await File.ReadAllBytesAsync(Path.Combine(_root, source.RelativePath)));
        Assert.Equal(
            versionsBefore,
            (await store.ListVersionsAsync(note.NoteId)).Count);
        var pending = Assert.Single(Directory.EnumerateFiles(
            versionDirectory,
            "*.json.pending",
            SearchOption.TopDirectoryOnly));
        var failedVersionId = Guid.Parse(
            Path.GetFileNameWithoutExtension(
                Path.GetFileNameWithoutExtension(pending)));
        await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
            store.LoadVersionAsync(note.NoteId, failedVersionId));

        var retried = await store.ResizeHandwritingAsync(
            note.NoteId,
            preview.MaterialId,
            new MemoryStream(resizedPng),
            resizedInk,
            480,
            270,
            expectedCurrentVersionId: inserted.CurrentVersionId);
        Assert.NotEqual(inserted.CurrentVersionId, retried.CurrentVersionId);
        var reloaded = await store.LoadAsync(note.NoteId);
        Assert.Equal(retried.CurrentVersionId, reloaded.CurrentVersionId);
        var retriedPreview = reloaded.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        Assert.Equal(480, retriedPreview.Width);
        Assert.Equal(270, retriedPreview.Height);
        Assert.Contains(
            NativeNoteDocumentLayout.CreateMarker(
                retriedPreview.MaterialId,
                480,
                270),
            reloaded.Markdown,
            StringComparison.Ordinal);
        var versionsAfterRetry = await store.ListVersionsAsync(note.NoteId);
        Assert.Equal(versionsBefore + 1, versionsAfterRetry.Count);
        Assert.Contains(
            versionsAfterRetry,
            version => version.VersionId == retried.CurrentVersionId);
        Assert.DoesNotContain(
            versionsAfterRetry,
            version => version.VersionId == failedVersionId);
        var retriedVersion = await store.LoadVersionAsync(
            note.NoteId,
            retried.CurrentVersionId);
        Assert.Contains(
            retriedVersion.MaterialIds,
            materialId => materialId == retriedPreview.MaterialId);
        var retriedPreviewFile = await store.ResolveMaterialFileAsync(
            note.NoteId,
            retriedPreview.MaterialId);
        Assert.Equal(
            resizedPng,
            await File.ReadAllBytesAsync(retriedPreviewFile.AbsolutePath));
        var retriedSource = LocalInkMaterialPairing.ResolveSource(
            retriedPreview.MaterialId,
            reloaded.Materials);
        var retriedSourceFile = await store.ResolveMaterialFileAsync(
            note.NoteId,
            retriedSource.MaterialId);
        var retriedInk = LocalInkDocumentCodec.Parse(
            await File.ReadAllTextAsync(retriedSourceFile.AbsolutePath));
        Assert.Equal(480, retriedInk.Width);
        Assert.Equal(270, retriedInk.Height);
    }

    [Fact]
    public async Task FailedNotePointerDoesNotPublishVersionAndRetryAddsOneReadableVersion()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("失败发布");
        var seeded = await store.SaveAsync(
            note.NoteId,
            "失败发布",
            "初始正文");
        var versionDirectory = Path.Combine(
            _root,
            "notes",
            note.NoteId.ToString("N"),
            "versions");
        var versionsBefore = (await store.ListVersionsAsync(note.NoteId)).Count;
        var filesBefore = Directory
            .EnumerateFiles(versionDirectory, "*.json", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var notePath = Path.Combine(
            _root,
            "notes",
            note.NoteId.ToString("N"),
            "note.json");
        var noteBytesBefore = await File.ReadAllBytesAsync(notePath);
        var currentVersionPath = Path.Combine(
            versionDirectory,
            seeded.CurrentVersionId.ToString("N") + ".json");
        var versionBytesBefore = await File.ReadAllBytesAsync(currentVersionPath);

        store.BeforeWriteForTest = stage =>
        {
            if (stage == LocalNoteStoreWriteStage.Note)
            {
                throw new IOException("仅模拟当前笔记指针写入失败");
            }
        };
        await Assert.ThrowsAsync<IOException>(() =>
            store.SaveAsync(note.NoteId, "失败发布", "失败正文"));
        store.BeforeWriteForTest = null;

        var reloaded = await new LocalNoteStore(_root).LoadAsync(note.NoteId);
        Assert.Equal(seeded.CurrentVersionId, reloaded.CurrentVersionId);
        Assert.Equal(seeded.Markdown, reloaded.Markdown);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(noteBytesBefore)),
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(notePath))));
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(versionBytesBefore)),
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(currentVersionPath))));
        Assert.Equal(
            versionsBefore,
            (await store.ListVersionsAsync(note.NoteId)).Count);
        Assert.Equal(
            filesBefore,
            Directory
                .EnumerateFiles(versionDirectory, "*.json", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray());
        var pending = Assert.Single(
            Directory.EnumerateFiles(
                versionDirectory,
                "*.json.pending",
                SearchOption.TopDirectoryOnly));
        var failedVersionId = Guid.Parse(
            Path.GetFileNameWithoutExtension(
                Path.GetFileNameWithoutExtension(pending)));
        await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
            store.LoadVersionAsync(note.NoteId, failedVersionId));

        var retried = await store.SaveAsync(
            note.NoteId,
            "失败发布",
            "成功正文");
        Assert.NotEqual(seeded.CurrentVersionId, retried.CurrentVersionId);
        var versionsAfterRetry = await store.ListVersionsAsync(note.NoteId);
        Assert.Equal(versionsBefore + 1, versionsAfterRetry.Count);
        Assert.Contains(
            versionsAfterRetry,
            version => version.VersionId == retried.CurrentVersionId);
        Assert.DoesNotContain(
            versionsAfterRetry,
            version => version.VersionId == failedVersionId);
        var retriedVersion = await store.LoadVersionAsync(
            note.NoteId,
            retried.CurrentVersionId);
        Assert.Equal("成功正文", retriedVersion.Markdown);
        Assert.Equal(
            filesBefore.Length + 1,
            Directory
                .EnumerateFiles(versionDirectory, "*.json", SearchOption.TopDirectoryOnly)
                .Count());
        Assert.Equal(
            "成功正文",
            (await new LocalNoteStore(_root).LoadAsync(note.NoteId)).Markdown);
    }

    [Fact]
    public async Task InterruptedVersionPublishRecoversCurrentPendingOnReopen()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("中断发布");
        var seeded = await store.SaveAsync(
            note.NoteId,
            "中断发布",
            "已发布正文");
        var versionDirectory = Path.Combine(
            _root,
            "notes",
            note.NoteId.ToString("N"),
            "versions");
        var publishedPath = Path.Combine(
            versionDirectory,
            seeded.CurrentVersionId.ToString("N") + ".json");
        var pendingPath = publishedPath + ".pending";
        File.Move(publishedPath, pendingPath);

        var reopened = new LocalNoteStore(_root);
        var loaded = await reopened.LoadAsync(note.NoteId);
        Assert.Equal(seeded.CurrentVersionId, loaded.CurrentVersionId);
        Assert.True(File.Exists(publishedPath));
        Assert.False(File.Exists(pendingPath));
        var version = await reopened.LoadVersionAsync(
            note.NoteId,
            seeded.CurrentVersionId);
        Assert.Equal("已发布正文", version.Markdown);
        Assert.Contains(
            await reopened.ListVersionsAsync(note.NoteId),
            item => item.VersionId == seeded.CurrentVersionId);
    }

    [Fact]
    public async Task ReplacingHandwritingWriteFailureKeepsCurrentVersionAndCanRetry()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("替换失败重试");
        var seeded = await store.SaveAsync(
            note.NoteId,
            "替换失败重试",
            "开头正文\n\n结尾正文");
        const string ink =
            """{"SchemaVersion":1,"Width":320,"Height":180,"Strokes":[[{"X":12,"Y":24,"Pressure":0.25}]]}""";
        var inserted = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1]),
            ink,
            "板书",
            320,
            180,
            expectedCurrentVersionId: seeded.CurrentVersionId,
            insertMarkerAtIndex: "开头正文".Length,
            markerWidth: 320,
            markerHeight: 180);
        var oldPreview = inserted.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        var oldSource = LocalInkMaterialPairing.ResolveSource(
            oldPreview.MaterialId,
            inserted.Materials);
        var oldMaterialIds = inserted.Materials
            .Select(material => material.MaterialId)
            .ToArray();
        var oldPreviewBytes = await File.ReadAllBytesAsync(
            Path.Combine(_root, oldPreview.RelativePath));
        var oldSourceBytes = await File.ReadAllBytesAsync(
            Path.Combine(_root, oldSource.RelativePath));
        var editedInk = LocalInkDocumentCodec.Serialize(
            LocalInkDocumentCodec.Parse(ink) with
            {
                Width = 400,
                Height = 300,
            });

        store.BeforeWriteForTest = stage =>
        {
            if (stage == LocalNoteStoreWriteStage.Note)
            {
                throw new IOException("模拟替换后的当前笔记指针写入失败");
            }
        };
        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                store.AddHandwritingAsync(
                    note.NoteId,
                    new MemoryStream([0x89, 0x50, 0x4E, 0x47, 2]),
                    editedInk,
                    "板书",
                    400,
                    300,
                    expectedCurrentVersionId: inserted.CurrentVersionId,
                    replaceHandwritingMaterialId: oldPreview.MaterialId,
                    markerWidth: 400,
                    markerHeight: 300));
        }
        finally
        {
            store.BeforeWriteForTest = null;
        }

        var afterFailure = await store.LoadAsync(note.NoteId);
        Assert.Equal(inserted.CurrentVersionId, afterFailure.CurrentVersionId);
        Assert.Equal(inserted.Markdown, afterFailure.Markdown);
        Assert.Equal(
            oldMaterialIds,
            afterFailure.Materials.Select(material => material.MaterialId));
        Assert.Equal(
            oldPreviewBytes,
            await File.ReadAllBytesAsync(Path.Combine(_root, oldPreview.RelativePath)));
        Assert.Equal(
            oldSourceBytes,
            await File.ReadAllBytesAsync(Path.Combine(_root, oldSource.RelativePath)));

        var retried = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 2]),
            editedInk,
            "板书",
            400,
            300,
            expectedCurrentVersionId: inserted.CurrentVersionId,
            replaceHandwritingMaterialId: oldPreview.MaterialId,
            markerWidth: 400,
            markerHeight: 300);
        Assert.NotEqual(inserted.CurrentVersionId, retried.CurrentVersionId);
        var newPreview = retried.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        Assert.Equal(400, newPreview.Width);
        Assert.Equal(300, newPreview.Height);
        Assert.Contains(
            NativeNoteDocumentLayout.CreateMarker(
                newPreview.MaterialId,
                400,
                300),
            retried.Markdown,
            StringComparison.Ordinal);
        var historical = await store.LoadVersionAsync(
            note.NoteId,
            inserted.CurrentVersionId);
        Assert.Equal(oldMaterialIds, historical.MaterialIds);
    }

    [Fact]
    public async Task RepeatedHandwritingNamesPairByFixedVersionMaterialOrder()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("重复手写名称");
        await store.AddHandwritingAsync(
            note.NoteId, new MemoryStream([1, 2, 3]),
            "{\"SchemaVersion\":1,\"Width\":320,\"Height\":180,\"Strokes\":[[{\"X\":10,\"Y\":20,\"Pressure\":0.2}]]}",
            "同名笔迹", 320, 180);
        var latest = await store.AddHandwritingAsync(
            note.NoteId, new MemoryStream([4, 5, 6]),
            "{\"SchemaVersion\":1,\"Width\":320,\"Height\":180,\"Strokes\":[[{\"X\":90,\"Y\":100,\"Pressure\":0.8}]]}",
            "同名笔迹", 320, 180);
        var files = await store.ResolveVersionMaterialsAsync(note.NoteId, latest.CurrentVersionId);
        var previews = files.Where(file => file.Material.Kind == LocalNoteMaterialKind.Handwriting).ToArray();

        Assert.Equal(2, previews.Length);
        foreach (var preview in previews)
        {
            var source = LocalInkMaterialPairing.ResolveSource(
                preview.Material.MaterialId,
                files.Select(file => file.Material).ToArray());
            var sourceFile = files.Single(file => file.Material.MaterialId == source.MaterialId);
            var ink = LocalInkDocumentCodec.Parse(await File.ReadAllTextAsync(sourceFile.AbsolutePath));
            var expectedX = preview.Material.ContentSha256 == Convert.ToHexString(SHA256.HashData([1, 2, 3])).ToLowerInvariant()
                ? 10d
                : 90d;
            Assert.Equal(expectedX, ink.Strokes[0].Points[0].X);
        }
    }

    [Fact]
    public async Task RepeatedEditsWithSameDisplayNameKeepEachPreviewBoundToItsOwnSource()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("重复编辑手写");
        LocalNoteDocument latest = note;
        var expectedXByPreviewId = new Dictionary<Guid, double>();

        for (var edit = 0; edit < 4; edit++)
        {
            var x = 10d + edit * 25;
            var ink = $"{{\"SchemaVersion\":1,\"Width\":320,\"Height\":180,\"Strokes\":[[{{\"X\":{x},\"Y\":20,\"Pressure\":0.5}}]]}}";
            var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, (byte)edit };
            latest = await store.AddHandwritingAsync(
                note.NoteId,
                new MemoryStream(png),
                ink,
                "同名笔迹",
                320,
                180,
                expectedCurrentVersionId: latest.CurrentVersionId);
            var preview = latest.Materials.Single(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting
                && material.ContentSha256 == Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant());
            expectedXByPreviewId.Add(preview.MaterialId, x);
        }

        var versionFiles = await store.ResolveVersionMaterialsAsync(note.NoteId, latest.CurrentVersionId);
        var materials = versionFiles.Select(file => file.Material).ToArray();
        var previews = materials.Where(material => material.Kind == LocalNoteMaterialKind.Handwriting).ToArray();
        Assert.Equal(4, previews.Length);

        foreach (var preview in previews)
        {
            var source = LocalInkMaterialPairing.ResolveSource(preview.MaterialId, materials);
            var sourceFile = versionFiles.Single(file => file.Material.MaterialId == source.MaterialId);
            var ink = LocalInkDocumentCodec.Parse(await File.ReadAllTextAsync(sourceFile.AbsolutePath));
            Assert.Equal(expectedXByPreviewId[preview.MaterialId], ink.Strokes[0].Points[0].X);
        }
    }

    [Fact]
    public async Task MissingMaterialFailsExportInsteadOfDroppingData()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync();
        var withPhoto = await store.AddMaterialsAsync(note.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(Encoding.UTF8.GetBytes("photo")),
                "a.png",
                LocalNoteMaterialKind.Photo),
        ]);
        var materialPath = Path.Combine(_root, withPhoto.Materials.Single().RelativePath);
        File.Delete(materialPath);

        await Assert.ThrowsAsync<LocalNoteStoreException>(() => store.ExportAsync(
            note.NoteId,
            withPhoto.CurrentVersionId,
            Path.Combine(_root, "exports", "broken.zip")));
    }

    [Fact]
    public async Task HistoricalVersionExportAndPackageImportPreserveFixedTextAndMaterials()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("原始标题");
        var photoBytes = Encoding.UTF8.GetBytes("historical-photo");
        var withPhoto = await store.AddMaterialsAsync(note.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(photoBytes),
                "history.png",
                LocalNoteMaterialKind.Photo,
                "image/png",
                Width: 1280,
                Height: 720),
        ]);
        var historical = await store.SaveAsync(note.NoteId, "历史标题", "历史固定正文");
        await store.SaveAsync(note.NoteId, "当前标题", "当前正文");

        var exportPath = Path.Combine(_root, "exports", "historical.pimnote.zip");
        var exported = await store.ExportAsync(note.NoteId, historical.CurrentVersionId, exportPath);
        using (var archive = ZipFile.OpenRead(exportPath))
        using (var reader = new StreamReader(archive.GetEntry("note.md")!.Open(), Encoding.UTF8))
        {
            Assert.Equal("历史固定正文", await reader.ReadToEndAsync());
        }

        Assert.Equal(historical.CurrentVersionId, exported.VersionId);
        var importRoot = Path.Combine(_root, "imported-library");
        var imported = await new LocalNoteStore(importRoot).ImportAsync(exportPath);

        Assert.Equal("历史标题", imported.Title);
        Assert.Single(imported.Materials);
        Assert.Equal(1280, imported.Materials[0].Width);
        Assert.Equal(720, imported.Materials[0].Height);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(photoBytes)).ToLowerInvariant(),
            imported.Materials[0].ContentSha256);
        var importedStore = new LocalNoteStore(importRoot);
        var importedNote = await importedStore.LoadAsync(imported.NoteId);
        Assert.Equal("历史固定正文", importedNote.Markdown);
        var importedVersion = await importedStore.LoadVersionAsync(
            imported.NoteId,
            importedNote.CurrentVersionId);
        Assert.Equal(LocalNoteCheckpointReason.ImportedPackage, importedVersion.Reason);
        Assert.Single(importedVersion.MaterialIds);

        var sourceVersionId = importedNote.CurrentVersionId;
        var restored = await importedStore.RestoreVersionAsync(
            imported.NoteId,
            sourceVersionId);
        Assert.Equal("历史固定正文", restored.Markdown);
        Assert.NotEqual(sourceVersionId, restored.CurrentVersionId);
        Assert.Equal(
            "历史固定正文",
            (await importedStore.LoadVersionAsync(imported.NoteId, sourceVersionId)).Markdown);
    }

    [Fact]
    public async Task RestoringEarlierVersionKeepsLaterVersionMaterialsExportable()
    {
        var store = new LocalNoteStore(_root);
        var initial = await store.CreateAsync("版本材料");
        var withPhoto = await store.AddMaterialsAsync(initial.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(Encoding.UTF8.GetBytes("fixed-photo")),
                "fixed.png",
                LocalNoteMaterialKind.Photo,
                "image/png"),
        ]);

        var restored = await store.RestoreVersionAsync(initial.NoteId, initial.CurrentVersionId);
        Assert.Empty(restored.Materials);

        var generatedVersionPath = Path.Combine(_root, "exports", "later-version.pimnote.zip");
        var exported = await store.ExportAsync(initial.NoteId, withPhoto.CurrentVersionId, generatedVersionPath);
        Assert.Equal(withPhoto.CurrentVersionId, exported.VersionId);
        Assert.Single(exported.Materials);

        using var archive = ZipFile.OpenRead(generatedVersionPath);
        Assert.Single(archive.Entries, entry =>
            entry.FullName.StartsWith("materials/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportRejectsTamperedMaterialWithoutCreatingPartialNote()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("防篡改");
        var withPhoto = await store.AddMaterialsAsync(note.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(Encoding.UTF8.GetBytes("original")),
                "photo.png",
                LocalNoteMaterialKind.Photo,
                "image/png"),
        ]);
        var exportPath = Path.Combine(_root, "exports", "tampered.pimnote.zip");
        await store.ExportAsync(note.NoteId, withPhoto.CurrentVersionId, exportPath);

        using (var archive = ZipFile.Open(exportPath, ZipArchiveMode.Update))
        {
            var material = archive.Entries.Single(entry =>
                entry.FullName.StartsWith("materials/", StringComparison.Ordinal));
            material.Delete();
            var replacement = archive.CreateEntry(material.FullName);
            await using var stream = replacement.Open();
            await stream.WriteAsync(Encoding.UTF8.GetBytes("tampered"));
        }

        var importRoot = Path.Combine(_root, "tamper-target");
        var importStore = new LocalNoteStore(importRoot);
        await Assert.ThrowsAsync<LocalNoteStoreException>(() => importStore.ImportAsync(exportPath));
        Assert.Empty(await importStore.ListAsync());
    }

    [Fact]
    public async Task ImportRejectsCompressedMetadataBombAndPreservesExistingLibrary()
    {
        var sourceStore = new LocalNoteStore(Path.Combine(_root, "metadata-source"));
        var source = await sourceStore.CreateAsync("元数据压缩炸弹");
        var packagePath = Path.Combine(_root, "exports", "metadata-bomb.pimnote.zip");
        await sourceStore.ExportAsync(source.NoteId, source.CurrentVersionId, packagePath);

        string versionJson;
        using (var archive = ZipFile.OpenRead(packagePath))
        {
            using var reader = new StreamReader(
                archive.GetEntry("version.json")!.Open(),
                Encoding.UTF8);
            versionJson = await reader.ReadToEndAsync();
        }

        await ReplaceZipEntryAsync(
            packagePath,
            "version.json",
            versionJson + new string(' ', 2 * 1024 * 1024));

        var libraryRoot = Path.Combine(_root, "metadata-target");
        var existingStore = new LocalNoteStore(libraryRoot);
        var existing = await existingStore.CreateAsync("保留笔记");
        var limitedStore = new LocalNoteStore(
            libraryRoot,
            new LocalNoteImportLimits
            {
                MaxMetadataEntryBytes = 64 * 1024,
            });

        await Assert.ThrowsAsync<LocalNoteStoreException>(() => limitedStore.ImportAsync(packagePath));

        var preserved = await existingStore.LoadAsync(existing.NoteId);
        Assert.Equal("保留笔记", preserved.Title);
        Assert.Single(await existingStore.ListAsync());
    }

    [Fact]
    public async Task ImportRejectsMaterialDocumentAndArchiveCountLimitsBeforeCommit()
    {
        var sourceRoot = Path.Combine(_root, "limits-source");
        var sourceStore = new LocalNoteStore(sourceRoot);
        var source = await sourceStore.CreateAsync("限制");
        await sourceStore.SaveAsync(source.NoteId, "限制", new string('x', 4096));
        var withPhoto = await sourceStore.AddMaterialsAsync(source.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(Encoding.UTF8.GetBytes("0123456789abcdef")),
                "photo.png",
                LocalNoteMaterialKind.Photo,
                "image/png"),
        ]);
        var packagePath = Path.Combine(_root, "exports", "limits.pimnote.zip");
        await sourceStore.ExportAsync(source.NoteId, withPhoto.CurrentVersionId, packagePath);

        await AssertImportRejectedWithoutNotesAsync(
            packagePath,
            new LocalNoteImportLimits { MaxDocumentEntryBytes = 1024 },
            "document");
        await AssertImportRejectedWithoutNotesAsync(
            packagePath,
            new LocalNoteImportLimits { MaxMaterialEntryBytes = 8 },
            "material");
        await AssertImportRejectedWithoutNotesAsync(
            packagePath,
            new LocalNoteImportLimits { MaxArchiveEntries = 2 },
            "entry-count");
    }

    [Fact]
    public async Task ImportRejectsDuplicateCriticalEntryAndBadShortDigest()
    {
        var sourceStore = new LocalNoteStore(Path.Combine(_root, "duplicate-source"));
        var source = await sourceStore.CreateAsync("重复项");
        var packagePath = Path.Combine(_root, "exports", "duplicate.pimnote.zip");
        await sourceStore.ExportAsync(source.NoteId, source.CurrentVersionId, packagePath);

        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Update))
        {
            var duplicate = archive.CreateEntry("version.json");
            await using var stream = duplicate.Open();
            await stream.WriteAsync(Encoding.UTF8.GetBytes("{}"));
        }

        await AssertImportRejectedWithoutNotesAsync(
            packagePath,
            LocalNoteImportLimits.Default,
            "duplicate");

        var digestPackagePath = Path.Combine(_root, "exports", "short-digest.pimnote.zip");
        var digestSource = await sourceStore.CreateAsync("坏摘要");
        var photo = await sourceStore.AddMaterialsAsync(digestSource.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(Encoding.UTF8.GetBytes("digest-material")),
                "digest.png",
                LocalNoteMaterialKind.Photo,
                "image/png"),
        ]);
        await sourceStore.ExportAsync(digestSource.NoteId, photo.CurrentVersionId, digestPackagePath);
        await ModifyZipJsonAsync(
            digestPackagePath,
            "bundle-manifest.json",
            root => root["materials"]![0]!["contentSha256"] = "abc");

        await AssertImportRejectedWithoutNotesAsync(
            digestPackagePath,
            LocalNoteImportLimits.Default,
            "short-digest");
    }

    [Fact]
    public async Task ImportRejectsStreamLongerThanManifestAndRollsBackEarlierMaterials()
    {
        var sourceStore = new LocalNoteStore(Path.Combine(_root, "stream-source"));
        var source = await sourceStore.CreateAsync("流上限");
        var withMaterials = await sourceStore.AddMaterialsAsync(source.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(Encoding.UTF8.GetBytes("first-material")),
                "first.png",
                LocalNoteMaterialKind.Photo,
                "image/png"),
            new LocalNoteMaterialInput(
                new MemoryStream(Encoding.UTF8.GetBytes("second-material")),
                "second.png",
                LocalNoteMaterialKind.Photo,
                "image/png"),
        ]);
        var packagePath = Path.Combine(_root, "exports", "stream-limit.pimnote.zip");
        await sourceStore.ExportAsync(source.NoteId, withMaterials.CurrentVersionId, packagePath);

        long metadataBytes;
        long firstMaterialBytes;
        using (var archive = ZipFile.OpenRead(packagePath))
        {
            metadataBytes = archive.GetEntry("version.json")!.Length
                + archive.GetEntry("bundle-manifest.json")!.Length
                + archive.GetEntry("note.md")!.Length;
            firstMaterialBytes = archive.Entries
                .Where(entry => entry.FullName.StartsWith("materials/", StringComparison.Ordinal))
                .OrderBy(entry => entry.FullName, StringComparer.Ordinal)
                .First()
                .Length;
        }

        var libraryRoot = Path.Combine(_root, "stream-target");
        var existingStore = new LocalNoteStore(libraryRoot);
        var existing = await existingStore.CreateAsync("原有笔记");
        var limitedStore = new LocalNoteStore(
            libraryRoot,
            new LocalNoteImportLimits
            {
                MaxTotalUncompressedBytes = metadataBytes + firstMaterialBytes,
            });

        await Assert.ThrowsAsync<LocalNoteStoreException>(() => limitedStore.ImportAsync(packagePath));

        Assert.Equal("原有笔记", (await existingStore.LoadAsync(existing.NoteId)).Title);
        Assert.Single(await existingStore.ListAsync());
        var materialsRoot = Path.Combine(libraryRoot, "materials");
        Assert.True(!Directory.Exists(materialsRoot) || !Directory.EnumerateFiles(
            materialsRoot,
            "*",
            SearchOption.AllDirectories).Any());

        var manifestLengthPackage = Path.Combine(_root, "exports", "manifest-length.pimnote.zip");
        await sourceStore.ExportAsync(source.NoteId, withMaterials.CurrentVersionId, manifestLengthPackage);
        await ModifyZipJsonAsync(
            manifestLengthPackage,
            "bundle-manifest.json",
            root => root["materials"]![0]!["length"] = 4);
        await AssertImportRejectedWithoutNotesAsync(
            manifestLengthPackage,
            LocalNoteImportLimits.Default,
            "stream-overrun");
    }

    [Fact]
    public void DefaultImportLimitsAccommodateLongRecordingPackages()
    {
        Assert.True(LocalNoteImportLimits.Default.MaxMaterialEntryBytes >= 4L * 1024 * 1024 * 1024);
        Assert.True(LocalNoteImportLimits.Default.MaxTotalUncompressedBytes >= 8L * 1024 * 1024 * 1024);
        Assert.True(LocalNoteImportLimits.Default.MaxArchiveEntries >= 1024);
    }

    [Fact]
    public async Task EmptyMaterialAndUnknownNoteFailClearly()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync();

        await Assert.ThrowsAsync<LocalNoteStoreException>(() => store.AddMaterialsAsync(note.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(),
                "empty.png",
                LocalNoteMaterialKind.Photo),
        ]));
        await Assert.ThrowsAsync<LocalNoteStoreException>(() => store.LoadAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task CorruptedFixedVersionIsRejectedInsteadOfLoadedSilently()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("完整性");
        var versionPath = Path.Combine(
            _root,
            "notes",
            note.NoteId.ToString("N"),
            "versions",
            note.CurrentVersionId.ToString("N") + ".json");
        var version = JsonNode.Parse(await File.ReadAllTextAsync(versionPath))!;
        version["documentSha256"] = new string('0', 64);
        await File.WriteAllTextAsync(versionPath, version.ToJsonString());

        await Assert.ThrowsAsync<LocalNoteStoreException>(
            () => store.LoadVersionAsync(note.NoteId, note.CurrentVersionId));
        await Assert.ThrowsAsync<LocalNoteStoreException>(
            () => store.LoadAsync(note.NoteId));
    }

    [Fact]
    public async Task PublishFailureKeepsPreviousPointerAndRetryAddsOneReadableVersion()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("发布回滚");
        var seeded = await store.SaveAsync(
            note.NoteId,
            "发布回滚",
            "开头正文\n\n结尾正文");
        const string ink =
            """{"SchemaVersion":1,"Width":320,"Height":240,"Strokes":[[{"X":12,"Y":24,"Pressure":0.25}]]}""";
        var inserted = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1]),
            ink,
            "板书",
            320,
            240,
            expectedCurrentVersionId: seeded.CurrentVersionId,
            insertMarkerAtIndex: "开头正文".Length,
            markerWidth: 320,
            markerHeight: 240);
        var preview = inserted.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        var source = LocalInkMaterialPairing.ResolveSource(
            preview.MaterialId,
            inserted.Materials);
        var oldMaterialIds = inserted.Materials
            .Select(material => material.MaterialId)
            .ToArray();
        var oldPreviewBytes = await File.ReadAllBytesAsync(
            Path.Combine(_root, preview.RelativePath));
        var oldSourceBytes = await File.ReadAllBytesAsync(
            Path.Combine(_root, source.RelativePath));
        var versionDirectory = Path.Combine(
            _root,
            "notes",
            note.NoteId.ToString("N"),
            "versions");
        var versionsBefore = (await store.ListVersionsAsync(note.NoteId)).Count;
        var notePath = Path.Combine(
            _root,
            "notes",
            note.NoteId.ToString("N"),
            "note.json");
        var noteBytesBefore = await File.ReadAllBytesAsync(notePath);
        var resizedInk = LocalInkDocumentCodec.Serialize(
            LocalInkDocumentCodec.Parse(ink) with
            {
                Width = 400,
                Height = 300,
            });

        store.BeforeWriteForTest = stage =>
        {
            if (stage == LocalNoteStoreWriteStage.Publish)
            {
                throw new IOException("模拟固定版本发布改名失败");
            }
        };
        await Assert.ThrowsAsync<IOException>(() =>
            store.ResizeHandwritingAsync(
                note.NoteId,
                preview.MaterialId,
                new MemoryStream([0x89, 0x50, 0x4E, 0x47, 2]),
                resizedInk,
                400,
                300,
                expectedCurrentVersionId: inserted.CurrentVersionId));
        store.BeforeWriteForTest = null;

        var pendingPath = Assert.Single(
            Directory.EnumerateFiles(
                versionDirectory,
                "*.json.pending",
                SearchOption.TopDirectoryOnly));
        var failedVersionId = Guid.Parse(
            Path.GetFileNameWithoutExtension(
                Path.GetFileNameWithoutExtension(pendingPath)));
        var reopenedStore = new LocalNoteStore(_root);
        var afterFailure = await reopenedStore.LoadAsync(note.NoteId);
        Assert.Equal(inserted.CurrentVersionId, afterFailure.CurrentVersionId);
        Assert.Equal(inserted.Markdown, afterFailure.Markdown);
        Assert.Equal(
            oldMaterialIds,
            afterFailure.Materials.Select(material => material.MaterialId));
        Assert.Equal(
            versionsBefore,
            (await reopenedStore.ListVersionsAsync(note.NoteId)).Count);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(noteBytesBefore)),
            Convert.ToHexString(SHA256.HashData(
                await File.ReadAllBytesAsync(notePath))));
        Assert.Equal(
            oldPreviewBytes,
            await File.ReadAllBytesAsync(Path.Combine(_root, preview.RelativePath)));
        Assert.Equal(
            oldSourceBytes,
            await File.ReadAllBytesAsync(Path.Combine(_root, source.RelativePath)));
        await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
            reopenedStore.LoadVersionAsync(note.NoteId, failedVersionId));

        var retried = await reopenedStore.ResizeHandwritingAsync(
            note.NoteId,
            preview.MaterialId,
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 2]),
            resizedInk,
            400,
            300,
            expectedCurrentVersionId: inserted.CurrentVersionId);
        Assert.Equal(
            versionsBefore + 1,
            (await reopenedStore.ListVersionsAsync(note.NoteId)).Count);
        var retriedPreview = Assert.Single(
            retried.Materials,
            material => material.Kind == LocalNoteMaterialKind.Handwriting);
        Assert.Equal(400, retriedPreview.Width);
        Assert.Equal(300, retriedPreview.Height);
        Assert.Contains(
            NativeNoteDocumentLayout.CreateMarker(
                retriedPreview.MaterialId,
                400,
                300),
            retried.Markdown,
            StringComparison.Ordinal);
        var oldVersion = await reopenedStore.LoadVersionAsync(
            note.NoteId,
            inserted.CurrentVersionId);
        Assert.Equal(oldMaterialIds, oldVersion.MaterialIds);
        Assert.Equal(inserted.Markdown, oldVersion.Markdown);
        Assert.Equal(
            oldPreviewBytes,
            await File.ReadAllBytesAsync(Path.Combine(_root, preview.RelativePath)));
        Assert.Equal(
            oldSourceBytes,
            await File.ReadAllBytesAsync(Path.Combine(_root, source.RelativePath)));
    }

    [Fact]
    public async Task CorruptNoteStaysVisibleWithReadFailureAndRecoversAfterRetry()
    {
        var store = new LocalNoteStore(_root);
        var healthy = await store.CreateAsync("完好笔记");
        var damaged = await store.CreateAsync("损坏笔记");
        var notePath = Path.Combine(
            _root,
            "notes",
            damaged.NoteId.ToString("N"),
            "note.json");
        var original = await File.ReadAllTextAsync(notePath);
        await File.WriteAllTextAsync(notePath, "{ not valid json");

        var failed = await store.ListWithFailuresAsync(
            null,
            LocalNoteSort.UpdatedAtDescending);

        Assert.Equal(2, failed.Notes.Count);
        var failure = Assert.Single(failed.Failures);
        Assert.Equal(damaged.NoteId, failure.NoteId);
        var damagedRow = failed.Notes.Single(summary => summary.NoteId == damaged.NoteId);
        Assert.NotNull(damagedRow.ReadError);
        Assert.Contains("损坏", damagedRow.ReadError, StringComparison.Ordinal);
        Assert.Contains(healthy.NoteId, failed.Notes.Select(summary => summary.NoteId));

        await File.WriteAllTextAsync(notePath, original);
        var recovered = await store.ListWithFailuresAsync(
            null,
            LocalNoteSort.UpdatedAtDescending);

        Assert.Empty(recovered.Failures);
        Assert.Equal(2, recovered.Notes.Count);
        Assert.All(recovered.Notes, summary => Assert.Null(summary.ReadError));
    }

    [Fact]
    public async Task MissingFixedVersionStaysVisibleWithAReadFailure()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("缺失固定版本");
        var versionPath = Path.Combine(
            _root,
            "notes",
            note.NoteId.ToString("N"),
            "versions",
            note.CurrentVersionId.ToString("N") + ".json");
        File.Delete(versionPath);

        var listed = await store.ListWithFailuresAsync(
            null,
            LocalNoteSort.UpdatedAtDescending);

        var summary = Assert.Single(listed.Notes);
        Assert.Equal(note.NoteId, summary.NoteId);
        Assert.NotNull(summary.ReadError);
        Assert.Contains("固定版本缺失", summary.ReadError, StringComparison.Ordinal);
        var failure = Assert.Single(listed.Failures);
        Assert.Equal(note.NoteId, failure.NoteId);
        await Assert.ThrowsAsync<LocalNoteStoreException>(() => store.LoadAsync(note.NoteId));
    }

    [Fact]
    public async Task MissingNoteMetadataFileStaysVisibleWithAReadFailure()
    {
        var store = new LocalNoteStore(_root);
        var healthy = await store.CreateAsync("完好笔记");
        var damaged = await store.CreateAsync("元数据缺失");
        var notePath = Path.Combine(
            _root,
            "notes",
            damaged.NoteId.ToString("N"),
            "note.json");
        var original = await File.ReadAllTextAsync(notePath);
        File.Delete(notePath);

        var listed = await store.ListWithFailuresAsync(
            null,
            LocalNoteSort.UpdatedAtDescending);

        Assert.Equal(2, listed.Notes.Count);
        var summary = Assert.Single(
            listed.Notes,
            note => note.NoteId == damaged.NoteId);
        Assert.NotNull(summary.ReadError);
        var failure = Assert.Single(listed.Failures);
        Assert.Equal(damaged.NoteId, failure.NoteId);
        Assert.Contains(
            healthy.NoteId,
            listed.Notes.Select(note => note.NoteId));

        await File.WriteAllTextAsync(notePath, original);
        var recovered = await store.ListWithFailuresAsync(
            null,
            LocalNoteSort.UpdatedAtDescending);

        Assert.Empty(recovered.Failures);
        Assert.All(recovered.Notes, note => Assert.Null(note.ReadError));
        Assert.Equal(2, recovered.Notes.Count);

        // A removed note directory is a deliberate deletion, so it must not come
        // back as a phantom read-failure row.
        Directory.Delete(
            Path.Combine(_root, "notes", damaged.NoteId.ToString("N")),
            recursive: true);
        var afterDelete = await store.ListWithFailuresAsync(
            null,
            LocalNoteSort.UpdatedAtDescending);

        Assert.Empty(afterDelete.Failures);
        var remaining = Assert.Single(afterDelete.Notes);
        Assert.Equal(healthy.NoteId, remaining.NoteId);
    }

    [Fact]
    public void WaveWriterFinalizesHeaderDurationAndPeakFromActualPcm()
    {
        var path = Path.Combine(_root, "recording.wav");
        using var writer = new WavePcmWriter(path, sampleRate: 16_000, channels: 1, bitsPerSample: 16);
        var samples = new short[] { 0, 8192, -16384, 32767 };
        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        writer.Append(bytes);
        writer.Append([1]);
        var result = writer.Complete();

        Assert.Equal(8, result.DataBytes);
        Assert.Equal(TimeSpan.FromMilliseconds(0.25), result.Duration);
        Assert.Equal(1, result.PeakLevel);
        var wave = File.ReadAllBytes(path);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wave, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wave, 8, 4));
        Assert.Equal(wave.Length - 8, BitConverter.ToInt32(wave, 4));
        Assert.Equal(8, BitConverter.ToInt32(wave, 40));
        Assert.Equal(bytes, wave[44..]);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static byte[] CreateSyntheticWave(int sampleCount)
    {
        const int sampleRate = 16000;
        const short channels = 1;
        const short bits = 16;
        var dataLength = sampleCount * channels * bits / 8;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataLength);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * bits / 8);
        writer.Write((short)(channels * bits / 8));
        writer.Write(bits);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataLength);
        for (var index = 0; index < sampleCount; index++)
        {
            var sample = (short)(Math.Sin(index * 2 * Math.PI * 440 / sampleRate) * 8000);
            writer.Write(sample);
        }

        writer.Flush();
        return stream.ToArray();
    }

    private async Task AssertImportRejectedWithoutNotesAsync(
        string packagePath,
        LocalNoteImportLimits limits,
        string scenario)
    {
        var libraryRoot = Path.Combine(_root, "rejected-" + scenario + "-" + Guid.NewGuid().ToString("N"));
        var store = new LocalNoteStore(libraryRoot, limits);
        await Assert.ThrowsAsync<LocalNoteStoreException>(() => store.ImportAsync(packagePath));
        Assert.Empty(await store.ListAsync());
    }

    private static async Task ReplaceZipEntryAsync(
        string packagePath,
        string entryName,
        string content)
    {
        using var archive = ZipFile.Open(packagePath, ZipArchiveMode.Update);
        archive.GetEntry(entryName)?.Delete();
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await using var writer = new StreamWriter(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync(content);
    }

    private static async Task ModifyZipJsonAsync(
        string packagePath,
        string entryName,
        Action<JsonNode> modify)
    {
        string json;
        using (var archive = ZipFile.OpenRead(packagePath))
        {
            await using var stream = archive.GetEntry(entryName)!.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            json = await reader.ReadToEndAsync();
        }

        var root = JsonNode.Parse(json)
            ?? throw new InvalidOperationException("测试包 JSON 为空。");
        modify(root);
        await ReplaceZipEntryAsync(packagePath, entryName, root.ToJsonString());
    }

    private static void AssertInkUnknownFields(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(
            "windows-ink-v1",
            root.GetProperty("futureRoot").GetProperty("owner").GetString());
        Assert.Equal(
            "red-thin",
            root.GetProperty("strokeStyles")[0].GetProperty("futureStyle").GetString());
        Assert.Equal(
            "blue-thick",
            root.GetProperty("strokeStyles")[1].GetProperty("futureStyle").GetString());
        Assert.Equal(1, root.GetProperty("strokes")[0].GetProperty("futureStroke").GetInt32());
        Assert.Equal(2, root.GetProperty("strokes")[1].GetProperty("futureStroke").GetInt32());
        Assert.Equal(
            new[] { 1, 2 },
            root.GetProperty("strokes")[0].GetProperty("points")[1]
                .GetProperty("futurePoint").EnumerateArray()
                .Select(value => value.GetInt32()));
    }
}
