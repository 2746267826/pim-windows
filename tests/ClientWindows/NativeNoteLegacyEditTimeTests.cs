using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Xunit.Sdk;

namespace Pim.Client.Tests;

/// <summary>
/// A02-01 / A02-02 / A04-03（e139 旧笔记未知编辑时间）：同一账号的三篇同词笔记，
/// 甲二保留可读旧格式（有可信创建时间、缺编辑值）。列表应把甲二当作可读行而不是
/// 读取失败行：显示「编辑时间未知」，最近编辑排序只把创建时间当作比较回落值，
/// 且回落值、文件修改时刻和上传回执时刻都不得变成持久化的编辑值。
/// </summary>
public sealed class NativeNoteLegacyEditTimeTests : IDisposable
{
    private const string Query = "梯度";
    private const string AccountId = "11111111-1111-1111-1111-111111111111";
    private const string ServerUrl = "http://127.0.0.1:5858";

    private static readonly DateTimeOffset Jia1Created =
        new(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia1Edited =
        new(2026, 9, 18, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia2Created =
        new(2026, 9, 14, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia3Created =
        new(2026, 9, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia3Edited =
        new(2026, 9, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia3Uploaded =
        new(2026, 9, 20, 11, 0, 0, TimeSpan.Zero);
    // File mtime must never be displayed, sorted or persisted as an edit time.
    private static readonly DateTimeOffset Jia2FileMtime =
        new(2026, 9, 15, 1, 2, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia2BodyEditedAt =
        new(2026, 10, 1, 3, 0, 0, TimeSpan.Zero);

    private static readonly Guid Jia2NoteId =
        Guid.Parse("dddddddd-4444-4444-8444-dddddddddddd");
    private static readonly Guid Jia2VersionId =
        Guid.Parse("eeeeeeee-5555-4555-8555-eeeeeeeeeeee");

    private static readonly Guid SameInstantKnownNoteId =
        Guid.Parse("99999999-9999-4999-8999-999999999999");
    private static readonly Guid SameInstantUnknownLowId =
        Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid SameInstantUnknownHighId =
        Guid.Parse("33333333-3333-4333-8333-333333333333");

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-legacy-edit-time-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LegacyNoteWithoutUpdatedAtStaysReadableUnknownAndSortsByCreatedTimeOnly()
    {
        var notesRoot = Path.Combine(_root, "notes");
        var now = Jia1Created;
        var store = new LocalNoteStore(notesRoot, clock: () => now);

        var jia1 = await store.CreateAsync("甲一 · 梯度");
        now = Jia1Edited;
        jia1 = await store.SaveAsync(jia1.NoteId, jia1.Title, "甲一 梯度下降 正文");

        now = Jia3Created;
        var jia3 = await store.CreateAsync("甲三 · 梯度");
        now = Jia3Edited;
        jia3 = await store.SaveAsync(jia3.NoteId, jia3.Title, "甲三 梯度 正文");
        now = Jia3Uploaded;
        await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
        {
            NoteId = jia3.NoteId,
            ServerUrl = ServerUrl,
            AccountId = AccountId,
            CurrentVersionId = jia3.CurrentVersionId,
            LastVersionId = jia3.CurrentVersionId,
            Phase = "Uploaded",
            UpdatedAt = Jia3Uploaded,
        });

        WriteLegacyNote(notesRoot);
        var legacyNotePath = Path.Combine(
            notesRoot,
            "notes",
            Jia2NoteId.ToString("N"),
            "note.json");
        File.SetLastWriteTimeUtc(legacyNotePath, Jia2FileMtime.UtcDateTime);

        await AssertLibraryAsync(store, jia1.NoteId, jia3.NoteId, "首次读取");

        // 新 store 模拟关闭后重开：未知态必须仍然可辨认。
        var reopened = new LocalNoteStore(notesRoot);
        await AssertLibraryAsync(reopened, jia1.NoteId, jia3.NoteId, "新 store 重开");

        // 列表/排序只读旧文件，回落值不得写回 note.json。
        var legacyJson = await File.ReadAllTextAsync(legacyNotePath);
        Assert.DoesNotContain("\"updatedAt\"", legacyJson, StringComparison.Ordinal);
        Assert.Equal(Jia2FileMtime, new DateTimeOffset(
            File.GetLastWriteTimeUtc(legacyNotePath),
            TimeSpan.Zero));

        // 已知编辑时间的旧版本继续按 note.json 原值读回（发行回执另行覆盖）。
        using var jia1Document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
            notesRoot,
            "notes",
            jia1.NoteId.ToString("N"),
            "note.json")));
        Assert.Equal(
            Jia1Created,
            jia1Document.RootElement.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(
            Jia1Edited,
            jia1Document.RootElement.GetProperty("updatedAt").GetDateTimeOffset());

        // 甲二经正常保存入口后转为已知编辑时间，创建值保持不变。
        now = Jia2BodyEditedAt;
        var promoted = await store.SaveAsync(Jia2NoteId, "甲二 · 梯度", "甲二 梯度 正文已编辑");
        Assert.Equal(Jia2Created, promoted.CreatedAt);
        Assert.Equal(Jia2BodyEditedAt, promoted.UpdatedAt);
        var promotedRows = await store.ListWithFailuresAsync(
            Query,
            LocalNoteSort.UpdatedAtDescending);
        Assert.Empty(promotedRows.Failures);
        var promotedRow = Assert.Single(
            promotedRows.Notes,
            note => note.NoteId == Jia2NoteId);
        Assert.Equal(Jia2BodyEditedAt, promotedRow.UpdatedAt);
        Assert.StartsWith("最后编辑 ", Presentation(promotedRow).UpdatedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SameCreatedInstantUsesKnownEditThenIdentityForRecentCreated()
    {
        var notesRoot = Path.Combine(_root, "notes");
        var createdAt = new DateTimeOffset(2026, 9, 14, 8, 0, 0, TimeSpan.Zero);
        // The known row has the largest identity so the recent-created order can
        // only put it first through the nullable edit-time secondary key; the two
        // unknown rows then only have identity left as the final tie-break.
        WriteNote(
            notesRoot,
            SameInstantKnownNoteId,
            Guid.Parse("a1111111-1111-4111-8111-111111111111"),
            "同刻 · 已知编辑",
            "同刻 已知编辑 正文",
            createdAt,
            createdAt);
        WriteNote(
            notesRoot,
            SameInstantUnknownLowId,
            Guid.Parse("a2222222-2222-4222-8222-222222222222"),
            "同刻 · 未知小二",
            "同刻 未知小二 正文",
            createdAt,
            updatedAt: null);
        WriteNote(
            notesRoot,
            SameInstantUnknownHighId,
            Guid.Parse("a3333333-3333-4333-8333-333333333333"),
            "同刻 · 未知大三",
            "同刻 未知大三 正文",
            createdAt,
            updatedAt: null);

        var store = new LocalNoteStore(notesRoot);
        var byCreated = await store.ListWithFailuresAsync(
            "同刻",
            LocalNoteSort.CreatedAtDescending);

        Assert.Empty(byCreated.Failures);
        Assert.Equal(
            new[]
            {
                SameInstantKnownNoteId,
                SameInstantUnknownLowId,
                SameInstantUnknownHighId,
            },
            byCreated.Notes.Select(note => note.NoteId).ToArray());
        var known = Assert.Single(
            byCreated.Notes,
            note => note.NoteId == SameInstantKnownNoteId);
        Assert.Equal(createdAt, known.UpdatedAt);
        Assert.StartsWith("最后编辑 ", Presentation(known).UpdatedText, StringComparison.Ordinal);
        foreach (var unknownId in new[]
                 {
                     SameInstantUnknownLowId,
                     SameInstantUnknownHighId,
                 })
        {
            var unknown = Assert.Single(byCreated.Notes, note => note.NoteId == unknownId);
            Assert.Null(unknown.UpdatedAt);
            Assert.Equal("编辑时间未知", Presentation(unknown).UpdatedText);
        }

        var byUpdated = await store.ListWithFailuresAsync(
            "同刻",
            LocalNoteSort.UpdatedAtDescending);
        Assert.Empty(byUpdated.Failures);
        Assert.Equal(
            new[]
            {
                SameInstantUnknownLowId,
                SameInstantUnknownHighId,
                SameInstantKnownNoteId,
            },
            byUpdated.Notes.Select(note => note.NoteId).ToArray());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("invalid")]
    public async Task LegacyNoteWithoutUsableCreatedAtStaysAReadFailure(string createdAtShape)
    {
        var notesRoot = Path.Combine(_root, "notes");
        var noteId = Guid.Parse("77777777-7777-4777-8777-777777777777");
        var versionId = Guid.Parse("88888888-8888-4888-8888-888888888888");
        var noteDirectory = Path.Combine(notesRoot, "notes", noteId.ToString("N"));
        Directory.CreateDirectory(Path.Combine(noteDirectory, "versions"));
        const string title = "损坏 · 缺创建值";
        const string markdown = "损坏 缺创建值 正文";
        var noteObject = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["noteId"] = noteId.ToString("D"),
            ["currentVersionId"] = versionId.ToString("D"),
            ["title"] = title,
            ["markdown"] = markdown,
            ["materials"] = new JsonArray(),
        };
        if (createdAtShape == "null")
        {
            noteObject["createdAt"] = null;
        }
        else if (createdAtShape == "invalid")
        {
            noteObject["createdAt"] = "not-a-timestamp";
        }
        var versionJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            noteId = noteId.ToString("D"),
            versionId = versionId.ToString("D"),
            parentVersionId = (Guid?)null,
            createdAt = new DateTimeOffset(2026, 9, 14, 8, 0, 0, TimeSpan.Zero),
            reason = "Initial",
            title,
            markdown,
            documentSha256 = Hash(title, markdown),
            materialIds = Array.Empty<string>(),
            materials = Array.Empty<object>(),
        }, WebOptions);
        await File.WriteAllTextAsync(
            Path.Combine(noteDirectory, "note.json"),
            noteObject.ToJsonString(WebOptions));
        await File.WriteAllTextAsync(
            Path.Combine(noteDirectory, "versions", versionId.ToString("N") + ".json"),
            versionJson);

        var store = new LocalNoteStore(notesRoot);
        var listed = await store.ListWithFailuresAsync(
            null,
            LocalNoteSort.CreatedAtDescending);

        var failure = Assert.Single(listed.Failures);
        Assert.Equal(noteId, failure.NoteId);
        Assert.Contains("损坏", failure.Message, StringComparison.Ordinal);
        var row = Assert.Single(listed.Notes);
        Assert.Equal(noteId, row.NoteId);
        Assert.False(string.IsNullOrWhiteSpace(row.ReadError));
        Assert.True(Presentation(row).IsReadFailure);
    }

    private async Task AssertLibraryAsync(
        LocalNoteStore store,
        Guid jia1NoteId,
        Guid jia3NoteId,
        string stage)
    {
        var byUpdated = await store.ListWithFailuresAsync(
            Query,
            LocalNoteSort.UpdatedAtDescending);
        if (byUpdated.Failures.Count > 0)
        {
            throw new XunitException(
                $"{stage}：缺 updatedAt 的旧笔记被当成读取失败"
                + $"（失败 {byUpdated.Failures.Count} 篇："
                + string.Join("；", byUpdated.Failures.Select(failure => failure.Message))
                + "）。");
        }

        Assert.Equal(3, byUpdated.Notes.Count);
        var updatedOrder = byUpdated.Notes.Select(note => note.NoteId).ToArray();
        if (!updatedOrder.SequenceEqual(new[] { jia1NoteId, Jia2NoteId, jia3NoteId }))
        {
            throw new XunitException(
                $"{stage}：最近编辑顺序应为甲一、甲二、甲三，实际 "
                + $"{Describe(updatedOrder, jia1NoteId, jia3NoteId)}。");
        }

        var jia2 = Assert.Single(byUpdated.Notes, note => note.NoteId == Jia2NoteId);
        Assert.Equal(Jia2Created, jia2.CreatedAt);
        Assert.NotEqual(Jia2FileMtime, jia2.UpdatedAt);
        Assert.Equal($"创建 {Format(Jia2Created)}", Presentation(jia2).CreatedText);
        if (Presentation(jia2).UpdatedText != "编辑时间未知")
        {
            throw new XunitException(
                $"{stage}：甲二的编辑时间文本应为「编辑时间未知」，实际「{Presentation(jia2).UpdatedText}」。");
        }
        Assert.False(Presentation(jia2).IsReadFailure);

        var jia1 = Assert.Single(byUpdated.Notes, note => note.NoteId == jia1NoteId);
        Assert.Equal(Jia1Created, jia1.CreatedAt);
        Assert.Equal(Jia1Edited, jia1.UpdatedAt);
        Assert.StartsWith("最后编辑 ", Presentation(jia1).UpdatedText, StringComparison.Ordinal);

        var jia3 = Assert.Single(byUpdated.Notes, note => note.NoteId == jia3NoteId);
        Assert.Equal(Jia3Created, jia3.CreatedAt);
        Assert.Equal(Jia3Edited, jia3.UpdatedAt);
        Assert.NotEqual(Jia3Uploaded, jia3.UpdatedAt);
        Assert.StartsWith("最后编辑 ", Presentation(jia3).UpdatedText, StringComparison.Ordinal);

        var byCreated = await store.ListWithFailuresAsync(
            Query,
            LocalNoteSort.CreatedAtDescending);
        var createdOrder = byCreated.Notes.Select(note => note.NoteId).ToArray();
        if (!createdOrder.SequenceEqual(new[] { Jia2NoteId, jia3NoteId, jia1NoteId }))
        {
            throw new XunitException(
                $"{stage}：最近创建顺序应为甲二、甲三、甲一，实际 "
                + $"{Describe(createdOrder, jia1NoteId, jia3NoteId)}。");
        }

        Assert.Empty(byCreated.Failures);
        Assert.Equal("编辑时间未知", Presentation(
            Assert.Single(byCreated.Notes, note => note.NoteId == Jia2NoteId)).UpdatedText);
    }

    private static NativeNoteListPresentation Presentation(LocalNoteSummary note)
        => NativeNoteListPresentation.Build(
            note,
            binding: null,
            processingStatus: null,
            statusLoadState: NativeNoteStatusLoadState.NotRequested,
            statusError: null,
            isAuthenticated: false);

    private static string Format(DateTimeOffset value)
        => value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private static string Describe(
        IEnumerable<Guid> ids,
        Guid jia1NoteId,
        Guid jia3NoteId)
        => string.Join(", ", ids.Select(id =>
            id == Jia2NoteId
                ? "甲二"
                : id == jia1NoteId
                    ? "甲一"
                    : id == jia3NoteId
                        ? "甲三"
                        : id.ToString("N")[..8]));

    /// <summary>
    /// 与已发行 <c>windows-v26.11.1262</c> 写出的 <c>note.json</c>/版本形状一致，
    /// 只缺 <c>updatedAt</c>（构造缺值样本；发行版自身一定会写该字段）。
    /// </summary>
    private static void WriteNote(
        string notesRoot,
        Guid noteId,
        Guid versionId,
        string title,
        string markdown,
        DateTimeOffset createdAt,
        DateTimeOffset? updatedAt = null,
        bool includeUpdatedAt = true)
    {
        var noteDirectory = Path.Combine(notesRoot, "notes", noteId.ToString("N"));
        Directory.CreateDirectory(Path.Combine(noteDirectory, "versions"));
        var noteJson = includeUpdatedAt
            ? JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                noteId = noteId.ToString("D"),
                createdAt,
                updatedAt,
                currentVersionId = versionId.ToString("D"),
                title,
                markdown,
                materials = Array.Empty<object>(),
            }, WebOptions)
            : JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                noteId = noteId.ToString("D"),
                createdAt,
                currentVersionId = versionId.ToString("D"),
                title,
                markdown,
                materials = Array.Empty<object>(),
            }, WebOptions);
        var versionJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            noteId = noteId.ToString("D"),
            versionId = versionId.ToString("D"),
            parentVersionId = (Guid?)null,
            createdAt,
            reason = "Initial",
            title,
            markdown,
            documentSha256 = Hash(title, markdown),
            materialIds = Array.Empty<string>(),
            materials = Array.Empty<object>(),
        }, WebOptions);
        File.WriteAllText(Path.Combine(noteDirectory, "note.json"), noteJson);
        File.WriteAllText(
            Path.Combine(noteDirectory, "versions", versionId.ToString("N") + ".json"),
            versionJson);
    }

    private static void WriteLegacyNote(string notesRoot)
    {
        const string title = "甲二 · 梯度";
        const string markdown = "甲二 梯度 旧格式正文";
        WriteNote(
            notesRoot,
            Jia2NoteId,
            Jia2VersionId,
            title,
            markdown,
            Jia2Created,
            updatedAt: null,
            includeUpdatedAt: false);
    }

    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

    private static string Hash(string title, string markdown)
        => Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(title + "\n" + markdown)))
            .ToLowerInvariant();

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
