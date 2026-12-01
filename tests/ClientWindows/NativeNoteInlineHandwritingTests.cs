using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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

            Assert.Equal(400, editor.Editor.Width);
            Assert.Equal(280, editor.Editor.Height);
            Assert.Equal(
                originalStroke.Points.Select(point => (point.X, point.Y)),
                editor.Editor.Strokes.Single().Points.Select(point => (point.X, point.Y)));

            var capture = editor.TryCapture();
            Assert.NotNull(capture);
            Assert.Equal(400, capture.Width);
            Assert.Equal(280, capture.Height);
            var captured = LocalInkDocumentCodec.Parse(capture.VectorJson);
            Assert.Equal(400, captured.Width);
            Assert.Equal(280, captured.Height);

            Assert.True(editor.Editor.Undo());
            Assert.Equal(320, editor.Editor.Width);
            Assert.Equal(240, editor.Editor.Height);
            Assert.True(editor.Editor.Redo());
            Assert.Equal(400, editor.Editor.Width);
            Assert.Equal(280, editor.Editor.Height);

            StartDrag(editor.ResizeHandle);
            Drag(editor.ResizeHandle, 300, 300);
            CompleteDrag(editor.ResizeHandle, 300, 300, canceled: true);
            Assert.Equal(400, editor.Editor.Width);
            Assert.Equal(280, editor.Editor.Height);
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
            Assert.Equal(NativeNoteBlockLayout.DefaultWidth, editor.Editor.Width);
            Assert.Equal(NativeNoteBlockLayout.DefaultHeight, editor.Editor.Height);
            var children = window.DocumentFlowChildrenForTest().ToList();
            var firstIndex = children.IndexOf(firstEditor);
            Assert.True(firstIndex >= 0);
            Assert.Equal(firstIndex + 1, children.IndexOf(host));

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

}
