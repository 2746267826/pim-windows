using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using Point = System.Windows.Point;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteListWindowTests(WpfApplicationFixture wpf) : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-note-list-window-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SortSwitchKeepsBothTimestampsAndReordersTheSameNotes()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var first = await store.CreateAsync("甲-先创建后编辑");
        first = await store.SaveAsync(first.NoteId, first.Title, "甲的正文");
        await Task.Delay(30);
        var second = await store.CreateAsync("乙-后创建未再编辑");
        second = await store.SaveAsync(second.NoteId, second.Title, "乙的正文");
        await Task.Delay(30);
        first = await store.SaveAsync(first.NoteId, first.Title, "甲的正文（后编辑）");

        await using var provider = Services(store);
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
                    Assert.True(await window.OpenNoteForTestAsync(first.NoteId));

                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var byUpdated = Rows(list);
                    Assert.Equal(2, byUpdated.Count);
                    Assert.Equal(first.NoteId, byUpdated[0].Note.NoteId);
                    Assert.Equal(second.NoteId, byUpdated[1].Note.NoteId);

                    var before = byUpdated.ToDictionary(
                        row => row.Note.NoteId,
                        row => (row.CreatedText, row.UpdatedText));
                    Assert.All(before.Values, value =>
                    {
                        Assert.Contains("创建 ", value.CreatedText, StringComparison.Ordinal);
                        Assert.Contains("最后编辑 ", value.UpdatedText, StringComparison.Ordinal);
                    });
                    Assert.NotEqual(
                        before[first.NoteId].CreatedText,
                        before[first.NoteId].UpdatedText);

                    var sort = Assert.IsType<ComboBox>(window.FindName("NotesSortBox"));
                    sort.SelectedIndex = 1;
                    await WaitForSortAsync(window);

                    var byCreated = Rows(list);
                    Assert.Equal(second.NoteId, byCreated[0].Note.NoteId);
                    Assert.Equal(first.NoteId, byCreated[1].Note.NoteId);
                    Assert.All(byCreated, row =>
                    {
                        var expected = before[row.Note.NoteId];
                        Assert.Equal(expected.CreatedText, row.CreatedText);
                        Assert.Equal(expected.UpdatedText, row.UpdatedText);
                    });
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
    public async Task UnreadableNoteKeepsReadableRowsAndRetriesInPlace()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var broken = await store.CreateAsync("损坏笔记");
        broken = await store.SaveAsync(broken.NoteId, broken.Title, "损坏笔记的正文");
        var readable = await store.CreateAsync("可读笔记");
        readable = await store.SaveAsync(readable.NoteId, readable.Title, "可读笔记的正文");
        for (var index = 1; index <= 12; index++)
        {
            var filler = await store.CreateAsync($"填充笔记 {index:D2}");
            await store.SaveAsync(filler.NoteId, filler.Title, $"填充正文 {index}");
        }

        var brokenPath = Path.Combine(
            store.Root,
            "notes",
            broken.NoteId.ToString("N"),
            "note.json");
        var original = File.ReadAllText(brokenPath);

        await using var provider = Services(store);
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
                    Assert.True(await window.OpenNoteForTestAsync(readable.NoteId));

                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    Assert.Equal(14, Rows(list).Count);
                    var listScroll = FindVisualChild<ScrollViewer>(list)
                        ?? throw new Xunit.Sdk.XunitException("笔记列表缺少滚动容器。");
                    listScroll.ScrollToEnd();
                    var visibleBefore = await WaitForVisibleRowsAsync(
                        window,
                        list,
                        listScroll);
                    var scrollBefore = listScroll.VerticalOffset;
                    Assert.True(scrollBefore > 0, "需要可滚动的笔记列表以验证浏览位置保留。");
                    Assert.NotEmpty(visibleBefore);

                    File.WriteAllText(brokenPath, "{ 这不是有效的笔记 JSON");
                    try
                    {
                        await window.RetryNoteReadAsync(broken.NoteId);
                    }
                    finally
                    {
                        File.WriteAllText(brokenPath, original);
                    }

                    var failedRows = Rows(list);
                    Assert.Equal(14, failedRows.Count);
                    var failedRow = Assert.Single(
                        failedRows,
                        row => row.Note.NoteId == broken.NoteId);
                    Assert.True(failedRow.Presentation.IsReadFailure);
                    Assert.Contains("本机读取失败", failedRow.ReadErrorText, StringComparison.Ordinal);
                    Assert.Equal(Visibility.Visible, failedRow.ReadRetryVisibility);
                    var statePanel = Assert.IsType<Border>(window.FindName("NotesListStatePanel"));
                    Assert.Equal(Visibility.Visible, statePanel.Visibility);
                    var stateText = Assert.IsType<TextBlock>(
                        window.FindName("NotesListStateText"));
                    Assert.Contains("读取失败", stateText.Text, StringComparison.Ordinal);
                    Assert.Single(Rows(list), row => row.Note.NoteId == readable.NoteId);
                    var visibleAfterFailure = await WaitForVisibleRowsAsync(
                        window,
                        list,
                        listScroll);
                    Assert.True(
                        visibleAfterFailure.Overlaps(visibleBefore),
                        "读取失败后原可见笔记不在浏览位置内。");

                    var retryButton = FindRowRetryButton(list, failedRow);
                    Assert.NotNull(retryButton);
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    retryButton.RaiseEvent(
                        new RoutedEventArgs(
                            System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    for (var attempt = 0; attempt < 80; attempt++)
                    {
                        await window.Dispatcher.InvokeAsync(
                            () => { },
                            DispatcherPriority.ApplicationIdle);
                        var current = Rows(list).FirstOrDefault(
                            row => row.Note.NoteId == broken.NoteId);
                        if (current is not null && !current.Presentation.IsReadFailure)
                        {
                            break;
                        }

                        await Task.Delay(50);
                    }

                    var recovered = Rows(list);
                    Assert.Equal(14, recovered.Count);
                    var recoveredRow = Assert.Single(
                        recovered,
                        row => row.Note.NoteId == broken.NoteId);
                    Assert.False(recoveredRow.Presentation.IsReadFailure);
                    Assert.Equal("损坏笔记", recoveredRow.Note.Title);
                    Assert.Equal(broken.CurrentVersionId, recoveredRow.Note.CurrentVersionId);
                    Assert.Equal(Visibility.Collapsed, recoveredRow.ReadRetryVisibility);
                    Assert.Contains("创建 ", recoveredRow.CreatedText, StringComparison.Ordinal);
                    Assert.Contains("最后编辑 ", recoveredRow.UpdatedText, StringComparison.Ordinal);
                    Assert.Equal(
                        Visibility.Collapsed,
                        statePanel.Visibility);
                    var visibleAfterRecovery = await WaitForVisibleRowsAsync(
                        window,
                        list,
                        listScroll);
                    Assert.True(
                        visibleAfterRecovery.Overlaps(visibleBefore),
                        "恢复后原可见笔记不在浏览位置内。");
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
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ServiceProvider Services(LocalNoteStore store)
    {
        var api = new ApiClient(() => new ThrowingHandler());
        var recording = new WindowsRecordingService(
            store,
            new NoopCaptureFactory(),
            Path.Combine(_root, "recordings"));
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

    private static List<NativeNoteListRow> Rows(ListBox list)
        => list.Items.Cast<NativeNoteListRow>().ToList();

    private static async Task WaitForSortAsync(Window window)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            var list = (ListBox)window.FindName("NotesList");
            var rows = Rows(list);
            if (rows.Count > 1 && rows[0].Note.Title.StartsWith("乙", StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException("切换排序后列表未在预期时间内按创建时间重排。");
    }

    private static void Close(Window window)
    {
        typeof(NativeNotesWindow)
            .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, true);
        window.Close();
    }

    private static Button? FindRowRetryButton(ListBox list, NativeNoteListRow row)
    {
        list.ScrollIntoView(row);
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromItem(row) is not DependencyObject container)
        {
            return null;
        }

        return FindVisualChildren<Button>(container)
            .FirstOrDefault(button =>
                string.Equals(button.Content as string, "重试读取", StringComparison.Ordinal));
    }

    private static HashSet<Guid> VisibleRowTitles(ListBox list, ScrollViewer scrollViewer)
    {
        var visible = new HashSet<Guid>();
        for (var index = 0; index < list.Items.Count; index++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(index)
                    is not FrameworkElement container
                || container.ActualHeight <= 0)
            {
                continue;
            }

            var top = container.TranslatePoint(new Point(0, 0), scrollViewer).Y;
            if (top + container.ActualHeight <= 0 || top >= scrollViewer.ViewportHeight)
            {
                continue;
            }

            visible.Add(((NativeNoteListRow)list.Items[index]).Note.NoteId);
        }

        return visible;
    }

    private static async Task<HashSet<Guid>> WaitForVisibleRowsAsync(
        Window window,
        ListBox list,
        ScrollViewer scrollViewer)
    {
        var visible = new HashSet<Guid>();
        for (var attempt = 0; attempt < 40; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            list.UpdateLayout();
            visible = VisibleRowTitles(list, scrollViewer);
            if (visible.Count > 0)
            {
                return visible;
            }

            await Task.Delay(50);
        }

        return visible;
    }

    private static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
        => FindVisualChildren<T>(parent).FirstOrDefault();

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent)
        where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, index);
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

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("本用例不访问网络。");
    }

    private sealed class NoopCaptureFactory : IAudioCaptureBackendFactory
    {
        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
            => new NoopCapture();
    }

    private sealed class NoopCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable;

        public void Start()
        {
        }

        public void Stop()
        {
        }

        public void Dispose()
        {
        }
    }
}
