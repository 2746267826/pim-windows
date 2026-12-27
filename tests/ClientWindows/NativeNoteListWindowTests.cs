using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.App.Services;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using Point = System.Windows.Point;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteListWindowTests(WpfApplicationFixture wpf) : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-note-list-window-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task InitialLibraryLoadFailureRetriesInPlaceAndThenShowsTheEmptyLibrary()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "library"));
        var notesPath = Path.Combine(store.Root, "notes");
        Directory.CreateDirectory(store.Root);
        File.WriteAllText(notesPath, "本轮以普通文件占用笔记目录");
        var diskError = await Assert.ThrowsAnyAsync<IOException>(() => store.ListWithFailuresAsync(
            null,
            LocalNoteSort.UpdatedAtDescending));
        var storeGate = GetStoreGate(store);
        await storeGate.WaitAsync();
        var gateHeld = true;

        await using var provider = Services(store);
        var previous = SwapServices(provider);
        var previousLogDir = Logger.LogDir;
        var logDir = Path.Combine(_root, "logs");
        try
        {
            Logger.LogDir = logDir;
            Logger.Initialize();
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    var progress = Assert.IsType<System.Windows.Controls.ProgressBar>(window.FindName("NotesLoadingBar"));
                    var title = Assert.IsType<TextBlock>(window.FindName("NotesStateTitleText"));
                    var detail = Assert.IsType<TextBlock>(window.FindName("NotesStateDetailText"));
                    var create = Assert.IsType<Button>(window.FindName("NotesStateCreateButton"));
                    var retry = Assert.IsType<Button>(window.FindName("NotesStateRetryButton"));
                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var record = Assert.IsType<Button>(window.FindName("RecordButton"));
                    var filter = Assert.IsType<TextBox>(window.FindName("SearchBox"));
                    var clear = Assert.IsType<Button>(window.FindName("NotesStateClearSearchButton"));
                    var library = Assert.IsType<Border>(window.FindName("NoteLibraryPanel"));
                    var toggle = Assert.IsType<Button>(window.FindName("LibraryToggleButton"));
                    window.UpdateLayout();
                    if (!library.IsVisible)
                    {
                        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }

                    await WaitForLibraryAsync(window, () => progress.IsVisible, "首读的加载占位",
                        () => $"library={library.Visibility}, progress={progress.Visibility}, title={title.Text}");
                    Assert.Contains("正在读取", title.Text, StringComparison.Ordinal);
                    Assert.Empty(detail.Text);
                    Assert.False(create.IsVisible);
                    Assert.False(retry.IsVisible);
                    Assert.Empty(list.Items);

                    storeGate.Release();
                    gateHeld = false;
                    await WaitForLibraryAsync(window, () => retry.IsVisible, "首读失败的原位重试入口");
                    Assert.False(progress.IsVisible);
                    Assert.False(create.IsVisible);
                    Assert.True(retry.IsEnabled);
                    Assert.Contains(CloudNoteErrorMessage.Describe(diskError), detail.Text, StringComparison.Ordinal);
                    Assert.Empty(list.Items);
                    var errorDetails = Assert.IsType<Expander>(window.FindName("NotesStateErrorDetails"));
                    var errorText = Assert.IsType<TextBox>(window.FindName("NotesStateErrorDetailsText"));
                    Assert.True(errorDetails.IsVisible);
                    Assert.False(errorDetails.IsExpanded);
                    Assert.False(errorText.IsVisible);
                    errorDetails.IsExpanded = true;
                    await WaitForLibraryAsync(window, () => errorText.IsVisible, "展开本机读取失败详情");
                    Assert.Contains(diskError.Message, errorText.Text, StringComparison.Ordinal);
                    Assert.Contains("第 1 次读取失败", errorText.Text, StringComparison.Ordinal);

                    File.Delete(notesPath);
                    retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForLibraryAsync(window, () => create.IsVisible && !retry.IsVisible,
                        "重试后的空库入口");
                    Assert.Equal("还没有笔记", title.Text);
                    Assert.Empty(detail.Text);
                    Assert.False(progress.IsVisible);
                    Assert.False(errorDetails.IsVisible);
                    Assert.Empty(list.Items);
                    Assert.Empty(await store.ListAsync());
                    var (historyPanel, historyDetails, historyText, historyIntro) =
                        RequireHistoryErrorDetails(window);
                    Assert.True(historyPanel.IsVisible);
                    Assert.False(historyDetails.IsExpanded);
                    Assert.Contains("此前的读取失败记录", historyIntro.Text, StringComparison.Ordinal);
                    historyDetails.IsExpanded = true;
                    await WaitForLibraryAsync(
                        window,
                        () => historyText.IsVisible && historyIntro.IsVisible,
                        "展开空库前的历史错误详情");
                    Assert.Contains("第 1 次读取失败", historyText.Text, StringComparison.Ordinal);
                    Assert.Contains("读取本机笔记库失败", historyText.Text, StringComparison.Ordinal);
                    historyDetails.IsExpanded = false;

                    create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForLibraryAsync(window, () => list.Items.Count == 1 && record.IsEnabled,
                        "从空状态新建实际笔记");
                    var note = Assert.Single(await store.ListAsync());
                    Assert.False(provider.GetRequiredService<WindowsRecordingService>().IsRecording);

                    if (!list.IsVisible)
                    {
                        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    filter.Text = "不会与新建笔记重合";
                    await WaitForLibraryAsync(window, () => clear.IsVisible, "无匹配搜索状态");
                    Assert.Equal("没有找到匹配的笔记", title.Text);
                    Assert.Equal("不会与新建笔记重合", filter.Text);
                    clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForLibraryAsync(window, () => list.IsVisible && list.Items.Count == 1,
                        "清除筛选并恢复原选中项");
                    Assert.Equal(note.NoteId, Assert.IsType<NativeNoteListRow>(list.SelectedItem).Note.NoteId);
                }
                finally
                {
                    Close(window);
                }
            });

            Logger.Shutdown();
            var log = Assert.Single(Directory.GetFiles(logDir, "pim-daemon-*.jsonl"));
            var events = File.ReadAllLines(log);
            Assert.Single(events, line =>
            {
                using var entry = JsonDocument.Parse(line);
                var root = entry.RootElement;
                return (root.TryGetProperty("@mt", out var message) || root.TryGetProperty("@m", out message))
                    && message.GetString()!.Contains("读取本机笔记库失败", StringComparison.Ordinal);
            });
        }
        finally
        {
            if (gateHeld)
            {
                storeGate.Release();
            }
            Logger.Shutdown();
            Logger.LogDir = previousLogDir;
            SwapServices(previous);
        }
    }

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

    [Fact]
    public async Task LibraryRefreshFailureAndRetryKeepTheMiddleOfTheFilteredList()
    {
        const string query = "中段笔记";
        const int rowCount = 30;
        var firstCreatedAt = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = firstCreatedAt;
        var store = new LocalNoteStore(Path.Combine(_root, "notes"), clock: () => clock);
        var noteIds = new List<Guid>();
        for (var index = 0; index < rowCount; index++)
        {
            clock = firstCreatedAt.AddMinutes(index);
            var note = await store.CreateAsync($"{query} {index:D2}");
            noteIds.Add(note.NoteId);
        }

        clock = firstCreatedAt.AddMinutes(rowCount);
        await store.CreateAsync("搜索范围外的笔记");
        var expectedOrder = noteIds.AsEnumerable().Reverse().ToArray();
        var targetId = expectedOrder[rowCount / 2];
        var notesPath = Path.Combine(store.Root, "notes");
        var savedNotesPath = Path.Combine(store.Root, "notes-held-for-refresh-failure");

        await using var provider = Services(store);
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow { Width = 1200, Height = 760 };
                try
                {
                    window.Show();
                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var filter = Assert.IsType<TextBox>(window.FindName("SearchBox"));
                    var sort = Assert.IsType<ComboBox>(window.FindName("NotesSortBox"));
                    var failure = Assert.IsType<Border>(window.FindName("NotesInlineErrorPanel"));
                    var error = Assert.IsType<TextBlock>(window.FindName("NotesInlineErrorText"));
                    var refreshProgress = Assert.IsType<System.Windows.Controls.ProgressBar>(
                        window.FindName("NotesRefreshBar"));
                    var retry = Assert.IsType<Button>(window.FindName("NotesInlineRetryButton"));
                    var libraryToggle = Assert.IsType<Button>(window.FindName("LibraryToggleButton"));
                    var rootLayout = Assert.IsType<Grid>(window.FindName("RootLayoutGrid"));
                    var title = Assert.IsType<TextBox>(window.FindName("TitleBox"));
                    var narrow = NativeNoteLayoutState.GetMode(rootLayout.ActualWidth)
                        == NativeNoteLayoutMode.Narrow;
                    await WaitForLibraryAsync(window,
                        () => list.Items.Count == rowCount + 1 && title.Text == "搜索范围外的笔记"
                            && (!narrow || !list.IsVisible),
                        "打开本机笔记库");
                    await ShowLibraryAsync();
                    filter.Text = query;
                    await WaitForLibraryAsync(window, () => list.Items.Count == rowCount, "按输入筛选本机笔记");
                    var target = Assert.Single(Rows(list), row => row.Note.NoteId == targetId);
                    list.SelectedItem = target;
                    await WaitForLibraryAsync(window,
                        () => title.Text == target.Note.Title && (!narrow || !list.IsVisible),
                        "打开中段笔记");
                    await ShowLibraryAsync();

                    var scroll = FindVisualChild<ScrollViewer>(list)
                        ?? throw new Xunit.Sdk.XunitException("笔记列表缺少滚动容器。");
                    list.ScrollIntoView(target);
                    await WaitForLibraryAsync(window,
                        () => ViewportRows(list, scroll).Any(row => row.NoteId == targetId),
                        "目标进入列表视口");
                    var targetTop = ViewportRows(list, scroll).Single(row => row.NoteId == targetId).Top;
                    scroll.ScrollToVerticalOffset(scroll.VerticalOffset + targetTop - scroll.ViewportHeight * 0.45);
                    await WaitForLibraryAsync(window,
                        () => ViewportRows(list, scroll).Any(row => row.NoteId == targetId
                            && row.Top >= scroll.ViewportHeight * 0.35
                            && row.Top <= scroll.ViewportHeight * 0.55),
                        "目标位于视口中段");
                    Assert.True(scroll.VerticalOffset > 0);
                    Assert.Equal(expectedOrder, Rows(list).Select(row => row.Note.NoteId));
                    var before = ViewportRows(list, scroll);
                    var targetIndex = Array.FindIndex(before, row => row.NoteId == targetId);
                    Assert.InRange(targetIndex, 1, before.Length - 2);
                    var reference = new[] { before[0], before[targetIndex - 1], before[targetIndex], before[targetIndex + 1] }
                        .DistinctBy(row => row.NoteId)
                        .ToArray();
                    var viewportTop = scroll.TranslatePoint(new Point(), window).Y;
                    var inlineDetails = Assert.IsType<Expander>(
                        window.FindName("NotesInlineErrorDetails"));
                    var inlineDetailsText = Assert.IsType<TextBox>(
                        window.FindName("NotesInlineErrorDetailsText"));

                    Directory.Move(notesPath, savedNotesPath);
                    try
                    {
                        File.WriteAllText(notesPath, "阻止本轮读取目录");
                        var storageFailure = await Assert.ThrowsAnyAsync<IOException>(async () =>
                            await store.ListWithFailuresAsync(query, LocalNoteSort.CreatedAtDescending));
                        var stateText = Assert.IsType<TextBlock>(window.FindName("NotesListStateText"));
                        Assert.Equal(0, sort.SelectedIndex);
                        var gate = GetStoreGate(store);
                        await gate.WaitAsync();
                        try
                        {
                            sort.SelectedIndex = 1;
                            await WaitForLibraryAsync(window, () => refreshProgress.IsVisible, "刷新时保留已有列表");
                            Assert.Equal(expectedOrder, Rows(list).Select(row => row.Note.NoteId));
                            AssertLibraryPosition(window, list, scroll, reference, viewportTop, targetId);
                        }
                        finally
                        {
                            gate.Release();
                        }
                        await WaitForLibraryAsync(
                            window,
                            () => failure.IsVisible && retry.IsVisible
                                && !string.IsNullOrWhiteSpace(error.Text),
                            "读取失败后就地提示",
                            () => $"sort={sort.SelectedIndex}, loaded={window.IsLoaded}, listVisible={list.IsVisible}, "
                                + $"inline={failure.Visibility}/{retry.Visibility}, inlineText={error.Text}, listText={stateText.Text}, "
                                + $"storage={storageFailure.Message}");
                        Assert.Equal(Visibility.Visible, failure.Visibility);
                        Assert.Equal(Visibility.Visible, retry.Visibility);
                        Assert.True(retry.IsEnabled);
                        Assert.Equal($"更新失败：{CloudNoteErrorMessage.Describe(storageFailure)}", error.Text);
                        Assert.Equal(expectedOrder, Rows(list).Select(row => row.Note.NoteId));
                        AssertLibraryPosition(window, list, scroll, reference, viewportTop, targetId);

                        Assert.Equal(Visibility.Visible, inlineDetails.Visibility);
                        Assert.False(inlineDetails.IsExpanded);
                        inlineDetails.IsExpanded = true;
                        await WaitForLibraryAsync(
                            window,
                            () => inlineDetailsText.IsVisible
                                && inlineDetailsText.Text.Contains(
                                    "第 1 次读取失败",
                                    StringComparison.Ordinal),
                            "展开刷新失败详情并保留首次失败记录");
                        Assert.Contains("读取本机笔记库失败", inlineDetailsText.Text, StringComparison.Ordinal);
                        Assert.Contains("System.IO.IOException", inlineDetailsText.Text, StringComparison.Ordinal);
                        Assert.Contains("发生时间：", inlineDetailsText.Text, StringComparison.Ordinal);

                        retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await WaitForLibraryAsync(
                            window,
                            () => failure.IsVisible
                                && retry.IsVisible
                                && inlineDetailsText.Text.Contains(
                                    "第 2 次读取失败",
                                    StringComparison.Ordinal),
                            "第二次刷新失败并追加失败记录");
                        Assert.Contains("第 1 次读取失败", inlineDetailsText.Text, StringComparison.Ordinal);
                        Assert.Contains("第 2 次读取失败", inlineDetailsText.Text, StringComparison.Ordinal);
                        Assert.Equal(expectedOrder, Rows(list).Select(row => row.Note.NoteId));
                        AssertLibraryPosition(window, list, scroll, reference, viewportTop, targetId);
                    }
                    finally
                    {
                        File.Delete(notesPath);
                        Directory.Move(savedNotesPath, notesPath);
                    }

                    clock = firstCreatedAt.AddMinutes(-1);
                    var recovered = await store.CreateAsync($"{query} 恢复后读到");
                    retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForLibraryAsync(window,
                        () => !failure.IsVisible && list.Items.Count == rowCount + 1,
                        "原地重试成功并读入新增笔记");
                    Assert.Equal(query, filter.Text);
                    Assert.Equal(1, sort.SelectedIndex);
                    Assert.Equal(expectedOrder.Append(recovered.NoteId), Rows(list).Select(row => row.Note.NoteId));
                    AssertLibraryPosition(window, list, scroll, reference, viewportTop, targetId);
                    Assert.Equal(Visibility.Collapsed, inlineDetails.Visibility);
                    Assert.Equal(Visibility.Collapsed, failure.Visibility);
                    Assert.Equal(string.Empty, error.Text);
                    var (historyPanel, historyDetails, historyText, historyIntro) =
                        RequireHistoryErrorDetails(window);
                    Assert.True(historyPanel.IsVisible);
                    Assert.False(historyDetails.IsExpanded);
                    Assert.Contains("此前的读取失败记录", historyIntro.Text, StringComparison.Ordinal);
                    historyDetails.IsExpanded = true;
                    await WaitForLibraryAsync(
                        window,
                        () => historyText.IsVisible && historyIntro.IsVisible,
                        "展开刷新成功后的历史错误详情");
                    Assert.Contains("第 1 次读取失败", historyText.Text, StringComparison.Ordinal);
                    Assert.Contains("第 2 次读取失败", historyText.Text, StringComparison.Ordinal);
                    Assert.Contains("读取本机笔记库失败", historyText.Text, StringComparison.Ordinal);
                    historyDetails.IsExpanded = false;

                    async Task ShowLibraryAsync()
                    {
                        if (!list.IsVisible)
                        {
                            libraryToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }

                        await WaitForLibraryAsync(window, () => list.IsVisible, "显示笔记列表");
                    }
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

    private static async Task WaitForLibraryAsync(
        Window window,
        Func<bool> ready,
        string action,
        Func<string>? details = null)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            if (ready())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException($"等待笔记列表超时：{action}。{details?.Invoke()}");
    }

    private static (Border Panel, Expander Details, TextBox Text, TextBlock Intro)
        RequireHistoryErrorDetails(Window window)
    {
        var panel = window.FindName("NotesHistoryErrorPanel") as Border;
        var details = window.FindName("NotesHistoryErrorDetails") as Expander;
        var text = window.FindName("NotesHistoryErrorDetailsText") as TextBox;
        var intro = window.FindName("NotesHistoryErrorIntroText") as TextBlock;
        if (panel is null || details is null || text is null || intro is null
            || !panel.IsVisible || !details.IsVisible || !details.IsEnabled)
        {
            var inline = window.FindName("NotesInlineErrorDetails") as Expander;
            var state = window.FindName("NotesStateErrorDetails") as Expander;
            throw new Xunit.Sdk.XunitException(
                "成功重试后缺少可见、可操作的历史错误详情入口；"
                + $"panel={panel?.Visibility.ToString() ?? "missing"}, "
                + $"details={details?.Visibility.ToString() ?? "missing"}, "
                + $"enabled={details?.IsEnabled.ToString() ?? "missing"}, "
                + $"inlineDetails={inline?.Visibility.ToString() ?? "missing"}, "
                + $"stateDetails={state?.Visibility.ToString() ?? "missing"}。");
        }

        return (panel, details, text, intro);
    }

    private static (Guid NoteId, double Top)[] ViewportRows(ListBox list, ScrollViewer scroll)
    {
        var visible = new List<(Guid NoteId, double Top)>();
        foreach (var row in list.Items.Cast<NativeNoteListRow>())
        {
            if (list.ItemContainerGenerator.ContainerFromItem(row) is not FrameworkElement container)
            {
                continue;
            }

            var top = container.TranslatePoint(new Point(), scroll).Y;
            if (top + container.ActualHeight > 0 && top < scroll.ViewportHeight)
            {
                visible.Add((row.Note.NoteId, top));
            }
        }

        return visible.OrderBy(row => row.Top).ToArray();
    }

    private static void AssertLibraryPosition(
        Window window,
        ListBox list,
        ScrollViewer scroll,
        (Guid NoteId, double Top)[] expectedRows,
        double viewportTop,
        Guid selectedId)
    {
        const double layoutTolerance = 6;
        Assert.True(list.IsVisible);
        Assert.Equal(selectedId, Assert.IsType<NativeNoteListRow>(list.SelectedItem).Note.NoteId);
        var visible = ViewportRows(list, scroll);
        Assert.NotEmpty(visible);
        Assert.True(expectedRows[0].NoteId == visible[0].NoteId,
            $"首个可见行从 {expectedRows[0]} 变为 {visible[0]}（滚动偏移 {scroll.VerticalOffset:F1}）。");
        // The inline error and history panels can shorten the list viewport without scrolling it.
        var expectedRowsStillInViewport = expectedRows
            .Where(row => row.Top < scroll.ViewportHeight)
            .ToArray();
        Assert.Equal(expectedRowsStillInViewport.Select(row => row.NoteId), visible
            .Where(row => expectedRowsStillInViewport.Any(expected => expected.NoteId == row.NoteId))
            .Select(row => row.NoteId));
        Assert.Contains(visible, row => row.NoteId == selectedId);
        foreach (var expected in expectedRowsStillInViewport)
        {
            var actualTop = visible.Single(row => row.NoteId == expected.NoteId).Top;
            Assert.True(Math.Abs(actualTop - expected.Top) <= layoutTolerance,
                $"行 {expected.NoteId} 从 {expected.Top:F1}px 移到 {actualTop:F1}px。");
        }

        var actualViewportTop = scroll.TranslatePoint(new Point(), window).Y;
        Assert.True(Math.Abs(actualViewportTop - viewportTop) <= layoutTolerance,
            $"列表视口顶部从 {viewportTop:F1}px 移到 {actualViewportTop:F1}px。");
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

    private static SemaphoreSlim GetStoreGate(LocalNoteStore store)
        => Assert.IsType<SemaphoreSlim>(typeof(LocalNoteStore)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store));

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
