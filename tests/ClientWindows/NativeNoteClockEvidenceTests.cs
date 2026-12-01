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
            new[]
            {
                "schemaVersion",
                "id",
                "revision",
                "createdAtMillis",
                "title",
                "blocks",
                "updatedAtMillis",
            },
            note.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(
            MaterialAddedAt.ToUnixTimeMilliseconds(),
            note.GetProperty("updatedAtMillis").GetInt64());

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

    /// <summary>
    /// 普通本机版本走 <c>BuildAsync</c> 的重建路径：本机 note.json 不写
    /// <c>updatedAtMillis</c>，新冻结版本按 e139 共用回执把版本内容保存时钟映射到
    /// <c>note.updatedAtMillis</c>；候选/未知字段仍需服务器来源夹具
    /// （<c>ServerSourceRebuildKeepsCandidateTimeAndUnknownNoteFields</c>）才有输入/输出对照。
    /// </summary>
    [Fact]
    public async Task RebuildPathEmitsOnlyFixedSixNoteFields()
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
        // 输入侧事实：本机 note.json 自始至终没有这两个键。
        using var stored = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(_root, "notes", note.NoteId.ToString("N"), "note.json")));
        Assert.False(stored.RootElement.TryGetProperty("updatedAtMillis", out _));
        Assert.False(stored.RootElement.TryGetProperty("futureNoteField", out _));
        Assert.Equal(
            new[]
            {
                "schemaVersion",
                "id",
                "revision",
                "createdAtMillis",
                "title",
                "blocks",
                "updatedAtMillis",
            },
            noteNode.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(
            BodyEditedAt.ToUnixTimeMilliseconds(),
            noteNode.GetProperty("updatedAtMillis").GetInt64());
    }

    /// <summary>
    /// 按已发行标签 <c>windows-v26.11.1262</c> 的提交
    /// <c>92521e584afae8e65418590af4fd6ac4b5c657fa</c>（合并 #61）实际写出的
    /// note.json 形状构造旧数据：同样的 camelCase 字段名、同样的 ISO-8601 offset
    /// 时间格式，没有 <c>updatedAtMillis</c>。该标签的
    /// <c>LocalNoteStore</c> 序列化选项仍是 <c>JsonSerializerDefaults.Web</c> +
    /// <c>WriteIndented = true</c> + <c>JsonStringEnumConverter</c>，
    /// <c>ServerNoteMaterialBundle.cs</c> 与当前提交同 blob
    /// <c>7dbfda5e66b2d492e60e3432b9fd7ac3356abb4c</c>。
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
        // 旧版冻结版本没有内容编辑时钟：材料包只带创建时间与服务端版本时钟。
        Assert.Equal(
            loaded.CreatedAt.ToUnixTimeMilliseconds(),
            note.GetProperty("createdAtMillis").GetInt64());
        Assert.NotNull(loaded.UpdatedAt);
        Assert.Equal(
            loaded.UpdatedAt!.Value.ToUnixTimeMilliseconds(),
            note.GetProperty("revision").GetInt64());
        Assert.False(note.TryGetProperty("updatedAtMillis", out _));
    }

    /// <summary>
    /// A02-02：同一离线正文版本延后上传时，组包只取版本自身的时钟。
    /// 创建、保存正文后隔一段时间才上传（重建 store 模拟重开），
    /// note.json 与材料包都不得带上「上传时刻」，否则列表的最后编辑时间会被
    /// 上传动作推进。
    /// </summary>
    [Fact]
    public async Task DelayedUploadOfSameOfflineVersionRepackagesIdenticalBundle()
    {
        var now = CreatedAt;
        var store = new LocalNoteStore(_root, clock: () => now);
        var created = await store.CreateAsync("甲·正文定位");
        now = BodyEditedAt;
        var edited = await store.SaveAsync(created.NoteId, "甲·正文定位", "梯度下降 学习率");

        var beforeBundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(edited.NoteId, edited.CurrentVersionId);
        var notePath = Path.Combine(
            _root,
            "notes",
            edited.NoteId.ToString("N"),
            "note.json");
        var noteJsonBefore = await File.ReadAllTextAsync(notePath);

        // 重开资料库并在更晚的时刻上传同一固定版本。
        now = MaterialAddedAt;
        var reopened = new LocalNoteStore(_root, clock: () => now);
        var reloaded = await reopened.LoadAsync(edited.NoteId);
        var afterBundle = await new ServerNoteMaterialBundleBuilder(reopened)
            .BuildAsync(reloaded.NoteId, reloaded.CurrentVersionId);

        Assert.Equal(beforeBundle.InputJson, afterBundle.InputJson);
        Assert.Equal(beforeBundle.ManifestJson, afterBundle.ManifestJson);

        using var input = JsonDocument.Parse(afterBundle.InputJson);
        var root = input.RootElement;
        var note = root.GetProperty("note");
        // 根 createdAtMillis 与 note.revision 都取正文版本时钟 11-03，取不到 11-20。
        Assert.Equal(
            BodyEditedAt.ToUnixTimeMilliseconds(),
            root.GetProperty("createdAtMillis").GetInt64());
        Assert.Equal(
            BodyEditedAt.ToUnixTimeMilliseconds(),
            note.GetProperty("revision").GetInt64());
        Assert.Equal(
            CreatedAt.ToUnixTimeMilliseconds(),
            note.GetProperty("createdAtMillis").GetInt64());
        Assert.NotEqual(
            MaterialAddedAt.ToUnixTimeMilliseconds(),
            root.GetProperty("createdAtMillis").GetInt64());

        // 组包本身不落盘，note.json 与重开后的列表时间都保持正文编辑时刻。
        Assert.Equal(noteJsonBefore, await File.ReadAllTextAsync(notePath));
        Assert.Equal(BodyEditedAt, reloaded.UpdatedAt);
        Assert.Equal(CreatedAt, reloaded.CreatedAt);
        var rows = await reopened.ListWithFailuresAsync(null, LocalNoteSort.UpdatedAtDescending);
        var row = Assert.Single(rows.Notes);
        Assert.Equal(CreatedAt, row.CreatedAt);
        Assert.Equal(BodyEditedAt, row.UpdatedAt);
    }

    /// <summary>
    /// A02-02 / A02-08：只写材料的检查点走 <c>AddMaterialsWithCheckpointAsync</c>，
    /// 版本 <c>Reason</c> 为 <c>MaterialAdded</c>；带录音材料时改写为
    /// <c>RecordingAdded</c>。上传回执按实际代码只落 <c>cloud-bindings.json</c>
    /// 的 <c>Phase</c>/<c>LastVersionId</c>/<c>UpdatedAt</c>，服务端处理结果由
    /// <c>UploadVersionAsync</c> 的响应阶段写回绑定，两者都不碰 <c>note.json</c>。
    /// </summary>
    [Fact]
    public async Task MaterialOnlyCheckpointAdvancesUpdatedAtButUploadReceiptOnlyTouchesBindings()
    {
        var now = CreatedAt;
        var store = new LocalNoteStore(_root, clock: () => now);
        var created = await store.CreateAsync("甲·材料定位");
        now = BodyEditedAt;
        var edited = await store.SaveAsync(created.NoteId, "甲·材料定位", "梯度下降 学习率");

        now = MaterialAddedAt;
        var withPhoto = await store.AddMaterialsAsync(edited.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(OnePixelPng),
                "板书.png",
                LocalNoteMaterialKind.Photo,
                "image/png"),
        ]);
        var photoVersion = await store.LoadVersionAsync(
            withPhoto.NoteId,
            withPhoto.CurrentVersionId);
        Assert.Equal(LocalNoteCheckpointReason.MaterialAdded, photoVersion.Reason);
        Assert.Equal(MaterialAddedAt, photoVersion.CreatedAt);
        Assert.Equal("梯度下降 学习率", photoVersion.Markdown);
        AssertNoteClock(withPhoto.NoteId, CreatedAt, MaterialAddedAt);

        // 录音材料把同一检查点标记为 RecordingAdded。
        var recordedAt = MaterialAddedAt.AddMinutes(5);
        now = recordedAt;
        var withRecording = await store.AddMaterialsAsync(
            withPhoto.NoteId,
            [
                new LocalNoteMaterialInput(
                    new MemoryStream(SyntheticWave()),
                    "录音 1.wav",
                    LocalNoteMaterialKind.Recording,
                    "audio/wav",
                    DurationMilliseconds: 65 * 60 * 1000),
            ],
            LocalNoteCheckpointReason.MaterialAdded);
        var recordingVersion = await store.LoadVersionAsync(
            withRecording.NoteId,
            withRecording.CurrentVersionId);
        Assert.Equal(LocalNoteCheckpointReason.RecordingAdded, recordingVersion.Reason);
        Assert.Equal(recordedAt, recordingVersion.CreatedAt);
        AssertNoteClock(withRecording.NoteId, CreatedAt, recordedAt);

        // 上传回执与服务端处理结果只写 cloud-bindings.json。
        var notePath = NotePath(withRecording.NoteId);
        var noteJsonBefore = await File.ReadAllTextAsync(notePath);
        now = UploadReceiptAt;
        await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
        {
            NoteId = withRecording.NoteId,
            ServerUrl = "http://127.0.0.1:5858",
            AccountId = "11111111-1111-1111-1111-111111111111",
            BaseVersionId = null,
            CurrentVersionId = withRecording.CurrentVersionId,
            LastVersionId = withRecording.CurrentVersionId,
            Phase = "Uploading",
            HasConflict = false,
            UpdatedAt = now,
            UploadAttemptId = Guid.Parse("99999999-9999-4999-8999-999999999999"),
        });
        Assert.Equal(noteJsonBefore, await File.ReadAllTextAsync(notePath));
        var uploading = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            "11111111-1111-1111-1111-111111111111"));
        Assert.Equal("Uploading", uploading.Phase);
        Assert.Equal(UploadReceiptAt, uploading.UpdatedAt);

        // 服务端受理后写回的完成回执仍不改 note.json，只是替换绑定阶段。
        var acceptedAt = UploadReceiptAt.AddMinutes(1);
        now = acceptedAt;
        var completed = uploading with
        {
            Phase = "Uploaded",
            UpdatedAt = acceptedAt,
            UploadAttemptId = null,
        };
        Assert.True(await store.SaveCloudBindingIfAttemptAsync(
            completed,
            uploading.UploadAttemptId!.Value));
        Assert.Equal(noteJsonBefore, await File.ReadAllTextAsync(notePath));
        var receipt = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            "11111111-1111-1111-1111-111111111111"));
        Assert.Equal("Uploaded", receipt.Phase);
        Assert.Equal(acceptedAt, receipt.UpdatedAt);
        Assert.Equal(withRecording.CurrentVersionId, receipt.LastVersionId);

        // 重开后列表的最后编辑仍是材料检查点，不是上传时刻。
        var reopened = new LocalNoteStore(_root);
        var rows = await reopened.ListWithFailuresAsync(null, LocalNoteSort.UpdatedAtDescending);
        var row = Assert.Single(rows.Notes);
        Assert.Equal(CreatedAt, row.CreatedAt);
        Assert.Equal(recordedAt, row.UpdatedAt);
    }

    private string NotePath(Guid noteId) =>
        Path.Combine(_root, "notes", noteId.ToString("N"), "note.json");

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
