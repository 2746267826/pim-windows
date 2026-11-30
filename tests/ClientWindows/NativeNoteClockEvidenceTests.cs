using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.Tests;

/// <summary>
/// A02-02 时间语义取证。
///
/// 这里不新增产品行为，只把本机持久化实际写出的 UTC 值、版本身份和材料包字段
/// 逐路径固定下来，供 API 岗判断「最后编辑时间」的字段来源：
/// - 创建：note.json createdAt/updatedAt 与初始版本 createdAt 一致；
/// - 正文编辑：note.json updatedAt 推进，新建版本 createdAt 同步；
/// - 仅新增材料：本机把 updatedAt 推进到材料检查点时钟（现存行为，登记缺口用）；
/// - 上传回执：只写 cloud-bindings.json，不改 note.json；
/// - 服务端来源建包：沿用 source.NoteJson，只覆盖 id/revision/title/blocks。
///
/// 时钟通过 <see cref="LocalNoteStore"/> 的可选参数注入，避免依赖真实时间。
/// </summary>
public sealed class NativeNoteClockEvidenceTests : IDisposable
{
    private static readonly DateTimeOffset CreatedAt =
        new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset BodyEditedAt =
        new(2026, 11, 3, 2, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset MaterialAddedAt =
        new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset UploadReceiptAt =
        new(2026, 11, 20, 0, 30, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-note-clock-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LocalClockWritesAreVisibleInNoteJsonVersionJsonAndUploadBundle()
    {
        var now = CreatedAt;
        var store = new LocalNoteStore(_root, clock: () => now);

        var created = await store.CreateAsync("甲·正文定位");
        Assert.Equal(CreatedAt, created.CreatedAt);
        Assert.Equal(CreatedAt, created.UpdatedAt);
        var initialVersion = await store.LoadVersionAsync(created.NoteId, created.CurrentVersionId);
        Assert.Equal(CreatedAt, initialVersion.CreatedAt);
        Assert.Equal(LocalNoteCheckpointReason.Initial, initialVersion.Reason);
        AssertNoteClock(created.NoteId, CreatedAt, CreatedAt);
        AssertVersionClock(created.NoteId, created.CurrentVersionId, CreatedAt);

        now = BodyEditedAt;
        var edited = await store.SaveAsync(created.NoteId, "甲·正文定位", "梯度下降 学习率");
        Assert.Equal(CreatedAt, edited.CreatedAt);
        Assert.Equal(BodyEditedAt, edited.UpdatedAt);
        Assert.NotEqual(created.CurrentVersionId, edited.CurrentVersionId);
        AssertNoteClock(edited.NoteId, CreatedAt, BodyEditedAt);
        AssertVersionClock(edited.NoteId, edited.CurrentVersionId, BodyEditedAt);

        // 仅新增材料（正文未动）：本机把 updatedAt 推进到材料检查点时钟。
        // 该值与 A02 L108「原材料版本上传时间不得当作最后编辑时间」的差额在此登记。
        now = MaterialAddedAt;
        var withMaterial = await store.AddMaterialsAsync(edited.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(OnePixelPng),
                "板书.png",
                LocalNoteMaterialKind.Photo,
                "image/png"),
        ]);
        Assert.Equal("梯度下降 学习率", withMaterial.Markdown);
        Assert.Equal(CreatedAt, withMaterial.CreatedAt);
        Assert.Equal(MaterialAddedAt, withMaterial.UpdatedAt);
        AssertNoteClock(withMaterial.NoteId, CreatedAt, MaterialAddedAt);
        AssertVersionClock(withMaterial.NoteId, withMaterial.CurrentVersionId, MaterialAddedAt);

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(withMaterial.NoteId, withMaterial.CurrentVersionId);
        using var input = JsonDocument.Parse(bundle.InputJson);
        var root = input.RootElement;
        var note = root.GetProperty("note");
        Assert.Equal(
            MaterialAddedAt.ToUnixTimeMilliseconds(),
            root.GetProperty("createdAtMillis").GetInt64());
        Assert.Equal(
            MaterialAddedAt.ToUnixTimeMilliseconds(),
            note.GetProperty("revision").GetInt64());
        Assert.Equal(
            CreatedAt.ToUnixTimeMilliseconds(),
            note.GetProperty("createdAtMillis").GetInt64());
        // Windows 材料包 note.json 没有独立正文编辑时间字段；上传包不会携带 11-03。
        Assert.Equal(
            new[] { "schemaVersion", "id", "revision", "createdAtMillis", "title", "blocks" },
            note.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.False(note.TryGetProperty("updatedAtMillis", out _));

        // 上传/处理回执只落在 cloud-bindings.json，不改 note.json。
        now = UploadReceiptAt;
        await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
        {
            NoteId = withMaterial.NoteId,
            ServerUrl = "http://127.0.0.1:5858",
            AccountId = "11111111-1111-1111-1111-111111111111",
            CurrentVersionId = withMaterial.CurrentVersionId,
            LastVersionId = withMaterial.CurrentVersionId,
            Phase = "Uploaded",
            UpdatedAt = now,
        });
        AssertNoteClock(withMaterial.NoteId, CreatedAt, MaterialAddedAt);
        var bindings = await store.LoadCloudBindingAsync(
            withMaterial.NoteId,
            "http://127.0.0.1:5858",
            "11111111-1111-1111-1111-111111111111");
        Assert.NotNull(bindings);
        Assert.Equal(UploadReceiptAt, bindings.UpdatedAt);

        // 重开本机库后，列表仍按 note.json 的 createdAt/updatedAt 展示与排序。
        var reopened = new LocalNoteStore(_root);
        var rows = await reopened.ListWithFailuresAsync(null, LocalNoteSort.UpdatedAtDescending);
        var row = Assert.Single(rows.Notes);
        Assert.Equal(CreatedAt, row.CreatedAt);
        Assert.Equal(MaterialAddedAt, row.UpdatedAt);
        Assert.Empty(rows.Failures);
    }

