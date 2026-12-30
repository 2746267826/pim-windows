using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.Tests;

public sealed class CloudNoteMaterialServiceTests : IDisposable
{
    private const string AccountId = "11111111-1111-1111-1111-111111111111";
    private const string ServerUrl = "http://127.0.0.1:5858";
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-cloud-note-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task BundleUsesServerSchemaAndPinsEveryMixedMaterial()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("课堂记录");
        note = await store.SaveAsync(note.NoteId, "课堂记录", "# 板书\n正文");
        await using (var photo = new MemoryStream(OnePixelPng))
        {
            note = await store.AddMaterialsAsync(note.NoteId,
            [
                new LocalNoteMaterialInput(photo, "photo.png", LocalNoteMaterialKind.Photo, "image/png"),
            ]);
        }

        using (var inkPreview = new MemoryStream(OnePixelPng))
        {
            var strokeId = Guid.Parse("33333333-3333-4333-8333-333333333333");
            note = await store.AddHandwritingAsync(
                note.NoteId,
                inkPreview,
                $$"""
                {
                  "schemaVersion": 1,
                  "width": 320,
                  "height": 180,
                  "futureRoot": "bundle-root",
                  "strokeIds": ["{{strokeId:D}}"],
                  "strokeStyles": [{"color": "#b8373c", "width": 1.8, "futureStyle": 9}],
                  "strokes": [
                    {
                      "color": "#b8373c",
                      "width": 1.8,
                      "futureStroke": "pen",
                      "points": [
                        {"x": 10, "y": 20, "pressure": 0.5, "futurePoint": 3},
                        {"x": 30, "y": 40, "pressure": 0.7, "futurePoint": 4}
                      ]
                    }
                  ]
                }
                """,
                "手写 1",
                320,
                180);
        }

        var wave = SyntheticWave(800);
        await using (var recording = new MemoryStream(wave))
        {
            note = await store.AddMaterialsAsync(note.NoteId,
            [
                new LocalNoteMaterialInput(
                    recording,
                    "录音 1.wav",
                    LocalNoteMaterialKind.Recording,
                    "audio/wav"),
            ]);
        }

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        using var input = JsonDocument.Parse(bundle.InputJson);
        using var manifest = JsonDocument.Parse(bundle.ManifestJson);
        using var serverNote = JsonDocument.Parse(
            input.RootElement.GetProperty("note").GetRawText());

        Assert.Equal(1, input.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(note.NoteId.ToString("D"), serverNote.RootElement.GetProperty("id").GetString());
        Assert.Equal("课堂记录", serverNote.RootElement.GetProperty("title").GetString());
        Assert.Equal(
            new[] { "markdown", "photo", "ink" },
            serverNote.RootElement.GetProperty("blocks").EnumerateArray()
                .Select(block => block.GetProperty("kind").GetString()).ToArray());
        var ink = serverNote.RootElement.GetProperty("blocks")[2].GetProperty("ink");
        Assert.Equal(320, ink.GetProperty("width").GetDouble());
        Assert.Equal(2, ink.GetProperty("strokes")[0].GetProperty("points").GetArrayLength());
        Assert.Equal(
            "33333333-3333-4333-8333-333333333333",
            ink.GetProperty("strokeIds")[0].GetString());
        Assert.Equal("#b8373c", ink.GetProperty("strokeStyles")[0].GetProperty("color").GetString());
        Assert.Equal(1.8, ink.GetProperty("strokeStyles")[0].GetProperty("width").GetDouble());
        Assert.Equal("#b8373c", ink.GetProperty("strokes")[0].GetProperty("color").GetString());
        Assert.Equal(1.8, ink.GetProperty("strokes")[0].GetProperty("width").GetDouble());
        Assert.False(ink.TryGetProperty("schemaVersion", out _));
        Assert.Equal("bundle-root", ink.GetProperty("futureRoot").GetString());
        Assert.Equal(9, ink.GetProperty("strokeStyles")[0].GetProperty("futureStyle").GetInt32());
        Assert.Equal("pen", ink.GetProperty("strokes")[0].GetProperty("futureStroke").GetString());
        Assert.Equal(
            3,
            ink.GetProperty("strokes")[0].GetProperty("points")[0]
                .GetProperty("futurePoint").GetInt32());

        var recordings = input.RootElement.GetProperty("recordings");
        Assert.Single(recordings.EnumerateArray());
        Assert.Equal(
            800,
            recordings[0].GetProperty("chunks")[0].GetProperty("samples").GetInt64());

        var files = manifest.RootElement.GetProperty("files");
        Assert.Equal(6, files.GetArrayLength());
        Assert.Equal("note.json", files[0].GetProperty("path").GetString());
        Assert.Equal("document.md", files[1].GetProperty("path").GetString());
        Assert.Equal("Photo", files[2].GetProperty("kind").GetString());
        Assert.Equal("InkPreview", files[3].GetProperty("kind").GetString());
        Assert.StartsWith("assets/", files[3].GetProperty("path").GetString(), StringComparison.Ordinal);
        Assert.EndsWith(".png", files[3].GetProperty("path").GetString(), StringComparison.Ordinal);
        Assert.Equal("RecordingManifest", files[4].GetProperty("kind").GetString());
        Assert.Equal("AudioChunk", files[5].GetProperty("kind").GetString());
        Assert.Contains("![手写卡片](assets/", bundle.Files[1].OpenReadText(), StringComparison.Ordinal);

        Assert.Equal(bundle.Files.Count, files.GetArrayLength());
        Assert.Equal(
            Hash(Encoding.UTF8.GetBytes(bundle.InputJson)),
            manifest.RootElement.GetProperty("inputSha256").GetString());
        foreach (var file in bundle.Files)
        {
            await using var stream = file.OpenRead();
            Assert.Equal(file.SizeBytes, stream.Length);
            Assert.Equal(file.Sha256, await HashAsync(stream));
        }
    }

