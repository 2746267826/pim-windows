using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Xunit.Sdk;

namespace Pim.Client.Tests;

/// <summary>
/// e139 固定包时钟（本机切片）：新冻结版本的 <c>note.updatedAtMillis</c> 来自该版本
/// 持久化的内容保存时间；结束记录只冻结、不改内容时沿用草稿的编辑时钟，
/// 结束记录同时保存新内容才推进。历史冻结版本与未知值不补写该字段，
/// 之后修改草稿也不得改变已冻结版本的包字节。
/// </summary>
public sealed class NativeNoteFrozenBundleClockTests : IDisposable
{
    private static readonly DateTimeOffset CreatedAt =
        new(2026, 11, 3, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset DraftSavedAt =
        new(2026, 11, 3, 2, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset RecordingSavedAt =
        new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FinalizedAt =
        new(2026, 11, 20, 1, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LaterDraftAt =
        new(2026, 11, 25, 2, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-frozen-bundle-clock-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FinalizeWithoutNewContentKeepsDraftEditClockInVersionAndBundle()
    {
        var now = CreatedAt;
        var store = new LocalNoteStore(_root, clock: () => now);
        var note = await store.CreateAsync("甲·正文定位");

        now = DraftSavedAt;
        var saved = await store.SaveAsync(note.NoteId, "甲·正文定位", "梯度下降 学习率");
        Assert.Equal(DraftSavedAt, saved.UpdatedAt);

        now = FinalizedAt;
        var finished = await store.FinalizeAsync(saved.NoteId, saved.Title, saved.Markdown);

        // 冻结本身不推进内容编辑时钟：note.json 仍是草稿保存时刻。
        Assert.Equal(DraftSavedAt, finished.UpdatedAt);
        var finishedVersion = await store.LoadVersionAsync(
            finished.NoteId,
            finished.CurrentVersionId);
        Assert.Equal(FinalizedAt, finishedVersion.CreatedAt);

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(finished.NoteId, finished.CurrentVersionId);
        using var input = JsonDocument.Parse(bundle.InputJson);
        var root = input.RootElement;
        var bundleNote = root.GetProperty("note");
        Assert.Equal(
            FinalizedAt.ToUnixTimeMilliseconds(),
            root.GetProperty("createdAtMillis").GetInt64());
        Assert.Equal(
            FinalizedAt.ToUnixTimeMilliseconds(),
            bundleNote.GetProperty("revision").GetInt64());
        Assert.Equal(
            CreatedAt.ToUnixTimeMilliseconds(),
            bundleNote.GetProperty("createdAtMillis").GetInt64());
        if (!bundleNote.TryGetProperty("updatedAtMillis", out var updatedAtMillis))
        {
            throw new XunitException(
                "仅冻结的结束版本缺 note.updatedAtMillis，服务端会把它读成未知。");
        }
        Assert.Equal(
            DraftSavedAt.ToUnixTimeMilliseconds(),
            updatedAtMillis.GetInt64());
        AssertNotFrozenClock(updatedAtMillis.GetInt64());
    }

    [Fact]
    public async Task FinalizeThatSavesNewContentAdvancesTheVersionEditClock()
    {
        var now = CreatedAt;
        var store = new LocalNoteStore(_root, clock: () => now);
        var note = await store.CreateAsync("甲·正文定位");

        now = DraftSavedAt;
        var saved = await store.SaveAsync(note.NoteId, "甲·正文定位", "梯度下降 学习率");

        now = FinalizedAt;
        var finished = await store.FinalizeAsync(
            saved.NoteId,
            "甲·正文定位",
            "梯度下降 学习率（结束前补写）");
        Assert.Equal(FinalizedAt, finished.UpdatedAt);

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(finished.NoteId, finished.CurrentVersionId);
        using var input = JsonDocument.Parse(bundle.InputJson);
        var bundleNote = input.RootElement.GetProperty("note");
        if (!bundleNote.TryGetProperty("updatedAtMillis", out var updatedAtMillis))
        {
            throw new XunitException(
                "结束记录同时保存新内容，新冻结版本缺 note.updatedAtMillis。");
        }
        Assert.Equal(
            FinalizedAt.ToUnixTimeMilliseconds(),
            updatedAtMillis.GetInt64());
    }

    [Fact]
    public async Task FirstRecordingDraftFreezesTheRecordingClockWhenOnlyFinishing()
    {
        var now = CreatedAt;
        var store = new LocalNoteStore(_root, clock: () => now);
        var note = await store.CreateAsync("甲·材料定位");

        now = DraftSavedAt;
        var saved = await store.SaveAsync(note.NoteId, "甲·材料定位", "录音前的正文");

        now = RecordingSavedAt;
        // 录制期间的草稿锚点：只有材料变化，不冻结整篇版本。
        var recordingDraft = await store.AddMaterialsWithoutCheckpointAsync(
            saved.NoteId,
            [
                new LocalNoteMaterialInput(
                    new MemoryStream(SyntheticWave()),
                    "录音 1.wav",
                    LocalNoteMaterialKind.Recording,
                    "audio/wav",
                    DurationMilliseconds: 100,
                    RecordingId: Guid.Parse("11111111-1111-4111-8111-111111111111"),
                    RecordingSegment: 1,
                    RecordingChunkIndex: 1),
            ]);
        Assert.Equal(RecordingSavedAt, recordingDraft.UpdatedAt);
        Assert.Equal(saved.CurrentVersionId, recordingDraft.CurrentVersionId);

        // 结束记录不改正文：只冻结一个版本，编辑时钟仍是首存录音的 11-20。
        now = FinalizedAt;
        var finished = await store.FinalizeAsync(
            recordingDraft.NoteId,
            recordingDraft.Title,
            recordingDraft.Markdown);
        Assert.Equal(RecordingSavedAt, finished.UpdatedAt);

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(finished.NoteId, finished.CurrentVersionId);
        using var input = JsonDocument.Parse(bundle.InputJson);
        var root = input.RootElement;
        var bundleNote = input.RootElement.GetProperty("note");
        Assert.Equal(
            FinalizedAt.ToUnixTimeMilliseconds(),
            root.GetProperty("createdAtMillis").GetInt64());
        Assert.Equal(
            FinalizedAt.ToUnixTimeMilliseconds(),
            bundleNote.GetProperty("revision").GetInt64());
        if (!bundleNote.TryGetProperty("updatedAtMillis", out var updatedAtMillis))
        {
            throw new XunitException(
                "首存录音后仅结束记录，新冻结版本缺 note.updatedAtMillis。");
        }
        Assert.Equal(
            RecordingSavedAt.ToUnixTimeMilliseconds(),
            updatedAtMillis.GetInt64());
        AssertNotDraftClock(updatedAtMillis.GetInt64());
        AssertNotFrozenClock(updatedAtMillis.GetInt64());

        // 组包只读固定版本：更晚的草稿编辑不改变已冻结版本的包字节。
        var frozenInput = bundle.InputJson;
        var frozenManifest = bundle.ManifestJson;
        now = LaterDraftAt;
        await store.SaveDraftAsync(
            finished.NoteId,
            finished.Title,
            "录音后的新草稿正文");
        var rebuilt = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(finished.NoteId, finished.CurrentVersionId);
        Assert.Equal(frozenInput, rebuilt.InputJson);
        Assert.Equal(frozenManifest, rebuilt.ManifestJson);
    }

    [Fact]
    public async Task LegacyFrozenVersionAndLegacyUnknownNoteAreNotBackfilled()
    {
        var noteId = Guid.Parse("dddddddd-4444-4444-8444-dddddddddddd");
        var versionId = Guid.Parse("eeeeeeee-5555-4555-8555-eeeeeeeeeeee");
        var noteDirectory = Path.Combine(_root, "notes", noteId.ToString("N"));
        Directory.CreateDirectory(Path.Combine(noteDirectory, "versions"));
        const string title = "甲二 · 旧格式";
        const string markdown = "甲二 旧格式正文";
        // 已发行 windows-v26.11.1262 写出的版本形状：没有 contentUpdatedAt。
        var legacyNoteJson = $$"""
        {
          "schemaVersion": 1,
          "noteId": "{{noteId:D}}",
          "createdAt": "2026-09-14T08:00:00+00:00",
          "currentVersionId": "{{versionId:D}}",
          "title": "{{title}}",
          "markdown": "{{markdown}}",
          "materials": []
        }
        """;
        var legacyVersionJson = $$"""
        {
          "schemaVersion": 1,
          "noteId": "{{noteId:D}}",
          "versionId": "{{versionId:D}}",
          "parentVersionId": null,
          "createdAt": "2026-09-14T08:00:00+00:00",
          "reason": "Initial",
          "title": "{{title}}",
          "markdown": "{{markdown}}",
          "documentSha256": "{{Hash(title + "\n" + markdown)}}",
          "materialIds": [],
          "materials": []
        }
        """;
        var notePath = Path.Combine(noteDirectory, "note.json");
        var versionPath = Path.Combine(noteDirectory, "versions", versionId.ToString("N") + ".json");
        await File.WriteAllTextAsync(notePath, legacyNoteJson);
        await File.WriteAllTextAsync(versionPath, legacyVersionJson);
        var versionBytes = await File.ReadAllBytesAsync(versionPath);

        var store = new LocalNoteStore(_root);
        var loaded = await store.LoadAsync(noteId);
        Assert.Null(loaded.UpdatedAt);

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(noteId, versionId);
        using var input = JsonDocument.Parse(bundle.InputJson);
        var bundleNote = input.RootElement.GetProperty("note");
        Assert.False(
            bundleNote.TryGetProperty("updatedAtMillis", out _),
            "历史冻结版本没有本机内容编辑时钟，不得用创建或版本时钟回填。");

        // 未知编辑的旧笔记只冻结、不改内容：仍保持未知，且不写回 note.json。
        var now = RecordingSavedAt;
        var reopened = new LocalNoteStore(_root, clock: () => now);
        var finalized = await reopened.FinalizeAsync(noteId, title, markdown);
        Assert.Null(finalized.UpdatedAt);

        var finalizedBundle = await new ServerNoteMaterialBundleBuilder(reopened)
            .BuildAsync(noteId, finalized.CurrentVersionId);
        using var finalizedInput = JsonDocument.Parse(finalizedBundle.InputJson);
        Assert.False(
            finalizedInput.RootElement.GetProperty("note").TryGetProperty("updatedAtMillis", out _));
        // 冻结后 note.json 仍不得出现已知编辑值；旧固定版本文件原字节不变。
        using var persisted = JsonDocument.Parse(await File.ReadAllTextAsync(notePath));
        Assert.True(
            !persisted.RootElement.TryGetProperty("updatedAt", out var persistedUpdatedAt)
            || persistedUpdatedAt.ValueKind == JsonValueKind.Null);
        Assert.Equal(versionBytes, await File.ReadAllBytesAsync(versionPath));
    }

    private static void AssertNotFrozenClock(long actualMillis)
        => Assert.NotEqual(FinalizedAt.ToUnixTimeMilliseconds(), actualMillis);

    private static void AssertNotDraftClock(long actualMillis)
        => Assert.NotEqual(DraftSavedAt.ToUnixTimeMilliseconds(), actualMillis);

    private static string Hash(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static byte[] SyntheticWave(int sampleCount = 1600)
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
            writer.Write((short)(Math.Sin(index * 2 * Math.PI * 440 / sampleRate) * 8000));
        }

        return stream.ToArray();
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
}