    [Fact]
    public async Task ServerSourceRebuildKeepsCandidateTimeAndUnknownNoteFields()
    {
        var store = new LocalNoteStore(_root);
        var fixture = CreateServerSourceFixture();
        var imported = await store.ImportServerRestoreAsync(fixture.Package);
        var loaded = await store.LoadAsync(imported.NoteId);

        var rebuilt = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(loaded.NoteId, loaded.CurrentVersionId);
        using var input = JsonDocument.Parse(rebuilt.InputJson);
        var note = input.RootElement.GetProperty("note");

        // 沿用路径原样保留候选字段和未知字段，但 revision 被改写为新版本时钟。
        Assert.Equal(
            fixture.CandidateUpdatedAtMillis,
            note.GetProperty("updatedAtMillis").GetInt64());
        Assert.Equal(
            "keep-me",
            note.GetProperty("futureNoteField").GetProperty("nested").GetString());
        var version = await store.LoadVersionAsync(loaded.NoteId, loaded.CurrentVersionId);
        Assert.Equal(
            version.CreatedAt.ToUnixTimeMilliseconds(),
            note.GetProperty("revision").GetInt64());
        Assert.Equal(
            version.CreatedAt.ToUnixTimeMilliseconds(),
            input.RootElement.GetProperty("createdAtMillis").GetInt64());
        // createdAtMillis 也沿用 source.note。重建路径会在新版本时钟里丢掉原值。
        Assert.Equal(
            fixture.NoteCreatedAtMillis,
            note.GetProperty("createdAtMillis").GetInt64());
    }

