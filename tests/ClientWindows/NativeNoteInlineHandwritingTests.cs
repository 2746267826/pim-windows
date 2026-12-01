using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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

}
