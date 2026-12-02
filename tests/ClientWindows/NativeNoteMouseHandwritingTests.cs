using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Button = System.Windows.Controls.Button;
using Point = System.Windows.Point;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteMouseHandwritingTests(WpfApplicationFixture wpf) : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-d08-mouse-handwriting-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FormalBodyCardMouseStrokeEraserUndoAndReopenReadBack()
    {
        await wpf.RunAsync(async () =>
        {
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D08 鼠标手写");
            note = await store.SaveAsync(note.NoteId, note.Title, "开头正文\n\n结尾正文");
            var appServices = typeof(App).GetProperty(
                nameof(App.Services),
                BindingFlags.Public | BindingFlags.Static)!;
            var previousServices = (IServiceProvider?)appServices.GetValue(null);
            ServiceProvider? services = null;
            NativeNotesWindow window = null!;
            var originalStrokeId = Guid.Empty;
            IReadOnlyList<(double X, double Y)> originalPoints = [];
            try
            {
                services = BuildServices(
                    store,
                    new WindowsRecordingService(store),
                    new CloudNoteMaterialService(new ApiClient(), store, () => null));
                appServices.SetValue(null, services);
                window = new NativeNotesWindow
                {
                    Width = 1_000,
                    Height = 820,
                    Left = 20,
                    Top = 20,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                };
                window.Show();
                window.Activate();
                Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                window.UpdateLayout();

                var addButton = Assert.IsType<Button>(
                    window.FindName("AddHandwritingButton"));
                addButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var editor = await WaitForInlineEditorAsync(window);
                window.UpdateLayout();
                var canvas = editor.Canvas;
                Assert.True(canvas.IsVisible);
                Assert.True(canvas.ActualWidth >= 600);
                Assert.True(canvas.ActualHeight >= 300);

                await DrawWithRealPointerAsync(
                    window,
                    canvas,
                    new Point(80, 160),
                    new Point(170, 160),
                    new Point(260, 160),
                    new Point(350, 160));
                Assert.Equal(1, editor.Editor.Strokes.Count);
                Assert.Equal(1, canvas.Strokes.Count);
                var original = Assert.Single(editor.Editor.Strokes);
                originalStrokeId = original.Id;
                originalPoints = original.Points
                    .Select(point => (point.X, point.Y))
                    .ToArray();

                var eraserButton = FindButton(editor, "橡皮");
                Assert.True(
                    eraserButton is not null,
                    "正式正文卡片缺少橡皮入口，无法完成 D08 鼠标擦除。");
                eraserButton!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(InkCanvasEditingMode.None, canvas.EditingMode);

                await EraseWithRealPointerAsync(
                    window,
                    canvas,
                    new Point(215, 100),
                    new Point(215, 220));
                Assert.Equal(2, editor.Editor.Strokes.Count);
                Assert.Equal(2, canvas.Strokes.Count);

                var undoButton = Assert.IsType<Button>(FindButton(editor, "撤销"));
                undoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1, editor.Editor.Strokes.Count);
                Assert.Equal(1, canvas.Strokes.Count);
                Assert.Equal(originalStrokeId, Assert.Single(editor.Editor.Strokes).Id);
                Assert.Equal(
                    originalPoints,
                    editor.Editor.Strokes.Single().Points
                        .Select(point => (point.X, point.Y))
                        .ToArray());

                var beforeSave = await store.LoadAsync(note.NoteId);
                var saveButton = Assert.IsType<Button>(FindButton(editor, "保存手写"));
                saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var saved = await WaitForVersionChangeAsync(
                    store,
                    note.NoteId,
                    beforeSave.CurrentVersionId);
                Assert.NotEqual(beforeSave.CurrentVersionId, saved.CurrentVersionId);
            }
            finally
            {
                if (window is not null)
                {
                    ForceClose(window);
                }

                appServices.SetValue(null, previousServices);
                if (services is not null)
                {
                    await services.DisposeAsync();
                }
            }

            var reopenedStore = new LocalNoteStore(store.Root);
            var reopenedNote = await reopenedStore.LoadAsync(note.NoteId);
            var source = Assert.Single(reopenedNote.Materials.Where(material =>
                material.Kind == LocalNoteMaterialKind.HandwritingSource));
            var sourceText = await File.ReadAllTextAsync(
                Path.Combine(reopenedStore.Root, source.RelativePath),
                new UTF8Encoding(false, true));
            var parsed = LocalInkDocumentCodec.Parse(sourceText);
            var parsedStroke = Assert.Single(parsed.Strokes);
            Assert.Equal(originalStrokeId, parsedStroke.Id);
            Assert.Equal(
                originalPoints,
                parsedStroke.Points.Select(point => (point.X, point.Y)).ToArray());

            services = BuildServices(
                reopenedStore,
                new WindowsRecordingService(reopenedStore),
                new CloudNoteMaterialService(
                    new ApiClient(),
                    reopenedStore,
                    () => null));
            appServices.SetValue(null, services);
            var reopenedWindow = new NativeNotesWindow()
            {
                Width = 1_000,
                Height = 820,
                Left = 20,
                Top = 20,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            try
            {
                reopenedWindow.Show();
                reopenedWindow.Activate();
                Assert.True(await reopenedWindow.OpenNoteForTestAsync(note.NoteId));
                reopenedWindow.UpdateLayout();

                var editButton = await WaitForButtonAsync(
                    reopenedWindow,
                    "在正文中编辑笔迹");
                editButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var reopenedEditor = await WaitForInlineEditorAsync(reopenedWindow);
                reopenedWindow.UpdateLayout();
                var reopenedStroke = Assert.Single(reopenedEditor.Editor.Strokes);
                Assert.Equal(originalStrokeId, reopenedStroke.Id);
                Assert.Equal(
                    originalPoints,
                    reopenedStroke.Points.Select(point => (point.X, point.Y)).ToArray());
                Assert.Equal(1, reopenedEditor.Canvas.Strokes.Count);
            }
            finally
            {
                ForceClose(reopenedWindow);
                appServices.SetValue(null, previousServices);
                if (services is not null)
                {
                    await services.DisposeAsync();
                }
            }
        });
    }

    [Fact]
    public async Task OffCanvasEraserDragUsesActualTrajectoryAndPreservesEdgeStroke()
    {
        await wpf.RunAsync(async () =>
        {
            var store = new LocalNoteStore(Path.Combine(_root, "notes"));
            var note = await store.CreateAsync("D08 越界橡皮");
            note = await store.SaveAsync(note.NoteId, note.Title, "开头正文\n\n结尾正文");
            var appServices = typeof(App).GetProperty(
                nameof(App.Services),
                BindingFlags.Public | BindingFlags.Static)!;
            var previousServices = (IServiceProvider?)appServices.GetValue(null);
            ServiceProvider? services = null;
            NativeNotesWindow window = null!;
            InkStrokeSnapshot edgeSnapshot = null!;
            InkStrokeSnapshot diagonalSnapshot = null!;
            var edgeId = Guid.Empty;
            var diagonalId = Guid.Empty;
            try
            {
                services = BuildServices(
                    store,
                    new WindowsRecordingService(store),
                    new CloudNoteMaterialService(new ApiClient(), store, () => null));
                appServices.SetValue(null, services);
                window = new NativeNotesWindow
                {
                    Width = 1_000,
                    Height = 820,
                    Left = 20,
                    Top = 20,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                };
                window.Show();
                window.Activate();
                Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                window.UpdateLayout();

                var addButton = Assert.IsType<Button>(
                    window.FindName("AddHandwritingButton"));
                addButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var editor = await WaitForInlineEditorAsync(window);
                window.UpdateLayout();
                var canvas = editor.Canvas;
                Assert.True(canvas.ActualWidth >= 600);
                Assert.True(canvas.ActualHeight >= 300);

                await DrawWithRealPointerAsync(
                    window,
                    canvas,
                    new Point(180, 315),
                    new Point(310, 315),
                    new Point(440, 315));
                await DrawWithRealPointerAsync(
                    window,
                    canvas,
                    new Point(500, 250),
                    new Point(550, 280),
                    new Point(600, 310));
                Assert.Equal(2, editor.Editor.Strokes.Count);
                Assert.Equal(2, canvas.Strokes.Count);
                var edge = editor.Editor.Strokes[0];
                var diagonal = editor.Editor.Strokes[1];
                edgeId = edge.Id;
                diagonalId = diagonal.Id;
                edgeSnapshot = Snapshot(edge);
                diagonalSnapshot = Snapshot(diagonal);

                var eraserButton = Assert.IsType<Button>(FindButton(editor, "橡皮"));
                eraserButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(InkCanvasEditingMode.None, canvas.EditingMode);

                await EraseWithRealPointerAsync(
                    window,
                    canvas,
                    new Point(40, 280),
                    new Point(40, 380),
                    new Point(540, 380));
                Assert.Equal(2, editor.Editor.Strokes.Count);
                Assert.Equal(2, canvas.Strokes.Count);
                AssertStrokePreserved(
                    edgeSnapshot,
                    editor.Editor.Strokes.Single(stroke => stroke.Id == edgeId));
                AssertStrokePreserved(
                    diagonalSnapshot,
                    editor.Editor.Strokes.Single(stroke => stroke.Id == diagonalId));

                await EraseWithRealPointerAsync(
                    window,
                    canvas,
                    new Point(450, 200),
                    new Point(680, 380),
                    new Point(100, 380),
                    new Point(100, 280));
                Assert.Equal(1, editor.Editor.Strokes.Count);
                Assert.Equal(1, canvas.Strokes.Count);
                AssertStrokePreserved(
                    edgeSnapshot,
                    Assert.Single(editor.Editor.Strokes));
                Assert.DoesNotContain(
                    editor.Editor.Strokes,
                    stroke => stroke.Id == diagonalId);

                var undoButton = Assert.IsType<Button>(FindButton(editor, "撤销"));
                undoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(2, editor.Editor.Strokes.Count);
                Assert.Equal(2, canvas.Strokes.Count);
                AssertStrokePreserved(
                    edgeSnapshot,
                    editor.Editor.Strokes.Single(stroke => stroke.Id == edgeId));
                AssertStrokePreserved(
                    diagonalSnapshot,
                    editor.Editor.Strokes.Single(stroke => stroke.Id == diagonalId));

                var beforeSave = await store.LoadAsync(note.NoteId);
                var saveButton = Assert.IsType<Button>(FindButton(editor, "保存手写"));
                saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var saved = await WaitForVersionChangeAsync(
                    store,
                    note.NoteId,
                    beforeSave.CurrentVersionId);
                Assert.NotEqual(beforeSave.CurrentVersionId, saved.CurrentVersionId);
            }
            finally
            {
                if (window is not null)
                {
                    ForceClose(window);
                }

                appServices.SetValue(null, previousServices);
                if (services is not null)
                {
                    await services.DisposeAsync();
                }
            }

            var reopenedStore = new LocalNoteStore(store.Root);
            var reopenedNote = await reopenedStore.LoadAsync(note.NoteId);
            var source = Assert.Single(reopenedNote.Materials.Where(material =>
                material.Kind == LocalNoteMaterialKind.HandwritingSource));
            var sourceText = await File.ReadAllTextAsync(
                Path.Combine(reopenedStore.Root, source.RelativePath),
                new UTF8Encoding(false, true));
            var parsed = LocalInkDocumentCodec.Parse(sourceText);
            Assert.Equal(2, parsed.Strokes.Count);
            AssertStrokePreserved(
                edgeSnapshot,
                parsed.Strokes.Single(stroke => stroke.Id == edgeId));
            AssertStrokePreserved(
                diagonalSnapshot,
                parsed.Strokes.Single(stroke => stroke.Id == diagonalId));

            services = BuildServices(
                reopenedStore,
                new WindowsRecordingService(reopenedStore),
                new CloudNoteMaterialService(
                    new ApiClient(),
                    reopenedStore,
                    () => null));
            appServices.SetValue(null, services);
            var reopenedWindow = new NativeNotesWindow
            {
                Width = 1_000,
                Height = 820,
                Left = 20,
                Top = 20,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            try
            {
                reopenedWindow.Show();
                reopenedWindow.Activate();
                Assert.True(await reopenedWindow.OpenNoteForTestAsync(note.NoteId));
                reopenedWindow.UpdateLayout();
                var editButton = await WaitForButtonAsync(
                    reopenedWindow,
                    "在正文中编辑笔迹");
                editButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var reopenedEditor = await WaitForInlineEditorAsync(reopenedWindow);
                reopenedWindow.UpdateLayout();
                Assert.Equal(2, reopenedEditor.Editor.Strokes.Count);
                AssertStrokePreserved(
                    edgeSnapshot,
                    reopenedEditor.Editor.Strokes.Single(stroke => stroke.Id == edgeId));
                AssertStrokePreserved(
                    diagonalSnapshot,
                    reopenedEditor.Editor.Strokes.Single(stroke => stroke.Id == diagonalId));
                Assert.Equal(2, reopenedEditor.Canvas.Strokes.Count);
            }
            finally
            {
                ForceClose(reopenedWindow);
                appServices.SetValue(null, previousServices);
                if (services is not null)
                {
                    await services.DisposeAsync();
                }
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

    private static async Task<InlineHandwritingEditor> WaitForInlineEditorAsync(
        NativeNotesWindow window)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            window.UpdateLayout();
            var editor = FindVisualChildren<InlineHandwritingEditor>(window)
                .FirstOrDefault();
            if (editor is not null
                && editor.Canvas.IsVisible
                && editor.Canvas.ActualWidth >= 600)
            {
                return editor;
            }

            await Task.Delay(25);
        }

        throw new InvalidOperationException("等待正文内手写编辑器超时。");
    }

    private static async Task<Button> WaitForButtonAsync(
        DependencyObject root,
        string content)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (root is FrameworkElement element)
            {
                element.UpdateLayout();
            }

            var button = FindButton(root, content);
            if (button is not null)
            {
                return button;
            }

            await Task.Delay(25);
        }

        throw new InvalidOperationException($"等待按钮“{content}”超时。");
    }

    private static Button? FindButton(DependencyObject root, string content)
        => FindVisualChildren<Button>(root)
            .FirstOrDefault(button => Equals(button.Content, content));

    private static InkStrokeSnapshot Snapshot(LocalInkStroke stroke)
        => new(
            stroke.Id,
            stroke.Points
                .Select(point => (point.X, point.Y, point.Pressure))
                .ToArray(),
            stroke.Color,
            stroke.Width);

    private static void AssertStrokePreserved(
        InkStrokeSnapshot expected,
        LocalInkStroke actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.True(
            expected.Points.SequenceEqual(
                actual.Points.Select(point => (point.X, point.Y, point.Pressure))),
            "笔迹采样顺序、坐标或压力不一致。");
        Assert.Equal(expected.Color, actual.Color);
        Assert.Equal(expected.Width, actual.Width);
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

    private static async Task DrawWithRealPointerAsync(
        Window window,
        InkCanvas canvas,
        params Point[] points)
    {
        await MoveAndPressAsync(window, canvas, points);
        RealPointer.Up();
        await Task.Delay(250);
    }

    private static async Task EraseWithRealPointerAsync(
        Window window,
        InkCanvas canvas,
        params Point[] points)
    {
        await MoveAndPressAsync(window, canvas, points);
        RealPointer.Up();
        await Task.Delay(250);
    }

    private static async Task MoveAndPressAsync(
        Window window,
        InkCanvas canvas,
        Point[] points)
    {
        SetForegroundWindow(new WindowInteropHelper(window).Handle);
        canvas.BringIntoView();
        window.UpdateLayout();
        await Task.Delay(100);

        RealPointer.MoveTo(canvas.PointToScreen(points[0]));
        await Task.Delay(100);
        RealPointer.Down();
        await Task.Delay(100);
        foreach (var point in points.Skip(1))
        {
            RealPointer.MoveTo(canvas.PointToScreen(point));
            await Task.Delay(100);
        }
    }

    private static async Task<LocalNoteDocument> WaitForVersionChangeAsync(
        LocalNoteStore store,
        Guid noteId,
        Guid previousVersionId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var note = await store.LoadAsync(noteId);
            if (note.CurrentVersionId != previousVersionId)
            {
                return note;
            }

            await Task.Delay(25);
        }

        throw new InvalidOperationException("等待正文手写保存为新的固定版本超时。");
    }

    private static void ForceClose(NativeNotesWindow window)
    {
        typeof(NativeNotesWindow)
            .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, true);
        window.Close();
    }

    private static ServiceProvider BuildServices(
        LocalNoteStore store,
        WindowsRecordingService recording,
        CloudNoteMaterialService cloud)
        => new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(new ApiClient(() => new ThrowingHandler()))
            .BuildServiceProvider();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);

    private sealed record InkStrokeSnapshot(
        Guid Id,
        (double X, double Y, double Pressure)[] Points,
        string Color,
        double Width);

    private static class RealPointer
    {
        private const uint LeftDown = 0x0002;
        private const uint LeftUp = 0x0004;

        public static void MoveTo(Point point)
        {
            if (!SetCursorPos(
                    (int)Math.Round(point.X),
                    (int)Math.Round(point.Y)))
            {
                throw new InvalidOperationException(
                    "SetCursorPos 失败；当前 Windows runner 不能注入鼠标指针。");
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

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("本用例不访问网络。");
    }
}
