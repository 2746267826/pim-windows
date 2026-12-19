using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Xunit.Abstractions;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using Point = System.Windows.Point;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

/// <summary>
/// A02-01 / A02-02（e139 第一条[确认]）：从笔记窗口真实的材料入口首次把一张
/// 照片或一段新录音保存到本篇材料列表。正文保持原样、创建时间不变，最后编辑
/// 时间取本次保存时刻；按笔记、固定版本和材料身份重开读回，组包只读且字节稳定。
///
/// 照片/音频文件入口的测试只跳过系统文件对话框（<c>ImportFilesForTestAsync</c>），
/// 之后与点击「添加照片」「添加音频」走同一条 <c>ImportFilesAsync</c>；窗口录音从
/// 真实的录音控件 <see cref="NativeNotesWindow.ToggleRecordingAsync"/> 开始和停止。
/// </summary>
[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteMaterialSaveWindowTests(WpfApplicationFixture wpf, ITestOutputHelper output) : IDisposable
{
    private static readonly DateTimeOffset CreatedAt =
        new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset BodyEditedAt =
        new(2026, 11, 3, 2, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset MaterialSavedAt =
        new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ReopenedAt =
        new(2026, 11, 25, 0, 0, 0, TimeSpan.Zero);

    private const string BodyText = "梯度下降 学习率";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-material-save-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task B14TouchKeyboardKeepsDockAndCaretVisibleAndDockSavePersistsTheDraft()
    {
        var notesRoot = Path.Combine(_root, "b14-keyboard-notes");
        var now = CreatedAt;
        var store = new LocalNoteStore(notesRoot, clock: () => now);
        var created = await store.CreateAsync("B14 触控键盘编辑");
        var recording = new WindowsRecordingService(
            store,
            new WindowCaptureFactory(),
            Path.Combine(_root, "b14-keyboard-recordings"));
        await using var provider = Services(store, recording);
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    Assert.True(await window.OpenNoteForTestAsync(created.NoteId));
                    await window.Dispatcher.InvokeAsync(
                        () => window.UpdateLayout(),
                        DispatcherPriority.ApplicationIdle);

                    var dock = Assert.IsType<Border>(window.FindName("EditorActionDock"));
                    var saveButton = Assert.IsType<Button>(window.FindName("EditorSaveButton"));
                    var scroll = Assert.IsType<ScrollViewer>(window.FindName("DocumentScroll"));
                    var editorColumn = Assert.IsType<Grid>(window.FindName("EditorColumnGrid"));
                    var editor = BodyEditor(window);
                    Assert.Equal(Visibility.Visible, dock.Visibility);

                    now = BodyEditedAt;
                    var body = string.Join(
                        Environment.NewLine,
                        Enumerable.Range(1, 100).Select(index => $"B14 正文行 {index:D3}"));
                    editor.Text = body;
                    editor.CaretIndex = body.Length;
                    window.UpdateLayout();
                    var unoccludedViewportHeight = scroll.ViewportHeight;

                    var keyboardTop = editorColumn.TranslatePoint(
                        new Point(0, Math.Max(0, editorColumn.ActualHeight - 260)),
                        window);
                    var keyboardBottom = editorColumn.TranslatePoint(
                        new Point(editorColumn.ActualWidth, editorColumn.ActualHeight),
                        window);
                    window.SetTouchKeyboardOcclusionForTest(
                        new Rect(keyboardTop, keyboardBottom));
                    Assert.True(editor.Focus());
                    editor.CaretIndex = body.Length;
                    await window.Dispatcher.InvokeAsync(
                        () => window.UpdateLayout(),
                        DispatcherPriority.ApplicationIdle);

                    Assert.True(dock.Margin.Bottom > 0);
                    Assert.True(scroll.ViewportHeight < unoccludedViewportHeight);
                    var caretRect = editor.GetRectFromCharacterIndex(editor.CaretIndex);
                    Assert.False(caretRect.IsEmpty);
                    var caretInViewport = editor
                        .TransformToAncestor(scroll)
                        .TransformBounds(caretRect);
                    Assert.True(caretInViewport.Top >= 0);
                    Assert.True(caretInViewport.Bottom <= scroll.ViewportHeight);

                    var heightBeforeKeyboardResize = window.ActualHeight;
                    window.Height = Math.Max(
                        window.MinHeight,
                        heightBeforeKeyboardResize - 80);
                    await window.Dispatcher.InvokeAsync(
                        () => window.UpdateLayout(),
                        DispatcherPriority.ApplicationIdle);
                    Assert.True(dock.Margin.Bottom > 0);
                    Assert.True(scroll.ViewportHeight < unoccludedViewportHeight);

                    window.Height = heightBeforeKeyboardResize;
                    await window.Dispatcher.InvokeAsync(
                        () => window.UpdateLayout(),
                        DispatcherPriority.ApplicationIdle);
                    Assert.True(dock.Margin.Bottom > 0);

                    saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        async () => (await store.LoadAsync(created.NoteId)).Markdown
                            .Contains("B14 正文行 100", StringComparison.Ordinal),
                        "触控键盘上方的保存按钮写回当前正文");
                    var saved = await store.LoadAsync(created.NoteId);
                    Assert.Equal(body, saved.Markdown);
                    Assert.Equal(BodyEditedAt, saved.UpdatedAt);
                    Assert.Contains("已保存", SaveStateText(window), StringComparison.Ordinal);

                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    window.SetTouchKeyboardOcclusionForTest(
                        new Rect(0, 0, editorColumn.ActualWidth, 260));
                    var title = Assert.IsType<TextBox>(window.FindName("TitleBox"));
                    Assert.True(title.Focus());
                    Assert.False(window.FocusedEditorRevealQueuedForTest);
                    editor.CaretIndex = body.Length;
                    Assert.True(editor.Focus());
                    Assert.False(window.FocusedEditorRevealQueuedForTest);

                    window.SetTouchKeyboardOcclusionForTest(Rect.Empty);
                    await window.Dispatcher.InvokeAsync(
                        () => window.UpdateLayout(),
                        DispatcherPriority.ApplicationIdle);
                    Assert.Equal(0, dock.Margin.Bottom);

                    window.Height = Math.Max(window.MinHeight, window.Height - 80);
                    await window.Dispatcher.InvokeAsync(
                        () => window.UpdateLayout(),
                        DispatcherPriority.ApplicationIdle);
                    Assert.Equal(Visibility.Visible, dock.Visibility);
                }
                finally
                {
                    Close(window);
                }
            });
        }
        finally
        {
            SwapServices(previous);
        }
    }

    [Fact]
    public void B14TouchKeyboardOcclusionRefreshKeepsSystemAndTestSourcesSeparate()
    {
        var state = new TouchKeyboardOcclusionState();
        var initialSystemRect = new Rect(0, 620, 800, 260);
        var resizedSystemRect = new Rect(0, 540, 800, 340);
        var testRect = new Rect(0, 500, 800, 300);

        state.RefreshFromSystem(initialSystemRect);
        Assert.Equal(initialSystemRect, state.Current);

        state.RefreshFromSystem(resizedSystemRect);
        Assert.Equal(resizedSystemRect, state.Current);

        state.SetTestOverride(testRect);
        var latestSystemRect = new Rect(0, 520, 800, 280);
        state.RefreshFromSystem(latestSystemRect);
        Assert.Equal(latestSystemRect, state.SystemSnapshot);
        Assert.Equal(testRect, state.Current);

        state.SetTestOverride(null);
        Assert.Equal(latestSystemRect, state.Current);

        state.RefreshFromSystem(Rect.Empty);
        Assert.Equal(Rect.Empty, state.Current);
    }

    [Theory]
    [InlineData(0, 260)]
    [InlineData(540, 0)]
    public void B14KeyboardDockInsetIgnoresNonDockedOcclusion(
        double occlusionTop,
        double occlusionHeight)
    {
        var editorBounds = new Rect(0, 0, 800, 600);
        var occlusionBounds = new Rect(0, occlusionTop, 800, occlusionHeight);

        Assert.Equal(
            0,
            NativeNotesWindow.CalculateKeyboardDockInset(
                editorBounds,
                occlusionBounds));
    }

    [Fact]
    public async Task FirstPhotoSaveFromTheWindowKeepsBodyAndCreatedTimeAndAdvancesEditTime()
    {
        var notesRoot = Path.Combine(_root, "notes");
        var now = CreatedAt;
        var store = new LocalNoteStore(notesRoot, clock: () => now);
        var created = await store.CreateAsync("甲·照片首存");
        Directory.CreateDirectory(_root);
        var photoPath = Path.Combine(_root, "板书.png");
        await File.WriteAllBytesAsync(photoPath, OnePixelPng);

        var captureFactory = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captureFactory,
            Path.Combine(_root, "recordings"));
        await using var provider = Services(store, recording);
        var previous = SwapServices(provider);
        var notePath = Path.Combine(notesRoot, "notes", created.NoteId.ToString("N"), "note.json");
        var photoId = Guid.Empty;
        var materialVersionId = Guid.Empty;
        var noteJson = string.Empty;
        var bundleInput = string.Empty;
        var bundleManifest = string.Empty;
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    Assert.True(window.IsLoaded);
                    Assert.True(await window.OpenNoteForTestAsync(created.NoteId));

                    now = BodyEditedAt;
                    var editor = BodyEditor(window);
                    editor.Text = BodyText;
                    // 真实输入后光标停在正文末尾；材料标记按该光标位置插入，
                    // 因此保存的 Markdown 是「正文 + 空行 + 标记」。
                    editor.CaretIndex = editor.Text.Length;
                    await WaitForAsync(
                        window,
                        async () => (await store.LoadAsync(created.NoteId)).Markdown == BodyText,
                        "窗口自动保存正文");
                    var bodySaved = await store.LoadAsync(created.NoteId);
                    Assert.Equal(CreatedAt, bodySaved.CreatedAt);
                    Assert.Equal(BodyEditedAt, bodySaved.UpdatedAt);
                    Assert.Equal(BodyText, bodySaved.Markdown);

                    now = MaterialSavedAt;
                    await window.ImportFilesForTestAsync(
                        [photoPath],
                        LocalNoteMaterialKind.Photo);
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);

                    var saved = await store.LoadAsync(created.NoteId);
                    var photo = Assert.Single(saved.Materials);
                    photoId = photo.MaterialId;
                    Assert.Equal(LocalNoteMaterialKind.Photo, photo.Kind);
                    Assert.Equal("板书.png", photo.DisplayName);
                    Assert.True(photo.Length > 0);

                    Assert.Equal(CreatedAt, saved.CreatedAt);
                    Assert.Equal(MaterialSavedAt, saved.UpdatedAt);
                    // 正文文本原样保留：控件里仍是同一段正文（只多出标记周围的空行），
                    // 持久化 Markdown 只多出材料标记。
                    Assert.Equal(BodyText, BodyEditor(window).Text.TrimEnd());
                    Assert.Contains(BodyText, saved.Markdown, StringComparison.Ordinal);
                    Assert.Contains(
                        NativeNoteDocumentLayout.CreateMarker(photo.MaterialId),
                        saved.Markdown,
                        StringComparison.Ordinal);

                    // 两次写入：材料检查点（正文未动）与标记写回（ManualSave）。
                    var versions = await store.ListVersionsAsync(created.NoteId);
                    Assert.Equal(4, versions.Count);
                    var materialVersion = Assert.Single(
                        versions,
                        version => version.Reason == LocalNoteCheckpointReason.MaterialAdded);
                    materialVersionId = materialVersion.VersionId;
                    Assert.Equal(MaterialSavedAt, materialVersion.CreatedAt);
                    Assert.Equal(BodyText, materialVersion.Markdown);
                    Assert.Contains(photo.MaterialId, materialVersion.MaterialIds);
                    var currentVersion = Assert.Single(
                        versions,
                        version => version.VersionId == saved.CurrentVersionId);
                    Assert.Equal(LocalNoteCheckpointReason.ManualSave, currentVersion.Reason);
                    Assert.Equal(MaterialSavedAt, currentVersion.CreatedAt);
                    Assert.Equal(materialVersion.VersionId, currentVersion.ParentVersionId);
                    Assert.Contains(photo.MaterialId, currentVersion.MaterialIds);

                    var row = RowFor(window, created.NoteId);
                    Assert.Equal($"创建 {Format(CreatedAt)}", row.CreatedText);
                    Assert.Equal($"最后编辑 {Format(MaterialSavedAt)}", row.UpdatedText);
                    Assert.Contains(
                        "照片 1",
                        MaterialsText(window),
                        StringComparison.Ordinal);
                    Assert.Contains(
                        Materials(window),
                        material => material.MaterialId == photo.MaterialId
                            && material.Kind == LocalNoteMaterialKind.Photo);
                    Assert.Contains(
                        "照片 · 板书.png",
                        CardTexts(window, photo.MaterialId),
                        StringComparison.Ordinal);
                    Assert.Contains(
                        "材料已保存为新的固定版本",
                        SaveStateText(window),
                        StringComparison.Ordinal);
                    var versionLabels = VersionLabels(window);
                    Assert.Contains(
                        versionLabels,
                        label => label.StartsWith(
                                MaterialSavedAt.ToLocalTime().ToString("MM-dd HH:mm"),
                                StringComparison.Ordinal)
                            && label.Contains("· 材料 ·", StringComparison.Ordinal));
                    Assert.Contains(
                        versionLabels,
                        label => label.StartsWith(
                                MaterialSavedAt.ToLocalTime().ToString("MM-dd HH:mm"),
                                StringComparison.Ordinal)
                            && label.Contains("· 正文保存 ·", StringComparison.Ordinal));

                    // 磁盘读回：note.json 的两个时钟与正文、标记。
                    noteJson = await File.ReadAllTextAsync(notePath);
                    using var noteDocument = JsonDocument.Parse(noteJson);
                    Assert.Equal(
                        CreatedAt,
                        noteDocument.RootElement.GetProperty("createdAt").GetDateTimeOffset());
                    Assert.Equal(
                        MaterialSavedAt,
                        noteDocument.RootElement.GetProperty("updatedAt").GetDateTimeOffset());

                    // 组包与保存分开：只读取当前固定版本，note.json 不因组包变化。
                    var bundle = await new ServerNoteMaterialBundleBuilder(store)
                        .BuildAsync(created.NoteId, saved.CurrentVersionId);
                    bundleInput = bundle.InputJson;
                    bundleManifest = bundle.ManifestJson;
                    using var input = JsonDocument.Parse(bundle.InputJson);
                    var bundleNote = input.RootElement.GetProperty("note");
                    Assert.Equal(
                        MaterialSavedAt.ToUnixTimeMilliseconds(),
                        input.RootElement.GetProperty("createdAtMillis").GetInt64());
                    Assert.Equal(
                        MaterialSavedAt.ToUnixTimeMilliseconds(),
                        bundleNote.GetProperty("revision").GetInt64());
                    Assert.Equal(
                        CreatedAt.ToUnixTimeMilliseconds(),
                        bundleNote.GetProperty("createdAtMillis").GetInt64());
                    Assert.Equal(
                        MaterialSavedAt.ToUnixTimeMilliseconds(),
                        bundleNote.GetProperty("updatedAtMillis").GetInt64());

                    // 照片独立成块：块身份、资产路径、媒体类型、摘要与尺寸（窗口导入不解析尺寸）。
                    var photoBlock = bundleNote.GetProperty("blocks").EnumerateArray().Single(block =>
                        block.GetProperty("kind").GetString() == "photo");
                    var photoBlockId = photoBlock.GetProperty("id").GetString();
                    Assert.Equal(photo.MaterialId.ToString("D"), photoBlock.GetProperty("assetId").GetString());
                    Assert.Equal("image/png", photoBlock.GetProperty("mimeType").GetString());
                    Assert.Equal(photo.ContentSha256, photoBlock.GetProperty("sha256").GetString());
                    Assert.Equal(JsonValueKind.Null, photoBlock.GetProperty("width").ValueKind);
                    Assert.Equal(JsonValueKind.Null, photoBlock.GetProperty("height").ValueKind);
                    var manifest = JsonDocument.Parse(bundle.ManifestJson);
                    var asset = manifest.RootElement.GetProperty("files").EnumerateArray().Single(file =>
                        file.GetProperty("path").GetString()
                            == $"assets/{photo.MaterialId:D}.png");
                    Assert.Equal("Photo", asset.GetProperty("kind").GetString());
                    Assert.Equal(photo.ContentSha256, asset.GetProperty("sha256").GetString());
                    Assert.Equal(photo.Length, asset.GetProperty("sizeBytes").GetInt64());
                    Assert.Equal(photoBlockId, asset.GetProperty("blockId").GetString());
                    Assert.Equal(noteJson, await File.ReadAllTextAsync(notePath));
                }
                finally
                {
                    Close(window);
                }
            });

            // 重开：新的资料库实例和窗口从磁盘按身份读回同一时钟、正文和材料。
            var reopened = new LocalNoteStore(notesRoot, clock: () => ReopenedAt);
            var reopenedRecording = new WindowsRecordingService(
                reopened,
                new WindowCaptureFactory(),
                Path.Combine(_root, "recordings-reopened"));
            await using var reopenedProvider = Services(reopened, reopenedRecording);
            SwapServices(reopenedProvider);
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    Assert.True(window.IsLoaded);
                    Assert.True(await window.OpenNoteForTestAsync(created.NoteId));
                    var reloaded = await reopened.LoadAsync(created.NoteId);

                    Assert.Equal(CreatedAt, reloaded.CreatedAt);
                    Assert.Equal(MaterialSavedAt, reloaded.UpdatedAt);
                    var photo = Assert.Single(reloaded.Materials);
                    Assert.Equal(photoId, photo.MaterialId);
                    Assert.Equal(LocalNoteMaterialKind.Photo, photo.Kind);
                    Assert.Equal(BodyText, BodyEditor(window).Text.TrimEnd());
                    Assert.DoesNotContain(
                        ReopenedAt,
                        new DateTimeOffset?[] { reloaded.CreatedAt, reloaded.UpdatedAt });

                    var row = RowFor(window, created.NoteId);
                    Assert.Equal($"创建 {Format(CreatedAt)}", row.CreatedText);
                    Assert.Equal($"最后编辑 {Format(MaterialSavedAt)}", row.UpdatedText);
                    Assert.Contains(
                        Materials(window),
                        material => material.MaterialId == photoId);
                    Assert.Contains(
                        "照片 · 板书.png",
                        CardTexts(window, photoId),
                        StringComparison.Ordinal);
                    var reloadedVersions = await reopened.ListVersionsAsync(created.NoteId);
                    var materialVersion = Assert.Single(
                        reloadedVersions,
                        version => version.VersionId == materialVersionId
                            && version.Reason == LocalNoteCheckpointReason.MaterialAdded
                            && version.CreatedAt == MaterialSavedAt);
                    var bodyVersion = Assert.Single(reloadedVersions,
                        version => version.VersionId == materialVersion.ParentVersionId);
                    var currentVersion = Assert.Single(reloadedVersions,
                        version => version.VersionId == reloaded.CurrentVersionId);
                    Assert.Equal(materialVersion.VersionId, currentVersion.ParentVersionId);
                    Assert.Equal(BodyText, bodyVersion.Markdown);
                    Assert.Equal(bodyVersion.Markdown, materialVersion.Markdown);
                    Assert.Equal(BodyEditedAt, bodyVersion.ContentUpdatedAt);
                    Assert.Equal(MaterialSavedAt, materialVersion.ContentUpdatedAt);
                    Assert.Equal(MaterialSavedAt, currentVersion.ContentUpdatedAt);

                    var bundleBuilder = new ServerNoteMaterialBundleBuilder(reopened);
                    var rebundled = await bundleBuilder.BuildAsync(created.NoteId, currentVersion.VersionId);
                    Assert.Equal(bundleInput, rebundled.InputJson);
                    Assert.Equal(bundleManifest, rebundled.ManifestJson);
                    Assert.Equal(noteJson, await File.ReadAllTextAsync(notePath));

                    var bodyBundle = await bundleBuilder.BuildAsync(created.NoteId, bodyVersion.VersionId);
                    var materialBundle = await bundleBuilder.BuildAsync(created.NoteId, materialVersion.VersionId);
                    Assert.DoesNotContain(bodyBundle.Files, file => file.Kind == "Photo");
                    var checkpointPhoto = Assert.Single(materialBundle.Files, file => file.Kind == "Photo");
                    var cardPhoto = Assert.Single(rebundled.Files, file => file.Kind == "Photo");
                    Assert.Equal(checkpointPhoto.Path, cardPhoto.Path);
                    Assert.Equal(checkpointPhoto.Sha256, cardPhoto.Sha256);
                    await TraceFrozenBundleAsync(output, "photo-body-parent", bodyBundle, bodyVersion, CreatedAt);
                    await TraceFrozenBundleAsync(output, "photo-material-checkpoint", materialBundle, materialVersion, CreatedAt);
                    await TraceFrozenBundleAsync(output, "photo-current-card", rebundled, currentVersion, CreatedAt);
                }
                finally
                {
                    Close(window);
                }
            });
        }
        finally
        {
            SwapServices(previous);
        }
    }

    internal static async Task TraceFrozenBundleAsync(
        ITestOutputHelper output, string fixture, ServerNoteMaterialBundle bundle,
        LocalNoteVersion version, DateTimeOffset createdAt)
    {
        Assert.Equal(version.NoteId, bundle.NoteId);
        Assert.Equal(version.VersionId, bundle.VersionId);
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using (var input = archive.CreateEntry("input.json").Open())
            {
                await input.WriteAsync(Encoding.UTF8.GetBytes(bundle.InputJson));
            }
            await using (var manifest = archive.CreateEntry("manifest.json").Open())
            {
                await manifest.WriteAsync(Encoding.UTF8.GetBytes(bundle.ManifestJson));
            }
            foreach (var file in bundle.Files)
            {
                await using var source = file.OpenRead();
                using var copy = new MemoryStream();
                await source.CopyToAsync(copy);
                var content = copy.ToArray();
                Assert.Equal(file.SizeBytes, content.LongLength);
                Assert.Equal(file.Sha256, Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());
                await using var entry = archive.CreateEntry("files/" + file.Path).Open();
                await entry.WriteAsync(content);
            }
        }

        var zip = buffer.ToArray();
        var trace = "[WPF-FROZEN-BUNDLE] " + JsonSerializer.Serialize(new
        {
            fixture,
            noteId = bundle.NoteId,
            versionId = bundle.VersionId,
            parentVersionId = version.ParentVersionId,
            reason = version.Reason.ToString(),
            createdAt,
            versionCreatedAt = version.CreatedAt,
            editedAt = version.ContentUpdatedAt,
            sha256 = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant(),
            zipBase64 = Convert.ToBase64String(zip),
        });
        output.WriteLine(trace);
        IsolatedApiEnvironment.Trace(trace);
    }

    [Fact]
    public async Task NewRecordingFromTheWindowKeepsBodyAndCreatedTimeAndMovesEditTimeWithoutNewFixedVersion()
    {
        var notesRoot = Path.Combine(_root, "notes");
        var now = CreatedAt;
        var store = new LocalNoteStore(notesRoot, clock: () => now);
        var created = await store.CreateAsync("甲·录音首存");

        var captureFactory = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captureFactory,
            Path.Combine(_root, "recordings"));
        await using var provider = Services(store, recording);
        var previous = SwapServices(provider);
        var notePath = Path.Combine(notesRoot, "notes", created.NoteId.ToString("N"), "note.json");
        var recordingMaterialId = Guid.Empty;
        var recordingId = Guid.Empty;
        var noteJson = string.Empty;
        var bundleInput = string.Empty;
        var bundleManifest = string.Empty;
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    Assert.True(window.IsLoaded);
                    Assert.True(await window.OpenNoteForTestAsync(created.NoteId));
                    now = BodyEditedAt;
                    var editor = BodyEditor(window);
                    editor.Text = BodyText;
                    // 真实输入后光标停在正文末尾；材料标记按该光标位置插入。
                    editor.CaretIndex = editor.Text.Length;
                    await WaitForAsync(
                        window,
                        async () => (await store.LoadAsync(created.NoteId)).Markdown == BodyText,
                        "窗口自动保存正文");
                    var bodySaved = await store.LoadAsync(created.NoteId);
                    var versionCountBefore = (await store.ListVersionsAsync(created.NoteId)).Count;
                    Assert.Equal(2, versionCountBefore);
                    Assert.Equal(CreatedAt, bodySaved.CreatedAt);
                    Assert.Equal(BodyEditedAt, bodySaved.UpdatedAt);

                    now = MaterialSavedAt;
                    await window.ToggleRecordingAsync();
                    Assert.True(recording.IsRecording);
                    captureFactory.Last.Emit([0, 0, 0, 32]);
                    await window.ToggleRecordingAsync();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    Assert.False(recording.IsRecording);

                    var saved = await store.LoadAsync(created.NoteId);
                    var material = Assert.Single(saved.Materials);
                    recordingMaterialId = material.MaterialId;
                    recordingId = Assert.IsType<Guid>(material.RecordingId);
                    Assert.Equal(LocalNoteMaterialKind.Recording, material.Kind);
                    Assert.True(material.Length > 0);

                    Assert.Equal(CreatedAt, saved.CreatedAt);
                    Assert.Equal(MaterialSavedAt, saved.UpdatedAt);
                    Assert.Equal(BodyText, BodyEditor(window).Text.TrimEnd());
                    Assert.Contains(BodyText, saved.Markdown, StringComparison.Ordinal);
                    Assert.Contains(
                        NativeNoteDocumentLayout.CreateMarker(material.MaterialId),
                        saved.Markdown,
                        StringComparison.Ordinal);

                    // 停止录音只写本机草稿：不新建固定版本，当前版本仍是正文保存的版本。
                    Assert.Equal(bodySaved.CurrentVersionId, saved.CurrentVersionId);
                    Assert.Equal(
                        versionCountBefore,
                        (await store.ListVersionsAsync(created.NoteId)).Count);

                    var row = RowFor(window, created.NoteId);
                    Assert.Equal($"创建 {Format(CreatedAt)}", row.CreatedText);
                    Assert.Equal($"最后编辑 {Format(MaterialSavedAt)}", row.UpdatedText);
                    Assert.Contains(
                        Materials(window),
                        item => item.MaterialId == recordingMaterialId
                            && item.Kind == LocalNoteMaterialKind.Recording);
                    Assert.Contains(
                        "录音 · ",
                        CardTexts(window, recordingMaterialId),
                        StringComparison.Ordinal);
                    Assert.Contains(
                        "音频 1",
                        MaterialsText(window),
                        StringComparison.Ordinal);
                    Assert.Contains(
                        "本次录音已保存到本机笔记草稿",
                        SaveStateText(window),
                        StringComparison.Ordinal);

                    noteJson = await File.ReadAllTextAsync(notePath);
                    using var noteDocument = JsonDocument.Parse(noteJson);
                    Assert.Equal(
                        CreatedAt,
                        noteDocument.RootElement.GetProperty("createdAt").GetDateTimeOffset());
                    Assert.Equal(
                        MaterialSavedAt,
                        noteDocument.RootElement.GetProperty("updatedAt").GetDateTimeOffset());

                    // 组包只读当前固定版本（录音只在本机草稿里），note.json 不因组包变化。
                    var bundle = await new ServerNoteMaterialBundleBuilder(store)
                        .BuildAsync(created.NoteId, saved.CurrentVersionId);
                    bundleInput = bundle.InputJson;
                    bundleManifest = bundle.ManifestJson;
                    using var input = JsonDocument.Parse(bundle.InputJson);
                    var bundleNote = input.RootElement.GetProperty("note");
                    Assert.Equal(
                        BodyEditedAt.ToUnixTimeMilliseconds(),
                        input.RootElement.GetProperty("createdAtMillis").GetInt64());
                    Assert.Equal(
                        BodyEditedAt.ToUnixTimeMilliseconds(),
                        bundleNote.GetProperty("revision").GetInt64());
                    Assert.Equal(
                        CreatedAt.ToUnixTimeMilliseconds(),
                        bundleNote.GetProperty("createdAtMillis").GetInt64());
                    Assert.Equal(
                        BodyEditedAt.ToUnixTimeMilliseconds(),
                        bundleNote.GetProperty("updatedAtMillis").GetInt64());
                    Assert.Equal(noteJson, await File.ReadAllTextAsync(notePath));
                }
                finally
                {
                    Close(window);
                }
            });

            var reopened = new LocalNoteStore(notesRoot, clock: () => ReopenedAt);
            var reopenedRecording = new WindowsRecordingService(
                reopened,
                new WindowCaptureFactory(),
                Path.Combine(_root, "recordings-reopened"));
            await using var reopenedProvider = Services(reopened, reopenedRecording);
            SwapServices(reopenedProvider);
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    Assert.True(window.IsLoaded);
                    Assert.True(await window.OpenNoteForTestAsync(created.NoteId));
                    var reloaded = await reopened.LoadAsync(created.NoteId);

                    Assert.Equal(CreatedAt, reloaded.CreatedAt);
                    Assert.Equal(MaterialSavedAt, reloaded.UpdatedAt);
                    var material = Assert.Single(reloaded.Materials);
                    Assert.Equal(recordingMaterialId, material.MaterialId);
                    Assert.Equal(recordingId, Assert.IsType<Guid>(material.RecordingId));
                    Assert.Equal(BodyText, BodyEditor(window).Text.TrimEnd());
                    Assert.DoesNotContain(
                        ReopenedAt,
                        new DateTimeOffset?[] { reloaded.CreatedAt, reloaded.UpdatedAt });

                    var row = RowFor(window, created.NoteId);
                    Assert.Equal($"创建 {Format(CreatedAt)}", row.CreatedText);
                    Assert.Equal($"最后编辑 {Format(MaterialSavedAt)}", row.UpdatedText);
                    Assert.Contains(
                        Materials(window),
                        item => item.MaterialId == recordingMaterialId
                            && item.Kind == LocalNoteMaterialKind.Recording);
                    Assert.Contains(
                        "录音 · ",
                        CardTexts(window, recordingMaterialId),
                        StringComparison.Ordinal);

                    var rebundled = await new ServerNoteMaterialBundleBuilder(reopened)
                        .BuildAsync(created.NoteId, reloaded.CurrentVersionId);
                    Assert.Equal(bundleInput, rebundled.InputJson);
                    Assert.Equal(bundleManifest, rebundled.ManifestJson);
                    Assert.Equal(noteJson, await File.ReadAllTextAsync(notePath));
                }
                finally
                {
                    Close(window);
                }
            });
        }
        finally
        {
            SwapServices(previous);
        }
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

    private static ServiceProvider Services(
        LocalNoteStore store,
        WindowsRecordingService recording)
    {
        var api = new ApiClient(() => new ThrowingHandler());
        var cloud = new CloudNoteMaterialService(api, store, () => null);
        return new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .BuildServiceProvider();
    }

    private static IServiceProvider? SwapServices(IServiceProvider? provider)
    {
        var appServices = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, provider);
        return previous;
    }

    private static async Task WaitForAsync(
        Window window,
        Func<Task<bool>> condition,
        string description)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            if (await condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new Xunit.Sdk.XunitException($"等待超时：{description}");
    }

    private static void Close(Window window)
    {
        typeof(NativeNotesWindow)
            .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, true);
        window.Close();
    }

    private static TextBox BodyEditor(Window window)
    {
        var flow = Assert.IsType<StackPanel>(window.FindName("DocumentFlowPanel"));
        return Assert.IsType<TextBox>(flow.Children.OfType<TextBox>().First());
    }

    private static NativeNoteListRow RowFor(Window window, Guid noteId)
    {
        var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
        return Assert.Single(
            list.Items.Cast<NativeNoteListRow>(),
            row => row.Note.NoteId == noteId);
    }

    private static IReadOnlyList<LocalNoteMaterial> Materials(Window window)
    {
        var list = Assert.IsType<ListBox>(window.FindName("MaterialsList"));
        return list.Items.Cast<LocalNoteMaterial>().ToArray();
    }

    private static string MaterialsText(Window window)
        => Assert.IsType<TextBlock>(window.FindName("MaterialsText")).Text;

    private static string SaveStateText(Window window)
        => Assert.IsType<TextBlock>(window.FindName("SaveStateText")).Text;

    private static IReadOnlyList<string> VersionLabels(Window window)
    {
        var box = Assert.IsType<ComboBox>(window.FindName("VersionsBox"));
        return box.Items.Cast<object>()
            .Select(item => item.GetType()
                .GetProperty("Label", BindingFlags.Instance | BindingFlags.Public)!
                .GetValue(item) as string ?? string.Empty)
            .ToArray();
    }

    private static string CardTexts(Window window, Guid materialId)
    {
        var flow = Assert.IsType<StackPanel>(window.FindName("DocumentFlowPanel"));
        var card = flow.Children.OfType<Border>()
            .FirstOrDefault(border =>
                border.Tag is LocalNoteMaterial material
                && material.MaterialId == materialId);
        Assert.NotNull(card);
        return string.Join(" | ", DescendantTexts(card!));
    }

    private static IEnumerable<string> DescendantTexts(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is TextBlock text)
            {
                yield return text.Text;
            }

            foreach (var nested in DescendantTexts(child))
            {
                yield return nested;
            }
        }
    }

    private static string Format(DateTimeOffset value)
        => value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    internal static byte[] OnePixelPng =>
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

    internal sealed class WindowCaptureFactory : IAudioCaptureBackendFactory
    {
        public WindowCapture Last { get; private set; } = null!;

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            Last = new WindowCapture();
            return Last;
        }
    }

    internal sealed class WindowCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable;

        public void Start()
        {
        }

        public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);

        public void Stop()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("本用例不访问网络。");
    }
}