    [Fact]
    public async Task RebuildPathDropsCandidateAndUnknownNoteFieldsAtBuildTime()
    {
        var now = CreatedAt;
        var store = new LocalNoteStore(_root, clock: () => now);
        var note = await store.CreateAsync("本机重建");
        now = BodyEditedAt;
        note = await store.SaveAsync(note.NoteId, "本机重建", "正文");

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        using var input = JsonDocument.Parse(bundle.InputJson);
        var noteNode = input.RootElement.GetProperty("note");
        Assert.Equal(
            new[] { "schemaVersion", "id", "revision", "createdAtMillis", "title", "blocks" },
            noteNode.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.False(noteNode.TryGetProperty("updatedAtMillis", out _));
        Assert.False(noteNode.TryGetProperty("futureNoteField", out _));
    }

    /// <summary>
    /// 按已发行版 <c>windows-v26.11.1262</c>（<c>cae736c19e24654a6e09b704db4e04143b61182c</c>）
    /// 实际写出的 note.json 形状构造旧数据：同样的 camelCase 字段名、同样的
    /// ISO-8601 offset 时间格式，没有 <c>updatedAtMillis</c>。
    /// 当前代码读回后应保持双时间语义，并且材料包沿用原 created/revision 规则。
    /// </summary>
    [Fact]
    public async Task NoteJsonWrittenByReleasedVersionLoadsWithBothTimesAndRepackages()
    {
        var noteId = Guid.Parse("dddddddd-4444-4444-8444-dddddddddddd");
        var versionId = Guid.Parse("eeeeeeee-5555-4555-8555-eeeeeeeeeeee");
        var noteDirectory = Path.Combine(_root, "notes", noteId.ToString("N"));
        Directory.CreateDirectory(Path.Combine(noteDirectory, "versions"));
        var legacyNoteJson = $$"""
        {
          "schemaVersion": 1,
          "noteId": "{{noteId:D}}",
          "createdAt": "2026-09-01T08:00:00+00:00",
          "updatedAt": "2026-09-12T10:00:00+00:00",
          "currentVersionId": "{{versionId:D}}",
          "title": "旧版笔记",
          "markdown": "旧版正文",
          "materials": []
        }
        """;
        await File.WriteAllTextAsync(Path.Combine(noteDirectory, "note.json"), legacyNoteJson);
        var legacyVersionJson = $$"""
        {
          "schemaVersion": 1,
          "noteId": "{{noteId:D}}",
          "versionId": "{{versionId:D}}",
          "parentVersionId": null,
          "createdAt": "2026-09-12T10:00:00+00:00",
          "reason": "ManualSave",
          "title": "旧版笔记",
          "markdown": "旧版正文",
          "documentSha256": "{{Hash(Encoding.UTF8.GetBytes("旧版笔记\n旧版正文"))}}",
          "materialIds": [],
          "materials": []
        }
        """;
        await File.WriteAllTextAsync(
            Path.Combine(noteDirectory, "versions", versionId.ToString("N") + ".json"),
            legacyVersionJson);

        var store = new LocalNoteStore(_root);
        var loaded = await store.LoadAsync(noteId);
        Assert.Equal(
            DateTimeOffset.Parse("2026-09-01T08:00:00+00:00"),
            loaded.CreatedAt);
        Assert.Equal(
            DateTimeOffset.Parse("2026-09-12T10:00:00+00:00"),
            loaded.UpdatedAt);

        var rows = await store.ListWithFailuresAsync(null, LocalNoteSort.UpdatedAtDescending);
        var row = Assert.Single(rows.Notes);
        Assert.Equal(loaded.CreatedAt, row.CreatedAt);
        Assert.Equal(loaded.UpdatedAt, row.UpdatedAt);

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(loaded.NoteId, loaded.CurrentVersionId);
        using var input = JsonDocument.Parse(bundle.InputJson);
        var note = input.RootElement.GetProperty("note");
        // 旧版没有单独的编辑时间字段，材料包只能带创建时间与服务端版本时钟。
        Assert.Equal(
            loaded.CreatedAt.ToUnixTimeMilliseconds(),
            note.GetProperty("createdAtMillis").GetInt64());
        Assert.Equal(
            loaded.UpdatedAt.ToUnixTimeMilliseconds(),
            note.GetProperty("revision").GetInt64());
        Assert.False(note.TryGetProperty("updatedAtMillis", out _));
    }

    private (LocalNoteServerRestorePackage Package, long CandidateUpdatedAtMillis, long NoteCreatedAtMillis)
        CreateServerSourceFixture()
    {
        var noteId = Guid.Parse("aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa");
        var versionId = Guid.Parse("bbbbbbbb-2222-4222-8222-bbbbbbbbbbbb");
        const long noteCreatedAtMillis = 1_790_000_000_000;
        const long candidateUpdatedAtMillis = 1_791_000_000_000;
        const string markdown = "服务端来源正文";
        var blockId = Guid.Parse("cccccccc-3333-4333-8333-cccccccccccc").ToString("D");
        var noteJson = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["id"] = noteId.ToString("D"),
            ["revision"] = 1_792_000_000_000,
            ["createdAtMillis"] = noteCreatedAtMillis,
            ["updatedAtMillis"] = candidateUpdatedAtMillis,
            ["title"] = "服务端来源",
            ["futureNoteField"] = new JsonObject { ["nested"] = "keep-me" },
            ["blocks"] = new JsonArray(new JsonObject
            {
                ["id"] = blockId,
                ["kind"] = "markdown",
                ["text"] = markdown,
            }),
        }.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var inputJson = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["id"] = versionId.ToString("D"),
            ["createdAtMillis"] = 1_792_000_000_000,
            ["note"] = JsonNode.Parse(noteJson),
            ["recordings"] = new JsonArray(),
        }.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var markdownBytes = Encoding.UTF8.GetBytes(markdown);
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            versionId = versionId.ToString("D"),
            noteId = noteId.ToString("D"),
            revision = 1_792_000_000_000,
            inputSha256 = Hash(Encoding.UTF8.GetBytes(inputJson)),
            files = new[]
            {
                new
                {
                    path = "note.json",
                    kind = "Document",
                    sha256 = Hash(noteBytes),
                    sizeBytes = noteBytes.Length,
                    blockId = (string?)null,
                    recordingId = (string?)null,
                    segment = (int?)null,
                    chunkIndex = (int?)null,
                    samples = (long?)null,
                },
                new
                {
                    path = "document.md",
                    kind = "Markdown",
                    sha256 = Hash(markdownBytes),
                    sizeBytes = markdownBytes.Length,
                    blockId = (string?)null,
                    recordingId = (string?)null,
                    segment = (int?)null,
                    chunkIndex = (int?)null,
                    samples = (long?)null,
                },
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var source = new LocalNoteServerSource(
            noteId,
            versionId,
            inputJson,
            manifestJson,
            noteJson,
            markdown,
            [
                new LocalNoteServerSourceBlock(
                    blockId,
                    "markdown",
                    JsonNode.Parse(noteJson)!["blocks"]![0]!.ToJsonString(),
                    []),
            ],
            [
                new LocalNoteServerSourceFile(
                    "note.json",
                    "Document",
                    Hash(noteBytes),
                    noteBytes.Length,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    noteJson),
                new LocalNoteServerSourceFile(
                    "document.md",
                    "Markdown",
                    Hash(markdownBytes),
                    markdownBytes.Length,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    markdown),
            ]);
        ServerNoteSourceIntegrity.Validate(source, "服务端来源", markdown, []);
        return (
            new LocalNoteServerRestorePackage(
                noteId,
                versionId,
                "服务端来源",
                markdown,
                [],
                source),
            candidateUpdatedAtMillis,
            noteCreatedAtMillis);
    }

    private void AssertNoteClock(Guid noteId, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        var path = Path.Combine(_root, "notes", noteId.ToString("N"), "note.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        Assert.Equal(createdAt, root.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(updatedAt, root.GetProperty("updatedAt").GetDateTimeOffset());
    }

    private void AssertVersionClock(Guid noteId, Guid versionId, DateTimeOffset createdAt)
    {
        var path = Path.Combine(
            _root,
            "notes",
            noteId.ToString("N"),
            "versions",
            versionId.ToString("N") + ".json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(createdAt, document.RootElement.GetProperty("createdAt").GetDateTimeOffset());
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static byte[] OnePixelPng =>
    [
        0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
        0x00, 0x00, 0x00, 0x0d, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1f, 0x15, 0xc4,
        0x89, 0x00, 0x00, 0x00, 0x0a, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9c, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0d, 0x0a, 0x2d, 0xb4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4e, 0x44, 0xae,
        0x42, 0x60, 0x82,
    ];

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
