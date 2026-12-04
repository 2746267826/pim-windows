using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteInlineHandwritingTests(WpfApplicationFixture wpf) : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-note-inline-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void CardResizeThumbCommitsOnceAndUsesIndependentAxes()
    {
        wpf.Run(() =>
        {
            var previews = new List<NativeNoteBlockSize>();
            var commits = new List<NativeNoteBlockSize>();
            var accepted = new List<NativeNoteBlockSize>();
            var binding = new InlineHandwritingCardResizeBinding(
                new NativeNoteBlockSize(320, 240),
                new NativeNoteBlockSize(80, 80),
                () => 500,
                previews.Add,
                size =>
                {
                    commits.Add(size);
                    return Task.FromResult(true);
                });
            binding.Accepted += (_, size) => accepted.Add(size);

            StartDrag(binding.Handle);
            Drag(binding.Handle, 40, 30);
            Drag(binding.Handle, 20, 20);
            CompleteDrag(binding.Handle, 60, 50, canceled: false);

            Assert.Equal(new NativeNoteBlockSize(380, 290), binding.Handle.CurrentSize);
            Assert.Single(commits);
            Assert.Equal(new NativeNoteBlockSize(380, 290), commits[0]);
            Assert.Single(accepted);
            Assert.Equal(new NativeNoteBlockSize(380, 290), binding.Current);
            Assert.Equal(new NativeNoteBlockSize(380, 290), previews[^1]);

            StartDrag(binding.Handle);
            Drag(binding.Handle, -40, 100);
            CompleteDrag(binding.Handle, -40, 100, canceled: true);

            Assert.Single(commits);
            Assert.Equal(new NativeNoteBlockSize(380, 290), binding.Handle.CurrentSize);
            Assert.Equal(new NativeNoteBlockSize(380, 290), previews[^1]);
            Assert.Equal(new NativeNoteBlockSize(380, 290), binding.Current);

            var capped = new InlineHandwritingCardResizeBinding(
                new NativeNoteBlockSize(320, 240),
                new NativeNoteBlockSize(80, 80),
                () => 400,
                _ => { },
                _ => Task.FromResult(true));
            StartDrag(capped.Handle);
            Drag(capped.Handle, 1_000, 5_000);
            CompleteDrag(capped.Handle, 1_000, 5_000, canceled: false);
            Assert.Equal(new NativeNoteBlockSize(400, 4_096), capped.Handle.CurrentSize);

            var scaled = new InlineHandwritingCardResizeBinding(
                new NativeNoteBlockSize(320, 240),
                new NativeNoteBlockSize(80, 80),
                () => 760,
                _ => { },
                _ => Task.FromResult(true),
                () => 0.5);
            StartDrag(scaled.Handle);
            Drag(scaled.Handle, 20, 10);
            CompleteDrag(scaled.Handle, 20, 10, canceled: false);
            Assert.Equal(new NativeNoteBlockSize(360, 260), scaled.Current);
        });
    }

    [Fact]
    public void RejectedCardResizeRestoresTheLastAcceptedSizeAndCanRetry()
    {
        wpf.Run(() =>
        {
            var previews = new List<NativeNoteBlockSize>();
            var attempts = 0;
            var binding = new InlineHandwritingCardResizeBinding(
                new NativeNoteBlockSize(320, 240),
                new NativeNoteBlockSize(80, 80),
                () => 760,
                previews.Add,
                _ => Task.FromResult(++attempts != 2));

            StartDrag(binding.Handle);
            Drag(binding.Handle, 80, 60);
            CompleteDrag(binding.Handle, 80, 60, canceled: false);
            Assert.Equal(new NativeNoteBlockSize(400, 300), binding.Current);

            StartDrag(binding.Handle);
            Drag(binding.Handle, 40, 40);
            CompleteDrag(binding.Handle, 40, 40, canceled: false);

            Assert.Equal(2, attempts);
            Assert.Equal(new NativeNoteBlockSize(400, 300), binding.Handle.CurrentSize);
            Assert.Equal(new NativeNoteBlockSize(400, 300), binding.Current);
            Assert.Equal(new NativeNoteBlockSize(400, 300), previews[^1]);

            StartDrag(binding.Handle);
            Drag(binding.Handle, 20, 0);
            CompleteDrag(binding.Handle, 20, 0, canceled: false);
            Assert.Equal(3, attempts);
            Assert.Equal(new NativeNoteBlockSize(420, 300), binding.Current);
        });
    }

    [Fact]
    public void InlineEditorResizeHandleIsOneUndoStepAndCaptureUsesTheAuthoredSize()
    {
        wpf.Run(() =>
        {
            var editor = new InlineHandwritingEditor(null, () => 760);
            editor.Editor.BeginStroke(new LocalInkPoint(20, 20, 0.5));
            editor.Editor.AppendPoint(new LocalInkPoint(100, 80, 0.7));
            editor.Editor.AppendPoint(new LocalInkPoint(180, 120, 0.4));
            var originalStroke = editor.Editor.EndStroke();
            Assert.NotNull(originalStroke);

            StartDrag(editor.ResizeHandle);
            Drag(editor.ResizeHandle, 80, 40);
            CompleteDrag(editor.ResizeHandle, 80, 40, canceled: false);

            Assert.Equal(700, editor.Editor.Width);
            Assert.Equal(360, editor.Editor.Height);
            Assert.Equal(
                originalStroke.Points.Select(point => (point.X, point.Y)),
                editor.Editor.Strokes.Single().Points.Select(point => (point.X, point.Y)));

            var capture = editor.TryCapture();
            Assert.NotNull(capture);
            Assert.Equal(700, capture.Width);
            Assert.Equal(360, capture.Height);
            var captured = LocalInkDocumentCodec.Parse(capture.VectorJson);
            Assert.Equal(700, captured.Width);
            Assert.Equal(360, captured.Height);

            Assert.True(editor.Editor.Undo());
            Assert.Equal(620, editor.Editor.Width);
            Assert.Equal(320, editor.Editor.Height);
            Assert.True(editor.Editor.Redo());
            Assert.Equal(700, editor.Editor.Width);
            Assert.Equal(360, editor.Editor.Height);

            StartDrag(editor.ResizeHandle);
            Drag(editor.ResizeHandle, 300, 300);
            CompleteDrag(editor.ResizeHandle, 300, 300, canceled: true);
            Assert.Equal(700, editor.Editor.Width);
            Assert.Equal(360, editor.Editor.Height);
        });
    }

    [Fact]
    public void NarrowColumnKeepsTheAuthoredCanvasWidth()
    {
        wpf.Run(() =>
        {
            var document = new LocalInkDocument(
                1,
                2_048,
                300,
                [
                    new LocalInkStroke(
                        Guid.NewGuid(),
                        [
                            new LocalInkPoint(20, 20, 0.5),
                            new LocalInkPoint(180, 120, 0.5),
                        ]),
                ]);
            var editor = new InlineHandwritingEditor(document, () => 320);

            Assert.Equal(2_048, editor.Editor.Width);
            Assert.Equal(300, editor.Editor.Height);
            Assert.Equal(2_048d, editor.Canvas.Width);

            StartDrag(editor.ResizeHandle);
            Drag(editor.ResizeHandle, 0, 40);
            CompleteDrag(editor.ResizeHandle, 0, 40, canceled: false);

            Assert.Equal(2_048, editor.Editor.Width);
            Assert.Equal(340, editor.Editor.Height);
            Assert.Equal(2_048d, editor.Canvas.Width);
        });
    }

    [Fact]
    public async Task OnlySelectedHandwritingCardShowsResizeHandleAndOwnsFocus()
    {
        await wpf.RunAsync(async () =>
        {
            var seed = await SeedTwoHandwritingCardsAsync("选中态");
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seed.Note.NoteId);
                window.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(window, 2);

                var firstCard = FindInlineHandwritingCard(window, seed.FirstPreview.MaterialId);
                var secondCard = FindInlineHandwritingCard(window, seed.SecondPreview.MaterialId);
                var firstHandle = Assert.Single(
                    FindVisualChildren<HandwritingResizeHandle>(firstCard));
                var secondHandle = Assert.Single(
                    FindVisualChildren<HandwritingResizeHandle>(secondCard));

                Assert.Equal(Visibility.Collapsed, firstHandle.Visibility);
                Assert.False(firstHandle.IsEnabled);
                Assert.Equal(Visibility.Collapsed, secondHandle.Visibility);
                Assert.False(secondHandle.IsEnabled);

                ClickInlineHandwritingCard(firstCard);
                window.UpdateLayout();
                Assert.Equal(Visibility.Visible, firstHandle.Visibility);
                Assert.True(firstHandle.IsEnabled);
                Assert.Equal(Visibility.Collapsed, secondHandle.Visibility);
                Assert.True(firstCard.IsKeyboardFocusWithin);

                ClickInlineHandwritingCard(secondCard);
                window.UpdateLayout();
                Assert.Equal(Visibility.Collapsed, firstHandle.Visibility);
                Assert.False(firstHandle.IsEnabled);
                Assert.Equal(Visibility.Visible, secondHandle.Visibility);
                Assert.True(secondHandle.IsEnabled);
                Assert.True(secondCard.IsKeyboardFocusWithin);
                Assert.False(firstCard.IsKeyboardFocusWithin);

                var body = window.FlowEditorsForTest()
                    .First(editor => editor.Text.Contains("开头正文", StringComparison.Ordinal));
                Assert.True(body.Focus());
                window.UpdateLayout();
                Assert.Equal(Visibility.Collapsed, firstHandle.Visibility);
                Assert.Equal(Visibility.Collapsed, secondHandle.Visibility);
                Assert.False(firstCard.IsKeyboardFocusWithin);
                Assert.False(secondCard.IsKeyboardFocusWithin);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task CardResizeWritesOnceUndoRestoresAllSurfacesAndCancelDoesNotWrite()
    {
        await wpf.RunAsync(async () =>
        {
            var seed = await SeedTwoHandwritingCardsAsync("保存撤销");
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            var windowClosed = false;
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seed.Note.NoteId);
                window.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(window, 2);

                var firstOriginal = seed.Note.Materials.Single(material =>
                    material.MaterialId == seed.FirstPreview.MaterialId);
                var originalPreviewBytes = await File.ReadAllBytesAsync(
                    Path.Combine(seed.Store.Root, firstOriginal.RelativePath));
                var originalSource = LocalInkMaterialPairing.ResolveSource(
                    firstOriginal.MaterialId,
                    seed.Note.Materials);
                var originalSourceBytes = await File.ReadAllBytesAsync(
                    Path.Combine(seed.Store.Root, originalSource.RelativePath));
                var versionsBefore = (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count;
                var beforeResizeVersionId = seed.Note.CurrentVersionId;

                var firstCard = FindInlineHandwritingCard(window, seed.FirstPreview.MaterialId);
                ClickInlineHandwritingCard(firstCard);
                var firstHandle = Assert.Single(
                    FindVisualChildren<HandwritingResizeHandle>(firstCard));
                Assert.True(firstHandle.IsEnabled);

                StartDrag(firstHandle);
                Drag(firstHandle, 60, 40);
                CompleteDrag(firstHandle, 60, 40, canceled: false);

                var resized = await WaitForCurrentVersionChangeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    beforeResizeVersionId);
                Assert.Equal(
                    versionsBefore + 1,
                    (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
                var resizedPreview = resized.Materials.Single(material =>
                    material.Kind == LocalNoteMaterialKind.Handwriting
                    && material.DisplayName == "第一张手写.png");
                Assert.Equal(380, resizedPreview.Width);
                Assert.Equal(280, resizedPreview.Height);
                Assert.Contains(
                    NativeNoteDocumentLayout.CreateMarker(
                        resizedPreview.MaterialId,
                        380,
                        280),
                    resized.Markdown,
                    StringComparison.Ordinal);
                await AssertPngSizeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    resizedPreview,
                    380,
                    280);

                await WaitForInlineHandwritingCardAsync(
                    window,
                    resizedPreview.MaterialId);
                var resizedCard = FindInlineHandwritingCard(
                    window,
                    resizedPreview.MaterialId);
                ClickInlineHandwritingCard(resizedCard);
                var undoButton = FindVisualChildren<Button>(resizedCard)
                    .SingleOrDefault(button => Equals(button.Content, "撤销尺寸调整"));
                Assert.NotNull(undoButton);
                Assert.Equal(Visibility.Visible, undoButton.Visibility);
                Assert.True(undoButton.IsEnabled);

                var resizedVersionId = resized.CurrentVersionId;
                undoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var afterUndo = await WaitForCurrentVersionChangeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    resizedVersionId);
                Assert.Equal(
                    versionsBefore + 2,
                    (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
                var restoredPreview = afterUndo.Materials.Single(material =>
                    material.Kind == LocalNoteMaterialKind.Handwriting
                    && material.DisplayName == "第一张手写.png");
                Assert.Equal(320, restoredPreview.Width);
                Assert.Equal(240, restoredPreview.Height);
                Assert.Contains(
                    NativeNoteDocumentLayout.CreateMarker(
                        restoredPreview.MaterialId,
                        320,
                        240),
                    afterUndo.Markdown,
                    StringComparison.Ordinal);
                await AssertPngSizeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    restoredPreview,
                    320,
                    240);

                var resizedVersion = await seed.Store.LoadVersionAsync(
                    seed.Note.NoteId,
                    resizedVersionId);
                Assert.Contains(
                    resizedVersion.MaterialIds,
                    materialId => materialId == resizedPreview.MaterialId);
                var beforeResizeVersion = await seed.Store.LoadVersionAsync(
                    seed.Note.NoteId,
                    beforeResizeVersionId);
                Assert.Contains(
                    beforeResizeVersion.MaterialIds,
                    materialId => materialId == firstOriginal.MaterialId);
                Assert.Contains(
                    beforeResizeVersion.MaterialIds,
                    materialId => materialId == originalSource.MaterialId);
                Assert.Equal(
                    originalPreviewBytes,
                    await File.ReadAllBytesAsync(
                        Path.Combine(seed.Store.Root, firstOriginal.RelativePath)));
                Assert.Equal(
                    originalSourceBytes,
                    await File.ReadAllBytesAsync(
                        Path.Combine(seed.Store.Root, originalSource.RelativePath)));

                var stalePng = CreatePreviewPng();
                var staleInk = LocalInkDocumentCodec.Serialize(
                    new LocalInkDocument(
                        1,
                        restoredPreview.Width!.Value,
                        restoredPreview.Height!.Value,
                        [
                            new LocalInkStroke(
                                Guid.NewGuid(),
                                [
                                    new LocalInkPoint(20, 20, 0.5),
                                    new LocalInkPoint(80, 60, 0.5),
                                ]),
                        ]));
                await Assert.ThrowsAsync<LocalNoteStoreException>(() =>
                    seed.Store.ResizeHandwritingAsync(
                        seed.Note.NoteId,
                        restoredPreview.MaterialId,
                        new MemoryStream(stalePng),
                        staleInk,
                        restoredPreview.Width.Value,
                        restoredPreview.Height.Value,
                        expectedCurrentVersionId: resizedVersionId));

                await WaitForInlineHandwritingCardAsync(
                    window,
                    restoredPreview.MaterialId);
                var restoredCard = FindInlineHandwritingCard(
                    window,
                    restoredPreview.MaterialId);
                ClickInlineHandwritingCard(restoredCard);
                var restoredHandle = Assert.Single(
                    FindVisualChildren<HandwritingResizeHandle>(restoredCard));
                var versionBeforeCancel = afterUndo.CurrentVersionId;
                StartDrag(restoredHandle);
                Drag(restoredHandle, 90, 70);
                CompleteDrag(restoredHandle, 90, 70, canceled: true);
                await Task.Delay(100);
                var afterCancel = await seed.Store.LoadAsync(seed.Note.NoteId);
                Assert.Equal(versionBeforeCancel, afterCancel.CurrentVersionId);
                Assert.Equal(320, restoredHandle.CurrentSize.Width);
                Assert.Equal(240, restoredHandle.CurrentSize.Height);

                window.Close();
                windowClosed = true;
                var reopenedStore = new LocalNoteStore(seed.Store.Root);
                await using var reopenedRecording =
                    new WindowsRecordingService(reopenedStore);
                var reopenedCloud = new CloudNoteMaterialService(
                    new ApiClient(),
                    reopenedStore,
                    () => null);
                var reopened = new NativeNotesWindow(
                    reopenedStore,
                    reopenedRecording,
                    reopenedCloud);
                try
                {
                    await reopened.LoadNoteForTestAsync(seed.Note.NoteId);
                    reopened.UpdateLayout();
                    await WaitForInlineHandwritingHandlesAsync(reopened, 2);
                    var reopenedNote = await reopenedStore.LoadAsync(seed.Note.NoteId);
                    var reopenedPreview = reopenedNote.Materials.Single(material =>
                        material.Kind == LocalNoteMaterialKind.Handwriting
                        && material.DisplayName == "第一张手写.png");
                    Assert.Equal(320, reopenedPreview.Width);
                    Assert.Equal(240, reopenedPreview.Height);
                    Assert.Contains(
                        NativeNoteDocumentLayout.CreateMarker(
                            reopenedPreview.MaterialId,
                            320,
                            240),
                        reopenedNote.Markdown,
                        StringComparison.Ordinal);
                    await AssertPngSizeAsync(
                        reopenedStore,
                        seed.Note.NoteId,
                        reopenedPreview,
                        320,
                        240);
                    Assert.All(
                        reopened.InlineHandwritingResizeHandlesForTest(),
                        handle => Assert.Equal(Visibility.Collapsed, handle.Visibility));
                }
                finally
                {
                    reopened.Close();
                }
            }
            finally
            {
                if (!windowClosed)
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public async Task CaretSurvivesFocusLossAndFailedSaveKeepsInkForRetryAndReopen()
    {
        await wpf.RunAsync(async () =>
        {
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 正文手写");
            var seeded = await store.SaveAsync(
                note.NoteId,
                "D01 正文手写",
                "第一段\n\n第二段");
            await using var recording = new WindowsRecordingService(store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                store,
                () => null);
            var window = new NativeNotesWindow(store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            window.Show();
            await window.AwaitInitializationForTestAsync();
            await window.LoadNoteForTestAsync(note.NoteId);
            window.UpdateLayout();

            var firstEditor = Assert.Single(
                window.FlowEditorsForTest(),
                editor => editor.Text.Contains("第一段", StringComparison.Ordinal));
            firstEditor.Focus();
            firstEditor.SelectionStart = "第一段".Length;
            firstEditor.SelectionLength = 0;
            var addButton = Assert.IsType<Button>(window.FindName("AddHandwritingButton"));
            var focusMoved = firstEditor.IsKeyboardFocusWithin
                && addButton.Focus()
                && !firstEditor.IsKeyboardFocusWithin;
            if (!focusMoved)
            {
                firstEditor.RaiseEvent(new KeyboardFocusChangedEventArgs(
                    Keyboard.PrimaryDevice,
                    Environment.TickCount,
                    firstEditor,
                    addButton)
                {
                    RoutedEvent = Keyboard.LostKeyboardFocusEvent,
                });
            }

            var insertion = window.CaptureInlineInsertionPointForTest();
            Assert.Equal(firstEditor.Tag, insertion.BlockId);
            Assert.Equal("第一段".Length, insertion.CaretIndex);

            var (editor, host, insertionPoint) =
                window.InsertNewInlineHandwritingForTest();
            Assert.Equal(insertion.BlockId, insertionPoint.BlockId);
            Assert.Equal(insertion.CaretIndex, insertionPoint.CaretIndex);
            Assert.Same(editor, host.Content);
            Assert.Equal(620, editor.Editor.Width);
            Assert.Equal(320, editor.Editor.Height);
            var children = window.DocumentFlowChildrenForTest().ToList();
            Assert.Equal(3, children.Count);
            var prefix = Assert.IsType<TextBox>(children[0]);
            var suffix = Assert.IsType<TextBox>(children[2]);
            Assert.Equal("第一段", prefix.Text);
            Assert.Same(host, children[1]);
            Assert.Contains("第二段", suffix.Text, StringComparison.Ordinal);

            editor.Editor.BeginStroke(new LocalInkPoint(20, 20, 0.5));
            editor.Editor.AppendPoint(new LocalInkPoint(80, 60, 0.7));
            editor.Editor.AppendPoint(new LocalInkPoint(140, 100, 0.4));
            Assert.NotNull(editor.Editor.EndStroke());
            var capture = editor.TryCapture();
            Assert.NotNull(capture);
            var versionBeforeFailure = seeded.CurrentVersionId;

            store.BeforeWriteForTest = stage =>
            {
                if (stage == LocalNoteStoreWriteStage.Note)
                {
                    throw new IOException("模拟当前笔记指针写入失败");
                }
            };
            try
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    window.SaveNewInlineHandwritingForTestAsync(
                        capture,
                        editor,
                        host,
                        insertionPoint));
            }
            finally
            {
                store.BeforeWriteForTest = null;
            }

            Assert.Same(editor, host.Content);
            Assert.Single(editor.Editor.Strokes);
            Assert.Contains(host, window.DocumentFlowChildrenForTest());
            var unchanged = await store.LoadAsync(note.NoteId);
            Assert.Equal(versionBeforeFailure, unchanged.CurrentVersionId);

            await window.SaveNewInlineHandwritingForTestAsync(
                capture,
                editor,
                host,
                insertionPoint);
            Assert.Null(host.Content);
            var saved = window.CurrentNoteForTest
                ?? throw new InvalidOperationException("保存后窗口没有当前笔记。");
            Assert.NotEqual(versionBeforeFailure, saved.CurrentVersionId);
            var preview = Assert.Single(
                saved.Materials,
                material => material.Kind == LocalNoteMaterialKind.Handwriting);
            Assert.Contains(
                NativeNoteDocumentLayout.CreateMarker(
                    preview.MaterialId,
                    capture.Width,
                    capture.Height),
                saved.Markdown,
                StringComparison.Ordinal);
            Assert.True(
                saved.Markdown.IndexOf("第一段", StringComparison.Ordinal)
                < saved.Markdown.IndexOf(
                    NativeNoteDocumentLayout.CreateMarker(
                        preview.MaterialId,
                        capture.Width,
                        capture.Height),
                    StringComparison.Ordinal));
            Assert.True(
                saved.Markdown.IndexOf(
                    NativeNoteDocumentLayout.CreateMarker(
                        preview.MaterialId,
                        capture.Width,
                        capture.Height),
                    StringComparison.Ordinal)
                < saved.Markdown.IndexOf("第二段", StringComparison.Ordinal));

            var reopenedStore = new LocalNoteStore(Path.Combine(_root, "notes"));
            await using var reopenedRecording = new WindowsRecordingService(reopenedStore);
            var reopenedCloud = new CloudNoteMaterialService(
                new ApiClient(),
                reopenedStore,
                () => null);
            var reopened = new NativeNotesWindow(
                reopenedStore,
                reopenedRecording,
                reopenedCloud);
            try
            {
                await reopened.LoadNoteForTestAsync(note.NoteId);
                reopened.UpdateLayout();
                var reopenedChildren = reopened.DocumentFlowChildrenForTest();
                Assert.Equal(3, reopenedChildren.Count);
                Assert.Contains(
                    "第一段",
                    Assert.IsType<TextBox>(reopenedChildren[0]).Text,
                    StringComparison.Ordinal);
                Assert.IsType<Border>(reopenedChildren[1]);
                Assert.Contains(
                    "第二段",
                    Assert.IsType<TextBox>(reopenedChildren[2]).Text,
                    StringComparison.Ordinal);
                Assert.NotNull(reopened.InlineHandwritingHostForTest(
                    preview.MaterialId));
                Assert.Equal(2, reopened.FlowEditorsForTest().Count);
            }
            finally
            {
                reopened.Close();
            }

            window.Close();
        });
    }

    [Fact]
    public async Task FailedProductSaveKeepsMidCaretDraftAcrossSwitchAndCloseAndCanRetry()
    {
        await wpf.RunAsync(async () =>
        {
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 段中草稿");
            var seeded = await store.SaveAsync(
                note.NoteId,
                "D01 段中草稿",
                "前面文字后面文字");
            var other = await store.CreateAsync("另一篇笔记");
            await store.SaveAsync(other.NoteId, "另一篇笔记", "另一篇正文");
            await using var recording = new WindowsRecordingService(store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                store,
                () => null);
            var window = new NativeNotesWindow(store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            window.Show();
            await window.AwaitInitializationForTestAsync();
            await window.LoadNoteForTestAsync(note.NoteId);
            window.UpdateLayout();

            var body = Assert.Single(window.FlowEditorsForTest());
            body.Focus();
            body.SelectionStart = "前面文字".Length;
            body.SelectionLength = 0;
            var addButton = Assert.IsType<Button>(window.FindName("AddHandwritingButton"));
            var focusMoved = body.IsKeyboardFocusWithin
                && addButton.Focus()
                && !body.IsKeyboardFocusWithin;
            if (!focusMoved)
            {
                body.RaiseEvent(new KeyboardFocusChangedEventArgs(
                    Keyboard.PrimaryDevice,
                    Environment.TickCount,
                    body,
                    addButton)
                {
                    RoutedEvent = Keyboard.LostKeyboardFocusEvent,
                });
            }

            var insertion = window.CaptureInlineInsertionPointForTest();
            var (editor, host, insertionPoint) =
                window.InsertNewInlineHandwritingForTest();
            window.UpdateLayout();
            var draftChildren = window.DocumentFlowChildrenForTest();
            Assert.Equal(3, draftChildren.Count);
            var prefix = Assert.IsType<TextBox>(draftChildren[0]);
            var suffix = Assert.IsType<TextBox>(draftChildren[2]);
            Assert.Equal("前面文字", prefix.Text);
            Assert.Same(host, draftChildren[1]);
            Assert.Equal("后面文字", suffix.Text);
            Assert.Equal(insertion.BlockId, insertionPoint.BlockId);
            Assert.Equal(insertion.CaretIndex, insertionPoint.CaretIndex);

            editor.Editor.BeginStroke(new LocalInkPoint(20, 20, 0.5));
            editor.Editor.AppendPoint(new LocalInkPoint(90, 70, 0.7));
            editor.Editor.AppendPoint(new LocalInkPoint(150, 110, 0.4));
            Assert.NotNull(editor.Editor.EndStroke());

            store.BeforeWriteForTest = stage =>
            {
                if (stage == LocalNoteStoreWriteStage.Note)
                {
                    throw new IOException("模拟正文手写保存的当前笔记指针写入失败");
                }
            };
            var saveButton = FindVisualChildren<Button>(editor)
                .Single(button => Equals(button.Content, "保存手写"));
            saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForNoticeAsync(window, "正文内手写未能保存");

            var unchanged = await store.LoadAsync(note.NoteId);
            Assert.Equal(seeded.CurrentVersionId, unchanged.CurrentVersionId);
            Assert.Equal(seeded.Title, unchanged.Title);
            Assert.Equal(seeded.Markdown, unchanged.Markdown);
            Assert.Same(editor, host.Content);
            Assert.Single(editor.Editor.Strokes);

            var switched = await window.OpenNoteForTestAsync(other.NoteId);
            Assert.False(switched);
            Assert.Equal(note.NoteId, window.CurrentNoteForTest!.NoteId);
            Assert.Same(host, Assert.Single(
                window.DocumentFlowChildrenForTest().OfType<ContentControl>()));
            Assert.Equal(
                "前面文字后面文字",
                string.Concat(window.FlowEditorsForTest().Select(item => item.Text)));

            window.Close();
            Assert.True(window.IsVisible);

            store.BeforeWriteForTest = null;
            saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(
                () => Task.FromResult(host.Content is null),
                "正文手写保存重试完成");
            var saved = await store.LoadAsync(note.NoteId);
            var preview = Assert.Single(
                saved.Materials,
                material => material.Kind == LocalNoteMaterialKind.Handwriting);
            var marker = NativeNoteDocumentLayout.CreateMarker(
                preview.MaterialId,
                preview.Width ?? 0,
                preview.Height ?? 0);
            Assert.Equal(seeded.Markdown, unchanged.Markdown);
            Assert.Contains(marker, saved.Markdown, StringComparison.Ordinal);
            Assert.True(
                saved.Markdown.IndexOf("前面文字", StringComparison.Ordinal)
                < saved.Markdown.IndexOf(marker, StringComparison.Ordinal));
            Assert.True(
                saved.Markdown.IndexOf(marker, StringComparison.Ordinal)
                < saved.Markdown.IndexOf("后面文字", StringComparison.Ordinal));
            Assert.NotEqual(seeded.CurrentVersionId, saved.CurrentVersionId);

            window.Close();
            var reopenedStore = new LocalNoteStore(Path.Combine(_root, "notes"));
            await using var reopenedRecording =
                new WindowsRecordingService(reopenedStore);
            var reopenedCloud = new CloudNoteMaterialService(
                new ApiClient(),
                reopenedStore,
                () => null);
            var reopened = new NativeNotesWindow(
                reopenedStore,
                reopenedRecording,
                reopenedCloud);
            try
            {
                await reopened.LoadNoteForTestAsync(note.NoteId);
                reopened.UpdateLayout();
                var children = reopened.DocumentFlowChildrenForTest();
                Assert.Equal(3, children.Count);
                Assert.Contains(
                    "前面文字",
                    Assert.IsType<TextBox>(children[0]).Text,
                    StringComparison.Ordinal);
                Assert.IsType<Border>(children[1]);
                Assert.Contains(
                    "后面文字",
                    Assert.IsType<TextBox>(children[2]).Text,
                    StringComparison.Ordinal);
                Assert.NotNull(reopened.InlineHandwritingHostForTest(
                    preview.MaterialId));
                var source = LocalInkMaterialPairing.ResolveSource(
                    preview.MaterialId,
                    saved.Materials);
                var sourceFile = await reopenedStore.ResolveMaterialFileAsync(
                    note.NoteId,
                    source.MaterialId);
                var ink = LocalInkDocumentCodec.Parse(
                    await File.ReadAllTextAsync(sourceFile.AbsolutePath));
                Assert.Single(ink.Strokes);
            }
            finally
            {
                reopened.Close();
            }
        });
    }

    [Fact]
    public async Task CancelMidCaretDraftRestoresOriginalTextAndDoesNotWriteVersion()
    {
        await wpf.RunAsync(async () =>
        {
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 段中取消");
            var seeded = await store.SaveAsync(
                note.NoteId,
                "D01 段中取消",
                "前面文字后面文字");
            await using var recording = new WindowsRecordingService(store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                store,
                () => null);
            var window = new NativeNotesWindow(store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            window.Show();
            await window.AwaitInitializationForTestAsync();
            await window.LoadNoteForTestAsync(note.NoteId);
            window.UpdateLayout();

            var body = Assert.Single(window.FlowEditorsForTest());
            body.Focus();
            body.SelectionStart = "前面文字".Length;
            body.SelectionLength = 0;
            var addButton = Assert.IsType<Button>(window.FindName("AddHandwritingButton"));
            var focusMoved = body.IsKeyboardFocusWithin
                && addButton.Focus()
                && !body.IsKeyboardFocusWithin;
            if (!focusMoved)
            {
                body.RaiseEvent(new KeyboardFocusChangedEventArgs(
                    Keyboard.PrimaryDevice,
                    Environment.TickCount,
                    body,
                    addButton)
                {
                    RoutedEvent = Keyboard.LostKeyboardFocusEvent,
                });
            }

            var (editor, host, _) = window.InsertNewInlineHandwritingForTest();
            window.UpdateLayout();
            Assert.Equal(3, window.DocumentFlowChildrenForTest().Count);

            editor.Editor.BeginStroke(new LocalInkPoint(20, 20, 0.5));
            editor.Editor.AppendPoint(new LocalInkPoint(90, 70, 0.7));
            Assert.NotNull(editor.Editor.EndStroke());
            var cancelButton = FindVisualChildren<Button>(editor)
                .Single(button => Equals(button.Content, "取消"));
            cancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(
                () => Task.FromResult(!window.DocumentFlowChildrenForTest().Contains(host)),
                "段中手写草稿取消");

            var restored = Assert.Single(window.DocumentFlowChildrenForTest());
            Assert.Equal("前面文字后面文字", Assert.IsType<TextBox>(restored).Text);
            var unchanged = await store.LoadAsync(note.NoteId);
            Assert.Equal(seeded.CurrentVersionId, unchanged.CurrentVersionId);
            Assert.Equal(seeded.Markdown, unchanged.Markdown);
            Assert.Empty(NativeNoteDocumentLayout.ReferencedMaterialIds(unchanged.Markdown));
            window.Close();
        });
    }

    [Fact]
    public async Task SameTargetResizeRetryAfterBodyCommitFailurePersistsOnce()
    {
        await wpf.RunAsync(async () =>
        {
            var seed = await SeedOneHandwritingCardAsync(
                "D06 同尺寸重试",
                320,
                240,
                320,
                240);
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            window.Show();
            await window.AwaitInitializationForTestAsync();
            await window.LoadNoteForTestAsync(seed.Note.NoteId);
            window.UpdateLayout();
            await WaitForInlineHandwritingHandlesAsync(window, 1);

            var body = window.FlowEditorsForTest()
                .First(item => item.Text.Contains("开头正文", StringComparison.Ordinal));
            body.Text = "开头正文补充";
            window.StopAutoSaveTimerForTest();
            var card = FindInlineHandwritingCard(window, seed.Preview.MaterialId);
            ClickInlineHandwritingCard(card);
            var handle = Assert.Single(FindVisualChildren<HandwritingResizeHandle>(card));
            var versionsBefore = (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count;
            var noteWrites = 0;
            seed.Store.BeforeWriteForTest = stage =>
            {
                if (stage == LocalNoteStoreWriteStage.Note
                    && Interlocked.Increment(ref noteWrites) == 2)
                {
                    throw new IOException("模拟尺寸写入的当前笔记指针失败");
                }
            };

            StartDrag(handle);
            Drag(handle, 80, 0);
            CompleteDrag(handle, 80, 0, canceled: false);
            await WaitForNoticeAsync(window, "手写尺寸未能保存");
            var afterFailure = await seed.Store.LoadAsync(seed.Note.NoteId);
            Assert.Contains("开头正文补充", afterFailure.Markdown, StringComparison.Ordinal);
            Assert.Equal(
                versionsBefore + 1,
                (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
            var afterFailurePreview = afterFailure.Materials.Single(material =>
                material.MaterialId == seed.Preview.MaterialId);
            Assert.Equal(320, afterFailurePreview.Width);
            Assert.Equal(240, afterFailurePreview.Height);
            Assert.Equal("开头正文补充", body.Text);

            seed.Store.BeforeWriteForTest = null;
            StartDrag(handle);
            Drag(handle, 80, 0);
            CompleteDrag(handle, 80, 0, canceled: false);
            var retried = await WaitForCurrentVersionChangeAsync(
                seed.Store,
                seed.Note.NoteId,
                afterFailure.CurrentVersionId);
            Assert.Equal(
                versionsBefore + 2,
                (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
            var resized = retried.Materials.Single(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting);
            Assert.Equal(400, resized.Width);
            Assert.Equal(240, resized.Height);
            Assert.Contains("开头正文补充", retried.Markdown, StringComparison.Ordinal);
            Assert.Contains(
                NativeNoteDocumentLayout.CreateMarker(
                    resized.MaterialId,
                    400,
                    240),
                retried.Markdown,
                StringComparison.Ordinal);
            await AssertPngSizeAsync(
                seed.Store,
                seed.Note.NoteId,
                resized,
                400,
                240);

            var reopenedStore = new LocalNoteStore(Path.Combine(_root, "notes"));
            var reopened = await reopenedStore.LoadAsync(seed.Note.NoteId);
            var reopenedPreview = reopened.Materials.Single(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting);
            Assert.Equal(400, reopenedPreview.Width);
            Assert.Equal(240, reopenedPreview.Height);
            Assert.Contains("开头正文补充", reopened.Markdown, StringComparison.Ordinal);
            window.Close();
            await using var reopenedRecording =
                new WindowsRecordingService(reopenedStore);
            var reopenedCloud = new CloudNoteMaterialService(
                new ApiClient(),
                reopenedStore,
                () => null);
            var reopenedWindow = new NativeNotesWindow(
                reopenedStore,
                reopenedRecording,
                reopenedCloud);
            try
            {
                await reopenedWindow.LoadNoteForTestAsync(seed.Note.NoteId);
                reopenedWindow.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(reopenedWindow, 1);
                var reopenedCard = FindInlineHandwritingCard(
                    reopenedWindow,
                    reopenedPreview.MaterialId);
                var reopenedHandle = Assert.Single(
                    FindVisualChildren<HandwritingResizeHandle>(reopenedCard));
                Assert.Equal(400, reopenedHandle.CurrentSize.Width);
                Assert.Equal(240, reopenedHandle.CurrentSize.Height);
                Assert.Contains(
                    reopenedWindow.FlowEditorsForTest(),
                    editor => editor.Text.Contains(
                        "开头正文补充",
                        StringComparison.Ordinal));
            }
            finally
            {
                reopenedWindow.Close();
            }
        });
    }

    [Fact]
    public async Task UndoResizeAtStrokeBoundaryRestoresAllSurfacesAndStrokeStyle()
    {
        await wpf.RunAsync(async () =>
        {
            var stroke = new LocalInkStroke(
                Guid.NewGuid(),
                [
                    new LocalInkPoint(314, 120, 0.7),
                    new LocalInkPoint(300, 130, 0.4),
                ],
                "#112233",
                6);
            var seed = await SeedOneHandwritingCardAsync(
                "D02 贴边撤销",
                320,
                240,
                320,
                240,
                stroke);
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            window.Show();
            await window.AwaitInitializationForTestAsync();
            await window.LoadNoteForTestAsync(seed.Note.NoteId);
            window.UpdateLayout();
            await WaitForInlineHandwritingHandlesAsync(window, 1);
            var versionsBefore = (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count;

            var card = FindInlineHandwritingCard(window, seed.Preview.MaterialId);
            ClickInlineHandwritingCard(card);
            var handle = Assert.Single(FindVisualChildren<HandwritingResizeHandle>(card));
            StartDrag(handle);
            Drag(handle, 80, 0);
            CompleteDrag(handle, 80, 0, canceled: false);
            var resized = await WaitForCurrentVersionChangeAsync(
                seed.Store,
                seed.Note.NoteId,
                seed.Note.CurrentVersionId);
            var resizedPreview = resized.Materials.Single(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting);
            Assert.Equal(400, resizedPreview.Width);
            await WaitForInlineHandwritingCardAsync(window, resizedPreview.MaterialId);

            var resizedCard = FindInlineHandwritingCard(
                window,
                resizedPreview.MaterialId);
            ClickInlineHandwritingCard(resizedCard);
            var undoButton = FindVisualChildren<Button>(resizedCard)
                .Single(button => Equals(button.Content, "撤销尺寸调整"));
            undoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var restored = await WaitForCurrentVersionChangeAsync(
                seed.Store,
                seed.Note.NoteId,
                resized.CurrentVersionId);
            Assert.Equal(
                versionsBefore + 2,
                (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
            var restoredPreview = restored.Materials.Single(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting);
            Assert.Equal(320, restoredPreview.Width);
            Assert.Equal(240, restoredPreview.Height);
            Assert.Contains(
                NativeNoteDocumentLayout.CreateMarker(
                    restoredPreview.MaterialId,
                    320,
                    240),
                restored.Markdown,
                StringComparison.Ordinal);
            await AssertPngSizeAsync(
                seed.Store,
                seed.Note.NoteId,
                restoredPreview,
                320,
                240);
            var source = LocalInkMaterialPairing.ResolveSource(
                restoredPreview.MaterialId,
                restored.Materials);
            var sourceFile = await seed.Store.ResolveMaterialFileAsync(
                seed.Note.NoteId,
                source.MaterialId);
            var ink = LocalInkDocumentCodec.Parse(
                await File.ReadAllTextAsync(sourceFile.AbsolutePath));
            var restoredStroke = Assert.Single(ink.Strokes);
            Assert.Equal(320, ink.Width);
            Assert.Equal(240, ink.Height);
            Assert.Equal(stroke.Points.Select(point => (point.X, point.Y, point.Pressure)),
                restoredStroke.Points.Select(point => (point.X, point.Y, point.Pressure)));
            Assert.Equal(stroke.Color, restoredStroke.Color);
            Assert.Equal(stroke.Width, restoredStroke.Width);
            window.Close();
        });
    }

    [Fact]
    public async Task UndoResizeRestoresOldMarkerDisplayAndAuthoredCanvasSeparately()
    {
        await wpf.RunAsync(async () =>
        {
            var stroke = new LocalInkStroke(
                Guid.NewGuid(),
                [
                    new LocalInkPoint(40, 50, 0.65),
                    new LocalInkPoint(280, 210, 0.35),
                ],
                "#445566",
                7);
            var seed = await SeedOneHandwritingCardAsync(
                "D02 旧版 marker 撤销",
                320,
                240,
                480,
                360,
                stroke);
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            window.Show();
            await window.AwaitInitializationForTestAsync();
            await window.LoadNoteForTestAsync(seed.Note.NoteId);
            window.UpdateLayout();
            await WaitForInlineHandwritingHandlesAsync(window, 1);
            var versionsBefore = (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count;

            var card = FindInlineHandwritingCard(window, seed.Preview.MaterialId);
            ClickInlineHandwritingCard(card);
            var handle = Assert.Single(FindVisualChildren<HandwritingResizeHandle>(card));
            Assert.Equal(480, handle.CurrentSize.Width);
            Assert.Equal(360, handle.CurrentSize.Height);
            StartDrag(handle);
            Drag(handle, 20, 0);
            CompleteDrag(handle, 20, 0, canceled: false);
            var resized = await WaitForCurrentVersionChangeAsync(
                seed.Store,
                seed.Note.NoteId,
                seed.Note.CurrentVersionId);
            var resizedPreview = resized.Materials.Single(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting);
            Assert.Equal(500, resizedPreview.Width);
            Assert.Equal(360, resizedPreview.Height);
            await WaitForInlineHandwritingCardAsync(window, resizedPreview.MaterialId);

            var resizedCard = FindInlineHandwritingCard(
                window,
                resizedPreview.MaterialId);
            ClickInlineHandwritingCard(resizedCard);
            var undoButton = FindVisualChildren<Button>(resizedCard)
                .Single(button => Equals(button.Content, "撤销尺寸调整"));
            undoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var restored = await WaitForCurrentVersionChangeAsync(
                seed.Store,
                seed.Note.NoteId,
                resized.CurrentVersionId);
            Assert.Equal(
                versionsBefore + 2,
                (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
            var restoredPreview = restored.Materials.Single(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting);
            Assert.Equal(320, restoredPreview.Width);
            Assert.Equal(240, restoredPreview.Height);
            var segment = NativeNoteDocumentLayout.Parse(
                    restored.Markdown,
                    restored.Materials)
                .Segments
                .Single(item => item.MaterialId == restoredPreview.MaterialId);
            Assert.Equal(480, segment.DisplayWidth.GetValueOrDefault());
            Assert.Equal(360, segment.DisplayHeight.GetValueOrDefault());
            await AssertPngSizeAsync(
                seed.Store,
                seed.Note.NoteId,
                restoredPreview,
                320,
                240);
            var source = LocalInkMaterialPairing.ResolveSource(
                restoredPreview.MaterialId,
                restored.Materials);
            var sourceFile = await seed.Store.ResolveMaterialFileAsync(
                seed.Note.NoteId,
                source.MaterialId);
            var ink = LocalInkDocumentCodec.Parse(
                await File.ReadAllTextAsync(sourceFile.AbsolutePath));
            Assert.Equal(320, ink.Width);
            Assert.Equal(240, ink.Height);
            var restoredStroke = Assert.Single(ink.Strokes);
            Assert.Equal(
                stroke.Points.Select(point => (point.X, point.Y, point.Pressure)),
                restoredStroke.Points.Select(point => (point.X, point.Y, point.Pressure)));
            Assert.Equal(stroke.Color, restoredStroke.Color);
            Assert.Equal(stroke.Width, restoredStroke.Width);

            var reopenedStore = new LocalNoteStore(Path.Combine(_root, "notes"));
            await using var reopenedRecording =
                new WindowsRecordingService(reopenedStore);
            var reopenedCloud = new CloudNoteMaterialService(
                new ApiClient(),
                reopenedStore,
                () => null);
            var reopened = new NativeNotesWindow(
                reopenedStore,
                reopenedRecording,
                reopenedCloud);
            try
            {
                await reopened.LoadNoteForTestAsync(seed.Note.NoteId);
                reopened.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(reopened, 1);
                var reopenedCard = FindInlineHandwritingCard(
                    reopened,
                    restoredPreview.MaterialId);
                var reopenedHandle = Assert.Single(
                    FindVisualChildren<HandwritingResizeHandle>(reopenedCard));
                Assert.Equal(480, reopenedHandle.CurrentSize.Width);
                Assert.Equal(360, reopenedHandle.CurrentSize.Height);
                var reopenedChildren = reopened.DocumentFlowChildrenForTest();
                Assert.Equal(3, reopenedChildren.Count);
                Assert.Contains(
                    "开头正文",
                    Assert.IsType<TextBox>(reopenedChildren[0]).Text,
                    StringComparison.Ordinal);
                Assert.IsType<Border>(reopenedChildren[1]);
                Assert.Contains(
                    "结尾正文",
                    Assert.IsType<TextBox>(reopenedChildren[2]).Text,
                    StringComparison.Ordinal);
            }
            finally
            {
                reopened.Close();
            }

            window.Close();
        });
    }

    [Fact]
    public async Task RealThumbPointerReturnAndCancelKeepAuthoredWidthWithoutPublishing()
    {
        await wpf.RunAsync(async () =>
        {
            var seed = await SeedOneHandwritingCardAsync(
                "D02 指针边界",
                380,
                240,
                380,
                240);
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 850,
                Height = 700,
                Left = 20,
                Top = 20,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            window.Show();
            window.Activate();
            await window.AwaitInitializationForTestAsync();
            await window.LoadNoteForTestAsync(seed.Note.NoteId);
            window.UpdateLayout();
            var flowPanel = Assert.IsType<StackPanel>(
                window.FindName("DocumentFlowPanel"));
            flowPanel.Width = 456;
            window.UpdateLayout();
            Assert.InRange(window.InlineHandwritingAvailableWidthForTest(), 399, 401);
            await WaitForInlineHandwritingHandlesAsync(window, 1);
            var card = FindInlineHandwritingCard(window, seed.Preview.MaterialId);
            ClickInlineHandwritingCard(card);
            var handle = Assert.Single(FindVisualChildren<HandwritingResizeHandle>(card));
            Assert.Equal(380, handle.CurrentSize.Width);
            var versionsBefore = (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count;
            handle.BringIntoView();
            window.UpdateLayout();
            await Task.Delay(80);
            SetForegroundWindow(new WindowInteropHelper(window).Handle);
            var start = handle.PointToScreen(new System.Windows.Point(
                handle.ActualWidth / 2,
                handle.ActualHeight / 2));
            RealPointer.MoveTo(start);
            await Task.Delay(80);
            RealPointer.Down();
            await Task.Delay(80);
            Assert.True(handle.IsMouseCaptured);
            RealPointer.MoveTo(new System.Windows.Point(start.X + 50, start.Y));
            await Task.Delay(120);
            RealPointer.MoveTo(start);
            await Task.Delay(120);
            RealPointer.Up();
            await Task.Delay(500);

            var afterReturn = await seed.Store.LoadAsync(seed.Note.NoteId);
            Assert.Equal(versionsBefore, (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
            var afterReturnPreview = afterReturn.Materials.Single(material =>
                material.MaterialId == seed.Preview.MaterialId);
            Assert.Equal(380, afterReturnPreview.Width);
            Assert.Equal(380, handle.CurrentSize.Width);

            RealPointer.MoveTo(start);
            await Task.Delay(80);
            RealPointer.Down();
            await Task.Delay(80);
            RealPointer.MoveTo(new System.Windows.Point(start.X + 50, start.Y));
            await Task.Delay(120);
            Assert.True(handle.IsMouseCaptured);
            handle.CancelDrag();
            await Task.Delay(120);
            RealPointer.Up();
            await Task.Delay(500);
            Assert.Equal(versionsBefore, (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
            Assert.Equal(380, handle.CurrentSize.Width);
            var afterCancel = await seed.Store.LoadAsync(seed.Note.NoteId);
            Assert.Equal(380, afterCancel.Materials.Single(material =>
                material.MaterialId == seed.Preview.MaterialId).Width);
            window.Close();
        });
    }

    [Fact]
    public async Task ProductListSwitchIsBlockedWhileExistingCardDraftIsOpenAndSaveCanRetry()
    {
        await wpf.RunAsync(async () =>
        {
            var seed = await SeedOneHandwritingCardAsync(
                "D01 列表切篇",
                320,
                240,
                320,
                240);
            var other = await seed.Store.CreateAsync("另一篇笔记");
            await seed.Store.SaveAsync(other.NoteId, "另一篇笔记", "另一篇正文");
            var oldSource = LocalInkMaterialPairing.ResolveSource(
                seed.Preview.MaterialId,
                seed.Note.Materials);
            var oldSourceFile = await seed.Store.ResolveMaterialFileAsync(
                seed.Note.NoteId,
                oldSource.MaterialId);
            var oldInk = LocalInkDocumentCodec.Parse(
                await File.ReadAllTextAsync(oldSourceFile.AbsolutePath));
            var versionsBefore = (await seed.Store.ListVersionsAsync(
                seed.Note.NoteId)).Count;
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seed.Note.NoteId);
                window.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(window, 1);

                var card = FindInlineHandwritingCard(
                    window,
                    seed.Preview.MaterialId);
                var editButton = FindVisualChildren<Button>(card).Single(button =>
                    Equals(button.Content, "在正文中编辑笔迹"));
                editButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.InlineHandwritingEditorForTest() is not null),
                    "正文手写编辑器打开");
                var editor = window.InlineHandwritingEditorForTest()!;
                editor.Editor.BeginStroke(new LocalInkPoint(40, 40, 0.5));
                editor.Editor.AppendPoint(new LocalInkPoint(120, 90, 0.7));
                editor.Editor.AppendPoint(new LocalInkPoint(200, 160, 0.4));
                Assert.NotNull(editor.Editor.EndStroke());

                seed.Store.BeforeWriteForTest = stage =>
                {
                    if (stage == LocalNoteStoreWriteStage.Note)
                    {
                        throw new IOException(
                            "模拟正文手写保存的当前笔记指针写入失败");
                    }
                };
                var saveButton = FindVisualChildren<Button>(editor).Single(button =>
                    Equals(button.Content, "保存手写"));
                saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForNoticeAsync(window, "正文内手写保存失败");
                Assert.Same(editor, window.InlineHandwritingEditorForTest());
                Assert.Equal(
                    seed.Note.CurrentVersionId,
                    (await seed.Store.LoadAsync(seed.Note.NoteId)).CurrentVersionId);

                var notesList = Assert.IsType<System.Windows.Controls.ListBox>(
                    window.FindName("NotesList"));
                var otherSummary = notesList.Items
                    .Cast<NativeNoteListRow>()
                    .Single(row => row.Note.NoteId == other.NoteId);
                notesList.SelectedItem = otherSummary;
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.CurrentNoteForTest?.NoteId == seed.Note.NoteId
                        && window.InlineHandwritingEditorForTest() is not null),
                    "列表切篇被拦后原笔记与草稿仍在窗口");
                await WaitUntilAsync(
                    () => Task.FromResult(
                        (notesList.SelectedItem as NativeNoteListRow)?.Note.NoteId
                            == seed.Note.NoteId),
                    $"列表选中项未恢复；{window.InlineHandwritingDebugForTest()}");
                Assert.Contains(
                    "正文内还有未保存的手写",
                    Assert.IsType<TextBlock>(
                        window.FindName("EditorNoticeText")).Text,
                    StringComparison.Ordinal);

                seed.Store.BeforeWriteForTest = null;
                saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.InlineHandwritingEditorForTest() is null),
                    "现有卡片草稿保存重试完成");
                var saved = await seed.Store.LoadAsync(seed.Note.NoteId);
                Assert.NotEqual(seed.Note.CurrentVersionId, saved.CurrentVersionId);
                Assert.Equal(
                    versionsBefore + 1,
                    (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
                var savedPreview = Assert.Single(
                    saved.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                var savedSource = LocalInkMaterialPairing.ResolveSource(
                    savedPreview.MaterialId,
                    saved.Materials);
                var savedSourceFile = await seed.Store.ResolveMaterialFileAsync(
                    seed.Note.NoteId,
                    savedSource.MaterialId);
                var savedInk = LocalInkDocumentCodec.Parse(
                    await File.ReadAllTextAsync(savedSourceFile.AbsolutePath));
                Assert.Equal(2, savedInk.Strokes.Count);
                Assert.Equal(
                    oldInk.Strokes.Single().Points.Select(point => (point.X, point.Y)),
                    savedInk.Strokes[0].Points.Select(point => (point.X, point.Y)));
                Assert.Contains("开头正文", saved.Markdown, StringComparison.Ordinal);
                Assert.Contains("结尾正文", saved.Markdown, StringComparison.Ordinal);
            }
            finally
            {
                seed.Store.BeforeWriteForTest = null;
                window.Close();
            }
        });
    }

    [Fact]
    public async Task PhotoImportIsBlockedWhileInlineDraftOpenAndDraftSavesAndReopens()
    {
        await wpf.RunAsync(async () =>
        {
            var seed = await SeedOneHandwritingCardAsync(
                "D01 照片入口",
                320,
                240,
                320,
                240);
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seed.Note.NoteId);
                window.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(window, 1);
                var card = FindInlineHandwritingCard(
                    window,
                    seed.Preview.MaterialId);
                FindVisualChildren<Button>(card)
                    .Single(button => Equals(button.Content, "在正文中编辑笔迹"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.InlineHandwritingEditorForTest() is not null),
                    "正文手写编辑器打开");
                var editor = window.InlineHandwritingEditorForTest()!;
                editor.Editor.BeginStroke(new LocalInkPoint(30, 30, 0.6));
                editor.Editor.AppendPoint(new LocalInkPoint(110, 80, 0.5));
                Assert.NotNull(editor.Editor.EndStroke());

                var addPhoto = Assert.IsType<Button>(
                    window.FindName("AddPhotoButton"));
                Assert.False(addPhoto.IsEnabled);
                var photoPath = Path.Combine(_root, "blocked-photo.png");
                await File.WriteAllBytesAsync(photoPath, CreatePreviewPng());
                await window.ImportFilesForTestAsync(
                    [photoPath],
                    LocalNoteMaterialKind.Photo);
                await WaitForNoticeAsync(window, "正文内还有未保存的手写");
                Assert.Same(editor, window.InlineHandwritingEditorForTest());
                var unchanged = await seed.Store.LoadAsync(seed.Note.NoteId);
                Assert.Equal(seed.Note.CurrentVersionId, unchanged.CurrentVersionId);
                Assert.DoesNotContain(
                    unchanged.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Photo);

                FindVisualChildren<Button>(editor)
                    .Single(button => Equals(button.Content, "保存手写"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.InlineHandwritingEditorForTest() is null),
                    "照片导入被挡后的草稿保存");
                var saved = await seed.Store.LoadAsync(seed.Note.NoteId);
                Assert.NotEqual(seed.Note.CurrentVersionId, saved.CurrentVersionId);
                var savedPreview = Assert.Single(
                    saved.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                Assert.DoesNotContain(
                    saved.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Photo);
                var savedSource = LocalInkMaterialPairing.ResolveSource(
                    savedPreview.MaterialId,
                    saved.Materials);
                var savedSourceFile = await seed.Store.ResolveMaterialFileAsync(
                    seed.Note.NoteId,
                    savedSource.MaterialId);
                var savedInk = LocalInkDocumentCodec.Parse(
                    await File.ReadAllTextAsync(savedSourceFile.AbsolutePath));
                Assert.Equal(2, savedInk.Strokes.Count);
                window.Close();

                var reopenedStore = new LocalNoteStore(seed.Store.Root);
                var reopened = await reopenedStore.LoadAsync(seed.Note.NoteId);
                var reopenedPreview = Assert.Single(
                    reopened.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                var reopenedSource = LocalInkMaterialPairing.ResolveSource(
                    reopenedPreview.MaterialId,
                    reopened.Materials);
                var reopenedSourceFile = await reopenedStore.ResolveMaterialFileAsync(
                    seed.Note.NoteId,
                    reopenedSource.MaterialId);
                var reopenedInk = LocalInkDocumentCodec.Parse(
                    await File.ReadAllTextAsync(reopenedSourceFile.AbsolutePath));
                Assert.Equal(2, reopenedInk.Strokes.Count);
                Assert.DoesNotContain(
                    reopened.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Photo);
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public async Task InsertAtStartOfTextAfterExistingCardKeepsMarkerOrder()
    {
        await wpf.RunAsync(async () =>
        {
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 卡片后插段首");
            var seeded = await store.SaveAsync(
                note.NoteId,
                "D01 卡片后插段首",
                "A\n\nB");
            var oldInk = LocalInkDocumentCodec.Serialize(
                new LocalInkDocument(
                    1,
                    320,
                    240,
                    [
                        new LocalInkStroke(
                            Guid.NewGuid(),
                            [
                                new LocalInkPoint(30, 30, 0.6),
                                new LocalInkPoint(150, 100, 0.5),
                            ]),
                    ]));
            var added = await store.AddHandwritingAsync(
                note.NoteId,
                new MemoryStream(CreatePreviewPng()),
                oldInk,
                "旧卡",
                320,
                240,
                expectedCurrentVersionId: seeded.CurrentVersionId,
                insertMarkerAtIndex: 1,
                markerWidth: 320,
                markerHeight: 240);
            var oldPreview = Assert.Single(
                added.Materials,
                material => material.Kind == LocalNoteMaterialKind.Handwriting);
            await using var recording = new WindowsRecordingService(store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                store,
                () => null);
            var window = new NativeNotesWindow(store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(note.NoteId);
                window.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(window, 1);
                var body = window.FlowEditorsForTest().Single(editor =>
                    editor.Text.Contains("B", StringComparison.Ordinal));
                var blockId = Assert.IsType<string>(body.Tag);
                window.SetFlowCaretForTest(blockId, 0);
                var insertion = window.CaptureInlineInsertionPointForTest();
                Assert.Equal(blockId, insertion.BlockId);
                Assert.Equal(0, insertion.CaretIndex);
                var expectedFlow = NativeNoteFlowDocument.Create(
                    added.Markdown,
                    added.Materials);
                Assert.Equal(
                    expectedFlow.ResolveOffset(blockId, 0),
                    insertion.DocumentOffset);

                var (editor, _, insertionPoint) =
                    window.InsertNewInlineHandwritingForTest();
                Assert.Equal(insertion.DocumentOffset, insertionPoint.DocumentOffset);
                editor.Editor.BeginStroke(new LocalInkPoint(20, 20, 0.5));
                editor.Editor.AppendPoint(new LocalInkPoint(100, 70, 0.7));
                Assert.NotNull(editor.Editor.EndStroke());
                FindVisualChildren<Button>(editor)
                    .Single(button => Equals(button.Content, "保存手写"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.InlineHandwritingEditorForTest() is null),
                    "卡片后段首手写保存");

                var saved = await store.LoadAsync(note.NoteId);
                var newPreview = Assert.Single(
                    saved.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting
                        && material.MaterialId != oldPreview.MaterialId);
                var segments = NativeNoteDocumentLayout.Parse(
                    saved.Markdown,
                    saved.Materials).Segments;
                Assert.Equal(
                    new[] { oldPreview.MaterialId, newPreview.MaterialId },
                    segments
                        .Where(segment => segment.Material is not null)
                        .Select(segment => segment.MaterialId!.Value)
                        .ToArray());
                Assert.Contains("A", segments[0].Text, StringComparison.Ordinal);
                Assert.Contains(
                    "B",
                    segments[^1].Text,
                    StringComparison.Ordinal);
                window.Close();

                var reopenedStore = new LocalNoteStore(store.Root);
                await using var reopenedRecording =
                    new WindowsRecordingService(reopenedStore);
                var reopenedCloud = new CloudNoteMaterialService(
                    new ApiClient(),
                    reopenedStore,
                    () => null);
                var reopened = new NativeNotesWindow(
                    reopenedStore,
                    reopenedRecording,
                    reopenedCloud);
                try
                {
                    await reopened.LoadNoteForTestAsync(note.NoteId);
                    reopened.UpdateLayout();
                    await WaitForInlineHandwritingHandlesAsync(reopened, 2);
                    var children = reopened.DocumentFlowChildrenForTest()
                        .Where(child => child is not TextBox text
                            || !string.IsNullOrWhiteSpace(text.Text))
                        .ToList();
                    Assert.True(
                        children.Count == 4,
                        string.Join(
                            " | ",
                            children.Select(child => child switch
                            {
                                TextBox text => $"text:{text.Text}",
                                Border border => $"border:{border.Tag}",
                                _ => child.GetType().Name,
                            })));
                    Assert.Contains(
                        "A",
                        Assert.IsType<TextBox>(children[0]).Text,
                        StringComparison.Ordinal);
                    Assert.Equal(
                        oldPreview.MaterialId,
                        Assert.IsType<LocalNoteMaterial>(
                            Assert.IsType<Border>(children[1]).Tag).MaterialId);
                    Assert.Equal(
                        newPreview.MaterialId,
                        Assert.IsType<LocalNoteMaterial>(
                            Assert.IsType<Border>(children[2]).Tag).MaterialId);
                    Assert.Contains(
                        "B",
                        Assert.IsType<TextBox>(children[3]).Text,
                        StringComparison.Ordinal);
                }
                finally
                {
                    reopened.Close();
                }
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public async Task PhotoImportInFlightBlocksHandwritingEntryAndRestoresItAfterImport()
    {
        await wpf.RunAsync(async () =>
        {
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 照片在途");
            var seeded = await store.SaveAsync(
                note.NoteId,
                note.Title,
                "开头正文\n\n结尾正文");
            await using var recording = new WindowsRecordingService(store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                store,
                () => null);
            var window = new NativeNotesWindow(store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seeded.NoteId);
                window.UpdateLayout();
                var photoPath = Path.Combine(_root, "photo-in-flight.png");
                await File.WriteAllBytesAsync(photoPath, CreatePreviewPng());
                var entered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                store.BeforeMaterialWriteAsyncForTest = async kind =>
                {
                    if (kind == LocalNoteMaterialKind.Photo)
                    {
                        entered.TrySetResult();
                        await release.Task;
                    }
                };

                var importTask = window.ImportFilesForTestAsync(
                    [photoPath],
                    LocalNoteMaterialKind.Photo);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                var addHandwriting = Assert.IsType<Button>(
                    window.FindName("AddHandwritingButton"));
                var enabledDuringImport = addHandwriting.IsEnabled;
                var draftDuringImport = false;
                if (enabledDuringImport)
                {
                    addHandwriting.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    await WaitUntilAsync(
                        () => Task.FromResult(
                            window.InlineHandwritingEditorForTest() is not null),
                        "照片导入在途时的正文手写入口");
                    var draft = window.InlineHandwritingEditorForTest()!;
                    draft.Editor.BeginStroke(new LocalInkPoint(40, 40, 0.5));
                    draft.Editor.AppendPoint(new LocalInkPoint(120, 90, 0.7));
                    Assert.NotNull(draft.Editor.EndStroke());
                    draftDuringImport = true;
                }

                release.TrySetResult();
                await importTask.WaitAsync(TimeSpan.FromSeconds(30));
                store.BeforeMaterialWriteAsyncForTest = null;
                window.UpdateLayout();
                var draftAfterImport =
                    window.InlineHandwritingEditorForTest() is not null;
                var imported = await store.LoadAsync(seeded.NoteId);
                var photo = imported.Materials.SingleOrDefault(
                    material => material.Kind == LocalNoteMaterialKind.Photo);
                var photoPlaced = photo is not null
                    && NativeNoteDocumentLayout.Parse(
                            imported.Markdown,
                            imported.Materials)
                        .Segments
                        .Any(segment => segment.MaterialId == photo.MaterialId);
                var noticeText = Assert.IsType<TextBlock>(
                    window.FindName("EditorNoticeText")).Text;
                var diagnostic =
                    $"enabledDuringImport={enabledDuringImport}; "
                    + $"draftDuringImport={draftDuringImport}; "
                    + $"draftAfterImport={draftAfterImport}; "
                    + $"photo={photo is not null}; photoPlaced={photoPlaced}; "
                    + $"buttonAfter={addHandwriting.IsEnabled}; "
                    + $"notice={noticeText}";
                Assert.False(enabledDuringImport, diagnostic);
                Assert.False(draftDuringImport, diagnostic);
                Assert.False(draftAfterImport, diagnostic);
                Assert.True(photoPlaced, diagnostic);
                Assert.True(addHandwriting.IsEnabled, diagnostic);

                addHandwriting.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.InlineHandwritingEditorForTest() is not null),
                    "照片导入完成后的正文手写入口");
                var editor = window.InlineHandwritingEditorForTest()!;
                editor.Editor.BeginStroke(new LocalInkPoint(30, 30, 0.6));
                editor.Editor.AppendPoint(new LocalInkPoint(140, 100, 0.4));
                Assert.NotNull(editor.Editor.EndStroke());
                FindVisualChildren<Button>(editor)
                    .Single(button => Equals(button.Content, "保存手写"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.InlineHandwritingEditorForTest() is null),
                    "照片导入后的正文手写保存");

                var saved = await store.LoadAsync(seeded.NoteId);
                Assert.Contains(
                    saved.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Photo);
                var savedHandwriting = Assert.Single(
                    saved.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                var source = LocalInkMaterialPairing.ResolveSource(
                    savedHandwriting.MaterialId,
                    saved.Materials);
                var sourceFile = await store.ResolveMaterialFileAsync(
                    seeded.NoteId,
                    source.MaterialId);
                var savedInk = LocalInkDocumentCodec.Parse(
                    await File.ReadAllTextAsync(sourceFile.AbsolutePath));
                Assert.Single(savedInk.Strokes);
                window.Close();

                var reopenedStore = new LocalNoteStore(store.Root);
                var reopened = await reopenedStore.LoadAsync(seeded.NoteId);
                Assert.Contains(
                    reopened.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Photo);
                var reopenedHandwriting = Assert.Single(
                    reopened.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                var reopenedSource = LocalInkMaterialPairing.ResolveSource(
                    reopenedHandwriting.MaterialId,
                    reopened.Materials);
                var reopenedSourceFile = await reopenedStore.ResolveMaterialFileAsync(
                    seeded.NoteId,
                    reopenedSource.MaterialId);
                var reopenedInk = LocalInkDocumentCodec.Parse(
                    await File.ReadAllTextAsync(reopenedSourceFile.AbsolutePath));
                Assert.Single(reopenedInk.Strokes);
                await using var reopenedRecording =
                    new WindowsRecordingService(reopenedStore);
                var reopenedCloud = new CloudNoteMaterialService(
                    new ApiClient(),
                    reopenedStore,
                    () => null);
                var reopenedWindow = new NativeNotesWindow(
                    reopenedStore,
                    reopenedRecording,
                    reopenedCloud)
                {
                    Width = 1_200,
                    Height = 800,
                };
                try
                {
                    await reopenedWindow.LoadNoteForTestAsync(seeded.NoteId);
                    reopenedWindow.UpdateLayout();
                    await WaitForInlineHandwritingHandlesAsync(reopenedWindow, 1);
                }
                finally
                {
                    reopenedWindow.Close();
                }
            }
            finally
            {
                store.BeforeMaterialWriteAsyncForTest = null;
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public async Task PhotoImportMaterialWriteFailureRestoresHandwritingEntry()
    {
        await wpf.RunAsync(async () =>
        {
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 照片写入失败");
            var seeded = await store.SaveAsync(
                note.NoteId,
                note.Title,
                "失败前后正文");
            await using var recording = new WindowsRecordingService(store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                store,
                () => null);
            var window = new NativeNotesWindow(store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seeded.NoteId);
                window.UpdateLayout();
                var photoPath = Path.Combine(_root, "photo-write-failure.png");
                await File.WriteAllBytesAsync(photoPath, CreatePreviewPng());
                var entered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                store.BeforeMaterialWriteAsyncForTest = async kind =>
                {
                    if (kind == LocalNoteMaterialKind.Photo)
                    {
                        entered.TrySetResult();
                        await release.Task;
                        throw new IOException("模拟照片材料写入失败");
                    }
                };

                var importTask = window.ImportFilesForTestAsync(
                    [photoPath],
                    LocalNoteMaterialKind.Photo);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                var addHandwriting = Assert.IsType<Button>(
                    window.FindName("AddHandwritingButton"));
                var enabledDuringImport = addHandwriting.IsEnabled;
                release.TrySetResult();
                await importTask.WaitAsync(TimeSpan.FromSeconds(30));
                store.BeforeMaterialWriteAsyncForTest = null;
                await WaitForNoticeAsync(window, "材料未能完整保存");
                window.UpdateLayout();
                var afterFailure = await store.LoadAsync(seeded.NoteId);
                var hasPhoto = afterFailure.Materials.Any(
                    material => material.Kind == LocalNoteMaterialKind.Photo);
                var diagnostic =
                    $"enabledDuringImport={enabledDuringImport}; "
                    + $"photo={hasPhoto}; "
                    + $"buttonAfter={addHandwriting.IsEnabled}; "
                    + $"draftAfter={window.InlineHandwritingEditorForTest() is not null}";
                Assert.False(enabledDuringImport, diagnostic);
                Assert.False(hasPhoto, diagnostic);
                Assert.True(addHandwriting.IsEnabled, diagnostic);
                Assert.Null(window.InlineHandwritingEditorForTest());

                addHandwriting.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.InlineHandwritingEditorForTest() is not null),
                    "照片写入失败后的正文手写入口");
                var editor = window.InlineHandwritingEditorForTest()!;
                editor.Editor.BeginStroke(new LocalInkPoint(20, 20, 0.5));
                editor.Editor.AppendPoint(new LocalInkPoint(100, 70, 0.7));
                Assert.NotNull(editor.Editor.EndStroke());
                FindVisualChildren<Button>(editor)
                    .Single(button => Equals(button.Content, "取消"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.InlineHandwritingEditorForTest() is null),
                    "照片写入失败后的手写取消");
                Assert.True(addHandwriting.IsEnabled);
                Assert.DoesNotContain(
                    (await store.LoadAsync(seeded.NoteId)).Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
            }
            finally
            {
                store.BeforeMaterialWriteAsyncForTest = null;
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public async Task PhotoImportCancellationDuringMaterialWriteRestoresHandwritingEntry()
    {
        await wpf.RunAsync(async () =>
        {
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 照片取消");
            var seeded = await store.SaveAsync(
                note.NoteId,
                note.Title,
                "取消前后正文");
            await using var recording = new WindowsRecordingService(store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                store,
                () => null);
            var window = new NativeNotesWindow(store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seeded.NoteId);
                window.UpdateLayout();
                var photoPath = Path.Combine(_root, "photo-canceled.png");
                await File.WriteAllBytesAsync(photoPath, CreatePreviewPng());
                var entered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                store.BeforeMaterialWriteAsyncForTest = async kind =>
                {
                    if (kind == LocalNoteMaterialKind.Photo)
                    {
                        entered.TrySetResult();
                        await release.Task;
                        throw new OperationCanceledException(
                            "模拟照片材料导入取消");
                    }
                };

                var importTask = window.ImportFilesForTestAsync(
                    [photoPath],
                    LocalNoteMaterialKind.Photo);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                var addHandwriting = Assert.IsType<Button>(
                    window.FindName("AddHandwritingButton"));
                var enabledDuringImport = addHandwriting.IsEnabled;
                release.TrySetResult();
                await importTask.WaitAsync(TimeSpan.FromSeconds(30));
                store.BeforeMaterialWriteAsyncForTest = null;
                await WaitForNoticeAsync(window, "材料未能完整保存");
                window.UpdateLayout();
                var hasPhoto = (await store.LoadAsync(seeded.NoteId)).Materials
                    .Any(material => material.Kind == LocalNoteMaterialKind.Photo);
                var diagnostic =
                    $"enabledDuringImport={enabledDuringImport}; "
                    + $"photo={hasPhoto}; "
                    + $"buttonAfter={addHandwriting.IsEnabled}; "
                    + $"draftAfter={window.InlineHandwritingEditorForTest() is not null}";
                Assert.False(enabledDuringImport, diagnostic);
                Assert.False(hasPhoto, diagnostic);
                Assert.True(addHandwriting.IsEnabled, diagnostic);
                Assert.Null(window.InlineHandwritingEditorForTest());

                addHandwriting.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.InlineHandwritingEditorForTest() is not null),
                    "照片导入取消后的正文手写入口");
                var editor = window.InlineHandwritingEditorForTest()!;
                editor.Editor.BeginStroke(new LocalInkPoint(20, 20, 0.5));
                editor.Editor.AppendPoint(new LocalInkPoint(100, 70, 0.7));
                Assert.NotNull(editor.Editor.EndStroke());
                FindVisualChildren<Button>(editor)
                    .Single(button => Equals(button.Content, "取消"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.InlineHandwritingEditorForTest() is null),
                    "照片导入取消后的手写取消");
                Assert.True(addHandwriting.IsEnabled);
            }
            finally
            {
                store.BeforeMaterialWriteAsyncForTest = null;
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public async Task ClosingWhilePhotoImportInFlightIsDeferredUntilImportCompletes()
    {
        await wpf.RunAsync(async () =>
        {
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 照片在途关窗");
            var seeded = await store.SaveAsync(
                note.NoteId,
                note.Title,
                "关窗前后正文");
            await using var recording = new WindowsRecordingService(store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                store,
                () => null);
            var window = new NativeNotesWindow(store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seeded.NoteId);
                window.UpdateLayout();
                var photoPath = Path.Combine(_root, "photo-close-in-flight.png");
                await File.WriteAllBytesAsync(photoPath, CreatePreviewPng());
                var entered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                store.BeforeMaterialWriteAsyncForTest = async kind =>
                {
                    if (kind == LocalNoteMaterialKind.Photo)
                    {
                        entered.TrySetResult();
                        await release.Task;
                    }
                };

                var importTask = window.ImportFilesForTestAsync(
                    [photoPath],
                    LocalNoteMaterialKind.Photo);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                window.Close();
                await WaitForNoticeAsync(window, "正在导入材料");
                Assert.True(window.IsVisible);
                release.TrySetResult();
                await importTask.WaitAsync(TimeSpan.FromSeconds(30));
                store.BeforeMaterialWriteAsyncForTest = null;
                window.Close();
                await WaitUntilAsync(
                    () => Task.FromResult(!window.IsVisible),
                    "照片导入完成后的窗口关闭");
            }
            finally
            {
                store.BeforeMaterialWriteAsyncForTest = null;
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public async Task PhotoImportDuringPendingHandwritingOpenIsRejectedAndDraftStillSaves()
    {
        await wpf.RunAsync(async () =>
        {
            var seed = await SeedOneHandwritingCardAsync(
                "D01 现有手写读取中照片导入",
                320,
                240,
                320,
                240);
            var store = seed.Store;
            var other = await store.CreateAsync("独立的存储占用夹具");
            var photoBytes = CreatePreviewPng();
            var photoPath = Path.Combine(_root, "pending-open-photo.png");
            await File.WriteAllBytesAsync(photoPath, photoBytes);
            await using var recording = new WindowsRecordingService(store);
            var cloud = new CloudNoteMaterialService(new ApiClient(), store, () => null);
            var window = new NativeNotesWindow(store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            var storeWriteEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStoreWrite = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var photoWriteEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePhotoWrite = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var photoWriteCount = 0;
            Task storeWrite = Task.CompletedTask;
            Task photoImport = Task.CompletedTask;
            using var otherPhoto = new MemoryStream(photoBytes);
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seed.Note.NoteId);
                window.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(window, 1);
                var card = FindInlineHandwritingCard(window, seed.Preview.MaterialId);
                var edit = FindVisualChildren<Button>(card)
                    .Single(button => Equals(button.Content, "在正文中编辑笔迹"));
                store.BeforeMaterialWriteAsyncForTest = async kind =>
                {
                    if (kind != LocalNoteMaterialKind.Photo)
                    {
                        return;
                    }

                    if (Interlocked.Increment(ref photoWriteCount) == 1)
                    {
                        storeWriteEntered.SetResult();
                        await releaseStoreWrite.Task;
                        return;
                    }

                    photoWriteEntered.SetResult();
                    await releasePhotoWrite.Task;
                };

                storeWrite = store.AddMaterialsAsync(
                    other.NoteId,
                    [new LocalNoteMaterialInput(
                        otherPhoto, "other.png", LocalNoteMaterialKind.Photo, "image/png")]);
                await storeWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.True(edit.IsEnabled);
                edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(window.HasOpenInlineHandwritingEditorForTest());
                photoImport = window.ImportFilesForTestAsync(
                    [photoPath],
                    LocalNoteMaterialKind.Photo);

                releaseStoreWrite.SetResult();
                await storeWrite.WaitAsync(TimeSpan.FromSeconds(15));
                await Task.WhenAny(photoWriteEntered.Task, photoImport)
                    .WaitAsync(TimeSpan.FromSeconds(15));

                window.UpdateLayout();
                var draft = window.InlineHandwritingEditorForTest();
                var canDrawDuringImport = photoWriteEntered.Task.IsCompleted
                    && draft is not null
                    && FindVisualChildren<InkCanvas>(draft)
                        .Any(canvas => canvas.IsEnabled);
                var strokesDuringImport = draft?.Editor.Strokes.Count ?? 0;
                if (canDrawDuringImport)
                {
                    draft!.Editor.BeginStroke(new LocalInkPoint(40, 50, 0.5));
                    draft.Editor.AppendPoint(new LocalInkPoint(100, 90, 0.7));
                    Assert.NotNull(draft.Editor.EndStroke());
                    strokesDuringImport = draft.Editor.Strokes.Count;
                }

                var noticeText = Assert.IsType<TextBlock>(
                    window.FindName("EditorNoticeText")).Text;
                var diagnostic =
                    $"draftCanDraw={canDrawDuringImport}; "
                    + $"strokesDuring={strokesDuringImport}; "
                    + $"photoWrites={photoWriteCount}; notice={noticeText}";
                Assert.False(canDrawDuringImport, diagnostic);
                Assert.Contains("正文内还有未保存的手写", noticeText);
                Assert.Equal(1, photoWriteCount);
                releasePhotoWrite.TrySetResult();
                await photoImport.WaitAsync(TimeSpan.FromSeconds(30));
                await WaitUntilAsync(
                    () => Task.FromResult(window.InlineHandwritingEditorForTest() is not null),
                    "读取返回后安装正文手写编辑器");

                var editor = window.InlineHandwritingEditorForTest()!;
                editor.Editor.BeginStroke(new LocalInkPoint(30, 30, 0.6));
                editor.Editor.AppendPoint(new LocalInkPoint(140, 100, 0.4));
                Assert.NotNull(editor.Editor.EndStroke());
                FindVisualChildren<Button>(editor)
                    .Single(button => Equals(button.Content, "保存手写"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(window.InlineHandwritingEditorForTest() is null),
                    "读取返回后的正文手写保存");

                var reopenedStore = new LocalNoteStore(store.Root);
                var reopened = await reopenedStore.LoadAsync(seed.Note.NoteId);
                Assert.DoesNotContain(
                    reopened.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Photo);
                var savedPreview = reopened.Materials.Single(
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                var savedSource = LocalInkMaterialPairing.ResolveSource(
                    savedPreview.MaterialId,
                    reopened.Materials);
                var savedSourceFile = await reopenedStore.ResolveMaterialFileAsync(
                    reopened.NoteId,
                    savedSource.MaterialId);
                var savedInk = LocalInkDocumentCodec.Parse(
                    await File.ReadAllTextAsync(savedSourceFile.AbsolutePath));
                Assert.Equal(2, savedInk.Strokes.Count);
            }
            finally
            {
                releaseStoreWrite.TrySetResult();
                releasePhotoWrite.TrySetResult();
                store.BeforeMaterialWriteAsyncForTest = null;
                await Task.WhenAll(storeWrite, photoImport)
                    .WaitAsync(TimeSpan.FromSeconds(30));
                window.UpdateLayout();
                if (window.InlineHandwritingEditorForTest() is { } draft)
                {
                    FindVisualChildren<Button>(draft)
                        .Single(button => Equals(button.Content, "取消"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }

                window.Close();
            }
        });
    }

    [Fact]
    public async Task PhotoMarkerCommitFailureKeepsMaterialAndInsertRetrySavesPlacement()
    {
        await wpf.RunAsync(async () =>
        {
            const string originalBody = "照片前后的正文";
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 照片定位提交失败");
            var seeded = await store.SaveAsync(note.NoteId, note.Title, originalBody);
            var versionCountBefore = (await store.ListVersionsAsync(note.NoteId)).Count;
            var versions = Path.Combine(
                store.Root,
                "notes",
                note.NoteId.ToString("N"),
                "versions");
            await using var recording = new WindowsRecordingService(store);
            var cloud = new CloudNoteMaterialService(new ApiClient(), store, () => null);
            var window = new NativeNotesWindow(store, recording, cloud);
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(note.NoteId);
                var bodyBeforeImport = Assert.Single(window.FlowEditorsForTest());
                Assert.Equal(originalBody, bodyBeforeImport.Text);
                window.SetFlowCaretForTest(
                    Assert.IsType<string>(bodyBeforeImport.Tag),
                    1);
                var photoPath = Path.Combine(_root, "marker-failure.png");
                await File.WriteAllBytesAsync(photoPath, CreatePreviewPng());
                var markerWriteFailed = false;
                store.BeforeWriteForTest = stage =>
                {
                    if (stage == LocalNoteStoreWriteStage.Note
                        && Directory.EnumerateFiles(versions, "*.json.pending").Any(
                            path => File.ReadAllText(path).Contains(
                                "pim-material:",
                                StringComparison.Ordinal)))
                    {
                        markerWriteFailed = true;
                        throw new IOException("模拟照片 marker 正文提交失败");
                    }
                };

                await window.ImportFilesForTestAsync([photoPath], LocalNoteMaterialKind.Photo);
                var notice = Assert.IsType<TextBlock>(window.FindName("EditorNoticeText")).Text;
                Assert.True(markerWriteFailed, notice);
                Assert.Contains("照片已保存为材料", notice, StringComparison.Ordinal);
                Assert.Contains("未能插入正文", notice, StringComparison.Ordinal);
                Assert.Equal(
                    originalBody,
                    Assert.Single(window.FlowEditorsForTest()).Text);
                var current = window.CurrentNoteForTest
                    ?? throw new InvalidOperationException("照片导入后没有当前笔记。");
                var photo = current.Materials.Single(
                    material => material.Kind == LocalNoteMaterialKind.Photo);
                var marker = NativeNoteDocumentLayout.CreateMarker(photo.MaterialId);
                Assert.DoesNotContain(marker, current.Markdown, StringComparison.Ordinal);
                Assert.Contains(
                    "照片 1",
                    Assert.IsType<TextBlock>(window.FindName("MaterialsText")).Text,
                    StringComparison.Ordinal);

                var reopenedStore = new LocalNoteStore(store.Root);
                var reopened = await reopenedStore.LoadAsync(note.NoteId);
                var reopenedPhoto = reopened.Materials.Single(
                    material => material.Kind == LocalNoteMaterialKind.Photo);
                Assert.Equal(photo.MaterialId, reopenedPhoto.MaterialId);
                Assert.DoesNotContain(marker, reopened.Markdown, StringComparison.Ordinal);
                Assert.Equal(
                    versionCountBefore + 1,
                    (await reopenedStore.ListVersionsAsync(note.NoteId)).Count);
                var oldVersion = await reopenedStore.LoadVersionAsync(
                    note.NoteId,
                    seeded.CurrentVersionId);
                Assert.Equal("照片前后的正文", oldVersion.Markdown);

                store.BeforeWriteForTest = null;
                window.UpdateLayout();
                var insert = FindVisualChildren<Button>(window)
                    .FirstOrDefault(button =>
                        Equals(button.Content, "插入正文")
                        && button.Tag is LocalNoteMaterial material
                        && material.MaterialId == photo.MaterialId);
                Assert.NotNull(insert);
                insert!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(
                        window.CurrentNoteForTest?.Markdown.Contains(
                            marker,
                            StringComparison.Ordinal) == true),
                    "照片材料落位重试");

                var finalStore = new LocalNoteStore(store.Root);
                var finalNote = await finalStore.LoadAsync(note.NoteId);
                var expectedFinal = NativeNoteDocumentLayout.InsertMarkers(
                    originalBody,
                    1,
                    [photo.MaterialId]).Markdown;
                Assert.Equal(expectedFinal, finalNote.Markdown);
                Assert.NotNull(finalNote.Materials.Single(
                    material => material.Kind == LocalNoteMaterialKind.Photo));
                Assert.Equal(
                    versionCountBefore + 2,
                    (await finalStore.ListVersionsAsync(note.NoteId)).Count);
                Assert.Equal(
                    originalBody,
                    (await finalStore.LoadVersionAsync(
                        note.NoteId,
                        seeded.CurrentVersionId)).Markdown);

                await using var finalRecording = new WindowsRecordingService(finalStore);
                var finalWindow = new NativeNotesWindow(
                    finalStore,
                    finalRecording,
                    new CloudNoteMaterialService(new ApiClient(), finalStore, () => null));
                try
                {
                    finalWindow.Show();
                    await finalWindow.AwaitInitializationForTestAsync();
                    await finalWindow.LoadNoteForTestAsync(note.NoteId);
                    finalWindow.UpdateLayout();
                    Assert.Equal(
                        expectedFinal,
                        finalWindow.CurrentNoteForTest?.Markdown);
                    var expectedEditors = NativeNoteFlowDocument.Create(
                            expectedFinal,
                            finalNote.Materials)
                        .Blocks
                        .Where(block => block.IsEditableText)
                        .Select(block => block.Text)
                        .ToArray();
                    Assert.Equal(
                        expectedEditors,
                        finalWindow.FlowEditorsForTest()
                            .Select(editor => editor.Text)
                            .ToArray());
                }
                finally
                {
                    finalWindow.Close();
                    await WaitUntilAsync(
                        () => Task.FromResult(!finalWindow.IsVisible),
                        "照片定位最终读回窗口关闭");
                }
            }
            finally
            {
                store.BeforeWriteForTest = null;
                window.Close();
                await WaitUntilAsync(
                    () => Task.FromResult(!window.IsVisible),
                    "照片定位失败窗口关闭");
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhotoMarkerCommitFailureKeepsBodyEditedDuringMaterialWrite(
        bool alsoEditDuringMarkerCommit)
    {
        await wpf.RunAsync(async () =>
        {
            const string savedBody = "照片导入前的正文";
            const string newText = "Text typed during photo import.";
            const string markerCommitText = "Text typed after the marker commit began.";
            const string retryText = "Text typed after marker failure.";
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 照片定位失败保全在途正文");
            var seeded = await store.SaveAsync(note.NoteId, note.Title, savedBody);
            var versionCountBefore = (await store.ListVersionsAsync(note.NoteId)).Count;
            var versions = Path.Combine(
                store.Root, "notes", note.NoteId.ToString("N"), "versions");
            var photoPath = Path.Combine(_root, "photo-with-body-edits.png");
            var photoBytes = CreatePreviewPng();
            await File.WriteAllBytesAsync(photoPath, photoBytes);

            await using var recording = new WindowsRecordingService(store);
            var cloud = new CloudNoteMaterialService(new ApiClient(), store, () => null);
            var window = new NativeNotesWindow(store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            var writingPhoto = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWrite = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Task import = Task.CompletedTask;
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(note.NoteId);
                var markerWriteHadNewText = false;
                var editedDuringMarkerCommit = false;
                store.BeforeMaterialWriteAsyncForTest = async kind =>
                {
                    if (kind == LocalNoteMaterialKind.Photo)
                    {
                        writingPhoto.SetResult();
                        await releaseWrite.Task;
                    }
                };
                store.BeforeWriteForTest = stage =>
                {
                    if (stage != LocalNoteStoreWriteStage.Note)
                    {
                        return;
                    }

                    var markerPayload = Directory.EnumerateFiles(versions, "*.json.pending")
                        .Select(File.ReadAllText)
                        .SingleOrDefault(payload => payload.Contains(
                            "pim-material:", StringComparison.Ordinal));
                    if (markerPayload is not null)
                    {
                        markerWriteHadNewText = markerPayload.Contains(
                            newText, StringComparison.Ordinal);
                        if (alsoEditDuringMarkerCommit)
                        {
                            window.Dispatcher.Invoke(() =>
                            {
                                var editor = window.FlowEditorsForTest().First();
                                if (editor.IsEnabled && !editor.IsReadOnly)
                                {
                                    editor.AppendText("\n" + markerCommitText);
                                    editedDuringMarkerCommit = editor.Text.Contains(
                                        markerCommitText, StringComparison.Ordinal);
                                }
                            }, System.Windows.Threading.DispatcherPriority.Input);
                        }

                        throw new IOException("模拟照片 marker 正文提交失败");
                    }
                };

                import = window.ImportFilesForTestAsync([photoPath], LocalNoteMaterialKind.Photo);
                await writingPhoto.Task.WaitAsync(TimeSpan.FromSeconds(15));
                var body = Assert.Single(window.FlowEditorsForTest(), editor =>
                    editor.Text.Contains(savedBody, StringComparison.Ordinal));
                Assert.True(body.IsEnabled);
                Assert.False(body.IsReadOnly);
                body.AppendText("\n" + newText);
                Assert.Contains(newText, body.Text, StringComparison.Ordinal);
                window.SetFlowCaretForTest(
                    Assert.IsType<string>(body.Tag),
                    body.Text.Length);
                releaseWrite.SetResult();
                await import.WaitAsync(TimeSpan.FromSeconds(30));

                Assert.True(markerWriteHadNewText);
                var notice = Assert.IsType<TextBlock>(window.FindName("EditorNoticeText")).Text;
                Assert.Contains("照片已保存为材料", notice, StringComparison.Ordinal);
                var keptInWindow = window.FlowEditorsForTest().Any(editor =>
                    editor.Text.Contains(newText, StringComparison.Ordinal));
                var markerCommitEditKeptInWindow = window.FlowEditorsForTest().Any(editor =>
                    editor.Text.Contains(markerCommitText, StringComparison.Ordinal));
                var keptBody = Assert.Single(
                    window.FlowEditorsForTest(),
                    editor => editor.Text.Contains(newText, StringComparison.Ordinal));
                Assert.True(keptBody.IsEnabled);
                Assert.False(keptBody.IsReadOnly);
                keptBody.AppendText("\n" + retryText);
                Assert.Contains(retryText, keptBody.Text, StringComparison.Ordinal);
                var bodyWithRetry = keptBody.Text;
                var retryCaret = savedBody.Length + 1 + newText.Length;
                var reopenedStore = new LocalNoteStore(store.Root);
                var afterFailure = await reopenedStore.LoadAsync(note.NoteId);
                var photo = Assert.Single(afterFailure.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Photo);
                var marker = NativeNoteDocumentLayout.CreateMarker(photo.MaterialId);
                var expectedFinal = NativeNoteDocumentLayout.InsertMarkers(
                    bodyWithRetry,
                    retryCaret,
                    [photo.MaterialId]).Markdown;
                Assert.DoesNotContain(marker, afterFailure.Markdown, StringComparison.Ordinal);
                Assert.Equal(versionCountBefore + 1,
                    (await reopenedStore.ListVersionsAsync(note.NoteId)).Count);
                Assert.Equal(
                    savedBody,
                    (await reopenedStore.LoadVersionAsync(
                        note.NoteId,
                        seeded.CurrentVersionId)).Markdown);
                var failedPhotoFile = await reopenedStore.ResolveMaterialFileAsync(
                    note.NoteId,
                    photo.MaterialId);
                Assert.Equal(
                    photoBytes,
                    await File.ReadAllBytesAsync(failedPhotoFile.AbsolutePath));

                store.BeforeWriteForTest = null;
                window.UpdateLayout();
                var insert = FindVisualChildren<Button>(window).First(button =>
                    Equals(button.Content, "插入正文")
                    && button.Tag is LocalNoteMaterial material
                    && material.MaterialId == photo.MaterialId);
                insert.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(window.CurrentNoteForTest?.Markdown.Contains(
                        marker, StringComparison.Ordinal) == true),
                    "在途正文与照片定位重试");

                var finalStore = new LocalNoteStore(store.Root);
                var final = await finalStore.LoadAsync(note.NoteId);
                Assert.Equal(expectedFinal, final.Markdown);
                Assert.Contains(marker, final.Markdown, StringComparison.Ordinal);
                var finalPhoto = Assert.Single(
                    final.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Photo);
                var finalLayout = NativeNoteDocumentLayout.Parse(
                    final.Markdown,
                    final.Materials);
                Assert.Contains(
                    finalLayout.Segments,
                    segment => segment.MaterialId == finalPhoto.MaterialId);
                Assert.DoesNotContain(
                    finalLayout.UnplacedMaterials,
                    material => material.MaterialId == finalPhoto.MaterialId);
                Assert.Equal(
                    savedBody,
                    (await finalStore.LoadVersionAsync(
                        note.NoteId,
                        seeded.CurrentVersionId)).Markdown);
                var finalPhotoFile = await finalStore.ResolveMaterialFileAsync(
                    note.NoteId,
                    finalPhoto.MaterialId);
                Assert.Equal(
                    photoBytes,
                    await File.ReadAllBytesAsync(finalPhotoFile.AbsolutePath));
                var savedAfterRetry = final.Markdown.Contains(newText, StringComparison.Ordinal)
                    && final.Markdown.Contains(retryText, StringComparison.Ordinal);
                Assert.True(keptInWindow && savedAfterRetry,
                    $"markerWriteHadNewText={markerWriteHadNewText}; "
                    + $"keptInWindow={keptInWindow}; markerSavedAfterRetry=True; "
                    + $"savedBodyEditAfterRetry={savedAfterRetry}; notice={notice}");
                var markerCommitEditSavedAfterRetry = final.Markdown.Contains(
                    markerCommitText, StringComparison.Ordinal);
                Assert.Equal(alsoEditDuringMarkerCommit, editedDuringMarkerCommit);
                Assert.True(
                    !editedDuringMarkerCommit
                    || (markerCommitEditKeptInWindow && markerCommitEditSavedAfterRetry),
                    $"editedDuringMarkerCommit={editedDuringMarkerCommit}; "
                    + $"markerCommitEditKeptInWindow={markerCommitEditKeptInWindow}; "
                    + $"markerCommitEditSavedAfterRetry={markerCommitEditSavedAfterRetry}; "
                    + $"markerSavedAfterRetry=True; notice={notice}");

                await using var finalRecording = new WindowsRecordingService(finalStore);
                var finalWindow = new NativeNotesWindow(
                    finalStore,
                    finalRecording,
                    new CloudNoteMaterialService(new ApiClient(), finalStore, () => null))
                {
                    Width = 1_200,
                    Height = 800,
                };
                try
                {
                    finalWindow.Show();
                    await finalWindow.AwaitInitializationForTestAsync();
                    await finalWindow.LoadNoteForTestAsync(note.NoteId);
                    finalWindow.UpdateLayout();
                    var reopenedText = string.Concat(
                        finalWindow.FlowEditorsForTest().Select(editor => editor.Text));
                    Assert.Contains(savedBody, reopenedText, StringComparison.Ordinal);
                    Assert.Contains(newText, reopenedText, StringComparison.Ordinal);
                    Assert.Contains(retryText, reopenedText, StringComparison.Ordinal);
                    if (alsoEditDuringMarkerCommit)
                    {
                        Assert.Contains(markerCommitText, reopenedText, StringComparison.Ordinal);
                    }

                    var reopenedCurrent = finalWindow.CurrentNoteForTest
                        ?? throw new InvalidOperationException("最终窗口没有当前笔记。");
                    Assert.Equal(expectedFinal, reopenedCurrent.Markdown);
                    var expectedEditors = NativeNoteFlowDocument.Create(
                            expectedFinal,
                            final.Materials)
                        .Blocks
                        .Where(block => block.IsEditableText)
                        .Select(block => block.Text)
                        .ToArray();
                    Assert.Equal(
                        expectedEditors,
                        finalWindow.FlowEditorsForTest()
                            .Select(editor => editor.Text)
                            .ToArray());
                    Assert.Contains(marker, reopenedCurrent.Markdown, StringComparison.Ordinal);
                    Assert.Single(
                        reopenedCurrent.Materials,
                        material => material.MaterialId == finalPhoto.MaterialId);
                    Assert.Contains(
                        FindVisualChildren<Button>(finalWindow),
                        button => Equals(button.Content, "打开")
                            && button.Tag is LocalNoteMaterial material
                            && material.MaterialId == finalPhoto.MaterialId);
                    Assert.DoesNotContain(
                        FindVisualChildren<Button>(finalWindow),
                        button => Equals(button.Content, "插入正文")
                            && button.Tag is LocalNoteMaterial material
                            && material.MaterialId == finalPhoto.MaterialId);
                }
                finally
                {
                    finalWindow.Close();
                    await WaitUntilAsync(
                        () => Task.FromResult(!finalWindow.IsVisible),
                        "照片最终状态窗口关闭");
                }
            }
            finally
            {
                releaseWrite.TrySetResult();
                store.BeforeMaterialWriteAsyncForTest = null;
                store.BeforeWriteForTest = null;
                await import.WaitAsync(TimeSpan.FromSeconds(30));
                window.Close();
                await WaitUntilAsync(() => Task.FromResult(!window.IsVisible), "照片回归窗口关闭");
            }
        });
    }

    [Theory]
    [InlineData(false, null, false, false, false, null, false)]
    [InlineData(true, "新增", false, false, false, null, false)]
    [InlineData(true, "新增\n\n", false, false, false, null, false)]
    [InlineData(true, "新增", true, false, false, null, false)]
    [InlineData(true, "新增\n\n片前后的正文X", false, false, false, null, false)]
    [InlineData(true, "", false, true, false, null, false)]
    [InlineData(true, "", false, false, true, null, false)]
    [InlineData(true, "", false, true, true, null, false)]
    [InlineData(true, null, false, false, false, "", false)]
    [InlineData(true, null, false, false, false, "新增", false)]
    [InlineData(true, null, false, false, false, "新增\n\n", false)]
    [InlineData(true, "", true, false, false, null, true)]
    public Task PhotoMarkerCommitFailureKeepsBodyEditedDuringRecoveryRead(
        bool editAtStartOfSuffix,
        string? textInsertedAtBlockStart,
        bool changeOriginalRightText,
        bool changeOriginalLeftText,
        bool appendAfterPrefix,
        string? textInsertedBetweenPhotos,
        bool undoTrackedSuffix)
        => VerifyPhotoMarkerFailureRecoveryAsync(
            editAtStartOfSuffix, textInsertedAtBlockStart, changeOriginalRightText,
            changeOriginalLeftText, appendAfterPrefix, textInsertedBetweenPhotos,
            undoTrackedSuffix, undoUserLineBreaks: false);

    [Fact]
    public Task PhotoMarkerCommitFailurePreservesUserLineBreaksRestoredByUndo()
        => VerifyPhotoMarkerFailureRecoveryAsync(
            editAtStartOfSuffix: true, textInsertedAtBlockStart: "新增",
            changeOriginalRightText: false, changeOriginalLeftText: false,
            appendAfterPrefix: false, textInsertedBetweenPhotos: null,
            undoTrackedSuffix: false, undoUserLineBreaks: true);

    [Fact]
    public Task PhotoMarkerCommitFailurePreservesAdjacentUserLineBreaksRestoredByUndo()
        => VerifyPhotoMarkerFailureRecoveryAsync(
            editAtStartOfSuffix: true, textInsertedAtBlockStart: "新增",
            changeOriginalRightText: false, changeOriginalLeftText: false,
            appendAfterPrefix: false, textInsertedBetweenPhotos: null,
            undoTrackedSuffix: false, undoUserLineBreaks: true,
            editUndoHistory: editor =>
            {
                editor.Focus();
                editor.Select(0, 0);
                editor.SelectedText = "\n\n";
                Assert.Equal("\n\n\n\n片前后的正文", editor.Text);
                editor.LockCurrentUndoUnit();
                editor.Select(2, 2);
                editor.SelectedText = string.Empty;
                Assert.Equal("\n\n片前后的正文", editor.Text);
                editor.LockCurrentUndoUnit();
                editor.Select(0, 2);
                editor.SelectedText = string.Empty;
                Assert.Equal("片前后的正文", editor.Text);

                var undoChanges = new List<TextChange>();
                editor.TextChanged += (_, args) =>
                {
                    if (args.UndoAction == UndoAction.Undo)
                    {
                        undoChanges.AddRange(args.Changes);
                    }
                };
                Assert.True(editor.Undo());
                Assert.Equal("\n\n片前后的正文", editor.Text);
                var undo = Assert.Single(undoChanges);
                Assert.Equal((0, 2, 0), (undo.Offset, undo.AddedLength, undo.RemovedLength));
            });

    [Fact]
    public Task PhotoMarkerCommitFailureRemovesTemporarySuffixRestoredAcrossTwoUndos()
        => VerifyPhotoMarkerFailureRecoveryAsync(
            editAtStartOfSuffix: true, textInsertedAtBlockStart: "新增",
            changeOriginalRightText: false, changeOriginalLeftText: false,
            appendAfterPrefix: false, textInsertedBetweenPhotos: null,
            undoTrackedSuffix: false, undoUserLineBreaks: false,
            editUndoHistory: editor =>
            {
                editor.Focus();
                editor.Select(0, 2);
                editor.SelectedText = string.Empty;
                Assert.Equal("片前后的正文", editor.Text);
                editor.LockCurrentUndoUnit();
                editor.Select(0, 0);
                editor.SelectedText = "试";
                Assert.Equal("试片前后的正文", editor.Text);
                editor.LockCurrentUndoUnit();
                Assert.True(editor.Undo());
                Assert.Equal("片前后的正文", editor.Text);
                Assert.True(editor.Undo());
                Assert.Equal("\n\n片前后的正文", editor.Text);
            });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PhotoMarkerCommitFailureRemovesSuffixRestoredByTypingUndo(bool mergeTyping)
        => VerifyPhotoMarkerFailureRecoveryAsync(
            editAtStartOfSuffix: true, textInsertedAtBlockStart: "新增",
            changeOriginalRightText: false, changeOriginalLeftText: false,
            appendAfterPrefix: false, textInsertedBetweenPhotos: null,
            undoTrackedSuffix: false, undoUserLineBreaks: false,
            editUndoHistory: editor =>
            {
                editor.Focus();
                editor.Select(0, 3);
                var actions = new List<UndoAction>();
                TextChangedEventHandler record = (_, args) =>
                {
                    if (args.Changes.Count != 0)
                    {
                        actions.Add(args.UndoAction);
                    }
                };
                editor.TextChanged += record;
                try
                {
                    TypeText("a");
                    if (mergeTyping)
                    {
                        TypeText("b");
                    }
                    Assert.Equal((mergeTyping ? "ab" : "a") + "前后的正文", editor.Text);
                    Assert.True(editor.Undo());
                    Assert.Equal("\n\n片前后的正文", editor.Text);
                    UndoAction[] expectedActions = mergeTyping
                        ? [UndoAction.Create, UndoAction.Merge, UndoAction.Undo]
                        : [UndoAction.Create, UndoAction.Undo];
                    Assert.Equal(expectedActions, actions);
                }
                finally
                {
                    editor.TextChanged -= record;
                }

                void TypeText(string text)
                {
                    var composition = new TextComposition(InputManager.Current, editor, text);
                    editor.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
                    {
                        RoutedEvent = TextCompositionManager.TextInputEvent,
                    });
                    editor.Dispatcher.Invoke(
                        () => { },
                        System.Windows.Threading.DispatcherPriority.Background);
                }
            });

    [Fact]
    public Task PhotoMarkerCommitFailureRemovesSuffixAfterUndoingAdjacentBodyDeletion()
        => VerifyPhotoMarkerFailureRecoveryAsync(
            editAtStartOfSuffix: true, textInsertedAtBlockStart: "新增",
            changeOriginalRightText: false, changeOriginalLeftText: false,
            appendAfterPrefix: false, textInsertedBetweenPhotos: null,
            undoTrackedSuffix: false, undoUserLineBreaks: false,
            editUndoHistory: editor =>
            {
                editor.Focus();
                editor.Select(0, 2);
                editor.SelectedText = string.Empty;
                Assert.Equal("片前后的正文", editor.Text);
                editor.LockCurrentUndoUnit();

                editor.Select(0, 1);
                editor.SelectedText = string.Empty;
                Assert.Equal("前后的正文", editor.Text);
                editor.LockCurrentUndoUnit();

                Assert.True(editor.Undo());
                Assert.Equal("片前后的正文", editor.Text);
                Assert.True(editor.Undo());
                Assert.Equal("\n\n片前后的正文", editor.Text);
            });

    private async Task VerifyPhotoMarkerFailureRecoveryAsync(
        bool editAtStartOfSuffix,
        string? textInsertedAtBlockStart,
        bool changeOriginalRightText,
        bool changeOriginalLeftText,
        bool appendAfterPrefix,
        string? textInsertedBetweenPhotos,
        bool undoTrackedSuffix,
        bool undoUserLineBreaks,
        Action<TextBox>? editUndoHistory = null)
    {
        await wpf.RunAsync(async () =>
        {
            var savedBody = editAtStartOfSuffix ? "照片前后的正文" : "照片导入前的正文";
            const int insideBody = 1;
            var retryCaret = editAtStartOfSuffix ? insideBody : savedBody.Length;
            var recoveryReadText = textInsertedBetweenPhotos ?? textInsertedAtBlockStart
                ?? "Text typed while failed marker state is being re-read.";
            var originalRight = savedBody[insideBody..];
            var editedRight = changeOriginalRightText ? "张前后的正文" : originalRight;
            var userLineBreaks = undoUserLineBreaks ? "\n\n" : string.Empty;
            var rightAfterRecovery = recoveryReadText + userLineBreaks + editedRight;
            var editedLeft = changeOriginalLeftText ? "张" : savedBody[..insideBody];
            var leftAppend = appendAfterPrefix ? "新增" : string.Empty;
            var recoveredBody = editAtStartOfSuffix
                ? editedLeft + leftAppend + rightAfterRecovery
                : savedBody + "\n" + recoveryReadText;
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 照片失败恢复读取保全正文");
            var seeded = await store.SaveAsync(note.NoteId, note.Title, savedBody);
            var versionCountBefore = (await store.ListVersionsAsync(note.NoteId)).Count;
            var otherNote = await store.CreateAsync("独立的存储占用夹具");
            var versions = Path.Combine(store.Root, "notes", note.NoteId.ToString("N"), "versions");
            var photoPath = Path.Combine(_root, "photo-recovery-read.png");
            var photoBytes = CreatePreviewPng();
            await File.WriteAllBytesAsync(photoPath, photoBytes);
            string[] photoPaths = [photoPath];
            if (textInsertedBetweenPhotos is not null)
            {
                var secondPhotoPath = Path.Combine(_root, "photo-recovery-read-second.png");
                await File.WriteAllBytesAsync(secondPhotoPath, photoBytes);
                photoPaths = [photoPath, secondPhotoPath];
            }
            using var otherPhoto = new MemoryStream(photoBytes, writable: false);

            await using var recording = new WindowsRecordingService(store);
            var window = new NativeNotesWindow(
                store,
                recording,
                new CloudNoteMaterialService(new ApiClient(), store, () => null))
            {
                Width = 1_200,
                Height = 800,
            };
            var blockingWriteEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBlockingWrite = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var markerWriteFailed = false;
            Task blockingWrite = Task.CompletedTask;
            Task import = Task.CompletedTask;
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(note.NoteId);
                if (editAtStartOfSuffix)
                {
                    var body = Assert.Single(window.FlowEditorsForTest());
                    window.SetFlowCaretForTest(Assert.IsType<string>(body.Tag), insideBody);
                }

                store.BeforeMaterialWriteAsyncForTest = async kind =>
                {
                    if (markerWriteFailed && kind == LocalNoteMaterialKind.Photo)
                    {
                        blockingWriteEntered.SetResult();
                        await releaseBlockingWrite.Task;
                    }
                };
                store.BeforeWriteForTest = stage =>
                {
                    if (stage != LocalNoteStoreWriteStage.Note || markerWriteFailed)
                    {
                        return;
                    }

                    if (Directory.EnumerateFiles(versions, "*.json.pending").Any(path =>
                            File.ReadAllText(path).Contains("pim-material:", StringComparison.Ordinal)))
                    {
                        // Queue a write before the failed SaveAsync releases the store gate.
                        markerWriteFailed = true;
                        blockingWrite = store.AddMaterialsAsync(
                            otherNote.NoteId,
                            [new LocalNoteMaterialInput(
                                otherPhoto, "other.png", LocalNoteMaterialKind.Photo, "image/png")]);
                        throw new IOException("模拟照片 marker 正文提交失败");
                    }
                };

                import = window.ImportFilesForTestAsync(
                    photoPaths,
                    LocalNoteMaterialKind.Photo);
                await blockingWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await WaitForNoticeAsync(window, "本机自动保存失败");
                await window.Dispatcher.InvokeAsync(() =>
                {
                    // Let the import's normal-priority continuation reach the blocked store read.
                    Assert.False(import.IsCompleted);
                    Assert.False(blockingWrite.IsCompleted);
                    var bodyText = editAtStartOfSuffix ? savedBody[insideBody..] : savedBody;
                    var editor = Assert.Single(
                        window.FlowEditorsForTest(),
                        item => item.Text.Contains(bodyText, StringComparison.Ordinal));
                    if (editAtStartOfSuffix && (changeOriginalLeftText || appendAfterPrefix))
                    {
                        var leftEditor = Assert.Single(
                            window.FlowEditorsForTest(),
                            item => item.Text == savedBody[..insideBody] + "\n\n");
                        Assert.True(leftEditor.IsEnabled);
                        Assert.False(leftEditor.IsReadOnly);
                        if (changeOriginalLeftText)
                        {
                            leftEditor.Select(0, 1);
                            leftEditor.SelectedText = "张";
                        }
                        if (appendAfterPrefix)
                        {
                            leftEditor.Select(leftEditor.Text.Length, 0);
                            leftEditor.SelectedText = "新增";
                        }
                        Assert.Equal(editedLeft + "\n\n" + leftAppend, leftEditor.Text);
                    }
                    Assert.True(editor.IsEnabled);
                    Assert.False(editor.IsReadOnly);
                    if (textInsertedBetweenPhotos is not null)
                    {
                        editor = Assert.Single(
                            window.FlowEditorsForTest(),
                            item => item.Text == "\n\n");
                        Assert.True(editor.IsEnabled);
                        Assert.False(editor.IsReadOnly);
                        editor.Focus();
                        editor.Select(0, 0);
                        editor.SelectedText = textInsertedBetweenPhotos;
                        Assert.Equal(textInsertedBetweenPhotos + "\n\n", editor.Text);
                    }
                    else if (editAtStartOfSuffix)
                    {
                        Assert.Equal("\n\n" + originalRight, editor.Text);
                        if (undoTrackedSuffix)
                        {
                            editor.Select(0, 2);
                            editor.SelectedText = string.Empty;
                            Assert.Equal(originalRight, editor.Text);
                            Assert.True(editor.CanUndo);
                            editor.Undo();
                            Assert.Equal("\n\n" + originalRight, editor.Text);
                        }
                        if (editUndoHistory is not null)
                        {
                            editUndoHistory(editor);
                        }
                        else if (undoUserLineBreaks)
                        {
                            editor.Focus();
                            editor.Select(0, 2);
                            editor.SelectedText = string.Empty;
                            Assert.Equal(originalRight, editor.Text);
                            editor.LockCurrentUndoUnit();
                            editor.Select(0, 0);
                            editor.SelectedText = userLineBreaks;
                            Assert.Equal(userLineBreaks + originalRight, editor.Text);
                            editor.LockCurrentUndoUnit();
                            editor.Select(0, userLineBreaks.Length);
                            editor.SelectedText = string.Empty;
                            Assert.Equal(originalRight, editor.Text);

                            var undoChanges = new List<TextChange>();
                            editor.TextChanged += (_, args) =>
                            {
                                if (args.UndoAction == UndoAction.Undo)
                                {
                                    undoChanges.AddRange(args.Changes);
                                }
                            };
                            Assert.True(editor.Undo());
                            Assert.Equal(userLineBreaks + originalRight, editor.Text);
                            var undo = Assert.Single(undoChanges);
                            Assert.Equal((0, userLineBreaks.Length, 0),
                                (undo.Offset, undo.AddedLength, undo.RemovedLength));
                        }
                        if (changeOriginalRightText)
                        {
                            editor.Select(2, 1);
                            editor.SelectedText = "张";
                        }
                        editor.Select(0, 0);
                        editor.SelectedText = recoveryReadText;
                        Assert.Equal(recoveryReadText + "\n\n" + editedRight, editor.Text);
                    }
                    else
                    {
                        editor.AppendText("\n" + recoveryReadText);
                    }
                    Assert.Contains(recoveryReadText, editor.Text, StringComparison.Ordinal);
                    window.StopAutoSaveTimerForTest();
                }, System.Windows.Threading.DispatcherPriority.Background);
                releaseBlockingWrite.SetResult();
                await blockingWrite.WaitAsync(TimeSpan.FromSeconds(15));
                await import.WaitAsync(TimeSpan.FromSeconds(30));

                await WaitForNoticeAsync(window, "照片已保存为材料");
                Assert.Equal(
                    recoveredBody,
                    Assert.Single(window.FlowEditorsForTest()).Text);
                var keptAfterRecovery = window.FlowEditorsForTest().Any(
                    editor => editor.Text.Contains(recoveryReadText, StringComparison.Ordinal));
                var reopenedStore = new LocalNoteStore(store.Root);
                var unplaced = await reopenedStore.LoadAsync(note.NoteId);
                var photos = unplaced.Materials
                    .Where(item => item.Kind == LocalNoteMaterialKind.Photo)
                    .ToArray();
                Assert.Equal(photoPaths.Length, photos.Length);
                var photo = photos[0];
                var marker = NativeNoteDocumentLayout.CreateMarker(photo.MaterialId);
                Assert.Equal(savedBody, unplaced.Markdown);
                Assert.Empty(NativeNoteDocumentLayout.ReferencedMaterialIds(unplaced.Markdown));
                Assert.Equal(versionCountBefore + 1, (await reopenedStore.ListVersionsAsync(note.NoteId)).Count);
                Assert.Equal(savedBody, (await reopenedStore.LoadVersionAsync(note.NoteId, seeded.CurrentVersionId)).Markdown);

                store.BeforeWriteForTest = null;
                window.UpdateLayout();
                var insert = FindVisualChildren<Button>(window).Single(button =>
                    Equals(button.Content, "插入正文")
                    && button.Tag is LocalNoteMaterial material
                    && material.MaterialId == photo.MaterialId);
                Assert.True(insert.IsEnabled);
                insert.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => Task.FromResult(window.CurrentNoteForTest?.Markdown.Contains(
                        marker, StringComparison.Ordinal) == true),
                    "失败恢复后重试照片定位");

                var finalStore = new LocalNoteStore(store.Root);
                var final = await finalStore.LoadAsync(note.NoteId);
                var expectedFinal = editAtStartOfSuffix
                    ? $"{recoveredBody[..insideBody]}\n\n{marker}\n\n{recoveredBody[insideBody..]}"
                    : NativeNoteDocumentLayout.InsertMarkers(
                        recoveredBody,
                        retryCaret,
                        [photo.MaterialId]).Markdown;
                Assert.Equal(expectedFinal, final.Markdown);
                Assert.Equal(versionCountBefore + 2, (await finalStore.ListVersionsAsync(note.NoteId)).Count);
                foreach (var imported in photos)
                {
                    var materialFile = await finalStore.ResolveMaterialFileAsync(note.NoteId, imported.MaterialId);
                    Assert.Equal(photoBytes, await File.ReadAllBytesAsync(materialFile.AbsolutePath));
                }
                var savedAfterRetry = final.Markdown.Contains(recoveryReadText, StringComparison.Ordinal);

                await using var finalRecording = new WindowsRecordingService(finalStore);
                var finalWindow = new NativeNotesWindow(
                    finalStore,
                    finalRecording,
                    new CloudNoteMaterialService(new ApiClient(), finalStore, () => null));
                try
                {
                    finalWindow.Show();
                    await finalWindow.AwaitInitializationForTestAsync();
                    await finalWindow.LoadNoteForTestAsync(note.NoteId);
                    finalWindow.UpdateLayout();
                    Assert.Equal(
                        expectedFinal,
                        finalWindow.CurrentNoteForTest?.Markdown);
                    var expectedEditors = NativeNoteFlowDocument.Create(
                            expectedFinal,
                            final.Materials)
                        .Blocks
                        .Where(block => block.IsEditableText)
                        .Select(block => block.Text)
                        .ToArray();
                    Assert.Equal(
                        expectedEditors,
                        finalWindow.FlowEditorsForTest()
                            .Select(editor => editor.Text)
                            .ToArray());
                    var keptAfterReopen = finalWindow.FlowEditorsForTest().Any(
                        editor => editor.Text.Contains(recoveryReadText, StringComparison.Ordinal));
                    Assert.True(keptAfterRecovery && savedAfterRetry && keptAfterReopen,
                        $"editedDuringRecoveryRead=True; keptAfterRecovery={keptAfterRecovery}; "
                        + $"savedAfterRetry={savedAfterRetry}; keptAfterReopen={keptAfterReopen}; "
                        + "markerSavedExactlyOnce=True");
                }
                finally
                {
                    finalWindow.Close();
                    await WaitUntilAsync(() => Task.FromResult(!finalWindow.IsVisible), "关闭最终读回窗口");
                }
            }
            finally
            {
                releaseBlockingWrite.TrySetResult();
                store.BeforeMaterialWriteAsyncForTest = null;
                store.BeforeWriteForTest = null;
                await Task.WhenAll(blockingWrite, import).WaitAsync(TimeSpan.FromSeconds(30));
                window.Close();
                await WaitUntilAsync(
                    () => Task.FromResult(!window.IsVisible),
                    "照片失败恢复窗口关闭");
            }
        });
    }

    [Fact]
    public async Task RetryingUnplacedPhotoAfterReopenKeepsNewInkDraft()
    {
        await wpf.RunAsync(async () =>
        {
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D01 照片重试保全手写草稿");
            await store.SaveAsync(note.NoteId, note.Title, "照片导入前的正文");
            var photoPath = Path.Combine(_root, "retry-after-reopen.png");
            await File.WriteAllBytesAsync(photoPath, CreatePreviewPng());
            await using var recording = new WindowsRecordingService(store);
            var window = new NativeNotesWindow(
                store, recording, new CloudNoteMaterialService(new ApiClient(), store, () => null));
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(note.NoteId);
                var noteWrites = 0;
                store.BeforeWriteForTest = stage =>
                {
                    if (stage == LocalNoteStoreWriteStage.Note && ++noteWrites == 2)
                    {
                        throw new IOException("模拟照片定位正文提交失败");
                    }
                };
                await window.ImportFilesForTestAsync([photoPath], LocalNoteMaterialKind.Photo);
                await WaitForNoticeAsync(window, "照片已保存为材料");
            }
            finally
            {
                store.BeforeWriteForTest = null;
                window.Close();
                await WaitUntilAsync(() => Task.FromResult(!window.IsVisible), "关闭导入窗口");
            }

            var reopenedStore = new LocalNoteStore(store.Root);
            var before = await reopenedStore.LoadAsync(note.NoteId);
            var photo = Assert.Single(before.Materials,
                material => material.Kind == LocalNoteMaterialKind.Photo);
            var marker = NativeNoteDocumentLayout.CreateMarker(photo.MaterialId);
            Assert.DoesNotContain(marker, before.Markdown, StringComparison.Ordinal);
            var beforePhotoFile = await reopenedStore.ResolveMaterialFileAsync(
                note.NoteId,
                photo.MaterialId);
            var photoBytes = await File.ReadAllBytesAsync(beforePhotoFile.AbsolutePath);
            await using var reopenedRecording = new WindowsRecordingService(reopenedStore);
            var reopened = new NativeNotesWindow(reopenedStore, reopenedRecording,
                new CloudNoteMaterialService(new ApiClient(), reopenedStore, () => null));
            try
            {
                reopened.Show();
                await reopened.AwaitInitializationForTestAsync();
                await reopened.LoadNoteForTestAsync(note.NoteId);
                var addHandwriting = Assert.IsType<Button>(reopened.FindName("AddHandwritingButton"));
                Assert.True(addHandwriting.IsEnabled);
                addHandwriting.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                reopened.UpdateLayout();
                var draft = Assert.IsType<InlineHandwritingEditor>(reopened.InlineHandwritingEditorForTest());
                draft.Editor.BeginStroke(new LocalInkPoint(30, 30, 0.6));
                draft.Editor.AppendPoint(new LocalInkPoint(140, 100, 0.4));
                Assert.NotNull(draft.Editor.EndStroke());
                var stroke = Assert.Single(draft.Editor.Strokes);

                Button FindInsertButton() => FindVisualChildren<Button>(reopened).Single(button =>
                    Equals(button.Content, "插入正文")
                    && button.Tag is LocalNoteMaterial material && material.MaterialId == photo.MaterialId);
                var insert = FindInsertButton();
                var insertEnabled = insert.IsEnabled;
                var notice = Assert.IsType<TextBlock>(reopened.FindName("EditorNoticeText"));
                if (insertEnabled)
                {
                    insert.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitUntilAsync(() => Task.FromResult(
                        reopened.CurrentNoteForTest?.Markdown.Contains(marker, StringComparison.Ordinal) == true
                        || notice.Text.Contains("正文内还有未保存的手写", StringComparison.Ordinal)),
                        "照片重试完成或被草稿拦截");
                }

                var survivingDraft = reopened.InlineHandwritingEditorForTest();
                var afterInsert = await reopenedStore.LoadAsync(note.NoteId);
                var markerPlaced = afterInsert.Markdown.Contains(marker, StringComparison.Ordinal);
                var survivingInk = survivingDraft?.Editor.Strokes.Count ?? 0;
                Assert.True(survivingDraft?.Editor.Strokes.Any(item => item.Id == stroke.Id) == true,
                    $"insertEnabled={insertEnabled}; inkBefore=1; inkAfter={survivingInk}; "
                    + $"markerPlaced={markerPlaced}; notice={notice.Text}");

                FindVisualChildren<Button>(survivingDraft!)
                    .Single(button => Equals(button.Content, "保存手写"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(() => Task.FromResult(!reopened.HasOpenInlineHandwritingEditorForTest()),
                    "重试之后保存正文手写");
                if (!markerPlaced)
                {
                    FindInsertButton().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitUntilAsync(() => Task.FromResult(reopened.CurrentNoteForTest?.Markdown.Contains(
                        marker, StringComparison.Ordinal) == true), "保存手写后插入照片");
                }

                var finalStore = new LocalNoteStore(store.Root);
                var final = await finalStore.LoadAsync(note.NoteId);
                var preview = Assert.Single(final.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                var source = LocalInkMaterialPairing.ResolveSource(preview.MaterialId, final.Materials);
                var sourceFile = await finalStore.ResolveMaterialFileAsync(note.NoteId, source.MaterialId);
                Assert.Equal(stroke.Id, Assert.Single(LocalInkDocumentCodec.Parse(
                    await File.ReadAllTextAsync(sourceFile.AbsolutePath)).Strokes).Id);
                Assert.Contains(marker, final.Markdown, StringComparison.Ordinal);
                var finalPhoto = Assert.Single(
                    final.Materials,
                    material => material.MaterialId == photo.MaterialId);
                var finalPhotoFile = await finalStore.ResolveMaterialFileAsync(
                    note.NoteId,
                    finalPhoto.MaterialId);
                Assert.Equal(
                    photoBytes,
                    await File.ReadAllBytesAsync(finalPhotoFile.AbsolutePath));

                await using var finalRecording = new WindowsRecordingService(finalStore);
                var finalWindow = new NativeNotesWindow(
                    finalStore,
                    finalRecording,
                    new CloudNoteMaterialService(new ApiClient(), finalStore, () => null))
                {
                    Width = 1_200,
                    Height = 800,
                };
                try
                {
                    finalWindow.Show();
                    await finalWindow.AwaitInitializationForTestAsync();
                    await finalWindow.LoadNoteForTestAsync(note.NoteId);
                    finalWindow.UpdateLayout();
                    await WaitForInlineHandwritingHandlesAsync(finalWindow, 1);
                    var finalBody = Assert.Single(
                        finalWindow.FlowEditorsForTest(),
                        editor => editor.Text.Contains(
                            "照片导入前的正文",
                            StringComparison.Ordinal));
                    Assert.Contains(
                        "照片导入前的正文",
                        finalBody.Text,
                        StringComparison.Ordinal);
                    var reopenedFinal = finalWindow.CurrentNoteForTest
                        ?? throw new InvalidOperationException("最终手写窗口没有当前笔记。");
                    Assert.Contains(marker, reopenedFinal.Markdown, StringComparison.Ordinal);
                    Assert.Single(
                        reopenedFinal.Materials,
                        material => material.MaterialId == preview.MaterialId);
                    Assert.Single(
                        reopenedFinal.Materials,
                        material => material.MaterialId == photo.MaterialId);
                    Assert.NotNull(FindInlineHandwritingCard(
                        finalWindow,
                        preview.MaterialId));
                    Assert.Contains(
                        FindVisualChildren<Button>(finalWindow),
                        button => Equals(button.Content, "打开")
                            && button.Tag is LocalNoteMaterial material
                            && material.MaterialId == photo.MaterialId);
                    Assert.DoesNotContain(
                        FindVisualChildren<Button>(finalWindow),
                        button => Equals(button.Content, "插入正文")
                            && button.Tag is LocalNoteMaterial material
                            && material.MaterialId == photo.MaterialId);
                }
                finally
                {
                    finalWindow.Close();
                    await WaitUntilAsync(
                        () => Task.FromResult(!finalWindow.IsVisible),
                        "手写与照片最终状态窗口关闭");
                }
            }
            finally
            {
                if (reopened.InlineHandwritingEditorForTest() is { } draft)
                {
                    FindVisualChildren<Button>(draft).Single(button => Equals(button.Content, "取消"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                reopened.Close();
                await WaitUntilAsync(() => Task.FromResult(!reopened.IsVisible), "关闭重开窗口");
            }
        });
    }

    [Fact]
    public async Task UndoResizeRestoresAuthoredCanvasForLegalEdgePoint()
    {
        await wpf.RunAsync(async () =>
        {
            var stroke = new LocalInkStroke(
                Guid.NewGuid(),
                [
                    new LocalInkPoint(319, 120, 0.7),
                    new LocalInkPoint(300, 130, 0.4),
                ],
                "#112233",
                6);
            var seed = await SeedOneHandwritingCardAsync(
                "D02 贴边 319 撤销",
                320,
                240,
                320,
                240,
                stroke);
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seed.Note.NoteId);
                window.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(window, 1);
                var versionsBefore = (await seed.Store.ListVersionsAsync(
                    seed.Note.NoteId)).Count;
                var card = FindInlineHandwritingCard(
                    window,
                    seed.Preview.MaterialId);
                ClickInlineHandwritingCard(card);
                var handle = Assert.Single(
                    FindVisualChildren<HandwritingResizeHandle>(card));
                StartDrag(handle);
                Drag(handle, 80, 0);
                CompleteDrag(handle, 80, 0, canceled: false);
                var resized = await WaitForCurrentVersionChangeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    seed.Note.CurrentVersionId);
                var resizedPreview = Assert.Single(
                    resized.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                Assert.Equal(400, resizedPreview.Width);
                Assert.Equal(240, resizedPreview.Height);

                await WaitForInlineHandwritingCardAsync(
                    window,
                    resizedPreview.MaterialId);
                var resizedCard = FindInlineHandwritingCard(
                    window,
                    resizedPreview.MaterialId);
                ClickInlineHandwritingCard(resizedCard);
                var undoButton = FindVisualChildren<Button>(resizedCard)
                    .Single(button => Equals(button.Content, "撤销尺寸调整"));
                Assert.True(
                    undoButton.IsEnabled,
                    window.InlineHandwritingDebugForTest());
                undoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var restored = await WaitForCurrentVersionChangeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    resized.CurrentVersionId);
                Assert.Equal(
                    versionsBefore + 2,
                    (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
                var restoredPreview = Assert.Single(
                    restored.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                Assert.Equal(320, restoredPreview.Width);
                Assert.Equal(240, restoredPreview.Height);
                Assert.Contains(
                    NativeNoteDocumentLayout.CreateMarker(
                        restoredPreview.MaterialId,
                        320,
                        240),
                    restored.Markdown,
                    StringComparison.Ordinal);
                await AssertPngSizeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    restoredPreview,
                    320,
                    240);
                var source = LocalInkMaterialPairing.ResolveSource(
                    restoredPreview.MaterialId,
                    restored.Materials);
                var sourceFile = await seed.Store.ResolveMaterialFileAsync(
                    seed.Note.NoteId,
                    source.MaterialId);
                var ink = LocalInkDocumentCodec.Parse(
                    await File.ReadAllTextAsync(sourceFile.AbsolutePath));
                Assert.Equal(320, ink.Width);
                Assert.Equal(240, ink.Height);
                var restoredStroke = Assert.Single(ink.Strokes);
                Assert.Equal(
                    stroke.Points.Select(point =>
                        (point.X, point.Y, point.Pressure)),
                    restoredStroke.Points.Select(point =>
                        (point.X, point.Y, point.Pressure)));
                Assert.Equal(stroke.Color, restoredStroke.Color);
                Assert.Equal(stroke.Width, restoredStroke.Width);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task UndoResizeRestoresOldMarkerWhenTargetEqualsAuthoredCanvas()
    {
        await wpf.RunAsync(async () =>
        {
            var stroke = new LocalInkStroke(
                Guid.NewGuid(),
                [
                    new LocalInkPoint(40, 50, 0.65),
                    new LocalInkPoint(280, 210, 0.35),
                ],
                "#445566",
                7);
            var seed = await SeedOneHandwritingCardAsync(
                "D02 同尺寸旧 marker 撤销",
                320,
                240,
                480,
                360,
                stroke);
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seed.Note.NoteId);
                window.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(window, 1);
                var versionsBefore = (await seed.Store.ListVersionsAsync(
                    seed.Note.NoteId)).Count;
                var card = FindInlineHandwritingCard(
                    window,
                    seed.Preview.MaterialId);
                ClickInlineHandwritingCard(card);
                var handle = Assert.Single(
                    FindVisualChildren<HandwritingResizeHandle>(card));
                Assert.Equal(480, handle.CurrentSize.Width);
                Assert.Equal(360, handle.CurrentSize.Height);
                StartDrag(handle);
                Drag(handle, -160, -120);
                CompleteDrag(handle, -160, -120, canceled: false);
                var resized = await WaitForCurrentVersionChangeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    seed.Note.CurrentVersionId);
                var resizedPreview = Assert.Single(
                    resized.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                Assert.Equal(320, resizedPreview.Width);
                Assert.Equal(240, resizedPreview.Height);
                var resizedSegment = NativeNoteDocumentLayout.Parse(
                        resized.Markdown,
                        resized.Materials)
                    .Segments
                    .Single(segment =>
                        segment.MaterialId == resizedPreview.MaterialId);
                Assert.Equal(320, resizedSegment.DisplayWidth);
                Assert.Equal(240, resizedSegment.DisplayHeight);

                await WaitForInlineHandwritingCardAsync(
                    window,
                    resizedPreview.MaterialId);
                var resizedCard = FindInlineHandwritingCard(
                    window,
                    resizedPreview.MaterialId);
                ClickInlineHandwritingCard(resizedCard);
                var undoButton = FindVisualChildren<Button>(resizedCard)
                    .Single(button => Equals(button.Content, "撤销尺寸调整"));
                Assert.True(
                    undoButton.IsEnabled,
                    window.InlineHandwritingDebugForTest());
                undoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var restored = await WaitForCurrentVersionChangeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    resized.CurrentVersionId);
                Assert.Equal(
                    versionsBefore + 2,
                    (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
                var restoredPreview = Assert.Single(
                    restored.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                Assert.Equal(320, restoredPreview.Width);
                Assert.Equal(240, restoredPreview.Height);
                var restoredSegment = NativeNoteDocumentLayout.Parse(
                        restored.Markdown,
                        restored.Materials)
                    .Segments
                    .Single(segment =>
                        segment.MaterialId == restoredPreview.MaterialId);
                Assert.Equal(480, restoredSegment.DisplayWidth);
                Assert.Equal(360, restoredSegment.DisplayHeight);
                await AssertPngSizeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    restoredPreview,
                    320,
                    240);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task UndoResizeFailureAfterBodyCommitCanBeRetriedAsOneStep()
    {
        await wpf.RunAsync(async () =>
        {
            var seed = await SeedOneHandwritingCardAsync(
                "D02 撤销失败重试",
                320,
                240,
                320,
                240);
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seed.Note.NoteId);
                window.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(window, 1);
                var card = FindInlineHandwritingCard(
                    window,
                    seed.Preview.MaterialId);
                ClickInlineHandwritingCard(card);
                var handle = Assert.Single(
                    FindVisualChildren<HandwritingResizeHandle>(card));
                StartDrag(handle);
                Drag(handle, 80, 0);
                CompleteDrag(handle, 80, 0, canceled: false);
                var resized = await WaitForCurrentVersionChangeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    seed.Note.CurrentVersionId);
                var resizedPreview = Assert.Single(
                    resized.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                Assert.Equal(400, resizedPreview.Width);

                var body = window.FlowEditorsForTest().Single(editor =>
                    editor.Text.Contains("开头正文", StringComparison.Ordinal));
                body.Text = "开头正文补充";
                window.StopAutoSaveTimerForTest();
                var versionsBeforeUndo = (await seed.Store.ListVersionsAsync(
                    seed.Note.NoteId)).Count;
                var noteWrites = 0;
                seed.Store.BeforeWriteForTest = stage =>
                {
                    if (stage == LocalNoteStoreWriteStage.Note
                        && Interlocked.Increment(ref noteWrites) == 2)
                    {
                        throw new IOException(
                            "模拟正文提交后的手写尺寸撤销写入失败");
                    }
                };

                await WaitForInlineHandwritingCardAsync(
                    window,
                    resizedPreview.MaterialId);
                var resizedCard = FindInlineHandwritingCard(
                    window,
                    resizedPreview.MaterialId);
                ClickInlineHandwritingCard(resizedCard);
                FindVisualChildren<Button>(resizedCard)
                    .Single(button => Equals(button.Content, "撤销尺寸调整"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForNoticeAsync(window, "手写尺寸撤销未保存");

                var afterFailure = await seed.Store.LoadAsync(seed.Note.NoteId);
                Assert.Contains(
                    "开头正文补充",
                    afterFailure.Markdown,
                    StringComparison.Ordinal);
                Assert.Equal(
                    versionsBeforeUndo + 1,
                    (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
                var afterFailurePreview = Assert.Single(
                    afterFailure.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                Assert.Equal(400, afterFailurePreview.Width);
                Assert.Equal(400, handle.CurrentSize.Width);

                var retryCard = FindInlineHandwritingCard(
                    window,
                    afterFailurePreview.MaterialId);
                ClickInlineHandwritingCard(retryCard);
                var retryButton = FindVisualChildren<Button>(retryCard)
                    .Single(button => Equals(button.Content, "撤销尺寸调整"));
                Assert.True(
                    retryButton.IsEnabled,
                    window.InlineHandwritingDebugForTest());
                seed.Store.BeforeWriteForTest = null;
                retryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var restored = await WaitForCurrentVersionChangeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    afterFailure.CurrentVersionId);
                Assert.Equal(
                    versionsBeforeUndo + 2,
                    (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
                Assert.Contains(
                    "开头正文补充",
                    restored.Markdown,
                    StringComparison.Ordinal);
                var restoredPreview = Assert.Single(
                    restored.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                Assert.Equal(320, restoredPreview.Width);
                Assert.Equal(240, restoredPreview.Height);
                Assert.Contains(
                    NativeNoteDocumentLayout.CreateMarker(
                        restoredPreview.MaterialId,
                        320,
                        240),
                    restored.Markdown,
                    StringComparison.Ordinal);
                await AssertPngSizeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    restoredPreview,
                    320,
                    240);

                var reopenedStore = new LocalNoteStore(seed.Store.Root);
                var reopened = await reopenedStore.LoadAsync(seed.Note.NoteId);
                Assert.Contains(
                    "开头正文补充",
                    reopened.Markdown,
                    StringComparison.Ordinal);
                Assert.Equal(
                    320,
                    Assert.Single(
                        reopened.Materials,
                        material =>
                            material.Kind == LocalNoteMaterialKind.Handwriting)
                        .Width);
            }
            finally
            {
                seed.Store.BeforeWriteForTest = null;
                window.Close();
            }
        });
    }

    [Fact]
    public async Task PublishFailureResetsCardAndReopenAgreesBeforeRetry()
    {
        await wpf.RunAsync(async () =>
        {
            var seed = await SeedOneHandwritingCardAsync(
                "D06 发布失败",
                320,
                240,
                320,
                240);
            await using var recording = new WindowsRecordingService(seed.Store);
            var cloud = new CloudNoteMaterialService(
                new ApiClient(),
                seed.Store,
                () => null);
            var window = new NativeNotesWindow(seed.Store, recording, cloud)
            {
                Width = 1_200,
                Height = 800,
            };
            try
            {
                window.Show();
                await window.AwaitInitializationForTestAsync();
                await window.LoadNoteForTestAsync(seed.Note.NoteId);
                window.UpdateLayout();
                await WaitForInlineHandwritingHandlesAsync(window, 1);
                var versionsBefore = (await seed.Store.ListVersionsAsync(
                    seed.Note.NoteId)).Count;
                var card = FindInlineHandwritingCard(
                    window,
                    seed.Preview.MaterialId);
                ClickInlineHandwritingCard(card);
                var handle = Assert.Single(
                    FindVisualChildren<HandwritingResizeHandle>(card));
                seed.Store.BeforeWriteForTest = stage =>
                {
                    if (stage == LocalNoteStoreWriteStage.Publish)
                    {
                        throw new IOException("模拟固定版本发布改名失败");
                    }
                };
                StartDrag(handle);
                Drag(handle, 80, 0);
                CompleteDrag(handle, 80, 0, canceled: false);
                await WaitForNoticeAsync(window, "手写尺寸未能保存");
                seed.Store.BeforeWriteForTest = null;

                Assert.Equal(320, handle.CurrentSize.Width);
                Assert.Equal(240, handle.CurrentSize.Height);
                var afterFailure = await seed.Store.LoadAsync(seed.Note.NoteId);
                Assert.Equal(seed.Note.CurrentVersionId, afterFailure.CurrentVersionId);
                Assert.Equal(
                    versionsBefore,
                    (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
                var afterFailurePreview = Assert.Single(
                    afterFailure.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                Assert.Equal(320, afterFailurePreview.Width);
                Assert.Equal(240, afterFailurePreview.Height);

                var reopenedStore = new LocalNoteStore(seed.Store.Root);
                var reopened = await reopenedStore.LoadAsync(seed.Note.NoteId);
                Assert.Equal(seed.Note.CurrentVersionId, reopened.CurrentVersionId);
                Assert.Equal(
                    320,
                    Assert.Single(
                        reopened.Materials,
                        material =>
                            material.Kind == LocalNoteMaterialKind.Handwriting)
                        .Width);

                StartDrag(handle);
                Drag(handle, 80, 0);
                CompleteDrag(handle, 80, 0, canceled: false);
                var retried = await WaitForCurrentVersionChangeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    afterFailure.CurrentVersionId);
                Assert.Equal(
                    versionsBefore + 1,
                    (await seed.Store.ListVersionsAsync(seed.Note.NoteId)).Count);
                var retriedPreview = Assert.Single(
                    retried.Materials,
                    material => material.Kind == LocalNoteMaterialKind.Handwriting);
                Assert.Equal(400, retriedPreview.Width);
                Assert.Equal(240, retriedPreview.Height);
                Assert.Contains(
                    NativeNoteDocumentLayout.CreateMarker(
                        retriedPreview.MaterialId,
                        400,
                        240),
                    retried.Markdown,
                    StringComparison.Ordinal);
                await AssertPngSizeAsync(
                    seed.Store,
                    seed.Note.NoteId,
                    retriedPreview,
                    400,
                    240);
            }
            finally
            {
                seed.Store.BeforeWriteForTest = null;
                window.Close();
            }
        });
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

    private static void StartDrag(HandwritingResizeHandle handle)
        => handle.RaiseEvent(new DragStartedEventArgs(0, 0)
        {
            RoutedEvent = Thumb.DragStartedEvent,
        });

    private static void Drag(
        HandwritingResizeHandle handle,
        double horizontalChange,
        double verticalChange)
        => handle.RaiseEvent(new DragDeltaEventArgs(
            horizontalChange,
            verticalChange)
        {
            RoutedEvent = Thumb.DragDeltaEvent,
        });

    private static void CompleteDrag(
        HandwritingResizeHandle handle,
        double horizontalChange,
        double verticalChange,
        bool canceled)
        => handle.RaiseEvent(new DragCompletedEventArgs(
            horizontalChange,
            verticalChange,
            canceled)
        {
            RoutedEvent = Thumb.DragCompletedEvent,
        });

    private async Task<TwoCardSeed> SeedTwoHandwritingCardsAsync(string title)
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync(title);
        var seeded = await store.SaveAsync(
            note.NoteId,
            title,
            "开头正文\n\n结尾正文");
        var firstInk = LocalInkDocumentCodec.Serialize(
            new LocalInkDocument(
                1,
                320,
                240,
                [
                    new LocalInkStroke(
                        Guid.NewGuid(),
                        [
                            new LocalInkPoint(20, 20, 0.5),
                            new LocalInkPoint(120, 80, 0.7),
                            new LocalInkPoint(180, 120, 0.4),
                        ]),
                ]));
        var first = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream(CreatePreviewPng()),
            firstInk,
            "第一张手写",
            320,
            240,
            expectedCurrentVersionId: seeded.CurrentVersionId,
            insertMarkerAtIndex: "开头正文".Length,
            markerWidth: 320,
            markerHeight: 240);
        var firstPreview = first.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        var secondInk = LocalInkDocumentCodec.Serialize(
            new LocalInkDocument(
                1,
                360,
                260,
                [
                    new LocalInkStroke(
                        Guid.NewGuid(),
                        [
                            new LocalInkPoint(30, 30, 0.6),
                            new LocalInkPoint(150, 100, 0.5),
                        ]),
                ]));
        var second = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream(CreatePreviewPng()),
            secondInk,
            "第二张手写",
            360,
            260,
            expectedCurrentVersionId: first.CurrentVersionId,
            insertMarkerAtIndex: first.Markdown.Length,
            markerWidth: 360,
            markerHeight: 260);
        var secondPreview = second.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting
            && material.DisplayName == "第二张手写.png");
        return new TwoCardSeed(
            store,
            second,
            firstPreview,
            secondPreview);
    }

    private static Border FindInlineHandwritingCard(
        NativeNotesWindow window,
        Guid materialId)
    {
        var host = window.InlineHandwritingHostForTest(materialId)
            ?? throw new InvalidOperationException(
                $"手写卡片 {materialId:N} 尚未出现在正文中。");
        return FindInlineHandwritingCardOrNull(host)
            ?? throw new InvalidOperationException(
                $"手写卡片 {materialId:N} 没有可用的卡片容器。");
    }

    private static Border? FindInlineHandwritingCardOrNull(DependencyObject host)
    {
        DependencyObject? current = host;
        while (current is not null)
        {
            if (current is Border border)
            {
                return border;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private static async Task WaitForInlineHandwritingHandlesAsync(
        NativeNotesWindow window,
        int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (window.InlineHandwritingResizeHandlesForTest().Count >= count)
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new InvalidOperationException(
            $"等待 {count} 个正文手写拖柄超时。");
    }

    private static async Task WaitForInlineHandwritingCardAsync(
        NativeNotesWindow window,
        Guid materialId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var host = window.InlineHandwritingHostForTest(materialId);
            var card = host is null
                ? null
                : FindInlineHandwritingCardOrNull(host);
            if (card is not null
                && FindVisualChildren<HandwritingResizeHandle>(card).Any())
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new InvalidOperationException(
            $"等待手写卡片 {materialId:N} 的拖柄超时。");
    }

    private static async Task<LocalNoteDocument> WaitForCurrentVersionChangeAsync(
        LocalNoteStore store,
        Guid noteId,
        Guid previousVersionId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var note = await store.LoadAsync(noteId);
            if (note.CurrentVersionId != previousVersionId)
            {
                return note;
            }

            await Task.Delay(25);
        }

        throw new InvalidOperationException(
            $"等待笔记 {noteId:N} 写入新固定版本超时。");
    }

    private static async Task AssertPngSizeAsync(
        LocalNoteStore store,
        Guid noteId,
        LocalNoteMaterial material,
        int expectedWidth,
        int expectedHeight)
    {
        var file = await store.ResolveMaterialFileAsync(noteId, material.MaterialId);
        using var stream = new FileStream(
            file.AbsolutePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);
        var frame = BitmapFrame.Create(
            stream,
            BitmapCreateOptions.None,
            BitmapCacheOption.OnLoad);
        Assert.Equal(expectedWidth, frame.PixelWidth);
        Assert.Equal(expectedHeight, frame.PixelHeight);
    }

    private static byte[] CreatePreviewPng()
    {
        const int width = 8;
        const int height = 8;
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        var bitmap = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            pixels,
            width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void ClickInlineHandwritingCard(Border card)
    {
        card.RaiseEvent(new MouseButtonEventArgs(
            Mouse.PrimaryDevice,
            Environment.TickCount,
            MouseButton.Left)
        {
            RoutedEvent = Mouse.PreviewMouseDownEvent,
            Source = card,
        });
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in FindVisualChildren<T>(child))
            {
                yield return nested;
            }
        }
    }

    private sealed record TwoCardSeed(
        LocalNoteStore Store,
        LocalNoteDocument Note,
        LocalNoteMaterial FirstPreview,
        LocalNoteMaterial SecondPreview);

    private sealed record SingleCardSeed(
        LocalNoteStore Store,
        LocalNoteDocument Note,
        LocalNoteMaterial Preview);

    private async Task<SingleCardSeed> SeedOneHandwritingCardAsync(
        string title,
        int authoredWidth,
        int authoredHeight,
        int markerWidth,
        int markerHeight,
        LocalInkStroke? stroke = null)
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync(title);
        var seeded = await store.SaveAsync(
            note.NoteId,
            title,
            "开头正文\n\n结尾正文");
        var ink = LocalInkDocumentCodec.Serialize(
            new LocalInkDocument(
                1,
                authoredWidth,
                authoredHeight,
                [
                    stroke ?? new LocalInkStroke(
                        Guid.NewGuid(),
                        [
                            new LocalInkPoint(30, 30, 0.6),
                            new LocalInkPoint(150, 100, 0.5),
                        ]),
                ]));
        var added = await store.AddHandwritingAsync(
            note.NoteId,
            new MemoryStream(CreatePreviewPng()),
            ink,
            "尺寸卡",
            authoredWidth,
            authoredHeight,
            expectedCurrentVersionId: seeded.CurrentVersionId,
            insertMarkerAtIndex: "开头正文".Length,
            markerWidth: authoredWidth,
            markerHeight: authoredHeight);
        if (markerWidth != authoredWidth || markerHeight != authoredHeight)
        {
            var addedPreview = added.Materials.Single(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting);
            added = await store.SaveAsync(
                note.NoteId,
                added.Title,
                NativeNoteDocumentLayout.SetMarkerSize(
                    added.Markdown,
                    addedPreview.MaterialId,
                    markerWidth,
                    markerHeight));
        }

        var preview = added.Materials.Single(material =>
            material.Kind == LocalNoteMaterialKind.Handwriting);
        return new SingleCardSeed(store, added, preview);
    }

    private static async Task WaitForNoticeAsync(
        NativeNotesWindow window,
        string fragment)
    {
        var notice = Assert.IsType<TextBlock>(window.FindName("EditorNoticeText"));
        await WaitUntilAsync(
            () => Task.FromResult(
                notice.Text.Contains(fragment, StringComparison.Ordinal)),
            $"窗口提示包含“{fragment}”");
    }

    private static async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new InvalidOperationException($"等待{description}超时。");
    }

    private static class RealPointer
    {
        private const uint LeftDown = 0x0002;
        private const uint LeftUp = 0x0004;

        public static void MoveTo(System.Windows.Point point)
        {
            if (!SetCursorPos(
                    (int)Math.Round(point.X),
                    (int)Math.Round(point.Y)))
            {
                throw new InvalidOperationException(
                    "SetCursorPos 失败；当前 Windows runner 不能注入真实指针。");
            }
        }

        public static void Down() => mouse_event(
            LeftDown,
            0,
            0,
            0,
            UIntPtr.Zero);

        public static void Up() => mouse_event(
            LeftUp,
            0,
            0,
            0,
            UIntPtr.Zero);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern void mouse_event(
            uint flags,
            uint dx,
            uint dy,
            uint data,
            UIntPtr extraInfo);
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);

}