    [Fact]
    public void ServerInkRestoreKeepsPerStrokeStyleAndIdentity()
    {
        const string serverInk = """
            {
              "width": 320,
              "height": 180,
              "futureRoot": "server-root",
              "strokeIds": [
                "11111111-1111-4111-8111-111111111111",
                "22222222-2222-4222-8222-222222222222"
              ],
              "strokeStyles": [
                {"color": "#245fba", "width": 6, "futureStyle": "blue"},
                {"color": "#216e4e", "width": 1.8, "futureStyle": "green"}
              ],
              "strokes": [
                {
                  "color": "#245fba",
                  "width": 6,
                  "futureStroke": "first",
                  "points": [{"x": 10, "y": 20, "pressure": 0.5, "futurePoint": 11}]
                },
                {
                  "color": "#216e4e",
                  "width": 1.8,
                  "futureStroke": "second",
                  "points": [{"x": 30, "y": 40, "pressure": 0.5, "futurePoint": 12}]
                }
              ]
            }
            """;

        var localSource = CloudNoteMaterialService.ConvertServerInkToLocalSource(
            serverInk,
            320,
            180);
        var parsed = LocalInkDocumentCodec.Parse(localSource);

        using var restored = JsonDocument.Parse(localSource);
        var restoredRoot = restored.RootElement;
        Assert.Equal(1, restoredRoot.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("server-root", restoredRoot.GetProperty("futureRoot").GetString());
        Assert.Equal(
            "blue",
            restoredRoot.GetProperty("strokeStyles")[0].GetProperty("futureStyle").GetString());
        Assert.Equal(
            "first",
            restoredRoot.GetProperty("strokes")[0].GetProperty("futureStroke").GetString());
        Assert.Equal(
            11,
            restoredRoot.GetProperty("strokes")[0].GetProperty("points")[0]
                .GetProperty("futurePoint").GetInt32());

        Assert.Equal(
            new[]
            {
                Guid.Parse("11111111-1111-4111-8111-111111111111"),
                Guid.Parse("22222222-2222-4222-8222-222222222222"),
            },
            parsed.Strokes.Select(stroke => stroke.Id));
        Assert.Equal(new[] { "#245fba", "#216e4e" }, parsed.Strokes.Select(stroke => stroke.Color));
        Assert.Equal(new[] { 6d, 1.8 }, parsed.Strokes.Select(stroke => stroke.Width));
    }

    [Fact]
    public void ServerInkRestoreRejectsPointsOutsideCanvas()
    {
        const string serverInk = """
            {
              "width": 320,
              "height": 180,
              "strokes": [
                {
                  "points": [{"x": -0.5, "y": 20, "pressure": 0.5}]
                }
              ]
            }
            """;

        Assert.Throws<InvalidDataException>(() =>
            CloudNoteMaterialService.ConvertServerInkToLocalSource(serverInk, 320, 180));
    }

    [Fact]
    public async Task UploadRecoversStableVersionSkipsPartsAndEstablishesHead()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("云端");
        note = await store.SaveAsync(note.NoteId, "云端", "第一版");
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new NoteCloudHandler(bundle);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var storageSettings = new LocalStorageCacheSettingsStore(
            Path.Combine(_root, "storage-cache-settings.json"));
        await storageSettings.SaveAsync(
            new LocalStorageCacheSettings(false, DateTimeOffset.MinValue));
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId),
            storageSettings: storageSettings);

        var first = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);
        Assert.Null(first.Binding.BaseVersionId);
        Assert.Equal(note.CurrentVersionId.ToString("D"), first.Binding.CurrentVersionId?.ToString("D"));
        Assert.Equal("Uploaded", first.Upload.Phase);
        Assert.Equal(2, handler.PartUploads);
        Assert.All(handler.PartDigests, digest => Assert.Matches("^[0-9a-f]{64}$", digest));
        var persisted = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Uploaded", persisted.Phase);
        Assert.Equal(note.CurrentVersionId, persisted.CurrentVersionId);
        Assert.Null(persisted.UploadAttemptId);
        Assert.Null(persisted.UploadError);

        handler.Reset(bundle, uploadedParts: true);
        var retry = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);
        Assert.Null(retry.Upload.BaseVersionId);
        Assert.Equal(0, handler.PartUploads);
        Assert.Equal(0, handler.BeginUploads);
        Assert.Equal(0, handler.CompleteUploads);

        note = await store.SaveAsync(note.NoteId, "云端", "第二版");
        bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        handler.Reset(bundle, uploadedParts: false);
        var second = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);
        Assert.Equal(first.Binding.CurrentVersionId?.ToString("D"), second.Upload.BaseVersionId);
        Assert.Equal(2, handler.PartUploads);
    }

    /// <summary>
    /// A02-02/A02-08：延后上传一个已存在的本机版本时，组包只取该版本的时钟，
    /// note.json / 版本 JSON 在整次上传前后逐字节不变；上传与处理回执只写
    /// cloud-bindings.json。服务端处理结果（Phase/CurrentVersionId）由
    /// <c>UploadVersionAsync</c> 的响应阶段回填，回执 UpdatedAt 取服务端调用时刻，
    /// 不写回笔记正文时间。
    /// </summary>
    [Fact]
    public async Task UploadingAnExistingVersionLaterKeepsNoteClockAndWritesOnlyBindings()
    {
        var createdAt = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var bodyEditedAt = new DateTimeOffset(2026, 11, 3, 2, 0, 0, TimeSpan.Zero);
        var uploadStartedAt = new DateTimeOffset(2026, 11, 25, 9, 0, 0, TimeSpan.Zero);
        var store = new LocalNoteStore(_root, clock: () => createdAt);
        var note = await store.CreateAsync("延后上传");
        store = new LocalNoteStore(_root, clock: () => bodyEditedAt);
        note = await store.SaveAsync(note.NoteId, "延后上传", "正文版本");

        var notePath = Path.Combine(_root, "notes", note.NoteId.ToString("N"), "note.json");
        var versionPath = Path.Combine(
            _root,
            "notes",
            note.NoteId.ToString("N"),
            "versions",
            note.CurrentVersionId.ToString("N") + ".json");
        var noteJsonBefore = await File.ReadAllTextAsync(notePath);
        var versionJsonBefore = await File.ReadAllTextAsync(versionPath);

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new NoteCloudHandler(bundle);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        // 更晚的 store 时钟模拟“同一天之后才点上传”。
        var uploadStore = new LocalNoteStore(_root, clock: () => uploadStartedAt);
        var storageSettings = new LocalStorageCacheSettingsStore(
            Path.Combine(_root, "storage-cache-settings.json"));
        await storageSettings.SaveAsync(
            new LocalStorageCacheSettings(false, DateTimeOffset.MinValue));
        var service = new CloudNoteMaterialService(
            api,
            uploadStore,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId),
            storageSettings: storageSettings);

        var before = DateTimeOffset.UtcNow;
        var result = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);
        var after = DateTimeOffset.UtcNow;

        // Handler 断言 begin 请求里的 inputJson 与上传前组包逐字节相同。
        Assert.Equal(1, handler.BeginUploads);
        Assert.Equal("Uploaded", result.Upload.Phase);

        // 整次上传不写笔记与版本文件。
        Assert.Equal(noteJsonBefore, await File.ReadAllTextAsync(notePath));
        Assert.Equal(versionJsonBefore, await File.ReadAllTextAsync(versionPath));

        var binding = Assert.Single(await uploadStore.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Uploaded", binding.Phase);
        Assert.Equal(note.CurrentVersionId, binding.LastVersionId);
        Assert.Equal(note.CurrentVersionId, binding.CurrentVersionId);
        Assert.Null(binding.UploadAttemptId);
        // 回执时钟取服务端调用时刻，不取 note.updatedAt。
        Assert.True(binding.UpdatedAt >= before && binding.UpdatedAt <= after);
        Assert.NotEqual(bodyEditedAt, binding.UpdatedAt);

        // 重开后列表与正文时间仍是 11-03，上传没有推进最后编辑。
        var reopened = new LocalNoteStore(_root);
        var reloaded = await reopened.LoadAsync(note.NoteId);
        Assert.Equal(createdAt, reloaded.CreatedAt);
        Assert.Equal(bodyEditedAt, reloaded.UpdatedAt);
        var rows = await reopened.ListWithFailuresAsync(null, LocalNoteSort.UpdatedAtDescending);
        var row = Assert.Single(rows.Notes);
        Assert.Equal(createdAt, row.CreatedAt);
        Assert.Equal(bodyEditedAt, row.UpdatedAt);
    }

    [Fact]
    public async Task OwnerServerBindingIsPersistedSeparatelyFromNoteContent()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("绑定");
        var binding = new LocalNoteCloudBinding
        {
            NoteId = note.NoteId,
            ServerUrl = "https://pim.example.test",
            AccountId = AccountId,
            BaseVersionId = null,
            CurrentVersionId = note.CurrentVersionId,
            LastVersionId = note.CurrentVersionId,
            Phase = "Uploaded",
            HasConflict = false,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await store.SaveCloudBindingAsync(binding);

        var loaded = await store.LoadCloudBindingAsync(
            note.NoteId,
            "https://pim.example.test",
            AccountId);
        Assert.Equal(binding, loaded);
        Assert.Null(await store.LoadCloudBindingAsync(
            note.NoteId,
            "https://other.example.test",
            AccountId));
        _ = await store.ExportAsync(
            note.NoteId,
            note.CurrentVersionId,
            Path.Combine(_root, "binding.zip"));
        using (var archive = System.IO.Compression.ZipFile.OpenRead(
                   Path.Combine(_root, "binding.zip")))
        {
            Assert.DoesNotContain(
                archive.Entries,
                entry => entry.FullName.Contains("cloud-bindings", StringComparison.OrdinalIgnoreCase));
        }

        var reloaded = Assert.Single(await store.ListCloudBindingsAsync(
            "https://pim.example.test",
            AccountId));
        Assert.Equal(binding, reloaded);
    }

    [Fact]
    public async Task UploadingIsPersistedBeforeBeginAndFailedAttemptIsRetryableAfterRestart()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("失败重试");
        note = await store.SaveAsync(note.NoteId, "失败重试", "同一个固定版本");
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new NoteCloudHandler(bundle);
        LocalNoteCloudBinding? persistedAtBegin = null;
        handler.BeforeBeginResponse = async _ =>
        {
            persistedAtBegin = Assert.Single(await store.ListCloudBindingsAsync(
                "http://127.0.0.1:5858",
                AccountId));
            throw new HttpRequestException("synthetic connection refused");
        };
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.UploadVersionAsync(
                note.NoteId,
                note.CurrentVersionId,
                userConfirmedStorage: true));

        Assert.NotNull(persistedAtBegin);
        Assert.Equal("Uploading", persistedAtBegin.Phase);
        Assert.NotEqual(Guid.Empty, persistedAtBegin.UploadAttemptId!.Value);
        Assert.Equal(note.CurrentVersionId, persistedAtBegin.LastVersionId);
        var failed = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Failed", failed.Phase);
        Assert.NotEqual(Guid.Empty, failed.UploadAttemptId!.Value);
        Assert.Equal(note.CurrentVersionId, failed.LastVersionId);
        Assert.Contains("网络不可达", failed.UploadError, StringComparison.Ordinal);

        handler.BeforeBeginResponse = null;
        handler.Reset(bundle, uploadedParts: false);
        var restartedService = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId));
        var retried = await restartedService.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);

        Assert.Equal(note.CurrentVersionId, retried.Binding.CurrentVersionId);
        Assert.Equal(1, handler.BeginUploads);
        Assert.Equal(1, handler.CompleteUploads);
        var completed = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Uploaded", completed.Phase);
        Assert.Null(completed.UploadError);
        Assert.Null(completed.UploadAttemptId);
    }

    [Fact]
    public async Task UploadStateChangesAreReportedInOrderWithoutChangingTheDurableResult()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("状态事件");
        note = await store.SaveAsync(note.NoteId, "状态事件", "事件只观察，不替代落盘");
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new NoteCloudHandler(bundle);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId));
        var observed = new List<string>();
        service.UploadStateChanged += binding => observed.Add(binding.Phase);

        await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);

        Assert.Equal(["Uploading", "Uploaded"], observed);
        var persisted = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Uploaded", persisted.Phase);
        Assert.Equal(note.CurrentVersionId, persisted.CurrentVersionId);
    }

    [Fact]
    public async Task CancelledUploadPersistsCancelledAndRetryReusesTheSameVersionWithoutCompletingTwice()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("取消");
        note = await store.SaveAsync(note.NoteId, "取消", "同一版本重试");
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new NoteCloudHandler(bundle);
        using var cts = new CancellationTokenSource();
        handler.BeforeBeginResponse = cancellationToken =>
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.UploadVersionAsync(
                note.NoteId,
                note.CurrentVersionId,
                userConfirmedStorage: true,
                cts.Token));

        var cancelled = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Cancelled", cancelled.Phase);
        Assert.Equal(note.CurrentVersionId, cancelled.LastVersionId);
        Assert.Contains("取消", cancelled.UploadError, StringComparison.Ordinal);
        Assert.Equal(0, handler.CompleteUploads);

        handler.Reset(bundle, uploadedParts: false);
        var retried = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);

        Assert.Equal(note.CurrentVersionId.ToString("D"), retried.Upload.VersionId);
        Assert.Equal(1, handler.BeginUploads);
        Assert.Equal(1, handler.CompleteUploads);
    }

    [Fact]
    public async Task LateFailureCannotOverwriteANewerUploadAttempt()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("竞态");
        note = await store.SaveAsync(note.NoteId, "竞态", "旧任务失败不能覆盖新任务");
        var newerAttempt = Guid.NewGuid();
        var staleAttempt = Guid.NewGuid();
        var uploading = new LocalNoteCloudBinding
        {
            NoteId = note.NoteId,
            ServerUrl = "http://127.0.0.1:5858",
            AccountId = AccountId,
            CurrentVersionId = note.CurrentVersionId,
            LastVersionId = note.CurrentVersionId,
            Phase = "Uploading",
            HasConflict = false,
            UpdatedAt = DateTimeOffset.UtcNow,
            UploadAttemptId = staleAttempt,
        };
        await store.SaveCloudBindingAsync(uploading);
        await store.SaveCloudBindingAsync(uploading with
        {
            Phase = "Uploading",
            UploadAttemptId = newerAttempt,
            UpdatedAt = uploading.UpdatedAt.AddSeconds(1),
        });

        var applied = await store.SaveCloudBindingIfAttemptAsync(
            uploading with
            {
                Phase = "Failed",
                UploadAttemptId = staleAttempt,
                UploadError = "旧任务迟到失败",
                UpdatedAt = uploading.UpdatedAt.AddSeconds(2),
            },
            staleAttempt);

        Assert.False(applied);
        var current = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Uploading", current.Phase);
        Assert.Equal(newerAttempt, current.UploadAttemptId);
        Assert.Null(current.UploadError);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "登录状态已失效")]
    [InlineData(HttpStatusCode.Forbidden, "没有访问")]
    public void UploadPermissionFailuresMapToDistinctUserMessages(
        HttpStatusCode statusCode,
        string expected)
    {
        var exception = new HttpRequestException(
            "synthetic response",
            null,
            statusCode);

        var message = CloudNoteErrorMessage.Describe(exception);

        Assert.Contains(expected, message, StringComparison.Ordinal);
    }

    [Fact]
    public void NetworkFailureMapsToUnreachableInsteadOfLoginOrPermission()
    {
        var message = CloudNoteErrorMessage.Describe(
            new HttpRequestException("connection refused"));

        Assert.Contains("网络不可达", message, StringComparison.Ordinal);
        Assert.DoesNotContain("登录", message, StringComparison.Ordinal);
        Assert.DoesNotContain("权限", message, StringComparison.Ordinal);
    }

    [Fact]
    public void CloudErrorSummariesDoNotExposeExceptionOrServerResponseText()
    {
        const string privateErrorText = "server token and internal exception details";
        var exceptionMessage = CloudNoteErrorMessage.Describe(new IOException(privateErrorText));
        var responseMessage = CloudNoteErrorMessage.Describe(new NoteApiResponseException(
            HttpStatusCode.BadRequest,
            73142,
            "private-correlation-id",
            privateErrorText,
            retryAfter: null));

        Assert.Contains("本机文件读写未完成", exceptionMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(privateErrorText, exceptionMessage, StringComparison.Ordinal);
        Assert.Contains("云端请求未完成", responseMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(privateErrorText, responseMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("73142", responseMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("private-correlation-id", responseMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PermissionFailureIsPersistedForRetryAndMapsToTheSameUserMessage()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("无权限");
        note = await store.SaveAsync(note.NoteId, "无权限", "服务端拒绝");
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new NoteCloudHandler(bundle);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId));
        handler.BeforeBeginResponse = _ => throw new HttpRequestException(
            "synthetic forbidden",
            null,
            HttpStatusCode.Forbidden);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.UploadVersionAsync(
                note.NoteId,
                note.CurrentVersionId,
                userConfirmedStorage: true));

        Assert.Contains("没有访问", CloudNoteErrorMessage.Describe(error), StringComparison.Ordinal);
        var failed = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Failed", failed.Phase);
        Assert.Equal(note.CurrentVersionId, failed.LastVersionId);
        Assert.Contains("没有访问", failed.UploadError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnauthorizedFailureIsPersistedAsLoginExpiredNotNetworkUnreachable()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("登录失效");
        note = await store.SaveAsync(note.NoteId, "登录失效", "令牌过期");
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new NoteCloudHandler(bundle);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId));
        handler.BeforeBeginResponse = _ => throw new HttpRequestException(
            "synthetic unauthorized",
            null,
            HttpStatusCode.Unauthorized);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.UploadVersionAsync(
                note.NoteId,
                note.CurrentVersionId,
                userConfirmedStorage: true));

        var failed = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Failed", failed.Phase);
        Assert.Contains("登录状态已失效", failed.UploadError, StringComparison.Ordinal);
        Assert.DoesNotContain("网络不可达", failed.UploadError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LostBindingRecoversTheOwnerServerHeadBeforeUploadingTheNextVersion()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("恢复");
        note = await store.SaveAsync(note.NoteId, "恢复", "第一版");
        var firstBundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new NoteCloudHandler(firstBundle);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var storageSettings = new LocalStorageCacheSettingsStore(
            Path.Combine(_root, "storage-cache-settings.json"));
        await storageSettings.SaveAsync(
            new LocalStorageCacheSettings(false, DateTimeOffset.MinValue));
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId),
            storageSettings: storageSettings);
        var first = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);

        File.Delete(Path.Combine(_root, "cloud-bindings.json"));
        note = await store.SaveAsync(note.NoteId, "恢复", "第二版");
        var secondBundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        handler.Reset(secondBundle, uploadedParts: false);
        var second = await service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);

        Assert.Equal(first.Upload.VersionId, second.Upload.BaseVersionId);
        Assert.Equal(note.CurrentVersionId.ToString("D"), second.Upload.VersionId);
        Assert.Equal(note.CurrentVersionId, second.Binding.CurrentVersionId);
    }

    [Fact]
    public async Task AccountSwitchAfterAPartAbortsBeforeTheNextPartAndWritesNoReceipt()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("账号切换");
        note = await store.SaveAsync(note.NoteId, "账号切换", "不得串到另一账号");
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new NoteCloudHandler(bundle);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-account-a-token");
        var activeAccount = AccountId;
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", activeAccount));
        handler.AfterPartUploaded = () =>
            activeAccount = "22222222-2222-2222-2222-222222222222";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UploadVersionAsync(
                note.NoteId,
                note.CurrentVersionId,
                userConfirmedStorage: true));

        Assert.Contains("操作期间已切换", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.PartUploads);
        var failed = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Failed", failed.Phase);
        Assert.False(string.IsNullOrWhiteSpace(failed.UploadError));
        Assert.NotEqual(Guid.Empty, failed.UploadAttemptId);
        Assert.Empty(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            activeAccount));
    }

    [Fact]
    public async Task CredentialSwitchAfterAPartAbortsAndWritesNoReceipt()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("凭据切换");
        note = await store.SaveAsync(note.NoteId, "凭据切换", "不得用新会话续传旧材料");
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new NoteCloudHandler(bundle);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-account-a-token");
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId));
        handler.AfterPartUploaded = () => api.SetAccessToken("synthetic-account-b-token");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UploadVersionAsync(
                note.NoteId,
                note.CurrentVersionId,
                userConfirmedStorage: true));

        Assert.Contains("操作期间已切换", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.PartUploads);
        var failed = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Failed", failed.Phase);
        Assert.False(string.IsNullOrWhiteSpace(failed.UploadError));
        Assert.NotEqual(Guid.Empty, failed.UploadAttemptId);
    }

    [Fact]
    public async Task ServerSwitchAfterAPartAbortsAndWritesNoReceipt()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("服务器切换");
        note = await store.SaveAsync(note.NoteId, "服务器切换", "不得续传到另一服务器");
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var handler = new NoteCloudHandler(bundle);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-account-a-token");
        var activeServer = "http://127.0.0.1:5858";
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope(activeServer, AccountId));
        handler.AfterPartUploaded = () => activeServer = "https://other.example.test";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UploadVersionAsync(
                note.NoteId,
                note.CurrentVersionId,
                userConfirmedStorage: true));

        Assert.Contains("操作期间已切换", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.PartUploads);
        var failed = Assert.Single(await store.ListCloudBindingsAsync(
            "http://127.0.0.1:5858",
            AccountId));
        Assert.Equal("Failed", failed.Phase);
        Assert.False(string.IsNullOrWhiteSpace(failed.UploadError));
        Assert.NotEqual(Guid.Empty, failed.UploadAttemptId);
        Assert.Empty(await store.ListCloudBindingsAsync(
            activeServer,
            AccountId));
    }

    [Fact]
    public async Task ExitPauseReadbackKeepsEveryServerConfirmedPartAcrossIdentitySwitches()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("退出暂停读回");
        note = await store.SaveAsync(note.NoteId, note.Title, "退出暂停正文");
        using (var photo = new MemoryStream(OnePixelPng))
        {
            note = await store.AddMaterialsAsync(
                note.NoteId,
                [new LocalNoteMaterialInput(
                    photo, "原件.png", LocalNoteMaterialKind.Photo, "image/png")]);
        }

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        Assert.Equal(3, bundle.Files.Count);
        var source = SourceDigest(bundle);
        var taskId = Guid.NewGuid();
        var confirmed = bundle.Files
            .Select((_, index) => index)
            .ToDictionary(
                index => index,
                index => index == 0 ? Array.Empty<int>() : new[] { 0 });
        await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
        {
            NoteId = note.NoteId,
            ServerUrl = ServerUrl,
            AccountId = AccountId,
            LastVersionId = note.CurrentVersionId,
            Phase = "PausedForExit",
            UpdatedAt = DateTimeOffset.UtcNow,
            UploadTaskId = taskId,
            UploadAttemptId = Guid.NewGuid(),
            UploadSourceSha256 = source,
            UploadPartSize = 1_048_576,
            ConfirmedUploadParts = confirmed.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToArray()),
        });
        var manual = await store.CreateAsync("手动继续上传");
        manual = await store.SaveAsync(manual.NoteId, manual.Title, "手动继续正文");
        await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
        {
            NoteId = manual.NoteId,
            ServerUrl = ServerUrl,
            AccountId = AccountId,
            LastVersionId = manual.CurrentVersionId,
            Phase = "Cancelled",
            UpdatedAt = DateTimeOffset.UtcNow,
            UploadAttemptId = Guid.NewGuid(),
        });

        var handler = new NoteCloudHandler(bundle)
        {
            UploadedPartsForFile = index => confirmed[index],
        };
        var blocked = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        handler.BeforePart = async (index, token) =>
        {
            if (index != 0)
            {
                return;
            }

            blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-account-a-token");
        var activeAccount = AccountId;
        var activeServer = ServerUrl;
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope(activeServer, activeAccount));

        var resume = service.ResumePausedUploadsAsync();
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var inFlight = await store.LoadCloudBindingAsync(note.NoteId, ServerUrl, AccountId);
        Assert.NotNull(inFlight);
        Assert.Equal("Uploading", inFlight!.Phase);
        Assert.Equal(taskId, inFlight.UploadTaskId);
        Assert.Equal(note.CurrentVersionId, inFlight.LastVersionId);
        Assert.Equal(source, inFlight.UploadSourceSha256);

        await service.PrepareUploadsForExitAsync(CancellationToken.None);
        await Record.ExceptionAsync(() => resume);

        var reopenedStore = new LocalNoteStore(_root);
        var paused = await reopenedStore.LoadCloudBindingAsync(note.NoteId, ServerUrl, AccountId);
        Assert.NotNull(paused);
        Assert.Equal("PausedForExit", paused!.Phase);
        Assert.Equal(taskId, paused.UploadTaskId);
        Assert.Equal(note.CurrentVersionId, paused.LastVersionId);
        Assert.Equal(source, paused.UploadSourceSha256);
        Assert.Equal(1_048_576, paused.UploadPartSize);
        Assert.Equal(inFlight.UploadAttemptId, paused.UploadAttemptId);
        Assert.NotNull(paused.ConfirmedUploadParts);
        Assert.Equal(
            confirmed.Keys.Order().ToArray(),
            paused.ConfirmedUploadParts!.Keys.Order().ToArray());
        foreach (var (fileIndex, expected) in confirmed)
        {
            Assert.True(
                paused.ConfirmedUploadParts.TryGetValue(fileIndex, out var indexes),
                $"本机暂停回执缺少文件 {fileIndex} 的已确认分片：{paused.ConfirmedUploadParts.Count} 项");
            Assert.Equal(expected, indexes);
            var file = bundle.Files[fileIndex];
            var partCount = checked((int)((file.SizeBytes + paused.UploadPartSize.Value - 1)
                / paused.UploadPartSize.Value));
            Assert.All(indexes, index => Assert.InRange(index, 0, partCount - 1));
        }

        // A process restart builds a new service over the persisted root; the
        // exit hold belongs to the old process and must not leak into it.
        var restarted = new CloudNoteMaterialService(
            api,
            reopenedStore,
            () => new CloudNoteAccountScope(activeServer, activeAccount));

        handler.BeforePart = null;
        handler.ResetCounts();
        activeAccount = "22222222-2222-2222-2222-222222222222";
        await restarted.ResumePausedUploadsAsync();
        Assert.Equal(0, handler.BeginUploads);
        Assert.Equal(0, handler.PartUploads);
        Assert.Equal(0, handler.CompleteUploads);
        Assert.Equal(
            "PausedForExit",
            (await reopenedStore.LoadCloudBindingAsync(note.NoteId, ServerUrl, AccountId))!.Phase);

        activeAccount = AccountId;
        activeServer = "https://other.example.test";
        await restarted.ResumePausedUploadsAsync();
        Assert.Equal(0, handler.BeginUploads);
        Assert.Equal(0, handler.PartUploads);
        Assert.Equal(0, handler.CompleteUploads);
        Assert.Equal(
            "PausedForExit",
            (await reopenedStore.LoadCloudBindingAsync(note.NoteId, ServerUrl, AccountId))!.Phase);

        activeServer = ServerUrl;
        await restarted.ResumePausedUploadsAsync();
        Assert.Equal(1, handler.BeginUploads);
        Assert.Equal(new[] { note.NoteId.ToString("D") }, handler.BeginNoteIds.ToArray());
        Assert.Equal(1, handler.PartUploads);
        Assert.Equal(new[] { 0 }, handler.PartIndexes);
        var uploaded = await reopenedStore.LoadCloudBindingAsync(note.NoteId, ServerUrl, AccountId);
        Assert.NotNull(uploaded);
        Assert.Equal("Uploaded", uploaded!.Phase);
        Assert.Equal(taskId, uploaded.UploadTaskId);
        Assert.Equal(source, uploaded.UploadSourceSha256);
        Assert.Equal(
            "Cancelled",
            (await reopenedStore.LoadCloudBindingAsync(manual.NoteId, ServerUrl, AccountId))!.Phase);
        Assert.DoesNotContain(
            handler.BeginNoteIds,
            id => id == manual.NoteId.ToString("D"));
    }

    [Fact]
    public async Task ManualRetryBeforeBeginKeepsThePersistedPartReceiptAcrossExitAndFailure()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("Begin 前保留分片确认");
        note = await store.SaveAsync(note.NoteId, note.Title, "固定版本正文");
        using (var photo = new MemoryStream(OnePixelPng))
        {
            note = await store.AddMaterialsAsync(
                note.NoteId,
                [new LocalNoteMaterialInput(
                    photo, "原件.png", LocalNoteMaterialKind.Photo, "image/png")]);
        }

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        var source = SourceDigest(bundle);
        var taskId = Guid.NewGuid();
        var confirmed = new Dictionary<int, int[]>
        {
            [0] = [0],
            [1] = [],
            [2] = [],
        };
        await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
        {
            NoteId = note.NoteId,
            ServerUrl = ServerUrl,
            AccountId = AccountId,
            LastVersionId = note.CurrentVersionId,
            Phase = "PausedForExit",
            UpdatedAt = DateTimeOffset.UtcNow,
            UploadTaskId = taskId,
            UploadAttemptId = Guid.NewGuid(),
            UploadSourceSha256 = source,
            UploadPartSize = 1_048_576,
            ConfirmedUploadParts = confirmed,
        });

        var handler = new NoteCloudHandler(bundle);
        var beginStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        handler.BeforeBeginResponse = async token =>
        {
            beginStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope(ServerUrl, AccountId));

        var retry = service.UploadVersionAsync(
            note.NoteId,
            note.CurrentVersionId,
            userConfirmedStorage: true);
        await beginStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.PrepareUploadsForExitAsync(
            new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token);
        await Record.ExceptionAsync(() => retry);

        var reopened = new LocalNoteStore(_root);
        var paused = await reopened.LoadCloudBindingAsync(
            note.NoteId, ServerUrl, AccountId);
        Assert.NotNull(paused);
        Assert.Equal("PausedForExit", paused!.Phase);
        Assert.Equal(taskId, paused.UploadTaskId);
        Assert.Equal(note.CurrentVersionId, paused.LastVersionId);
        Assert.Equal(source, paused.UploadSourceSha256);
        Assert.Equal(1_048_576, paused.UploadPartSize);
        AssertParts(confirmed, paused.ConfirmedUploadParts);

        service.AllowUploadsAfterExitFailure();
        handler.BeforeBeginResponse = _ => throw new HttpRequestException(
            "synthetic temporary network failure");
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.UploadVersionAsync(
                note.NoteId,
                note.CurrentVersionId,
                userConfirmedStorage: true));

        var afterFailure = await new LocalNoteStore(_root).LoadCloudBindingAsync(
            note.NoteId, ServerUrl, AccountId);
        Assert.NotNull(afterFailure);
        Assert.Equal("Failed", afterFailure!.Phase);
        Assert.Equal(taskId, afterFailure.UploadTaskId);
        Assert.Equal(source, afterFailure.UploadSourceSha256);
        Assert.Equal(1_048_576, afterFailure.UploadPartSize);
        AssertParts(confirmed, afterFailure.ConfirmedUploadParts);

        static void AssertParts(
            IReadOnlyDictionary<int, int[]> expected,
            IReadOnlyDictionary<int, int[]>? actual)
        {
            Assert.NotNull(actual);
            Assert.Equal(expected.Keys.Order().ToArray(), actual!.Keys.Order().ToArray());
            foreach (var (fileIndex, indexes) in expected)
            {
                Assert.True(actual.TryGetValue(fileIndex, out var persisted));
                Assert.Equal(indexes, persisted);
            }
        }
    }

    [Fact]
    public async Task PartialBeginResponseMissingFileKeepsTheCarriedPartReceiptAndRetriesOnlyMissingFiles()
    {
        var fixture = await CreatePausedUploadFixtureAsync("部分 Begin 缺文件");
        var handler = new NoteCloudHandler(fixture.Bundle)
        {
            BeginResponseMutator = upload =>
            {
                upload.Limits.PartSizeBytes = 524_288;
                upload.Files.RemoveAt(upload.Files.Count - 1);
                return upload;
            },
        };
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var service = new CloudNoteMaterialService(
            api,
            fixture.Store,
            () => new CloudNoteAccountScope(ServerUrl, AccountId));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.UploadVersionAsync(
                fixture.Note.NoteId,
                fixture.Note.CurrentVersionId,
                userConfirmedStorage: true));
        Assert.Contains("文件数量", error.Message, StringComparison.Ordinal);

        var reopened = new LocalNoteStore(_root);
        var failed = await reopened.LoadCloudBindingAsync(
            fixture.Note.NoteId, ServerUrl, AccountId);
        Assert.NotNull(failed);
        Assert.Equal("Failed", failed!.Phase);
        Assert.Equal(fixture.TaskId, failed.UploadTaskId);
        Assert.Equal(fixture.Note.CurrentVersionId, failed.LastVersionId);
        Assert.Equal(fixture.Source, failed.UploadSourceSha256);
        Assert.Equal(1_048_576, failed.UploadPartSize);
        AssertConfirmedParts(fixture.Confirmed, failed.ConfirmedUploadParts);

        handler.BeginResponseMutator = null;
        handler.UploadedPartsForFile = index => index == 0 ? new[] { 0 } : Array.Empty<int>();
        handler.ResetCounts();
        var retried = await service.UploadVersionAsync(
            fixture.Note.NoteId,
            fixture.Note.CurrentVersionId,
            userConfirmedStorage: true);

        Assert.Equal("Uploaded", retried.Upload.Phase);
        Assert.Equal(1, handler.BeginUploads);
        Assert.Equal(2, handler.PartUploads);
        Assert.Equal(new[] { 1, 2 }, handler.PartIndexes.ToArray());
        Assert.Equal(1, handler.CompleteUploads);
        var uploaded = await new LocalNoteStore(_root).LoadCloudBindingAsync(
            fixture.Note.NoteId, ServerUrl, AccountId);
        Assert.NotNull(uploaded);
        Assert.Equal("Uploaded", uploaded!.Phase);
        Assert.Equal(fixture.TaskId, uploaded.UploadTaskId);
        Assert.Equal(fixture.Source, uploaded.UploadSourceSha256);
    }

    [Fact]
    public async Task PartialBeginResponseAfterAValidFileDoesNotOverwriteTheCarriedPartReceipt()
    {
        var fixture = await CreatePausedUploadFixtureAsync("部分 Begin 后项失败");
        var handler = new NoteCloudHandler(fixture.Bundle)
        {
            BeginResponseMutator = upload =>
            {
                upload.Limits.PartSizeBytes = 524_288;
                upload.Files[^1].PartCount = 2;
                return upload;
            },
        };
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var service = new CloudNoteMaterialService(
            api,
            fixture.Store,
            () => new CloudNoteAccountScope(ServerUrl, AccountId));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.UploadVersionAsync(
                fixture.Note.NoteId,
                fixture.Note.CurrentVersionId,
                userConfirmedStorage: true));
        Assert.Contains("分片数量", error.Message, StringComparison.Ordinal);

        var failed = await new LocalNoteStore(_root).LoadCloudBindingAsync(
            fixture.Note.NoteId, ServerUrl, AccountId);
        Assert.NotNull(failed);
        Assert.Equal("Failed", failed!.Phase);
        Assert.Equal(fixture.TaskId, failed.UploadTaskId);
        Assert.Equal(fixture.Note.CurrentVersionId, failed.LastVersionId);
        Assert.Equal(fixture.Source, failed.UploadSourceSha256);
        Assert.Equal(1_048_576, failed.UploadPartSize);
        AssertConfirmedParts(fixture.Confirmed, failed.ConfirmedUploadParts);
        Assert.Equal(0, handler.PartUploads);
        Assert.Equal(0, handler.CompleteUploads);
    }

    [Fact]
    public async Task ExitCancellationDuringBundleBuildKeepsTheCarriedPartReceipt()
    {
        // Many materials make the bundle build yield after UploadVersionAsync
        // has returned, so the exit pause is observed inside BuildAsync before
        // the carried receipt could be copied by the old implementation.
        var fixture = await CreatePausedUploadFixtureAsync(
            "构建阶段退出取消",
            extraPhotos: 512);
        var handler = new NoteCloudHandler(fixture.Bundle);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var service = new CloudNoteMaterialService(
            api,
            fixture.Store,
            () => new CloudNoteAccountScope(ServerUrl, AccountId));

        var upload = service.UploadVersionAsync(
            fixture.Note.NoteId,
            fixture.Note.CurrentVersionId,
            userConfirmedStorage: true);
        await service.PrepareUploadsForExitAsync(
            new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
        await Record.ExceptionAsync(() => upload);

        Assert.Equal(0, handler.BeginUploads);
        var paused = await new LocalNoteStore(_root).LoadCloudBindingAsync(
            fixture.Note.NoteId, ServerUrl, AccountId);
        Assert.NotNull(paused);
        Assert.Equal("PausedForExit", paused!.Phase);
        Assert.Equal(fixture.TaskId, paused.UploadTaskId);
        Assert.Equal(fixture.Note.CurrentVersionId, paused.LastVersionId);
        Assert.Equal(fixture.Source, paused.UploadSourceSha256);
        Assert.Equal(1_048_576, paused.UploadPartSize);
        AssertConfirmedParts(fixture.Confirmed, paused.ConfirmedUploadParts);
    }

    [Fact]
    public async Task NaturalTokenRenewalKeepsThePinnedOperationScope()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("令牌续期");
        var handler = new NoteCloudHandler(
            await new ServerNoteMaterialBundleBuilder(store)
                .BuildAsync(note.NoteId, note.CurrentVersionId));
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-expiring-token");
        api.IsTokenRenewalDue = () => true;
        api.RenewTokenAsync = () =>
        {
            api.SetAccessToken("synthetic-renewed-token");
            return Task.FromResult(true);
        };
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId));
        var generationBeforeRenewal = service.AccountGeneration;

        _ = await service.GetVersionsAsync(note.NoteId);

        Assert.Equal("Bearer synthetic-renewed-token", handler.LastAuthorization);
        Assert.Equal(generationBeforeRenewal, service.AccountGeneration);

        api.SetAccessToken("synthetic-explicit-switch-token");
        Assert.NotEqual(generationBeforeRenewal, service.AccountGeneration);
    }

    [Fact]
    public async Task ResultRevisionSourcesAndConflictOperationsUseTheTypedContract()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("结果");
        var noteId = note.NoteId.ToString("D");
        const string ArtifactId = "88888888-8888-8888-8888-888888888888";
        const string HeadVersionId = "99999999-9999-9999-9999-999999999999";
        const string ConflictVersionId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        var artifactJson = $$"""
            {
              "artifactId": "{{ArtifactId}}",
              "headVersionId": "{{HeadVersionId}}",
              "kind": "CompleteRecord",
              "noteId": "{{noteId}}",
              "revision": "artifact-head-revision",
              "versions": [
                {
                  "author": "Model",
                  "contentSha256": "{{new string('a', 64)}}",
                  "createdAt": "2026-11-01T01:02:03Z",
                  "generationTaskId": "66666666-6666-6666-6666-666666666666",
                  "hasConflict": false,
                  "isHead": true,
                  "sourceVersionId": "22222222-2222-2222-2222-222222222222",
                  "versionId": "{{HeadVersionId}}"
                },
                {
                  "author": "User",
                  "contentSha256": "{{new string('b', 64)}}",
                  "createdAt": "2026-11-01T01:03:03Z",
                  "hasConflict": true,
                  "isHead": false,
                  "parentVersionId": "{{HeadVersionId}}",
                  "sourceVersionId": "22222222-2222-2222-2222-222222222222",
                  "versionId": "{{ConflictVersionId}}"
                }
              ]
            }
            """;
        var versionJson = $$"""
            {
              "artifactId": "{{ArtifactId}}",
              "author": "User",
              "contentMarkdown": "# 并发修订",
              "contentSha256": "{{new string('b', 64)}}",
              "createdAt": "2026-11-01T01:03:03Z",
              "hasConflict": true,
              "inputSha256": "{{new string('c', 64)}}",
              "isHead": false,
              "kind": "CompleteRecord",
              "manifestSha256": "{{new string('d', 64)}}",
              "observedHeadVersionId": "{{HeadVersionId}}",
              "parentVersionId": "{{HeadVersionId}}",
              "planVersion": "plan-v1",
              "promptVersion": "prompt-v1",
              "sourceVersionId": "22222222-2222-2222-2222-222222222222",
              "versionId": "{{ConflictVersionId}}"
            }
            """;
        var mutationJson = $$"""
            {
              "artifact": {{artifactJson}},
              "hasConflict": true,
              "isHead": false,
              "versionId": "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"
            }
            """;
        var sourceJson = $$"""
            {
              "items": [
                {
                  "createdAt": "2026-11-01T01:00:00Z",
                  "hasConflict": false,
                  "isCurrent": true,
                  "noteId": "{{noteId}}",
                  "recordings": 1,
                  "sampleRate": 16000,
                  "phase": "Uploaded",
                  "title": "结果",
                  "totalSamples": 32000,
                  "versionId": "22222222-2222-2222-2222-222222222222"
                },
                {
                  "createdAt": "2026-11-01T00:59:00Z",
                  "hasConflict": true,
                  "isCurrent": false,
                  "noteId": "{{noteId}}",
                  "recordings": 1,
                  "sampleRate": 16000,
                  "phase": "Conflict",
                  "title": "结果旧版",
                  "totalSamples": 16000,
                  "versionId": "33333333-3333-3333-3333-333333333333"
                }
              ],
              "offset": 0,
              "total": 3
            }
            """;
        var sourceLastJson = $$"""
            {
              "items": [
                {
                  "createdAt": "2026-11-01T00:58:00Z",
                  "hasConflict": false,
                  "isCurrent": false,
                  "noteId": "{{noteId}}",
                  "recordings": 0,
                  "sampleRate": 16000,
                  "phase": "Uploaded",
                  "title": "无录音材料",
                  "totalSamples": 0,
                  "versionId": "44444444-4444-4444-4444-444444444444"
                }
              ],
              "offset": 2,
              "total": 3
            }
            """;
        var handler = new CloudResultHandler(
            artifactJson,
            versionJson,
            mutationJson,
            sourceJson,
            sourceLastJson);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var service = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountId));

        var sources = await service.GetMaterialSourcesAsync(pageSize: 2);
        Assert.Equal(3, sources.Count);
        Assert.Equal([0, 2], handler.SourceOffsets);
        Assert.True(sources[1].HasConflict);

        var artifacts = await service.GetDerivedArtifactsAsync(note.NoteId);
        var artifact = Assert.Single(artifacts);
        Assert.Equal(2, artifact.Versions.Count);
        Assert.True(artifact.Versions[1].HasConflict);

        var version = await service.GetDerivedVersionAsync(
            Guid.Parse(ArtifactId),
            Guid.Parse(ConflictVersionId));
        Assert.True(version.HasConflict);
        Assert.Equal("# 并发修订", version.ContentMarkdown);

        var saved = await service.SaveManualRevisionAsync(
            Guid.Parse(ArtifactId),
            Guid.Parse(HeadVersionId),
            "artifact-head-revision",
            "# 人工修订");
        Assert.True(saved.HasConflict);
        Assert.False(saved.IsHead);
        Assert.Equal("# 人工修订", handler.LastManualRevisionContent);
        Assert.Equal(Guid.Parse(HeadVersionId), handler.LastExpectedHeadVersionId);

        var selected = await service.SelectDerivedVersionAsync(
            Guid.Parse(ArtifactId),
            Guid.Parse(ConflictVersionId),
            "artifact-head-revision");
        Assert.Equal(HeadVersionId, selected.HeadVersionId);
        Assert.Equal(ConflictVersionId, handler.LastSelectedVersionId);
    }

    [Fact]
    public void AutomaticUploadRetryStopsAfterNineFailuresAndUsesBoundedExponentialDelay()
    {
        Assert.Equal(9, CloudNoteMaterialService.MaximumAutomaticUploadFailures);
        Assert.True(CloudNoteMaterialService.ShouldScheduleAutomaticRetry(8));
        Assert.False(CloudNoteMaterialService.ShouldScheduleAutomaticRetry(9));
        Assert.Equal(TimeSpan.FromSeconds(15), CloudNoteMaterialService.AutomaticRetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(30), CloudNoteMaterialService.AutomaticRetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(900), CloudNoteMaterialService.AutomaticRetryDelay(9));
    }

    [Fact]
    public void AutomaticUploadRestartIncludesRecoverableStatesAndLeavesManualFailuresPaused()
    {
        Assert.True(CloudNoteMaterialService.IsAutomaticUploadPending("Queued"));
        Assert.True(CloudNoteMaterialService.IsAutomaticUploadPending("WaitingForNetwork"));
        Assert.True(CloudNoteMaterialService.IsAutomaticUploadPending("Uploading"));
        Assert.True(CloudNoteMaterialService.IsAutomaticUploadPending("AuthenticationRequired"));
        Assert.False(CloudNoteMaterialService.IsAutomaticUploadPending("Failed"));
        Assert.False(CloudNoteMaterialService.IsAutomaticUploadPending("PermissionRequired"));
        Assert.False(CloudNoteMaterialService.IsAutomaticUploadPending("ValidationFailed"));
    }

    [Fact]
    public void AutomaticUploadFailuresAreClassifiedAndRetainServerRetryAfter()
    {
        var throttled = CloudNoteMaterialService.ClassifyAutomaticUploadFailure(
            new NoteApiResponseException(
                HttpStatusCode.TooManyRequests,
                42901,
                "synthetic-rate-limit",
                "rate limited",
                TimeSpan.FromHours(3)));
        var authentication = CloudNoteMaterialService.ClassifyAutomaticUploadFailure(
            new HttpRequestException("unauthorized", null, HttpStatusCode.Unauthorized));
        var permission = CloudNoteMaterialService.ClassifyAutomaticUploadFailure(
            new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden));
        var quota = CloudNoteMaterialService.ClassifyAutomaticUploadFailure(
            new HttpRequestException("quota", null, HttpStatusCode.RequestEntityTooLarge));
        var checksum = CloudNoteMaterialService.ClassifyAutomaticUploadFailure(
            new NoteApiResponseException(
                HttpStatusCode.BadRequest,
                40021,
                null,
                "材料 SHA-256 摘要不匹配",
                null));
        var validation = CloudNoteMaterialService.ClassifyAutomaticUploadFailure(
            new HttpRequestException("invalid material", null, HttpStatusCode.UnprocessableEntity));
        var network = CloudNoteMaterialService.ClassifyAutomaticUploadFailure(
            new HttpRequestException("connection refused"));

        Assert.Equal("RateLimited", throttled.Phase);
        Assert.Equal(TimeSpan.FromHours(3), throttled.RetryAfter);
        Assert.Equal(42901, throttled.Code);
        Assert.Equal("AuthenticationRequired", authentication.Phase);
        Assert.Equal("PermissionRequired", permission.Phase);
        Assert.Equal("QuotaExceeded", quota.Phase);
        Assert.Equal("ChecksumFailed", checksum.Phase);
        Assert.Equal("ValidationFailed", validation.Phase);
        Assert.Equal("RetryScheduled", network.Phase);
        Assert.Equal("TemporaryNetwork", network.Kind);
    }

    [Fact]
    public void OfflineTemporaryRequestFailuresWaitWithoutCountingAsServerFailures()
    {
        Assert.True(CloudNoteMaterialService.IsOfflineTemporaryUploadFailure(
            new HttpRequestException("network unavailable"),
            networkAvailable: false));
        Assert.True(CloudNoteMaterialService.IsOfflineTemporaryUploadFailure(
            new TimeoutException("request timed out"),
            networkAvailable: false));
        Assert.False(CloudNoteMaterialService.IsOfflineTemporaryUploadFailure(
            new HttpRequestException("service unavailable", null, HttpStatusCode.ServiceUnavailable),
            networkAvailable: false));
        Assert.False(CloudNoteMaterialService.IsOfflineTemporaryUploadFailure(
            new HttpRequestException("network unavailable"),
            networkAvailable: true));
    }

    [Fact]
    public void AutomaticUploadRetryAfterIsPersistedWithoutShorteningServerDelay()
    {
        var now = DateTimeOffset.Parse("2026-12-30T12:00:00Z");
        var serverDelay = TimeSpan.FromDays(2);

        var retryAt = CloudNoteMaterialService.ComputeAutomaticRetryAt(now, serverDelay, retryCount: 1);

        Assert.Equal(now + serverDelay, retryAt);
        Assert.Equal(now, CloudNoteMaterialService.ComputeAutomaticRetryAt(
            now,
            TimeSpan.FromSeconds(-1),
            retryCount: 1));
        Assert.Equal(DateTimeOffset.MaxValue, CloudNoteMaterialService.ComputeAutomaticRetryAt(
            now,
            TimeSpan.MaxValue,
            retryCount: 1));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static byte[] SyntheticWave(int sampleCount)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + sampleCount * 2);
        writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(16_000);
        writer.Write(32_000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(sampleCount * 2);
        for (var index = 0; index < sampleCount; index++)
        {
            writer.Write((short)(index % 100));
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static string Hash(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string SourceDigest(ServerNoteMaterialBundle bundle)
    {
        var input = SHA256.HashData(Encoding.UTF8.GetBytes(bundle.InputJson));
        var manifest = SHA256.HashData(Encoding.UTF8.GetBytes(bundle.ManifestJson));
        return Convert.ToHexString(SHA256.HashData([.. input, .. manifest]));
    }

    private async Task<PausedUploadFixture> CreatePausedUploadFixtureAsync(
        string title,
        int extraPhotos = 0)
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync(title);
        note = await store.SaveAsync(note.NoteId, note.Title, "固定版本正文");
        var photoCount = 1 + extraPhotos;
        var photos = new List<MemoryStream>();
        try
        {
            var inputs = new List<LocalNoteMaterialInput>(photoCount);
            for (var index = 0; index < photoCount; index++)
            {
                var photo = new MemoryStream(OnePixelPng);
                photos.Add(photo);
                inputs.Add(new LocalNoteMaterialInput(
                    photo,
                    $"原件 {index}.png",
                    LocalNoteMaterialKind.Photo,
                    "image/png"));
            }

            note = await store.AddMaterialsAsync(
                note.NoteId,
                inputs);
        }
        finally
        {
            foreach (var photo in photos)
            {
                photo.Dispose();
            }
        }

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        Assert.Equal(2 + photoCount, bundle.Files.Count);
        var source = SourceDigest(bundle);
        var taskId = Guid.NewGuid();
        var confirmed = bundle.Files
            .Select((_, index) => index)
            .ToDictionary(
                index => index,
                index => index == 0 ? new[] { 0 } : Array.Empty<int>());
        await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
        {
            NoteId = note.NoteId,
            ServerUrl = ServerUrl,
            AccountId = AccountId,
            LastVersionId = note.CurrentVersionId,
            Phase = "PausedForExit",
            UpdatedAt = DateTimeOffset.UtcNow,
            UploadTaskId = taskId,
            UploadAttemptId = Guid.NewGuid(),
            UploadSourceSha256 = source,
            UploadPartSize = 1_048_576,
            ConfirmedUploadParts = confirmed,
        });
        return new PausedUploadFixture(store, note, bundle, taskId, confirmed, source);
    }

    private static void AssertConfirmedParts(
        IReadOnlyDictionary<int, int[]> expected,
        IReadOnlyDictionary<int, int[]>? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Keys.Order().ToArray(), actual!.Keys.Order().ToArray());
        foreach (var (fileIndex, indexes) in expected)
        {
            Assert.True(
                actual.TryGetValue(fileIndex, out var persisted),
                $"本机回执缺少文件 {fileIndex} 的已确认分片：{actual.Count} 项");
            Assert.Equal(indexes, persisted);
        }
    }

    private sealed record PausedUploadFixture(
        LocalNoteStore Store,
        LocalNoteDocument Note,
        ServerNoteMaterialBundle Bundle,
        Guid TaskId,
        Dictionary<int, int[]> Confirmed,
        string Source);

    private static async Task<string> HashAsync(Stream stream)
        => Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();

    private sealed class NoteCloudHandler(ServerNoteMaterialBundle initialBundle) : HttpMessageHandler
    {
        private ServerNoteMaterialBundle _bundle = initialBundle;
        private bool _uploadedParts;
        private NoteMaterialUploadDto? _current;
        private string? _baseVersionId;
        private readonly List<string> _digests = [];

        public int PartUploads { get; private set; }
        public int BeginUploads { get; private set; }
        public int CompleteUploads { get; private set; }
        public IReadOnlyList<string> PartDigests => _digests;
        public List<int> PartIndexes { get; } = [];
        public List<string> BeginNoteIds { get; } = [];
        public int PartResponseCode { get; set; }
        public Func<CancellationToken, Task>? BeforeBeginResponse { get; set; }
        public Func<int, CancellationToken, Task>? BeforePart { get; set; }
        public Func<int, IReadOnlyList<int>>? UploadedPartsForFile { get; set; }
        public Func<NoteMaterialUploadDto, NoteMaterialUploadDto>? BeginResponseMutator { get; set; }
        public Action? AfterPartUploaded { get; set; }
        public string? LastAuthorization { get; private set; }

        public void Reset(ServerNoteMaterialBundle bundle, bool uploadedParts)
        {
            _bundle = bundle;
            _uploadedParts = uploadedParts;
            PartUploads = 0;
            BeginUploads = 0;
            CompleteUploads = 0;
            _digests.Clear();
            PartIndexes.Clear();
            BeginNoteIds.Clear();
        }

        public void ResetCounts()
        {
            PartUploads = 0;
            BeginUploads = 0;
            CompleteUploads = 0;
            _digests.Clear();
            PartIndexes.Clear();
            BeginNoteIds.Clear();
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            LastAuthorization = request.Headers.Authorization?.ToString();
            if (request.Method == HttpMethod.Post
                && uri.AbsolutePath == "/api/v1/native-notes/versions")
            {
                BeginUploads++;
                if (BeforeBeginResponse is not null)
                {
                    await BeforeBeginResponse(cancellationToken);
                }
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.Equal(_bundle.InputJson, document.RootElement.GetProperty("inputJson").GetString());
                Assert.Equal(_bundle.ManifestJson, document.RootElement.GetProperty("manifestJson").GetString());
                Assert.True(document.RootElement.GetProperty("storageConsent").GetBoolean());
                BeginNoteIds.Add(document.RootElement.GetProperty("noteId").GetString()!);
                _baseVersionId = document.RootElement.GetProperty("baseVersionId").GetString();
                _current = UploadDto(phase: "Uploading");
                if (BeginResponseMutator is not null)
                {
                    _current = BeginResponseMutator(_current);
                }
                return JsonResponse(new NoteMaterialUploadDtoApiResponse
                {
                    Code = 0,
                    Data = _current,
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            if (request.Method == HttpMethod.Put && uri.AbsolutePath.Contains("/parts/", StringComparison.Ordinal))
            {
                var digest = QueryValue(uri.Query, "sha256");
                var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                Assert.Equal(digest, Hash(body));
                var index = int.Parse(
                    uri.AbsolutePath.Split('/')[^3],
                    System.Globalization.CultureInfo.InvariantCulture);
                if (BeforePart is not null)
                {
                    await BeforePart(index, cancellationToken);
                }
                _digests.Add(digest);
                PartIndexes.Add(index);
                PartUploads++;
                AfterPartUploaded?.Invoke();
                return JsonResponse(new StringApiResponse
                {
                    Code = PartResponseCode,
                    Data = digest,
                    Message = PartResponseCode == 0 ? "ok" : "分片未被服务器接受",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            if (request.Method == HttpMethod.Post && uri.AbsolutePath.EndsWith("/complete", StringComparison.Ordinal))
            {
                CompleteUploads++;
                _uploadedParts = true;
                _current = UploadDto(phase: "Uploaded");
                return JsonResponse(new NoteMaterialUploadDtoApiResponse
                {
                    Code = 0,
                    Data = _current,
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            if (request.Method == HttpMethod.Get && uri.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal))
            {
                return JsonResponse(new NoteMaterialUploadDtoIReadOnlyListApiResponse
                {
                    Code = 0,
                    Data = _current is null ? [] : [_current],
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private NoteMaterialUploadDto UploadDto(string phase)
        {
            return new NoteMaterialUploadDto
            {
                BaseVersionId = _baseVersionId,
                CreatedAt = DateTimeOffset.UtcNow,
                CurrentVersionId = phase == "Uploaded" ? _bundle.VersionId.ToString("D") : null,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                Files = _bundle.Files.Select((file, index) => new NoteMaterialUploadFileDto
                {
                    Index = index,
                    Kind = file.Kind,
                    PartCount = 1,
                    Path = file.Path,
                    Sha256 = file.Sha256,
                    SizeBytes = file.SizeBytes,
                    UploadedParts = UploadedPartsForFile?.Invoke(index)?.ToList()
                        ?? (_uploadedParts ? [0] : []),
                }).ToList(),
                HasConflict = false,
                IsCurrent = phase == "Uploaded",
                Limits = new NoteMaterialUploadLimitsDto
                {
                    PartSizeBytes = 1_048_576,
                    MaxMetadataCharacters = 8_388_608,
                    MaxVersionBytes = 64L * 1024 * 1024 * 1024,
                    MaxUserReservedBytes = 64L * 1024 * 1024 * 1024,
                    MaxFiles = 100_000,
                    MaxPendingVersions = 20,
                    MaxVersionsPerUser = 10_000,
                    UploadExpiryHours = 24,
                },
                NoteId = _bundle.NoteId.ToString("D"),
                Phase = phase,
                VersionId = _bundle.VersionId.ToString("D"),
            };
        }

        private static string QueryValue(string query, string name)
        {
            foreach (var item in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = item.Split('=', 2);
                if (parts.Length == 2
                    && string.Equals(Uri.UnescapeDataString(parts[0]), name, StringComparison.Ordinal))
                {
                    return Uri.UnescapeDataString(parts[1]);
                }
            }

            throw new InvalidOperationException($"缺少 query {name}");
        }

        private static HttpResponseMessage JsonResponse<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    Encoding.UTF8,
                    "application/json"),
            };
    }

    private sealed class CloudResultHandler(
        string artifactJson,
        string versionJson,
        string mutationJson,
        string firstSourcesJson,
        string lastSourcesJson) : HttpMessageHandler
    {
        private readonly List<int> _sourceOffsets = [];

        public IReadOnlyList<int> SourceOffsets => _sourceOffsets;
        public string? LastManualRevisionContent { get; private set; }
        public Guid? LastExpectedHeadVersionId { get; private set; }
        public string? LastSelectedVersionId { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Get
                && uri.AbsolutePath == "/api/v1/native-notes/asr-tasks/sources")
            {
                var offset = int.Parse(QueryValue(uri.Query, "offset"), System.Globalization.CultureInfo.InvariantCulture);
                _sourceOffsets.Add(offset);
                Assert.Equal("2", QueryValue(uri.Query, "limit"));
                return RawJson(offset == 0 ? firstSourcesJson : lastSourcesJson);
            }

            if (request.Method == HttpMethod.Get
                && uri.AbsolutePath == "/api/v1/native-notes/derived-artifacts")
            {
                Assert.Contains("noteId=", uri.Query, StringComparison.Ordinal);
                return RawJson($"[{artifactJson}]");
            }

            if (request.Method == HttpMethod.Get
                && uri.AbsolutePath.EndsWith(
                    "/derived-artifacts/88888888-8888-8888-8888-888888888888/versions/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                    StringComparison.Ordinal))
            {
                return RawJson(versionJson);
            }

            if (request.Method == HttpMethod.Post
                && uri.AbsolutePath.EndsWith("/manual-revisions", StringComparison.Ordinal))
            {
                using var document = JsonDocument.Parse(
                    await request.Content!.ReadAsStringAsync(cancellationToken));
                LastManualRevisionContent =
                    document.RootElement.GetProperty("contentMarkdown").GetString();
                LastExpectedHeadVersionId = Guid.Parse(
                    document.RootElement.GetProperty("expectedHeadVersionId").GetString()!);
                Assert.Equal("artifact-head-revision",
                    document.RootElement.GetProperty("expectedHeadRevision").GetString());
                Assert.NotEqual(Guid.Empty, Guid.Parse(
                    document.RootElement.GetProperty("revisionId").GetString()!));
                return RawJson(mutationJson);
            }

            if (request.Method == HttpMethod.Post
                && uri.AbsolutePath.EndsWith("/select", StringComparison.Ordinal))
            {
                using var document = JsonDocument.Parse(
                    await request.Content!.ReadAsStringAsync(cancellationToken));
                LastSelectedVersionId =
                    document.RootElement.GetProperty("versionId").GetString();
                Assert.Equal("artifact-head-revision",
                    document.RootElement.GetProperty("expectedHeadRevision").GetString());
                return RawJson(artifactJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage RawJson(string json)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""{"code":0,"data":{{json}},"message":"ok","timestamp":"2026-11-01T00:00:00Z"}""",
                    Encoding.UTF8,
                    "application/json"),
            };

        private static string QueryValue(string query, string name)
        {
            foreach (var item in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = item.Split('=', 2);
                if (parts.Length == 2
                    && string.Equals(Uri.UnescapeDataString(parts[0]), name, StringComparison.Ordinal))
                {
                    return Uri.UnescapeDataString(parts[1]);
                }
            }

            throw new InvalidOperationException($"缺少 query {name}");
        }
    }
}

internal static class ServerBundleTestExtensions
{
    public static string OpenReadText(this ServerNoteMaterialFile file)
    {
        using var stream = file.OpenRead();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
