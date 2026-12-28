using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using Expander = System.Windows.Controls.Expander;
using ListBox = System.Windows.Controls.ListBox;
using Point = System.Windows.Point;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using StackPanel = System.Windows.Controls.StackPanel;
using TabControl = System.Windows.Controls.TabControl;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteSearchWindowTests(WpfApplicationFixture wpf) : IDisposable
{
    private const string AccountA =
        "11111111-1111-4111-8111-111111111111";
    private const string AccountB =
        "22222222-2222-4222-8222-222222222222";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-note-search-window-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SearchFromNoteListGroupsByNoteKeepsSourceAndReturnsToSameResults()
    {
        var (store, bodyNote, transcriptNote, _) = await StoreWithLocalCopiesAsync();
        var handler = new SearchHandler();
        var page = Page(
            query: "梯度",
            sort: "recent_edited",
            items:
            [
                Hit(bodyNote, "甲-正文命中", "……梯度下降用于训练……", ("body", "正文", 1)),
                Hit(transcriptNote, "甲-材料命中", "……转写里提到梯度……", ("transcript", "转写", 1)),
                Hit(bodyNote, "甲-正文命中（重复投递）", "……同一篇的第二个命中……", ("title", "标题", null)),
            ],
            totalCount: 2,
            totalPages: 1);
        handler.EnqueuePage(page);

        await using var provider = Services(store, handler, () => Scope(AccountA));
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

                    var count = await window.SearchForTestAsync("梯度", "all", "recent_edited");
                    var items = window.SearchItemsForTest;
                    Assert.Equal(2, count);
                    Assert.Equal(2, window.SearchTotalCountForTest);

                    var byNote = items
                        .GroupBy(item => item.Id)
                        .ToDictionary(group => group.Key, group => group.ToList());
                    Assert.True(byNote.ContainsKey(bodyNote.ToString("D")));
                    Assert.Equal(1, byNote[bodyNote.ToString("D")].Count);
                    Assert.Equal(1, byNote[transcriptNote.ToString("D")].Count);
                    Assert.Equal(
                        new[] { "body", "title" },
                        byNote[bodyNote.ToString("D")][0]
                            .FieldLocations!
                            .Select(location => location.Field)
                            .ToArray());
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var sourceBox = Assert.IsType<ComboBox>(
                        window.FindName("ServerSearchSourceBox"));
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    Assert.Equal(
                        new[] { "正文 · 第 1 块", "标题" },
                        sourceBox.Items
                            .OfType<ComboBoxItem>()
                            .Select(item => item.Content?.ToString())
                            .ToArray());
                    Assert.Equal("note", Assert.Single(handler.SearchRequests).Scope);
                    Assert.Equal("/api/v1/search", Assert.Single(handler.SearchRequests).Path);
                    Assert.Equal("梯度", Assert.Single(handler.SearchRequests).Query);
                    Assert.Equal("recent_edited", Assert.Single(handler.SearchRequests).Sort);

                    Assert.Contains("已加载 2 / 2 条", window.SearchStatusForTest, StringComparison.Ordinal);
                    Assert.False(window.SearchRetryVisibleForTest);
                    Assert.False(window.SearchMoreVisibleForTest);

                    var opened = await window.OpenSearchResultForTestAsync(transcriptNote);
                    Assert.True(opened);
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("转写", notice, StringComparison.Ordinal);
                    // A04-04 判别性断言：未找到分支不含“已定位并滚动到”，
                    // 所以定位失效时这两条必须失败。
                    Assert.Contains(
                        "已定位并滚动到本机材料卡片：录音 · 录音-001.wav",
                        notice,
                        StringComparison.Ordinal);
                    var materialsList = Assert.IsType<ListBox>(window.FindName("MaterialsList"));
                    var selectedMaterial = Assert.IsType<LocalNoteMaterial>(materialsList.SelectedItem);
                    Assert.Equal("录音-001.wav", selectedMaterial.DisplayName);
                    Assert.Equal(LocalNoteMaterialKind.Recording, selectedMaterial.Kind);
                    Assert.True(window.SearchReturnVisibleForTest);
                    Assert.Equal("梯度", window.SearchQueryForTest);

                    handler.EnqueuePage(page);
                    await window.ReturnToSearchForTestAsync();
                    Assert.Equal(2, window.SearchItemsForTest.Count);
                    Assert.Equal("梯度", window.SearchQueryForTest);
                    Assert.Contains("已加载 2 / 2 条", window.SearchStatusForTest, StringComparison.Ordinal);
                    Assert.False(window.SearchReturnVisibleForTest);
                    Assert.Equal(new[] { "1", "1" }, handler.SearchRequests.Select(request => request.Page));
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

    /// <summary>
    /// A04-01/02：六类内容范围必须是真实可独立勾选的窗口入口，默认全选。
    /// 全选时按契约省略 noteFields；部分范围发送所选字段，空范围不回退全量。
    /// </summary>
    [Fact]
    public async Task SixNoteFieldControlsDefaultToAllAndSendSelectedScope()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("六类范围");
        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "六类",
            items: [Hit(note.NoteId, note.Title, "……六类……", ("summary", "总结", 1))],
            totalCount: 1));
        handler.EnqueuePage(Page(
            query: "六类",
            items: [Hit(note.NoteId, note.Title, "……六类……", ("summary", "总结", 1))],
            totalCount: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var title = Assert.IsType<CheckBox>(
                        window.FindName("ServerSearchFieldTitle"));
                    var body = Assert.IsType<CheckBox>(
                        window.FindName("ServerSearchFieldBody"));
                    var transcript = Assert.IsType<CheckBox>(
                        window.FindName("ServerSearchFieldTranscript"));
                    var summary = Assert.IsType<CheckBox>(
                        window.FindName("ServerSearchFieldSummary"));
                    var overview = Assert.IsType<CheckBox>(
                        window.FindName("ServerSearchFieldOverview"));
                    var tags = Assert.IsType<CheckBox>(
                        window.FindName("ServerSearchFieldTags"));
                    Assert.All(
                        new[] { title, body, transcript, summary, overview, tags },
                        control => Assert.True(
                            control.IsChecked == true,
                            $"六类范围默认必须全选：{control.Name}"));

                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    searchBox.Text = "六类";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 1);
                    Assert.Equal(string.Empty, handler.SearchNoteFields[0]);
                    Assert.Equal("六类", handler.SearchRequests[0].Query);

                    body.IsChecked = false;
                    await PumpAsync(window, 100);
                    Assert.Empty(window.SearchItemsForTest);
                    Assert.Contains(
                        "内容范围已变化",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 2);
                    Assert.Equal(2, handler.SearchRequests.Count);
                    Assert.Equal(
                        "title,transcript,summary,overview,tags",
                        handler.SearchNoteFields[1]);
                    Assert.Single(window.SearchItemsForTest);

                    foreach (var control in new[]
                             {
                                 title, body, transcript, summary, overview, tags,
                             })
                    {
                        control.IsChecked = false;
                    }

                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await PumpAsync(window, 100);
                    Assert.Equal(2, handler.SearchRequests.Count);
                    Assert.Contains(
                        "至少选择一类",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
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

    /// <summary>
    /// A04：正式窗口说明图片及手写识别文字归入正文搜索范围，并在清空范围
    /// 后恢复默认时继续准确表达。
    /// </summary>
    [Fact]
    public async Task ScopeHelpIncludesRecognitionTextInBodyScope()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        _ = await store.CreateAsync("范围文案");
        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "范围文案",
            items: [],
            totalCount: 0,
            totalPages: 0));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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
                    var status = Assert.IsType<TextBlock>(
                        window.FindName("ServerSearchStatusText"));
                    var body = Assert.IsType<CheckBox>(
                        window.FindName("ServerSearchFieldBody"));
                    var fields = new[]
                    {
                        Assert.IsType<CheckBox>(window.FindName("ServerSearchFieldTitle")),
                        body,
                        Assert.IsType<CheckBox>(window.FindName("ServerSearchFieldTranscript")),
                        Assert.IsType<CheckBox>(window.FindName("ServerSearchFieldSummary")),
                        Assert.IsType<CheckBox>(window.FindName("ServerSearchFieldOverview")),
                        Assert.IsType<CheckBox>(window.FindName("ServerSearchFieldTags")),
                    };

                    AssertBodyScopeCopy(status.Text, "初始状态");
                    Assert.NotNull(body.ToolTip);
                    AssertBodyScopeCopy(body.ToolTip.ToString() ?? string.Empty, "正文提示");

                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    searchBox.Text = "范围文案";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 1);
                    Assert.Empty(window.SearchItemsForTest);
                    Assert.Contains(
                        "没有找到",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);

                    foreach (var field in fields)
                    {
                        field.IsChecked = false;
                    }

                    await PumpAsync(window, 100);
                    Assert.Contains(
                        "至少选择一类",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);

                    foreach (var field in fields)
                    {
                        field.IsChecked = true;
                    }

                    await PumpAsync(window, 100);
                    AssertBodyScopeCopy(
                        window.SearchStatusForTest,
                        "恢复默认范围");
                    Assert.NotNull(body.ToolTip);
                    AssertBodyScopeCopy(body.ToolTip.ToString() ?? string.Empty, "正文提示");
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

    /// <summary>
    /// A04：图片及手写识别文字按 API 的正文范围参与搜索。取消正文范围后
    /// 不再命中，重新选择后恢复命中。该夹具覆盖客户端字段范围传递。
    /// </summary>
    [Fact]
    public async Task RecognizedImageAndHandwritingTextFollowBodyScope()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("识别范围夹具");
        note = await store.SaveAsync(
            note.NoteId,
            note.Title,
            "这篇正文只写普通说明");
        var handler = new RecognitionAwareSearchHandler(note.NoteId, note.Title)
        {
            Markdown = "这篇正文只写普通说明",
            Summary = "总结也不含识别词",
            Overview = "概览也不含识别词",
            Tags = new[] { "普通标签" },
        };
        handler.RecognitionFields.Add(("image", "图片识别独有词"));
        handler.RecognitionFields.Add(("handwriting", "手写识别独有词"));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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
                    var status = Assert.IsType<TextBlock>(
                        window.FindName("ServerSearchStatusText"));
                    AssertBodyScopeCopy(status.Text, "初始状态");
                    var body = Assert.IsType<CheckBox>(
                        window.FindName("ServerSearchFieldBody"));

                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    searchBox.Text = "图片识别独有词";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 1);
                    var imageHit = Assert.Single(window.SearchItemsForTest);
                    var imageLocation = Assert.Single(imageHit.FieldLocations!);
                    Assert.Equal("image", imageLocation.Field);
                    Assert.Equal("图片文字", imageLocation.Label);
                    Assert.Contains(
                        "图片识别独有词",
                        imageHit.Snippet,
                        StringComparison.Ordinal);
                    Assert.Equal(
                        new[] { "图片识别独有词" },
                        handler.Queries.ToArray());

                    body.IsChecked = false;
                    await PumpAsync(window, 100);
                    Assert.Empty(window.SearchItemsForTest);
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 2);
                    Assert.Empty(window.SearchItemsForTest);

                    body.IsChecked = true;
                    await PumpAsync(window, 100);
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 3);
                    var restoredImageHit = Assert.Single(window.SearchItemsForTest);
                    Assert.Equal(
                        "image",
                        Assert.Single(restoredImageHit.FieldLocations!).Field);

                    searchBox.Text = "手写识别独有词";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 4);
                    var handwritingHit = Assert.Single(window.SearchItemsForTest);
                    var handwritingLocation = Assert.Single(handwritingHit.FieldLocations!);
                    Assert.Equal("handwriting", handwritingLocation.Field);
                    Assert.Equal("手写文字", handwritingLocation.Label);
                    Assert.Contains(
                        "手写识别独有词",
                        handwritingHit.Snippet,
                        StringComparison.Ordinal);
                    Assert.Contains(
                        "已加载 1 / 1 条",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);

                    body.IsChecked = false;
                    await PumpAsync(window, 100);
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 5);
                    Assert.Empty(window.SearchItemsForTest);
                    Assert.Equal(5, handler.Queries.Count);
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

    /// <summary>
    /// A04-01/02：范围变化必须作废已执行的旧条件。重试不能重发旧范围，
    /// 部分范围按所选字段发送，范围变化前的在途回执不能覆盖新条件。
    /// </summary>
    [Fact]
    public async Task SearchScopeChangeInvalidatesRetriesAndDiscardsLateResponses()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("部分范围失效");
        var handler = new SearchHandler();
        var firstPage = Page(
            query: "部分范围",
            items:
            [
                Hit(note.NoteId, note.Title, "……部分范围……", ("body", "正文", 1)),
            ],
            totalCount: 42,
            totalPages: 3);
        handler.EnqueuePage(firstPage);
        handler.EnqueueFailure(HttpStatusCode.ServiceUnavailable, "partial-scope-retry");
        handler.EnqueuePage(Page(
            query: "部分范围",
            items:
            [
                Hit(note.NoteId, note.Title, "……部分范围……", ("summary", "总结", 1)),
            ],
            totalCount: 42,
            totalPages: 3));
        var releaseLatePage = handler.EnqueueHeldPage(Page(
            query: "部分范围",
            page: 2,
            items:
            [
                Hit(Guid.NewGuid(), "第二页", "……部分范围……", ("summary", "总结", 1)),
            ],
            totalCount: 42,
            totalPages: 3));
        handler.EnqueuePage(firstPage);

        await using var provider = Services(store, handler, () => Scope(AccountA));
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
                    var body = Assert.IsType<CheckBox>(
                        window.FindName("ServerSearchFieldBody"));
                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var more = Assert.IsType<Button>(
                        window.FindName("ServerSearchMoreButton"));
                    var initialRetry = Assert.IsType<Button>(
                        window.FindName("ServerSearchRetryButton"));
                    var pageRetry = Assert.IsType<Button>(
                        window.FindName("ServerSearchMoreRetryButton"));
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));

                    searchBox.Text = "部分范围";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 1);
                    Assert.Single(window.SearchItemsForTest);
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 2);
                    Assert.Equal(2, handler.SearchRequests.Count);
                    Assert.True(window.SearchRetryVisibleForTest);

                    body.IsChecked = false;
                    await PumpAsync(window, 100);
                    Assert.Contains(
                        "内容范围已变化",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    Assert.Empty(window.SearchItemsForTest);
                    Assert.Empty(window.SearchResultRowIdsForTest);
                    Assert.Equal(0, results.Items.Count);
                    Assert.False(window.SearchMoreVisibleForTest);
                    Assert.False(window.SearchRetryVisibleForTest);

                    var blockedAt = handler.SearchRequests.Count;
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    initialRetry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    pageRetry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await PumpAsync(window, 120);
                    Assert.Equal(blockedAt, handler.SearchRequests.Count);
                    Assert.Contains(
                        "内容范围已变化",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);

                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 3);
                    Assert.Equal(
                        "title,transcript,summary,overview,tags",
                        handler.SearchNoteFields[2]);
                    Assert.Single(window.SearchItemsForTest);
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await handler.HeldResponseStarted!.Task.WaitAsync(
                        TimeSpan.FromSeconds(10));
                    body.IsChecked = true;
                    await PumpAsync(window, 80);
                    Assert.Contains(
                        "内容范围已变化",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    releaseLatePage.TrySetResult();
                    await WaitForSettledSearchRequestsAsync(window, 4);
                    await PumpAsync(window, 100);
                    Assert.Equal(4, handler.SearchRequests.Count);
                    Assert.Empty(window.SearchItemsForTest);
                    Assert.Empty(window.SearchResultRowIdsForTest);
                    Assert.Equal(0, results.Items.Count);
                    Assert.Contains(
                        "内容范围已变化",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    Assert.DoesNotContain(
                        "已加载",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);

                    var lateBlockedAt = handler.SearchRequests.Count;
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    initialRetry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    pageRetry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await PumpAsync(window, 120);
                    Assert.Equal(lateBlockedAt, handler.SearchRequests.Count);
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 5);
                    Assert.Equal(5, handler.SearchRequests.Count);
                    Assert.Equal(string.Empty, handler.SearchNoteFields[4]);
                    Assert.Single(window.SearchItemsForTest);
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

    /// <summary>
    /// A04-01/02：显式空范围同样不能从续页、重试或主搜索回退为旧全量。
    /// 空范围变化前已在途的全量页回执必须被丢弃，不能替换“至少选择一类”
    /// 的当前范围限制。
    /// </summary>
    [Fact]
    public async Task EmptyScopeChangeInvalidatesLoadMoreRetryAndLateFullResponse()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("空范围失效");
        var handler = new SearchHandler();
        var firstPage = Page(
            query: "空范围",
            items:
            [
                Hit(note.NoteId, note.Title, "……空范围……", ("body", "正文", 1)),
            ],
            totalCount: 42,
            totalPages: 3);
        handler.EnqueuePage(firstPage);
        var releaseLatePage = handler.EnqueueHeldPage(Page(
            query: "空范围",
            page: 2,
            items:
            [
                Hit(Guid.NewGuid(), "第二页", "……空范围……", ("body", "正文", 1)),
            ],
            totalCount: 42,
            totalPages: 3));
        handler.EnqueuePage(firstPage);
        handler.EnqueueFailure(HttpStatusCode.ServiceUnavailable, "empty-scope-retry");

        await using var provider = Services(store, handler, () => Scope(AccountA));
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
                    var fields = new[]
                    {
                        Assert.IsType<CheckBox>(window.FindName("ServerSearchFieldTitle")),
                        Assert.IsType<CheckBox>(window.FindName("ServerSearchFieldBody")),
                        Assert.IsType<CheckBox>(window.FindName("ServerSearchFieldTranscript")),
                        Assert.IsType<CheckBox>(window.FindName("ServerSearchFieldSummary")),
                        Assert.IsType<CheckBox>(window.FindName("ServerSearchFieldOverview")),
                        Assert.IsType<CheckBox>(window.FindName("ServerSearchFieldTags")),
                    };
                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var more = Assert.IsType<Button>(
                        window.FindName("ServerSearchMoreButton"));
                    var initialRetry = Assert.IsType<Button>(
                        window.FindName("ServerSearchRetryButton"));
                    var pageRetry = Assert.IsType<Button>(
                        window.FindName("ServerSearchMoreRetryButton"));
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));

                    searchBox.Text = "空范围";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 1);
                    Assert.Single(window.SearchItemsForTest);
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await handler.HeldResponseStarted!.Task.WaitAsync(
                        TimeSpan.FromSeconds(10));
                    foreach (var field in fields)
                    {
                        field.IsChecked = false;
                    }

                    await PumpAsync(window, 100);
                    Assert.Contains(
                        "至少选择一类",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    releaseLatePage.TrySetResult();
                    await WaitForSettledSearchRequestsAsync(window, 2);
                    await PumpAsync(window, 100);
                    Assert.Equal(2, handler.SearchRequests.Count);
                    Assert.Empty(window.SearchItemsForTest);
                    Assert.Empty(window.SearchResultRowIdsForTest);
                    Assert.Equal(0, results.Items.Count);
                    Assert.Contains(
                        "至少选择一类",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);

                    var blockedAt = handler.SearchRequests.Count;
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    initialRetry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    pageRetry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await PumpAsync(window, 120);
                    Assert.Equal(blockedAt, handler.SearchRequests.Count);

                    foreach (var field in fields)
                    {
                        field.IsChecked = true;
                    }

                    await PumpAsync(window, 50);
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 3);
                    Assert.Single(window.SearchItemsForTest);
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 4);
                    Assert.True(window.SearchRetryVisibleForTest);

                    foreach (var field in fields)
                    {
                        field.IsChecked = false;
                    }

                    await PumpAsync(window, 100);
                    Assert.Contains(
                        "至少选择一类",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    Assert.Empty(window.SearchItemsForTest);
                    Assert.Empty(window.SearchResultRowIdsForTest);
                    Assert.False(window.SearchRetryVisibleForTest);
                    var retryBlockedAt = handler.SearchRequests.Count;
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    initialRetry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    pageRetry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await PumpAsync(window, 120);
                    Assert.Equal(retryBlockedAt, handler.SearchRequests.Count);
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

    /// <summary>
    /// A04-04：旧搜索响应里的手写序号 0 指向响应到达前的原卡 A。响应放行前
    /// 删除 A，B 会在新固定版中占用序号 0；此时必须按发起搜索时的版本锚定，
    /// 不得用响应到达后的当前序号重建快照，也不得把 A 的摘录贴到 B。
    /// </summary>
    [Fact]
    public async Task SearchResponseBeforeCardRemovalCannotBindOrdinalToReplacement()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("响应前删卡");
        var ink = """{"schemaVersion":1,"width":320,"height":180,"strokes":[[[10,20,0.5],[30,40,0.5]]]}""";
        await using (var firstPng = new MemoryStream(PhotoBytes()))
        {
            note = await store.AddHandwritingAsync(
                note.NoteId,
                firstPng,
                ink,
                "手写-A",
                320,
                180,
                expectedCurrentVersionId: note.CurrentVersionId);
        }
        var firstPreview = Assert.Single(
            note.Materials.Where(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting));
        await using (var secondPng = new MemoryStream(PhotoBytes()))
        {
            note = await store.AddMaterialsAsync(
                note.NoteId,
                [
                    new LocalNoteMaterialInput(
                        secondPng,
                        "手写-B.png",
                        LocalNoteMaterialKind.Handwriting,
                        "image/png",
                        320,
                        180),
                ]);
        }
        // Keep another note open so the search hit's note is loaded from the
        // post-removal fixed version only when the real Open button runs.
        var other = await store.CreateAsync("响应前删卡占位");

        var handler = new SearchHandler();
        var releaseResponse = handler.EnqueueHeldPage(Page(
            query: "甲手写摘录",
            items:
            [
                Hit(
                    note.NoteId,
                    note.Title,
                    "……甲手写摘录……",
                    ("handwriting", "手写文字", 0)),
            ],
            totalCount: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == other.NoteId,
                        "初始打开占位笔记");
                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var materialsList = Assert.IsType<ListBox>(
                        window.FindName("MaterialsList"));
                    var document = Assert.IsType<StackPanel>(
                        window.FindName("DocumentFlowPanel"));

                    searchBox.Text = "甲手写摘录";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await handler.HeldResponseStarted!.Task.WaitAsync(
                        TimeSpan.FromSeconds(10));
                    var beforeRemoval = await store.LoadAsync(note.NoteId);
                    Assert.Equal(note.CurrentVersionId, beforeRemoval.CurrentVersionId);
                    await store.RemoveHandwritingAsync(
                        note.NoteId,
                        firstPreview.MaterialId,
                        expectedCurrentVersionId: beforeRemoval.CurrentVersionId);
                    releaseResponse.TrySetResult();

                    await WaitForSettledSearchRequestsAsync(window, 1);
                    await WaitForAsync(
                        window,
                        () => window.SearchItemsForTest.Count == 1
                              && results.Items.Count == 1,
                        "旧搜索响应应显示一行结果");
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    Assert.True(openButton.IsEnabled);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == note.NoteId
                              && window.SearchNoticeForTest is not null,
                        "打开响应前已删除原卡的手写命中");

                    Assert.Null(materialsList.SelectedItem);
                    Assert.DoesNotContain(
                        FindVisualChildren<TextBlock>(document),
                        text => text.Text.Contains(
                            "甲手写摘录",
                            StringComparison.Ordinal));
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.True(
                        notice.Contains("无法确认", StringComparison.Ordinal)
                        || notice.Contains("已变化", StringComparison.Ordinal)
                        || notice.Contains("不存在", StringComparison.Ordinal),
                        $"响应前删卡必须 fail closed，实际提示：{notice}");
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

    /// <summary>
    /// A04-04：同一篇笔记命中总结和概览两个来源时，用户必须能在真实结果行上
    /// 选定具体来源；打开后进入对应页签并在实际内容中定位、高亮，而不是按
    /// 固定字段优先级跳到别的来源。
    /// </summary>
    [Fact]
    public async Task SearchMultiSourceHitUsesTheSelectedSourcePageAndRealContent()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var serverNoteId = Guid.NewGuid();
        var imported = await store.ImportServerRestoreAsync(
            CreateServerRestorePackage(
                serverNoteId,
                Guid.NewGuid(),
                "材料定位",
                "正文没有命中词。",
                AccountA,
                DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
                summary: "总结：梯度裁剪参数。",
                overview: "概览：梯度用于训练。",
                tags: ["训练", "梯度"]));

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "梯度",
            items:
            [
                HitSources(
                    serverNoteId,
                    "材料定位",
                    "……梯度裁剪参数……",
                    ("summary", "总结", null),
                    ("overview", "概览", null)),
            ],
            totalCount: 1,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var sourceBox = Assert.IsType<ComboBox>(
                        window.FindName("ServerSearchSourceBox"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));

                    Assert.Equal(1, await window.SearchForTestAsync("梯度"));
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 80);

                    Assert.Equal(
                        new[] { "总结", "概览" },
                        sourceBox.Items
                            .OfType<ComboBoxItem>()
                            .Select(item => item.Content?.ToString())
                            .ToArray());
                    sourceBox.SelectedIndex = 1;
                    await PumpAsync(window, 50);

                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == imported.NoteId
                              && window.SearchNoticeForTest is not null,
                        "打开多来源同篇命中");
                    await PumpAsync(window, 120);

                    var tabs = Assert.IsType<TabControl>(
                        window.FindName("NoteContentTabs"));
                    Assert.Equal(2, tabs.SelectedIndex);
                    var overview = Assert.IsType<TextBox>(
                        window.FindName("OverviewBox"));
                    Assert.Contains("梯度", overview.Text, StringComparison.Ordinal);
                    Assert.Equal("梯度", overview.SelectedText);
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("命中“概览”", notice, StringComparison.Ordinal);
                    Assert.Contains("已定位", notice, StringComparison.Ordinal);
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

    /// <summary>
    /// A04-04：标签命中进入总结页头部，并在真实标签文本中选中命中词，
    /// 不能只在结果摘录里标记。
    /// </summary>
    [Fact]
    public async Task SearchTagHitHighlightsTheRealTagInSummaryHeader()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var serverNoteId = Guid.NewGuid();
        var imported = await store.ImportServerRestoreAsync(
            CreateServerRestorePackage(
                serverNoteId,
                Guid.NewGuid(),
                "标签材料",
                "正文没有命中词。",
                AccountA,
                DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
                tags: ["训练", "梯度"]));
        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "梯度",
            items:
            [
                Hit(serverNoteId, "标签材料", "训练、梯度", ("tags", "标签", null)),
            ],
            totalCount: 1,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    Assert.Equal(1, await window.SearchForTestAsync("梯度"));
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 80);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == imported.NoteId
                              && window.SearchNoticeForTest is not null,
                        "打开标签命中");
                    await PumpAsync(window, 120);

                    var tabs = Assert.IsType<TabControl>(
                        window.FindName("NoteContentTabs"));
                    Assert.Equal(1, tabs.SelectedIndex);
                    var tags = Assert.IsType<TextBox>(window.FindName("TagsBox"));
                    Assert.Contains("梯度", tags.Text, StringComparison.Ordinal);
                    Assert.Equal("梯度", tags.SelectedText);
                    var summaryHit = Assert.IsType<TextBlock>(
                        window.FindName("SummaryHitText"));
                    Assert.Equal(Visibility.Visible, summaryHit.Visibility);
                    Assert.Contains("标签", summaryHit.Text, StringComparison.Ordinal);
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

    /// <summary>
    /// A04-04：总结命中进入总结页并选中服务器当前固定版本里的真实总结文本，
    /// 不能只停在结果摘录或正文页。
    /// </summary>
    [Fact]
    public async Task SearchSummaryHitLandsOnSummaryPageAndHighlightsRealContent()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var serverNoteId = Guid.NewGuid();
        var imported = await store.ImportServerRestoreAsync(
            CreateServerRestorePackage(
                serverNoteId,
                Guid.NewGuid(),
                "总结材料",
                "正文没有命中词。",
                AccountA,
                DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
                summary: "总结：梯度裁剪参数。"));
        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "梯度",
            items:
            [
                Hit(serverNoteId, "总结材料", "……梯度裁剪参数……", ("summary", "总结", null)),
            ],
            totalCount: 1,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    Assert.Equal(1, await window.SearchForTestAsync("梯度"));
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 80);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == imported.NoteId
                              && window.SearchNoticeForTest is not null,
                        "打开总结命中");
                    await PumpAsync(window, 120);

                    var tabs = Assert.IsType<TabControl>(
                        window.FindName("NoteContentTabs"));
                    Assert.Equal(1, tabs.SelectedIndex);
                    var summary = Assert.IsType<TextBox>(
                        window.FindName("SummaryBox"));
                    Assert.Contains("梯度裁剪参数", summary.Text, StringComparison.Ordinal);
                    Assert.Equal("梯度", summary.SelectedText);
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("命中“总结”", notice, StringComparison.Ordinal);
                    Assert.Contains("已定位", notice, StringComparison.Ordinal);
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

    /// <summary>
    /// A04-04：手写识别文字命中定位到对应材料卡片。视觉证据的序号是 0 基
    /// ordinal，不能落到第一张卡；卡片上还要直接显示服务器返回的识别片段。
    /// </summary>
    [Fact]
    public async Task SearchHandwritingHitOpensTheOrdinalCardAndShowsRecognizedSnippet()
    {
        var clock = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
        var store = new LocalNoteStore(
            Path.Combine(_root, "notes"),
            clock: () => clock = clock.AddSeconds(1));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("手写定位");
        note = await store.SaveAsync(note.NoteId, note.Title, "正文没有命中词。");
        await using (var first = new MemoryStream(PhotoBytes()))
        {
            note = await store.AddMaterialsAsync(
                note.NoteId,
                [
                    new LocalNoteMaterialInput(
                        first,
                        "手写-01.png",
                        LocalNoteMaterialKind.Handwriting,
                        "image/png",
                        320,
                        160),
                ]);
        }
        await using (var second = new MemoryStream(PhotoBytes()))
        {
            note = await store.AddMaterialsAsync(
                note.NoteId,
                [
                    new LocalNoteMaterialInput(
                        second,
                        "手写-02.png",
                        LocalNoteMaterialKind.Handwriting,
                        "image/png",
                        320,
                        160),
                ]);
        }
        var expected = Assert.Single(
            note.Materials.Where(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting
                && material.DisplayName == "手写-02.png"));

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "林岚",
            items:
            [
                // image/handwriting ordinals are zero-based in vision evidence.
                Hit(note.NoteId, "手写定位", "……林岚的签名……", ("handwriting", "手写文字", 1)),
            ],
            totalCount: 1,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var materialsList = Assert.IsType<ListBox>(
                        window.FindName("MaterialsList"));
                    Assert.Equal(1, await window.SearchForTestAsync("林岚"));
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 80);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == note.NoteId
                              && window.SearchNoticeForTest is not null
                              && materialsList.SelectedItem is LocalNoteMaterial,
                        "打开手写材料命中");
                    await PumpAsync(window, 150);

                    var tabs = Assert.IsType<TabControl>(
                        window.FindName("NoteContentTabs"));
                    Assert.Equal(0, tabs.SelectedIndex);
                    var selected = Assert.IsType<LocalNoteMaterial>(
                        materialsList.SelectedItem);
                    Assert.Equal(expected.MaterialId, selected.MaterialId);
                    Assert.Equal("手写-02.png", selected.DisplayName);

                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("命中“手写文字”", notice, StringComparison.Ordinal);
                    Assert.Contains("命中识别片段", notice, StringComparison.Ordinal);
                    Assert.Contains("林岚", notice, StringComparison.Ordinal);

                    var flowPanel = Assert.IsType<StackPanel>(
                        window.FindName("DocumentFlowPanel"));
                    var cardSnippet = FindVisualChildren<TextBlock>(flowPanel)
                        .FirstOrDefault(text =>
                            text.Text.Contains("命中识别片段：", StringComparison.Ordinal)
                            && text.Text.Contains("林岚", StringComparison.Ordinal));
                    Assert.NotNull(cardSnippet);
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

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public async Task OutOfRangeHandwritingHitDoesNotSelectOrAnnotateAnotherCard(int index)
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("手写材料留存");
        await using var first = new MemoryStream(PhotoBytes());
        await using var second = new MemoryStream(PhotoBytes());
        note = await store.AddMaterialsAsync(
            note.NoteId,
            [
                new LocalNoteMaterialInput(first, "手写-01.png", LocalNoteMaterialKind.Handwriting, "image/png"),
                new LocalNoteMaterialInput(second, "手写-02.png", LocalNoteMaterialKind.Handwriting, "image/png"),
            ]);

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "旧签名",
            items:
            [
                Hit(note.NoteId, note.Title, "……旧签名……", ("handwriting", "手写文字", index)),
            ],
            totalCount: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

                    var results = Assert.IsType<ListBox>(window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(window.FindName("ServerSearchOpenButton"));
                    var materialsList = Assert.IsType<ListBox>(window.FindName("MaterialsList"));
                    var document = Assert.IsType<StackPanel>(window.FindName("DocumentFlowPanel"));

                    Assert.Equal(1, await window.SearchForTestAsync("旧签名"));
                    results.SelectedIndex = 0;
                    Assert.True(openButton.IsEnabled);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == note.NoteId && window.SearchNoticeForTest is not null,
                        "打开手写搜索结果");

                    Assert.Equal(2, materialsList.Items.Count);
                    Assert.Null(materialsList.SelectedItem);
                    Assert.DoesNotContain(
                        FindVisualChildren<TextBlock>(document),
                        text => text.Text.Contains("旧签名", StringComparison.Ordinal));
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("本机材料卡片中没有找到对应条目", notice, StringComparison.Ordinal);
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

    /// <summary>
    /// A04-04：结果里的手写序号 0 指向打开前的原卡 A。打开前删除 A，原第二
    /// 张手写卡 B 会移入序号 0；此时必须按“同一固定版、同一材料身份”核对，
    /// 不得把 A 的摘录贴到 B，也不得静默选中替代卡。
    /// </summary>
    [Fact]
    public async Task StaleHandwritingOrdinalFailsClosedAfterTheOriginalCardIsRemoved()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("旧序号手写");
        var ink = """{"schemaVersion":1,"width":320,"height":180,"strokes":[[[10,20,0.5],[30,40,0.5]]]}""";
        await using (var firstPng = new MemoryStream(PhotoBytes()))
        {
            note = await store.AddHandwritingAsync(
                note.NoteId,
                firstPng,
                ink,
                "手写-A",
                320,
                180,
                expectedCurrentVersionId: note.CurrentVersionId);
        }
        var firstPreview = Assert.Single(
            note.Materials.Where(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting));
        await using (var secondPng = new MemoryStream(PhotoBytes()))
        {
            note = await store.AddMaterialsAsync(
                note.NoteId,
                [
                    new LocalNoteMaterialInput(
                        secondPng,
                        "手写-B.png",
                        LocalNoteMaterialKind.Handwriting,
                        "image/png",
                        320,
                        180),
                ]);
        }
        var secondPreview = Assert.Single(
            note.Materials.Where(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting
                && material.MaterialId != firstPreview.MaterialId));

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "甲手写摘录",
            items:
            [
                Hit(
                    note.NoteId,
                    note.Title,
                    "……甲手写摘录……",
                    ("handwriting", "手写文字", 0)),
            ],
            totalCount: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    Assert.Equal(1, await window.SearchForTestAsync("甲手写摘录"));
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var materialsList = Assert.IsType<ListBox>(
                        window.FindName("MaterialsList"));
                    var document = Assert.IsType<StackPanel>(
                        window.FindName("DocumentFlowPanel"));

                    var beforeRemoval = await store.LoadAsync(note.NoteId);
                    await store.RemoveHandwritingAsync(
                        note.NoteId,
                        firstPreview.MaterialId,
                        expectedCurrentVersionId: beforeRemoval.CurrentVersionId);
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var remaining = Assert.Single(
                        materialsList.Items.OfType<LocalNoteMaterial>());
                    Assert.Equal(secondPreview.MaterialId, remaining.MaterialId);

                    results.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    Assert.True(openButton.IsEnabled);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == note.NoteId
                              && window.SearchNoticeForTest is not null,
                        "打开已被删除材料的手写搜索结果");

                    Assert.Null(materialsList.SelectedItem);
                    Assert.DoesNotContain(
                        FindVisualChildren<TextBlock>(document),
                        text => text.Text.Contains(
                            "甲手写摘录",
                            StringComparison.Ordinal));
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.True(
                        notice.Contains("已更新", StringComparison.Ordinal)
                        || notice.Contains("不存在", StringComparison.Ordinal)
                        || notice.Contains("材料已变化", StringComparison.Ordinal),
                        $"旧手写命中应提示材料已变化，实际：{notice}");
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

    /// <summary>
    /// A04-04：原卡与固定版本都未变化时，返回搜索后再次打开同一命中仍须
    /// 定位到同一张手写卡，不能因重新读取结果而换成同序号的另一张卡。
    /// </summary>
    [Fact]
    public async Task HandwritingHitReopensTheSameMaterialAfterReturningToSearch()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("手写重复打开");
        await using (var firstPng = new MemoryStream(PhotoBytes()))
        {
            note = await store.AddMaterialsAsync(
                note.NoteId,
                [
                    new LocalNoteMaterialInput(
                        firstPng,
                        "手写-01.png",
                        LocalNoteMaterialKind.Handwriting,
                        "image/png",
                        320,
                        180),
                ]);
        }
        await using (var secondPng = new MemoryStream(PhotoBytes()))
        {
            note = await store.AddMaterialsAsync(
                note.NoteId,
                [
                    new LocalNoteMaterialInput(
                        secondPng,
                        "手写-02.png",
                        LocalNoteMaterialKind.Handwriting,
                        "image/png",
                        320,
                        180),
                ]);
        }
        var expected = Assert.Single(
            note.Materials.Where(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting
                && material.DisplayName == "手写-02.png"));
        var page = Page(
            query: "重复打开",
            items:
            [
                Hit(
                    note.NoteId,
                    note.Title,
                    "……重复打开的手写摘录……",
                    ("handwriting", "手写文字", 1)),
            ],
            totalCount: 1);

        var handler = new SearchHandler();
        handler.EnqueuePage(page);
        handler.EnqueuePage(page);

        await using var provider = Services(store, handler, () => Scope(AccountA));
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
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var materialsList = Assert.IsType<ListBox>(
                        window.FindName("MaterialsList"));

                    Assert.Equal(1, await window.SearchForTestAsync("重复打开"));
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == note.NoteId
                              && window.SearchNoticeForTest is not null
                              && materialsList.SelectedItem is LocalNoteMaterial,
                        "首次打开手写命中");
                    Assert.Equal(
                        expected.MaterialId,
                        Assert.IsType<LocalNoteMaterial>(
                            materialsList.SelectedItem).MaterialId);

                    await window.ReturnToSearchForTestAsync();
                    await WaitForSettledSearchRequestsAsync(window, 2);
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == note.NoteId
                              && window.SearchNoticeForTest is not null
                              && materialsList.SelectedItem is LocalNoteMaterial,
                        "返回搜索后再次打开手写命中");
                    Assert.Equal(
                        expected.MaterialId,
                        Assert.IsType<LocalNoteMaterial>(
                            materialsList.SelectedItem).MaterialId);
                    Assert.Contains(
                        "重复打开的手写摘录",
                        Assert.IsType<string>(window.SearchNoticeForTest),
                        StringComparison.Ordinal);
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

    /// <summary>
    /// A04-04：卡片都还在，但本地固定版本已经变化时，旧序号不再能证明
    /// 指向同一材料；必须 fail closed，不得把同序号卡当作旧命中。
    /// </summary>
    [Fact]
    public async Task HandwritingOrdinalFailsClosedAfterTheFixedVersionChanges()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("固定版变化");
        await using (var firstPng = new MemoryStream(PhotoBytes()))
        {
            note = await store.AddMaterialsAsync(
                note.NoteId,
                [
                    new LocalNoteMaterialInput(
                        firstPng,
                        "手写-01.png",
                        LocalNoteMaterialKind.Handwriting,
                        "image/png",
                        320,
                        180),
                ]);
        }
        var first = Assert.Single(
            note.Materials.Where(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting));

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "固定版摘录",
            items:
            [
                Hit(
                    note.NoteId,
                    note.Title,
                    "……固定版摘录……",
                    ("handwriting", "手写文字", 0)),
            ],
            totalCount: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    Assert.Equal(1, await window.SearchForTestAsync("固定版摘录"));
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var materialsList = Assert.IsType<ListBox>(
                        window.FindName("MaterialsList"));
                    var document = Assert.IsType<StackPanel>(
                        window.FindName("DocumentFlowPanel"));

                    await store.SaveAsync(
                        note.NoteId,
                        note.Title,
                        "正文保存成新的固定版本，手写卡仍在。");
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    Assert.Contains(
                        first.MaterialId,
                        Assert.IsType<ListBox>(window.FindName("MaterialsList"))
                            .Items.OfType<LocalNoteMaterial>()
                            .Select(material => material.MaterialId));

                    results.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == note.NoteId
                              && window.SearchNoticeForTest is not null,
                        "固定版变化后打开手写命中");

                    Assert.Null(materialsList.SelectedItem);
                    Assert.DoesNotContain(
                        FindVisualChildren<TextBlock>(document),
                        text => text.Text.Contains(
                            "固定版摘录",
                            StringComparison.Ordinal));
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("材料已变化", notice, StringComparison.Ordinal);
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

    /// <summary>
    /// A04-03：相关程度排序由服务器决定。即使服务端返回的编辑时间顺序被
    /// 有意打乱，WPF 也必须按响应行序显示，不能自行按时间重排。
    /// </summary>
    [Fact]
    public async Task RelevanceOrderKeepsTheServerRowOrderWhenTimesAreShuffled()
    {
        var (store, _, _, _) = await StoreWithLocalCopiesAsync();
        var oldest = Hit(Guid.NewGuid(), "旧-行一", "梯度", ("body", "正文", 1));
        oldest.UpdatedAt = DateTimeOffset.Parse("2026-10-01T00:00:00Z");
        var newest = Hit(Guid.NewGuid(), "新-行二", "梯度", ("body", "正文", 1));
        newest.UpdatedAt = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
        var middle = Hit(Guid.NewGuid(), "中-行三", "梯度", ("body", "正文", 1));
        middle.UpdatedAt = DateTimeOffset.Parse("2026-11-01T00:00:00Z");
        var expectedIds = new[] { oldest, newest, middle }
            .Select(item => item.Id)
            .ToArray();

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "梯度",
            sort: "relevance",
            items: [oldest, newest, middle],
            totalCount: 3,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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
                    Assert.Equal(3, await window.SearchForTestAsync("梯度"));
                    Assert.Equal(expectedIds, window.SearchResultRowIdsForTest);
                    Assert.Equal("relevance", Assert.Single(handler.SearchRequests).Sort);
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

    /// <summary>
    /// A04-04：转写命中用正式的处理状态与 ASR 分段接口读取当前转写，
    /// 进入转写页并选中真实命中片段，不能落回普通正文或只显示摘录。
    /// </summary>
    [Fact]
    public async Task SearchTranscriptHitLandsOnTranscriptPageAndHighlightsRealSegment()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var serverNoteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var transcriptSegments = Enumerable.Range(0, 25)
            .Select(index => (
                Index: index,
                Transcript: index == 21
                    ? "这里提到梯度用于训练"
                    : $"转写片段 {index:D2}"))
            .ToArray();
        var imported = await store.ImportServerRestoreAsync(
            CreateServerRestorePackage(
                serverNoteId,
                versionId,
                "转写材料",
                "正文没有命中词。",
                AccountA,
                DateTimeOffset.Parse("2026-12-01T00:00:00Z")));

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "梯度",
            items:
            [
                // The formal search location is one-based (ASR step 21 -> 22).
                Hit(serverNoteId, "转写材料", "……这里提到梯度……", ("transcript", "转写", 22)),
            ],
            totalCount: 1,
            totalPages: 1));
        handler.EnqueueProcessingStatus(
            ProcessingStatus(serverNoteId, versionId, taskId));
        handler.EnqueueAsrSegments(Segments(transcriptSegments));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var transcript = Assert.IsType<TextBox>(
                        window.FindName("TranscriptBox"));
                    Assert.Equal(1, await window.SearchForTestAsync("梯度"));
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 80);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == imported.NoteId
                              && transcript.Text.Contains("梯度", StringComparison.Ordinal)
                              && transcript.SelectedText == "梯度",
                        "读取转写并定位真实片段");

                    var tabs = Assert.IsType<TabControl>(
                        window.FindName("NoteContentTabs"));
                    Assert.Equal(3, tabs.SelectedIndex);
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("命中“转写”", notice, StringComparison.Ordinal);
                    Assert.Contains("已定位", notice, StringComparison.Ordinal);
                    Assert.Contains("梯度用于训练", transcript.Text, StringComparison.Ordinal);
                    Assert.Contains("转写片段 24", transcript.Text, StringComparison.Ordinal);
                    Assert.Equal(
                        transcript.Text.IndexOf("梯度", StringComparison.Ordinal),
                        transcript.SelectionStart);
                    Assert.Equal(
                        new[] { (0, 20), (20, 20) },
                        handler.SegmentRequests
                            .Select(request => (request.Offset, request.Limit))
                            .ToArray());
                    Assert.Contains(
                        (serverNoteId, versionId),
                        handler.ProcessingRequests);
                    Assert.All(
                        handler.ProcessingRequests,
                        request => Assert.Equal((serverNoteId, versionId), request));
                    Assert.All(
                        handler.SegmentRequests,
                        request => Assert.Equal(taskId, request.TaskId));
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

    /// <summary>
    /// A04-09：旧版本的转写步骤已不存在时，即使当前转写别处出现同一个词，
    /// 也不得把它当成原命中高亮；必须明确提示该处已更新。
    /// </summary>
    [Fact]
    public async Task StaleTranscriptStepDoesNotHighlightTheSameWordInAnotherSegment()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var serverNoteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var transcriptSegments = Enumerable.Range(0, 8)
            .Select(index => (
                Index: index,
                Transcript: index == 2
                    ? "旧转写里提到梯度"
                    : $"新转写片段 {index:D2}"))
            .ToArray();
        var imported = await store.ImportServerRestoreAsync(
            CreateServerRestorePackage(
                serverNoteId,
                versionId,
                "旧转写命中",
                "正文没有命中词。",
                AccountA,
                DateTimeOffset.Parse("2026-12-01T00:00:00Z")));

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "梯度",
            items:
            [
                // 99 no longer exists after the server changed the transcript.
                Hit(serverNoteId, "旧转写命中", "……旧转写里提到梯度……", ("transcript", "转写", 99)),
            ],
            totalCount: 1,
            totalPages: 1));
        handler.EnqueueProcessingStatus(
            ProcessingStatus(serverNoteId, versionId, taskId));
        handler.EnqueueAsrSegments(Segments(transcriptSegments));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var transcript = Assert.IsType<TextBox>(
                        window.FindName("TranscriptBox"));
                    Assert.Equal(1, await window.SearchForTestAsync("梯度"));
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 80);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == imported.NoteId
                              && transcript.Text.Contains("梯度", StringComparison.Ordinal)
                              && window.SearchNoticeForTest is not null,
                        "读取新转写并检查旧步骤");
                    await PumpAsync(window, 120);

                    var tabs = Assert.IsType<TabControl>(
                        window.FindName("NoteContentTabs"));
                    Assert.Equal(3, tabs.SelectedIndex);
                    Assert.Equal(0, transcript.SelectionLength);
                    Assert.Equal(string.Empty, transcript.SelectedText);
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("该处已更新", notice, StringComparison.Ordinal);
                    Assert.Contains("未高亮过期位置", notice, StringComparison.Ordinal);
                    Assert.DoesNotContain("已定位", notice, StringComparison.Ordinal);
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

    /// <summary>
    /// A04-04/A04-09：标题命中进入总结页并在头部标出真实命中；阅读期间标题
    /// 有效内容变化后，原选中片段若已不存在必须撤回过期高亮并给出“该处已
    /// 更新”，不能继续选中旧位置。
    /// </summary>
    [Fact]
    public async Task SearchTitleHitLandsInSummaryHeaderAndWithdrawsStaleTitleHighlight()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("季度梯度复盘");
        note = await store.SaveAsync(note.NoteId, note.Title, "正文保留梯度词。");

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "梯度",
            items:
            [
                HitSources(
                    note.NoteId, note.Title, "季度梯度复盘",
                    ("title", "标题", null), ("body", "正文", 1)),
            ],
            totalCount: 1,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    Assert.IsType<Expander>(window.FindName("ServerSearchExpander")).IsExpanded = true;
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var sourceBox = Assert.IsType<ComboBox>(
                        window.FindName("ServerSearchSourceBox"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var titleBox = Assert.IsType<TextBox>(window.FindName("TitleBox"));

                    Assert.Equal(1, await window.SearchForTestAsync("梯度"));
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 80);
                    sourceBox.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == note.NoteId
                              && window.SearchNoticeForTest is not null,
                        "打开标题命中");
                    await PumpAsync(window, 250);

                    var tabs = Assert.IsType<TabControl>(
                        window.FindName("NoteContentTabs"));
                    Assert.Equal(1, tabs.SelectedIndex);
                    Assert.Equal("梯度", titleBox.SelectedText);
                    var summaryHit = Assert.IsType<TextBlock>(
                        window.FindName("SummaryHitText"));
                    Assert.Equal(Visibility.Visible, summaryHit.Visibility);
                    Assert.Contains("标题", summaryHit.Text, StringComparison.Ordinal);

                    titleBox.Text = "季度复盘";
                    await PumpAsync(window, 120);
                    Assert.Equal(0, titleBox.SelectionLength);
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("该处已更新", notice, StringComparison.Ordinal);
                    Assert.DoesNotContain("已选中关键词", notice, StringComparison.Ordinal);

                    handler.EnqueuePage(Page(
                        query: "梯度",
                        items: [Hit(note.NoteId, "季度复盘", "正文保留梯度词。", ("body", "正文", 1))],
                        totalCount: 1));
                    await window.ReturnToSearchForTestAsync();
                    Assert.Equal(note.NoteId.ToString("D"), window.SelectedSearchResultIdForTest);
                    var remainingSource = Assert.IsType<ComboBoxItem>(Assert.Single(sourceBox.Items));
                    Assert.Equal("body", Assert.IsType<SearchFieldLocation>(remainingSource.Tag).Field);
                    Assert.True(Assert.IsType<TextBox>(window.FindName("ServerSearchBox")).IsKeyboardFocused);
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
    public async Task MaterialHitWithoutACardSaysItDidNotLocateOne()
    {
        var (store, bodyNote, _, _) = await StoreWithLocalCopiesAsync();
        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "照片",
            items:
            [
                // 本篇没有任何照片材料，定位必须落到“没有找到对应条目”。
                Hit(bodyNote, "甲-正文命中", "……照片……", ("photo", "图片", null)),
            ],
            totalCount: 1,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

                    Assert.Equal(1, await window.SearchForTestAsync("照片"));
                    Assert.True(await window.OpenSearchResultForTestAsync(bodyNote));
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("本机材料卡片中没有找到对应条目", notice, StringComparison.Ordinal);
                    Assert.DoesNotContain("已定位并滚动到本机材料卡片", notice, StringComparison.Ordinal);
                    var materialsList = Assert.IsType<ListBox>(window.FindName("MaterialsList"));
                    Assert.Null(materialsList.SelectedItem);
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

    /// <summary>
    /// A04-11：HTTP 503 与响应解析失败都必须留下可查的客户端记录，
    /// 且重试成功后原失败记录仍可读。
    /// </summary>
    [Fact]
    public async Task SearchFailuresAreLoggedWithCauseAndSurviveASuccessfulRetry()
    {
        var (store, bodyNote, _, _) = await StoreWithLocalCopiesAsync();
        var handler = new SearchHandler();
        handler.EnqueueFailure(HttpStatusCode.ServiceUnavailable);
        handler.EnqueuePage(Page(
            query: "梯度",
            items:
            [
                Hit(bodyNote, "甲-正文命中", "……梯度下降……", ("body", "正文", 1)),
            ],
            totalCount: 1,
            totalPages: 1));
        handler.EnqueueRaw("{not-json");

        await using var provider = Services(store, handler, () => Scope(AccountA));
        var previous = SwapServices(provider);
        var journal = new NoteSearchFailureLog(
            Path.Combine(store.Root, "search-failures.jsonl"));
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    var saveState = Assert.IsType<TextBlock>(window.FindName("SaveStateText"));
                    await WaitForAsync(window, () => saveState.Text == "已加载笔记内容", "首次打开本机笔记");
                    var searchPanel = Assert.IsType<Expander>(window.FindName("ServerSearchExpander"));
                    if (!searchPanel.IsVisible)
                    {
                        Assert.IsType<Button>(window.FindName("LibraryToggleButton"))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    searchPanel.IsExpanded = true;
                    var input = Assert.IsType<TextBox>(window.FindName("ServerSearchBox"));
                    var search = Assert.IsType<Button>(window.FindName("ServerSearchButton"));
                    await WaitForAsync(window, () => search.IsVisible && search.IsEnabled, "展开全文搜索");
                    input.Text = "梯度";
                    search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 1);
                    Assert.Empty(window.SearchItemsForTest);
                    Assert.Contains("搜索服务请求失败（HTTP 503）", window.SearchStatusForTest, StringComparison.Ordinal);
                    var details = Assert.IsType<Expander>(window.FindName("ServerSearchErrorDetails"));
                    Assert.DoesNotContain("关联编号", window.SearchStatusForTest, StringComparison.Ordinal);
                    Assert.True(details.IsVisible);
                    Assert.False(details.IsExpanded);
                    var detailsText = Assert.IsType<TextBox>(details.Content);
                    Assert.False(detailsText.IsVisible);
                    ExpandDetails(details);
                    await WaitForAsync(window, () => detailsText.IsVisible, "展开首次搜索失败详情");
                    Assert.Contains("HTTP 503", detailsText.Text, StringComparison.Ordinal);
                    Assert.Contains("未收到可解析关联编号", detailsText.Text, StringComparison.Ordinal);

                    var after503 = Assert.Single(await journal.ReadAsync());
                    Assert.Equal("windows", after503.Surface);
                    Assert.Equal("search", after503.Stage);
                    Assert.Equal("http", after503.Kind);
                    Assert.Equal("HTTP 503", after503.Code);
                    Assert.Equal("HTTP 503", after503.HttpStatus);
                    Assert.Null(after503.CorrelationId);
                    Assert.True(after503.Retryable);
                    Assert.Equal(2, after503.QueryLength);
                    Assert.Equal(NoteSearchFailureLog.HashQuery("梯度"), after503.QueryHash);
                    Assert.Contains("503", after503.Message, StringComparison.Ordinal);

                    // 2) 重试成功：原失败记录仍在，且只追加不重写。
                    var retry = Assert.IsType<Button>(window.FindName("ServerSearchRetryButton"));
                    Assert.True(retry.IsVisible && retry.IsEnabled);
                    retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 2);
                    Assert.Equal(bodyNote.ToString("D"), Assert.Single(window.SearchItemsForTest).Id);
                    Assert.Equal(Visibility.Collapsed, details.Visibility);
                    Assert.False(details.IsExpanded);
                    var afterRetry = Assert.Single(await journal.ReadAsync());
                    Assert.Equal(after503.OccurredAt, afterRetry.OccurredAt);
                    Assert.Equal(after503.Message, afterRetry.Message);

                    // 3) 响应解析失败：另一条可选区的记录。
                    Assert.True(search.IsVisible && search.IsEnabled);
                    input.Text = "解析失败";
                    search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 3);
                    Assert.Empty(window.SearchItemsForTest);
                    Assert.Contains("服务器响应无法解析", window.SearchStatusForTest, StringComparison.Ordinal);
                    var records = await journal.ReadAsync();
                    Assert.Equal(2, records.Count);
                    Assert.Equal("parse", records[1].Kind);
                    Assert.Null(records[1].Code);
                    Assert.Equal(4, records[1].QueryLength);
                    // 第一条（503）在新增解析失败后仍原样可读。
                    Assert.Equal(after503.OccurredAt, records[0].OccurredAt);
                    Assert.Equal("HTTP 503", records[0].Code);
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
    public async Task NextPageFailureKeepsLoadedResultsAndRetriesWithoutDuplicatesOrGaps()
    {
        var store = new LocalNoteStore(_root);
        var firstNote = Guid.NewGuid();
        var secondNote = Guid.NewGuid();
        var thirdNote = Guid.NewGuid();
        const string correlationId = "search-page-two-503";
        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "梯度",
            items:
            [
                Hit(firstNote, "第一篇", "梯度 A", ("body", "正文", 1)),
                Hit(secondNote, "第二篇", "梯度 B", ("body", "正文", 2)),
            ],
            totalCount: 42,
            totalPages: 3));
        handler.EnqueueFailure(HttpStatusCode.ServiceUnavailable, correlationId);
        handler.EnqueuePage(Page(
            query: "梯度",
            page: 2,
            items:
            [
                Hit(thirdNote, "第三篇", "梯度 C", ("body", "正文", 1)),
            ],
            totalCount: 42,
            totalPages: 3));

        await using var provider = Services(store, handler, () => Scope(AccountA));
        var previous = SwapServices(provider);
        var journal = new NoteSearchFailureLog(Path.Combine(store.Root, "search-failures.jsonl"));
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

                    var search = Assert.IsType<Expander>(window.FindName("ServerSearchExpander"));
                    if (!search.IsVisible)
                    {
                        Assert.IsType<Button>(window.FindName("LibraryToggleButton"))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    search.IsExpanded = true;
                    var searchButton = Assert.IsType<Button>(window.FindName("ServerSearchButton"));
                    await WaitForAsync(window, () => searchButton.IsVisible && searchButton.IsEnabled,
                        "展开笔记列表中的全文搜索");
                    Assert.IsType<TextBox>(window.FindName("ServerSearchBox")).Text = "梯度";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 1);
                    var results = Assert.IsType<ListBox>(window.FindName("ServerSearchResultsList"));
                    Assert.Equal(2, results.Items.Count);
                    results.SelectedIndex = 1;
                    var more = Assert.IsType<Button>(window.FindName("ServerSearchMoreButton"));
                    Assert.True(more.IsVisible && more.IsEnabled,
                        $"搜索侧栏可见={search.IsVisible}，续页按钮可见={more.IsVisible}，可用={more.IsEnabled}。");
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 2);

                    Assert.Equal(2, window.SearchItemsForTest.Count);
                    Assert.Equal(secondNote.ToString("D"), window.SelectedSearchResultIdForTest);
                    Assert.Contains("已加载结果仍保留", window.SearchStatusForTest, StringComparison.Ordinal);
                    Assert.DoesNotContain(correlationId, window.SearchStatusForTest, StringComparison.Ordinal);
                    var initialRetry = Assert.IsType<Button>(window.FindName("ServerSearchRetryButton"));
                    Assert.False(initialRetry.IsVisible, "续页失败的重试入口应留在已有结果的末尾。");
                    var initialDetails = Assert.IsType<Expander>(window.FindName("ServerSearchErrorDetails"));
                    var pageDetails = Assert.IsType<Expander>(window.FindName("ServerSearchMoreErrorDetails"));
                    Assert.Equal(Visibility.Collapsed, initialDetails.Visibility);
                    Assert.True(pageDetails.IsVisible);
                    Assert.False(pageDetails.IsExpanded);
                    ExpandDetails(pageDetails);
                    var pageDetailsText = Assert.IsType<TextBox>(pageDetails.Content);
                    Assert.True(pageDetailsText.IsVisible);
                    Assert.Contains("HTTP 503", pageDetailsText.Text, StringComparison.Ordinal);
                    Assert.Contains(correlationId, pageDetailsText.Text, StringComparison.Ordinal);
                    var failure = Assert.Single(await journal.ReadAsync());
                    Assert.Equal("load-more", failure.Stage);
                    Assert.Equal("HTTP 503", failure.HttpStatus);
                    Assert.Equal(correlationId, failure.CorrelationId);
                    var pageRetry = Assert.IsType<Button>(window.FindName("ServerSearchMoreRetryButton"));
                    Assert.True(pageRetry.IsVisible && pageRetry.IsEnabled);
                    window.UpdateLayout();
                    Assert.True(pageRetry.TranslatePoint(new Point(0, 0), window).Y
                        >= results.TranslatePoint(new Point(0, results.ActualHeight), window).Y);
                    pageRetry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 3);
                    Assert.False(pageDetails.IsVisible);
                    Assert.False(pageDetails.IsExpanded);
                    Assert.Equal(failure, Assert.Single(await journal.ReadAsync()));
                    var items = window.SearchItemsForTest;
                    Assert.Equal(3, items.Count);
                    var expectedIds = new[]
                    {
                        firstNote.ToString("D"),
                        secondNote.ToString("D"),
                        thirdNote.ToString("D"),
                    };
                    Assert.Equal(expectedIds, items.Select(item => item.Id).ToArray());
                    Assert.Equal(expectedIds, window.SearchResultRowIdsForTest);
                    // 42 hits at 20 per page still leave a third page to load.
                    Assert.True(window.SearchMoreVisibleForTest);
                    Assert.False(window.SearchRetryVisibleForTest);
                    Assert.Equal(3, handler.SearchRequests.Count);
                    Assert.Equal("2", handler.SearchRequests[2].Page);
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
    public async Task AnotherAccountsPrivateNoteNeverAppearsInThisAccountsResults()
    {
        var (store, accountBNote, accountAOnlyNote, _) = await StoreWithLocalCopiesAsync();
        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "梯度",
            items: [Hit(accountBNote, "乙的私有笔记", "梯度 B", ("body", "正文", 1))],
            totalCount: 1,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountB));
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

                    Assert.Equal(1, await window.SearchForTestAsync("梯度"));
                    Assert.Equal("note", Assert.Single(handler.SearchRequests).Scope);
                    Assert.DoesNotContain(
                        window.SearchItemsForTest,
                        item => item.Id == accountAOnlyNote.ToString("D"));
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

    /// <summary>
    /// A04-06/A04-10：同一真实窗口从甲切到乙时，甲的首批仍在网络途中。
    /// 切换必须立即清空甲的结果、选中项和打开/翻页/重试状态；乙的新查询
    /// 按完整有序身份显示后，等甲响应完成客户端处置，再核乙结果和控件未回退。
    /// </summary>
    [Fact]
    public async Task AccountSwitchClearsInFlightResultsBeforeDisplayingTheNewAccountsOrderedHits()
    {
        var oldIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var newIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var handler = new AccountSwitchSearchHandler(
            oldPage: Page(
                query: "梯度",
                items:
                [
                    Hit(oldIds[0], "甲-旧结果一", "甲账号的旧命中", ("body", "正文", 1)),
                    Hit(oldIds[1], "甲-旧结果二", "甲账号的旧命中", ("body", "正文", 1)),
                ],
                totalCount: 2,
                totalPages: 1),
            newPage: Page(
                query: "梯度",
                items:
                [
                    Hit(newIds[0], "乙-结果一", "乙账号命中一", ("body", "正文", 1)),
                    Hit(newIds[1], "乙-结果二", "乙账号命中二", ("body", "正文", 1)),
                    Hit(newIds[2], "乙-结果三", "乙账号命中三", ("body", "正文", 1)),
                ],
                totalCount: 3,
                totalPages: 1));

        var (store, _, _, _) = await StoreWithLocalCopiesAsync();
        CloudNoteAccountScope account = Scope(AccountA);
        await using var provider = Services(store, handler, () => account);
        var api = provider.GetRequiredService<ApiClient>();
        api.SetAccessToken("token-account-a");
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

                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var moreButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchMoreButton"));
                    var retryButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchRetryButton"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));

                    searchBox.Text = "梯度";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForRequestCountAsync(handler, 1);
                    Assert.Equal("正在搜索服务器…", window.SearchStatusForTest);

                    // 真实登录切换会更新账号 provider，并由 ApiClient 发出
                    // ExternalScopeChanged；窗口必须在同一 UI 轮次立即失效旧结果。
                    account = Scope(AccountB);
                    api.SetAccessToken("token-account-b");

                    Assert.Empty(window.SearchItemsForTest);
                    Assert.Empty(window.SearchResultRowIdsForTest);
                    Assert.Equal(0, results.Items.Count);
                    Assert.Null(window.SelectedSearchResultIdForTest);
                    Assert.Contains(
                        "旧搜索结果已清空",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    Assert.True(searchButton.IsEnabled);
                    Assert.Equal(Visibility.Collapsed, moreButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, retryButton.Visibility);
                    Assert.False(openButton.IsEnabled);

                    searchBox.Text = "梯度";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 3 / 3 条");
                    var expectedNewIds = newIds
                        .Select(id => id.ToString("D"))
                        .ToArray();
                    Assert.Equal(
                        expectedNewIds,
                        window.SearchItemsForTest.Select(item => item.Id).ToArray());
                    Assert.Equal(expectedNewIds, window.SearchResultRowIdsForTest);
                    Assert.Equal(3, results.Items.Count);
                    Assert.Equal(Visibility.Collapsed, moreButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, retryButton.Visibility);
                    Assert.False(openButton.IsEnabled);

                    results.SelectedIndex = 1;
                    await PumpAsync(window, 50);
                    Assert.Equal(newIds[1].ToString("D"), window.SelectedSearchResultIdForTest);
                    Assert.True(openButton.IsEnabled);

                    // 替身先放行甲响应，测试再等待窗口完成反序列化、范围判断、
                    // Apply/丢弃和 finally 结算，随后核乙的完整顺序与操作状态。
                    handler.ReleaseOldResponse();
                    await handler.OldResponseDelivered.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    await WaitForSettledSearchRequestsAsync(window, 2);
                    Assert.Equal(1, window.DiscardedSearchResponsesForTest);
                    Assert.Equal(expectedNewIds, window.SearchResultRowIdsForTest);
                    Assert.Equal(newIds[1].ToString("D"), window.SelectedSearchResultIdForTest);
                    Assert.Contains(
                        "已加载 3 / 3 条",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    Assert.DoesNotContain(
                        oldIds[0].ToString("D"),
                        window.SearchResultRowIdsForTest);
                    Assert.DoesNotContain(
                        oldIds[1].ToString("D"),
                        window.SearchResultRowIdsForTest);
                    Assert.Equal(Visibility.Collapsed, moreButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, retryButton.Visibility);
                    Assert.True(openButton.IsEnabled);

                    Assert.Equal(2, handler.Requests.Count);
                    Assert.Equal(
                        ("梯度", "token-account-a"),
                        (handler.Requests[0].Query, handler.Requests[0].Authorization));
                    Assert.Equal(
                        ("梯度", "token-account-b"),
                        (handler.Requests[1].Query, handler.Requests[1].Authorization));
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

    /// <summary>
    /// A04-06：断网时只能搜索当前服务器/账号实际缓存的本机内容。同一 store
    /// 中乙的同词笔记不得出现在甲的结果里；命中通过真实结果行和打开按钮直达
    /// 甲的本机副本。网络失败仍须留下可追溯记录，并提供恢复联网后的重试入口。
    /// </summary>
    [Fact]
    public async Task OfflineSearchShowsOnlyTheCurrentAccountsCachedHitAndOpensItsLocalCopy()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();

        var accountALocal = await store.CreateAsync("甲-离线缓存");
        accountALocal = await store.SaveAsync(
            accountALocal.NoteId,
            accountALocal.Title,
            "甲账号缓存的断网梯度内容");
        await MarkUploadedAsync(store, accountALocal, AccountA);

        var accountBLocal = await store.CreateAsync("乙-离线缓存");
        accountBLocal = await store.SaveAsync(
            accountBLocal.NoteId,
            accountBLocal.Title,
            "乙账号缓存的断网梯度内容");
        await MarkUploadedAsync(store, accountBLocal, AccountB);
        var legacyImport = await store.ImportServerRestoreAsync(
            CreateServerRestorePackage(
                accountALocal.NoteId,
                Guid.NewGuid(),
                "无归属旧恢复副本",
                "断网梯度 旧恢复副本",
                accountId: null,
                DateTimeOffset.UtcNow.AddHours(2)));

        var handler = new SearchHandler();
        handler.EnqueueNetworkFailure();
        handler.EnqueueNetworkFailure();
        await using var provider = Services(store, handler, () => Scope(AccountA));
        var previous = SwapServices(provider);
        var journal = new NoteSearchFailureLog(
            Path.Combine(store.Root, "search-failures.jsonl"));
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

                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var retryButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchRetryButton"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));

                    searchBox.Text = "断网梯度";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已断网 · 仅搜索本机缓存");

                    Assert.Equal(
                        [accountALocal.NoteId.ToString("D")],
                        window.SearchItemsForTest.Select(item => item.Id).ToArray());
                    Assert.Equal(
                        [accountALocal.NoteId.ToString("D")],
                        window.SearchResultRowIdsForTest);
                    Assert.Equal(1, results.Items.Count);
                    Assert.DoesNotContain(
                        accountBLocal.NoteId.ToString("D"),
                        window.SearchResultRowIdsForTest);
                    Assert.DoesNotContain(
                        legacyImport.NoteId.ToString("D"),
                        window.SearchResultRowIdsForTest);
                    Assert.Contains(
                        "本机缓存",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    Assert.Equal(Visibility.Visible, retryButton.Visibility);
                    var record = Assert.Single(await journal.ReadAsync());
                    Assert.Equal("network", record.Kind);
                    Assert.Equal("search", record.Stage);
                    Assert.True(record.Retryable);

                    retryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 2);
                    Assert.Contains(
                        "已断网 · 仅搜索本机缓存",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    Assert.Equal(
                        [accountALocal.NoteId.ToString("D")],
                        window.SearchResultRowIdsForTest);
                    Assert.Equal(2, (await journal.ReadAsync()).Count);

                    results.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    Assert.True(openButton.IsEnabled);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == accountALocal.NoteId,
                        "从离线缓存命中打开甲的本机副本");
                    Assert.NotEqual(accountBLocal.NoteId, window.CurrentNoteIdForTest);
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

    /// <summary>
    /// A04-06/A04-11：断网缓存命中较多时重试恢复联网，服务器第一页全组
    /// 总数可以小于缓存行数；此时必须按服务器首页替换缓存并正常渲染，
    /// 不能把有效的较小结果集误判成坏响应。
    /// </summary>
    [Fact]
    public async Task RetryFromOfflineCacheAcceptsASmallerOnlineFirstPage()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var first = await store.CreateAsync("甲-重试缓存一");
        first = await store.SaveAsync(first.NoteId, first.Title, "重试缓存词 第一篇");
        await MarkUploadedAsync(store, first, AccountA);
        var second = await store.CreateAsync("甲-重试缓存二");
        second = await store.SaveAsync(second.NoteId, second.Title, "重试缓存词 第二篇");
        await MarkUploadedAsync(store, second, AccountA);

        var handler = new SearchHandler();
        handler.EnqueueNetworkFailure();
        handler.EnqueuePage(Page(
            query: "重试缓存词",
            items: [Hit(first.NoteId, first.Title, "服务器只保留第一篇", ("body", "正文", 1))],
            totalCount: 1,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var retryButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchRetryButton"));

                    searchBox.Text = "重试缓存词";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已断网 · 仅搜索本机缓存");
                    Assert.Equal(2, window.SearchResultRowIdsForTest.Count);
                    Assert.Equal(2, window.SearchTotalCountForTest);
                    Assert.Equal(Visibility.Visible, retryButton.Visibility);

                    retryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 1 / 1 条");
                    Assert.Equal(
                        [first.NoteId.ToString("D")],
                        window.SearchResultRowIdsForTest);
                    Assert.Equal(1, window.SearchTotalCountForTest);
                    Assert.Equal(Visibility.Collapsed, retryButton.Visibility);
                    Assert.DoesNotContain(
                        "无效",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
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

    /// <summary>
    /// A04-06：联网搜索按当前设备最新草稿判断。服务器仍返回被替换的旧词时，
    /// 同账号待同步原稿必须接管该篇结果；新词和保存后的再次修改可在真实窗口
    /// 打开并标“正在同步”。同步回执追上当前版本后，服务器命中保留同一身份，
    /// 待同步标记消失。
    /// </summary>
    [Fact]
    public async Task PendingDraftReplacesServerTextAndKeepsIdentityAfterSynchronization()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("甲-待同步原稿");
        note = await store.SaveAsync(note.NoteId, note.Title, "旧原稿里的旧词");
        var uploadedVersionId = note.CurrentVersionId;
        note = await store.SaveAsync(note.NoteId, note.Title, "新原稿里的新词");
        await MarkBindingAsync(
            store,
            note.NoteId,
            AccountA,
            uploadedVersionId,
            "Uploaded",
            hasConflict: false,
            currentVersionId: note.CurrentVersionId);

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "旧词",
            items: [Hit(note.NoteId, note.Title, "服务器旧原稿里的旧词", ("body", "正文", 1))],
            totalCount: 1,
            totalPages: 1));
        handler.EnqueuePage(Page(
            query: "新词",
            items: [],
            totalCount: 0,
            totalPages: 0));
        handler.EnqueuePage(Page(
            query: "再次更新词",
            items: [],
            totalCount: 0,
            totalPages: 0));
        handler.EnqueuePage(Page(
            query: "再次更新词",
            items:
            [
                Hit(note.NoteId, note.Title, "同步后服务器读到再次更新词", ("body", "正文", 1)),
            ],
            totalCount: 1,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));

                    // 1) 服务器仍返回旧稿，但本机待同步内容已删除“旧词”：
                    //    当前设备所见最新文字不得被旧服务器内容冒充命中。
                    searchBox.Text = "旧词";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 1);
                    Assert.Empty(window.SearchResultRowIdsForTest);
                    Assert.Equal(0, results.Items.Count);
                    Assert.Equal(0, window.SearchTotalCountForTest);
                    Assert.DoesNotContain(
                        "0 / 1",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);

                    // 2) 新词只存在本机待同步原稿，仍需出现在联网结果并标状态。
                    searchBox.Text = "新词";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 2);
                    await WaitForAsync(
                        window,
                        () => window.SearchResultRowIdsForTest.Count == 1,
                        "待同步新词进入联网搜索结果");
                    Assert.Equal(
                        [note.NoteId.ToString("D")],
                        window.SearchResultRowIdsForTest);
                    var pendingLabel = window.SearchRowLabelForTest(
                        note.NoteId.ToString("D"));
                    Assert.Contains("正在同步", pendingLabel ?? string.Empty, StringComparison.Ordinal);

                    results.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    Assert.True(openButton.IsEnabled);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == note.NoteId,
                        "从联网待同步命中打开所属本机草稿");

                    // 3) 保存后同一本机版本继续提供最新文字。
                    note = await store.SaveAsync(
                        note.NoteId,
                        note.Title,
                        "保存后的再次更新词");
                    searchBox.Text = "再次更新词";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 3);
                    await WaitForAsync(
                        window,
                        () => window.SearchResultRowIdsForTest.Count == 1,
                        "保存后的待同步文字进入联网搜索结果");
                    Assert.Equal(
                        [note.NoteId.ToString("D")],
                        window.SearchResultRowIdsForTest);
                    Assert.Contains(
                        "正在同步",
                        window.SearchRowLabelForTest(note.NoteId.ToString("D"))
                            ?? string.Empty,
                        StringComparison.Ordinal);

                    // 4) 同步回执追上当前本机版本：服务器返回相同稳定身份，
                    //    仍只有一行且退出待同步呈现。
                    await MarkUploadedAsync(store, note, AccountA);
                    searchBox.Text = "再次更新词";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 4);
                    Assert.Equal(
                        [note.NoteId.ToString("D")],
                        window.SearchResultRowIdsForTest);
                    Assert.DoesNotContain(
                        "正在同步",
                        window.SearchRowLabelForTest(note.NoteId.ToString("D"))
                            ?? string.Empty,
                        StringComparison.Ordinal);
                    Assert.Contains(
                        "已加载 1 / 1 条",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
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

    /// <summary>
    /// A04-06/A04-10：首屏待同步命中替换成同篇本机结果时不得少算服务端
    /// 全组总数；继续加载后仍为原总数、无重复身份，且末尾按钮状态正确。
    /// </summary>
    [Fact]
    public async Task PendingDraftReplacementKeepsServerTotalAcrossLoadedPages()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("甲-待同步分页");
        note = await store.SaveAsync(note.NoteId, note.Title, "旧稿 分页词");
        var uploadedVersionId = note.CurrentVersionId;
        note = await store.SaveAsync(note.NoteId, note.Title, "新稿 分页词");
        await MarkBindingAsync(
            store,
            note.NoteId,
            AccountA,
            uploadedVersionId,
            "Uploaded",
            hasConflict: false,
            currentVersionId: note.CurrentVersionId);

        var firstPageIds = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        var secondPageIds = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        secondPageIds[12] = note.NoteId;
        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "分页词",
            items: firstPageIds
                .Select((id, index) => Hit(
                    id,
                    $"甲-结果一-{index:D2}",
                    "分页词",
                    ("body", "正文", 1)))
                .ToList(),
            totalCount: 40,
            totalPages: 2));
        handler.EnqueuePage(Page(
            query: "分页词",
            page: 2,
            items: secondPageIds
                .Select((id, index) => Hit(
                    id,
                    index == 12 ? note.Title : $"甲-结果二-{index:D2}",
                    index == 12 ? "服务器旧稿 分页词" : "分页词",
                    ("body", "正文", 1)))
                .ToList(),
            totalCount: 40,
            totalPages: 2));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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
                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var moreButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchMoreButton"));

                    searchBox.Text = "分页词";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 21 / 40 条");
                    Assert.Equal(40, window.SearchTotalCountForTest);
                    Assert.Equal(21, window.SearchResultRowIdsForTest.Count);
                    Assert.Single(
                        window.SearchResultRowIdsForTest,
                        id => id == note.NoteId.ToString("D"));
                    Assert.Contains(
                        "正在同步",
                        window.SearchRowLabelForTest(note.NoteId.ToString("D"))
                            ?? string.Empty,
                        StringComparison.Ordinal);
                    Assert.True(moreButton.IsEnabled);
                    Assert.Equal(Visibility.Visible, moreButton.Visibility);

                    moreButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 40 / 40 条");
                    Assert.Equal(40, window.SearchTotalCountForTest);
                    Assert.Equal(40, window.SearchResultRowIdsForTest.Count);
                    Assert.Equal(
                        window.SearchResultRowIdsForTest.Count,
                        window.SearchResultRowIdsForTest.Distinct(StringComparer.Ordinal).Count());
                    Assert.Single(
                        window.SearchResultRowIdsForTest,
                        id => id == note.NoteId.ToString("D"));
                    Assert.Equal(Visibility.Collapsed, moreButton.Visibility);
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

    /// <summary>
    /// A04-06/A04-10：待同步稿已删除旧词、服务器旧命中只落在未加载后页时，
    /// 首屏先保留未知总数；实际到达后页时撤下旧行并且只减一次，不能把同一
    /// 身份在后续页重复扣减。
    /// </summary>
    [Fact]
    public async Task PendingDraftOnLaterPageIsWithdrawnOnceFromEffectiveTotal()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("甲-后页旧稿");
        note = await store.SaveAsync(note.NoteId, note.Title, "旧稿里的旧词");
        var uploadedVersionId = note.CurrentVersionId;
        note = await store.SaveAsync(note.NoteId, note.Title, "新稿已经删掉该命中");
        await MarkBindingAsync(
            store,
            note.NoteId,
            AccountA,
            uploadedVersionId,
            "Uploaded",
            hasConflict: false,
            currentVersionId: note.CurrentVersionId);

        var firstPageIds = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "旧词",
            items: firstPageIds
                .Select((id, index) => Hit(
                    id,
                    $"甲-后页结果-{index:D2}",
                    "旧词",
                    ("body", "正文", 1)))
                .ToList(),
            totalCount: 21,
            totalPages: 2));
        handler.EnqueuePage(Page(
            query: "旧词",
            page: 2,
            items: [Hit(note.NoteId, note.Title, "服务器旧稿里的旧词", ("body", "正文", 1))],
            totalCount: 21,
            totalPages: 2));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var moreButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchMoreButton"));

                    searchBox.Text = "旧词";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 20 / 21 条");
                    Assert.Equal(21, window.SearchTotalCountForTest);
                    Assert.DoesNotContain(
                        note.NoteId.ToString("D"),
                        window.SearchResultRowIdsForTest);
                    Assert.Equal(Visibility.Visible, moreButton.Visibility);

                    moreButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 20 / 20 条");
                    Assert.Equal(20, window.SearchTotalCountForTest);
                    Assert.Equal(20, window.SearchResultRowIdsForTest.Count);
                    Assert.DoesNotContain(
                        note.NoteId.ToString("D"),
                        window.SearchResultRowIdsForTest);
                    Assert.Equal(Visibility.Collapsed, moreButton.Visibility);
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

    /// <summary>
    /// A04-07：本机保留的冲突待确认改动可被断网缓存搜索命中，行内明确标
    /// “冲突待确认 · 待确认改动”；用真实结果行和打开按钮进入该篇后，普通
    /// 用户界面必须显示两侧语义选择，而不是暴露版本或 Head 控件。
    /// </summary>
    [Fact]
    public async Task OfflineConflictHitOpensSemanticConflictChoices()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("甲-冲突待确认");
        note = await store.SaveAsync(note.NoteId, note.Title, "周五 冲突待确认词");
        var currentVersionId = Guid.NewGuid();
        var conflictVersionId = Guid.NewGuid();
        await MarkBindingAsync(
            store,
            note.NoteId,
            AccountA,
            conflictVersionId,
            "Conflict",
            hasConflict: true,
            currentVersionId: currentVersionId);

        var handler = new SearchHandler();
        handler.EnqueueNetworkFailure();
        handler.EnqueueVersions(
            note.NoteId,
            ServerVersion(
                note.NoteId,
                currentVersionId,
                isCurrent: true,
                hasConflict: false,
                phase: "Uploaded"),
            ServerVersion(
                note.NoteId,
                conflictVersionId,
                isCurrent: false,
                hasConflict: true,
                phase: "Conflict"));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));

                    searchBox.Text = "冲突待确认词";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已断网 · 仅搜索本机缓存");
                    Assert.Equal(
                        [note.NoteId.ToString("D")],
                        window.SearchResultRowIdsForTest);
                    Assert.Contains(
                        "冲突待确认",
                        window.SearchRowLabelForTest(note.NoteId.ToString("D"))
                            ?? string.Empty,
                        StringComparison.Ordinal);
                    Assert.Contains(
                        "待确认改动",
                        window.SearchRowLabelForTest(note.NoteId.ToString("D"))
                            ?? string.Empty,
                        StringComparison.Ordinal);

                    results.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == note.NoteId
                              && window.CloudPanelVisibleForTest
                              && window.ConflictChoiceVisibleForTest,
                        "冲突命中显示语义化两侧选择");
                    Assert.Null(window.FindName("VersionsBox"));
                    Assert.Null(window.FindName("CloudVersionsList"));
                    Assert.Null(window.FindName("CloudArtifactsList"));
                    Assert.Contains(
                        "请选择服务器当前内容或此设备的改动",
                        window.CloudStatusForTest,
                        StringComparison.Ordinal);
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

    /// <summary>
    /// A04-06：同一 store 中乙有同 serverNoteId 的较新恢复副本时，甲从服务器
    /// 命中打开仍必须落到甲已绑定笔记，不能被全局“最新副本”查找带到乙。
    /// </summary>
    [Fact]
    public async Task SearchOpenNeverUsesAnotherAccountsNewerCopyOfTheSameServerNote()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var accountALocal = await store.CreateAsync("甲-同身份副本");
        accountALocal = await store.SaveAsync(
            accountALocal.NoteId,
            accountALocal.Title,
            "甲账号绑定的同名服务器笔记");
        await MarkUploadedAsync(store, accountALocal, AccountA);

        var accountBImport = await store.ImportServerRestoreAsync(
            CreateServerRestorePackage(
                accountALocal.NoteId,
                Guid.NewGuid(),
                "乙-同 serverNoteId 恢复副本",
                "乙账号更晚编辑的同身份副本",
                AccountB,
                DateTimeOffset.UtcNow.AddHours(1)));
        Assert.NotEqual(accountALocal.NoteId, accountBImport.NoteId);
        var legacyImport = await store.ImportServerRestoreAsync(
            CreateServerRestorePackage(
                accountALocal.NoteId,
                Guid.NewGuid(),
                "无归属旧恢复副本",
                "旧版本没有服务器或账号 provenance",
                accountId: null,
                DateTimeOffset.UtcNow.AddHours(2)));
        Assert.NotEqual(accountALocal.NoteId, legacyImport.NoteId);

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "同名",
            items:
            [
                Hit(accountALocal.NoteId, "甲-同身份副本", "服务器命中", ("body", "正文", 1)),
            ],
            totalCount: 1,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var searchBox = Assert.IsType<TextBox>(
                        window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));

                    searchBox.Text = "同名";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 1 / 1 条");
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == accountALocal.NoteId,
                        "打开甲账号同 serverNoteId 的绑定副本");
                    Assert.NotEqual(accountBImport.NoteId, window.CurrentNoteIdForTest);
                    Assert.NotEqual(legacyImport.NoteId, window.CurrentNoteIdForTest);
                    Assert.Equal(
                        accountALocal.NoteId,
                        await store.FindLocalNoteIdForCloudScopeAsync(
                            accountALocal.NoteId,
                            Scope(AccountA).ServerUrl,
                            AccountA));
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

    /// <summary>
    /// A04-03：搜索控件切换查询时，先发的一页在新结果之后才返回。
    /// 迟到响应不得覆盖当前结果、状态或“加载更多”的查询归属。
    /// </summary>
    [Fact]
    public async Task SwitchingQueryWhileAnOlderPageIsInFlightKeepsNewResultsAndPages()
    {
        var oldIds = Enumerable.Range(0, 40).Select(_ => Guid.NewGuid()).ToArray();
        var newIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var handler = new LateSearchHandler(
            oldPageOne: Page(
                query: "旧查询",
                items: oldIds.Take(20)
                    .Select((id, index) => Hit(id, $"旧-{index:D2}", "旧查询命中", ("body", "正文", 1)))
                    .ToList(),
                totalCount: 40,
                totalPages: 2),
            oldPageTwo: Page(
                query: "旧查询",
                items: oldIds.Skip(20)
                    .Select((id, index) => Hit(id, $"旧-{index + 20:D2}", "旧查询命中", ("body", "正文", 1)))
                    .ToList(),
                page: 2,
                totalCount: 40,
                totalPages: 2),
            newPageOne: Page(
                query: "新查询",
                items:
                [
                    Hit(newIds[0], "新-01", "新查询命中 A", ("body", "正文", 1)),
                    Hit(newIds[1], "新-02", "新查询命中 B", ("body", "正文", 1)),
                ],
                totalCount: 42,
                totalPages: 3),
            newPageTwo: Page(
                query: "新查询",
                items: [Hit(newIds[2], "新-03", "新查询命中 C", ("body", "正文", 1))],
                page: 2,
                totalCount: 42,
                totalPages: 3));

        var (store, _, _, _) = await StoreWithLocalCopiesAsync();
        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var box = Assert.IsType<TextBox>(window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(window.FindName("ServerSearchButton"));
                    var moreButton = Assert.IsType<Button>(window.FindName("ServerSearchMoreButton"));

                    // 1) 真实搜索按钮发起旧查询；第 1 页立即返回。
                    box.Text = "旧查询";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 20 / 40 条");
                    Assert.True(window.SearchMoreVisibleForTest);

                    // 2) 旧查询第 2 页先发并挂起。
                    moreButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForRequestCountAsync(handler, 2);
                    Assert.Equal(
                        ("旧查询", "2"),
                        (handler.Requests[1].Query, handler.Requests[1].Page));

                    // 3) 旧页仍在加载时搜索按钮已禁用，切换只能来自真实文本框回车；
                    //    新查询先完成。
                    box.Text = "新查询";
                    Assert.False(searchButton.IsEnabled);
                    RaiseEnter(window, box);
                    await WaitForStatusAsync(window, "已加载 2 / 42 条");
                    Assert.Equal(
                        new[] { newIds[0].ToString("D"), newIds[1].ToString("D") },
                        window.SearchItemsForTest.Select(item => item.Id));
                    Assert.True(window.SearchMoreVisibleForTest);
                    Assert.False(window.SearchRetryVisibleForTest);

                    // 4) 迟到的旧查询第 2 页返回：等待窗口真正处置完该请求，
                    //    再按完整有序 ID 检查当前结果、状态与控件行。
                    handler.ReleaseOldPageTwo();
                    await handler.OldResponseDelivered.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    await WaitForSettledSearchRequestsAsync(window, 3);
                    Assert.Equal(1, window.DiscardedSearchResponsesForTest);
                    Assert.Equal(
                        new[] { newIds[0].ToString("D"), newIds[1].ToString("D") },
                        window.SearchItemsForTest.Select(item => item.Id).ToArray());
                    Assert.Equal(
                        new[] { newIds[0].ToString("D"), newIds[1].ToString("D") },
                        window.SearchResultRowIdsForTest);
                    Assert.Equal(2, window.SearchItemsForTest.Count);
                    Assert.Contains("已加载 2 / 42 条", window.SearchStatusForTest, StringComparison.Ordinal);
                    Assert.True(window.SearchMoreVisibleForTest);
                    Assert.False(window.SearchRetryVisibleForTest);

                    // 5) 下一页必须仍属新查询，并只追加新查询的第 2 页。
                    moreButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 3 / 42 条");
                    Assert.Contains("第 2 页", window.SearchStatusForTest, StringComparison.Ordinal);
                    Assert.Equal(3, window.SearchItemsForTest.Count);
                    Assert.Equal(
                        new[]
                        {
                            newIds[0].ToString("D"),
                            newIds[1].ToString("D"),
                            newIds[2].ToString("D"),
                        },
                        window.SearchItemsForTest.Select(item => item.Id).ToArray());
                    Assert.Equal(
                        new[]
                        {
                            newIds[0].ToString("D"),
                            newIds[1].ToString("D"),
                            newIds[2].ToString("D"),
                        },
                        window.SearchResultRowIdsForTest);
                    var requests = handler.Requests;
                    Assert.Equal(4, requests.Count);
                    Assert.Equal(("旧查询", "1"), (requests[0].Query, requests[0].Page));
                    Assert.Equal(("旧查询", "2"), (requests[1].Query, requests[1].Page));
                    Assert.Equal(("新查询", "1"), (requests[2].Query, requests[2].Page));
                    Assert.Equal(("新查询", "2"), (requests[3].Query, requests[3].Page));
                    Assert.All(requests, request => Assert.Equal("note", request.Scope));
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

    /// <summary>
    /// A04-04：用真实结果列表、打开按钮和返回按钮走一遍。返回时必须保留
    /// 原选中结果、查询/匹配/排序条件、已加载三页的完整有序身份，以及
    /// 搜索结果列表和笔记列表的实际滚动视口。
    /// </summary>
    [Fact]
    public async Task SearchOpenAndReturnRestoreSelectedHitAndRealViewportsAcrossThreeLoadedPages()
    {
        var (store, bodyNote, transcriptNote, _) = await StoreWithLocalCopiesAsync();
        for (var index = 0; index < 24; index++)
        {
            await store.CreateAsync($"列表-{index:D2}");
        }

        var pageOneIds = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        var pageTwoIds = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        pageTwoIds[5] = bodyNote;
        var pageThreeIds = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        pageThreeIds[2] = transcriptNote;
        var handler = new SearchHandler();
        var pageOne = Page(
            query: "梯度",
            match: "any",
            sort: "recent_created",
            items: pageOneIds
                .Select((id, index) => Hit(
                    id,
                    $"结果一-{index:D2}",
                    "……梯度下降……",
                    ("body", "正文", 1)))
                .ToList(),
            totalCount: 45,
            totalPages: 3);
        var pageTwo = Page(
            query: "梯度",
            match: "any",
            sort: "recent_created",
            page: 2,
            items: pageTwoIds
                .Select((id, index) => Hit(
                    id,
                    index == 5 ? "甲-材料命中" : $"结果二-{index:D2}",
                    "……梯度……",
                    ("body", "正文", 1)))
                .ToList(),
            totalCount: 45,
            totalPages: 3);
        var pageThree = Page(
            query: "梯度",
            match: "any",
            sort: "recent_created",
            page: 3,
            items: pageThreeIds
                .Select((id, index) => Hit(
                    id,
                    index == 2 ? "甲-材料命中" : $"结果三-{index:D2}",
                    "……梯度……",
                    ("body", "正文", 1)))
                .ToList(),
            totalCount: 45,
            totalPages: 3);
        handler.EnqueuePage(pageOne);
        handler.EnqueuePage(pageTwo);
        handler.EnqueuePage(pageThree);

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var expander = Assert.IsType<Expander>(
                        window.FindName("ServerSearchExpander"));
                    expander.IsExpanded = true;
                    var resultsList = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var notesList = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var moreButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchMoreButton"));
                    var returnButton = Assert.IsType<Button>(
                        window.FindName("SearchReturnButton"));

                    Assert.Equal(20, await window.SearchForTestAsync(
                        "梯度",
                        "any",
                        "recent_created"));
                    moreButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 40 / 45 条");
                    Assert.True(window.SearchMoreVisibleForTest);
                    moreButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 45 / 45 条");
                    Assert.False(window.SearchMoreVisibleForTest);

                    var allIds = pageOneIds
                        .Concat(pageTwoIds)
                        .Concat(pageThreeIds)
                        .Select(id => id.ToString("D"))
                        .ToArray();
                    Assert.Equal(allIds, window.SearchResultRowIdsForTest);

                    var resultsScroll = FindVisualChild<ScrollViewer>(resultsList)
                        ?? throw new Xunit.Sdk.XunitException("搜索结果列表缺少滚动容器。");
                    var notesScroll = FindVisualChild<ScrollViewer>(notesList)
                        ?? throw new Xunit.Sdk.XunitException("笔记列表缺少滚动容器。");
                    await PumpAsync(window, 100);
                    notesScroll.ScrollToVerticalOffset(320);
                    resultsScroll.ScrollToVerticalOffset(12);
                    await PumpAsync(window, 100);
                    Assert.True(
                        resultsScroll.VerticalOffset > 0,
                        "搜索结果列表需要非零视口才能验证返回位置。");
                    Assert.True(
                        notesScroll.VerticalOffset > 0,
                        "笔记列表需要非零视口才能验证返回位置。");

                    resultsList.SelectedIndex = 25;
                    await PumpAsync(window, 100);
                    Assert.Equal(bodyNote.ToString("D"), window.SelectedSearchResultIdForTest);
                    Assert.Contains(
                        "正文",
                        window.SearchRowLabelForTest(bodyNote.ToString("D"))
                            ?? string.Empty,
                        StringComparison.Ordinal);
                    var resultsOffsetBeforeOpen = resultsScroll.VerticalOffset;
                    var notesOffsetBeforeOpen = notesScroll.VerticalOffset;

                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == bodyNote
                              && window.SearchNoticeForTest is not null,
                        "打开搜索结果并应用正文定位");
                    Assert.Equal(Visibility.Visible, returnButton.Visibility);

                    handler.EnqueuePage(pageOne);
                    handler.EnqueueFailure(HttpStatusCode.ServiceUnavailable);
                    returnButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 4);
                    Assert.Contains("已加载结果仍保留", window.SearchStatusForTest, StringComparison.Ordinal);
                    Assert.Equal(allIds, window.SearchResultRowIdsForTest);
                    Assert.Equal(bodyNote.ToString("D"), window.SelectedSearchResultIdForTest);

                    handler.EnqueuePage(pageOne);
                    handler.EnqueuePage(pageTwo);
                    var newestThirdPage = pageThree.Data!.Items.ToArray();
                    newestThirdPage[2] = Hit(
                        transcriptNote, "甲-材料命中", "……第三页更新后的梯度……", ("body", "正文", 1));
                    handler.EnqueuePage(Page(
                        query: "梯度", items: newestThirdPage, page: 3,
                        totalCount: 45, totalPages: 3, match: "any", sort: "recent_created"));
                    var retry = Assert.IsType<Button>(window.FindName("ServerSearchMoreRetryButton"));
                    Assert.True(retry.IsVisible && retry.IsEnabled);
                    retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSettledSearchRequestsAsync(window, 5);

                    Assert.Equal(bodyNote.ToString("D"), window.SelectedSearchResultIdForTest);
                    Assert.Equal("梯度", window.SearchQueryForTest);
                    var matchBox = Assert.IsType<System.Windows.Controls.ComboBox>(
                        window.FindName("ServerSearchMatchBox"));
                    var sortBox = Assert.IsType<System.Windows.Controls.ComboBox>(
                        window.FindName("ServerSearchSortBox"));
                    Assert.Equal(1, matchBox.SelectedIndex);
                    Assert.Equal(2, sortBox.SelectedIndex);
                    Assert.InRange(
                        Math.Abs(
                            window.SearchResultsScrollOffsetForTest
                            - resultsOffsetBeforeOpen),
                        0d,
                        0.51d);
                    Assert.InRange(
                        Math.Abs(
                            window.NotesListScrollOffsetForTest
                            - notesOffsetBeforeOpen),
                        0d,
                        1d);
                    Assert.Equal(allIds, window.SearchResultRowIdsForTest);
                    Assert.Equal(45, window.SearchItemsForTest.Count);
                    Assert.Contains("第三页更新后的梯度",
                        window.SearchRowLabelForTest(transcriptNote.ToString("D")), StringComparison.Ordinal);
                    Assert.Contains(
                        "已加载 45 / 45 条",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    Assert.Equal(new[] { "1", "2", "3", "1", "2", "1", "2", "3" },
                        handler.SearchRequests.Select(request => request.Page));
                    Assert.All(handler.SearchRequests, request =>
                        Assert.Equal(("梯度", "any", "recent_created"), (request.Query, request.Match, request.Sort)));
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

    /// <summary>
    /// A04-09：搜索打开的命中必须落在真实正文段落；阅读期间同篇有效内容
    /// 更新后，保留页签/相邻上下文并撤回旧高亮，分别给出“该处已更新”与
    /// “该段已删除”。返回时按原条件重新读取结果。
    /// </summary>
    [Fact]
    public async Task SearchOpenLandsOnCurrentParagraphAndWithdrawsStaleHighlightAfterUpdates()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();

        var background = string.Join(
            "\n",
            Enumerable.Range(0, 30).Select(index => $"背景段落 {index:D2}"));
        var note = await store.CreateAsync("更新中的命中");
        note = await store.SaveAsync(note.NoteId, note.Title, background);
        await using (var image = new MemoryStream(PhotoBytes()))
        {
            note = await store.AddMaterialsAsync(
                note.NoteId,
                [
                    new LocalNoteMaterialInput(
                        image,
                        "上下文照片.png",
                        LocalNoteMaterialKind.Photo,
                        "image/png"),
                ]);
        }

        var marker = NativeNoteDocumentLayout.CreateMarker(
            note.Materials.First(material => material.Kind == LocalNoteMaterialKind.Photo)
                .MaterialId);
        note = await store.SaveAsync(
            note.NoteId,
            note.Title,
            $"{background}\n\n{marker}\n\n梯度下降用于训练\n\n结尾段落");
        var noteId = note.NoteId;

        var stillMatching = await store.CreateAsync("相邻命中");
        stillMatching = await store.SaveAsync(stillMatching.NoteId, stillMatching.Title, "梯度方法");
        var neighboringHit = Hit(stillMatching.NoteId, stillMatching.Title, "梯度方法", ("body", "正文", 1));

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "梯度",
            items:
            [
                Hit(noteId, "更新中的命中", "……梯度下降……", ("body", "正文", 1)),
                neighboringHit,
            ],
            totalCount: 2,
            totalPages: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    var expander = Assert.IsType<Expander>(
                        window.FindName("ServerSearchExpander"));
                    expander.IsExpanded = true;
                    var results = Assert.IsType<ListBox>(
                        window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchOpenButton"));
                    var returnButton = Assert.IsType<Button>(
                        window.FindName("SearchReturnButton"));

                    Assert.Equal(2, await window.SearchForTestAsync("梯度"));
                    results.SelectedIndex = 0;
                    await PumpAsync(window, 50);
                    openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == noteId
                              && window.SearchNoticeForTest is not null,
                        "打开更新中的命中");
                    await PumpAsync(window, 100);

                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains(
                        "已在本机正文的对应段落中定位并选中关键词",
                        notice,
                        StringComparison.Ordinal);
                    Assert.True(
                        window.DocumentScrollOffsetForTest > 0,
                        "命中段落在视口下方，打开后应实际滚动正文。");

                    var flowPanel = Assert.IsType<StackPanel>(
                        window.FindName("DocumentFlowPanel"));
                    var editors = flowPanel.Children.OfType<TextBox>().ToArray();
                    var hitEditor = Assert.Single(
                        editors,
                        editor => editor.Text.Contains("梯度", StringComparison.Ordinal));
                    Assert.Equal("梯度", hitEditor.SelectedText);

                    // 1) 最新内容重新载入但关键词仍在：仍定位到最新段落并高亮。
                    hitEditor.Text = hitEditor.Text.Replace(
                        "结尾段落",
                        "更新后的结尾段落",
                        StringComparison.Ordinal);
                    await PumpAsync(window, 80);
                    Assert.True(
                        await window.OpenNoteForTestAsync(noteId),
                        "应能重新载入同一篇笔记的最新本机内容。");
                    await PumpAsync(window, 150);
                    notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains(
                        "已按最新内容重新定位并选中关键词",
                        notice,
                        StringComparison.Ordinal);
                    hitEditor = Assert.Single(
                        Assert.IsType<StackPanel>(
                                window.FindName("DocumentFlowPanel"))
                            .Children
                            .OfType<TextBox>(),
                        editor => editor.Text.Contains("梯度", StringComparison.Ordinal));
                    Assert.Equal("梯度", hitEditor.SelectedText);
                    Assert.Contains(
                        "更新后的结尾段落",
                        hitEditor.Text,
                        StringComparison.Ordinal);

                    // 2) 同段内替换命中词：段落仍在，撤回过期高亮。
                    hitEditor.Text = hitEditor.Text.Replace(
                        "梯度下降",
                        "反向传播",
                        StringComparison.Ordinal);
                    await PumpAsync(window, 120);
                    notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("该处已更新", notice, StringComparison.Ordinal);
                    Assert.DoesNotContain("已选中关键词", notice, StringComparison.Ordinal);
                    Assert.Equal(0, hitEditor.SelectionLength);
                    Assert.Contains("结尾段落", hitEditor.Text, StringComparison.Ordinal);

                    // 3) 删除整段：保留相邻段落，并明确告知该段已删除。
                    hitEditor.Text = hitEditor.Text.Replace(
                        "反向传播用于训练\n\n",
                        string.Empty,
                        StringComparison.Ordinal);
                    await PumpAsync(window, 120);
                    notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("该段已删除", notice, StringComparison.Ordinal);
                    Assert.Contains("结尾段落", hitEditor.Text, StringComparison.Ordinal);
                    Assert.Equal(0, hitEditor.SelectionLength);

                    // 4) 服务端重新索引后，返回时原命中退出，仍匹配的相邻篇保留。
                    handler.EnqueuePage(Page(query: "梯度", items: [neighboringHit], totalCount: 1));
                    returnButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => !window.SearchReturnVisibleForTest,
                        "返回搜索结果");
                    await WaitForSettledSearchRequestsAsync(window, 2);
                    Assert.Equal(stillMatching.NoteId.ToString("D"), Assert.Single(window.SearchResultRowIdsForTest));
                    Assert.Equal(1, window.SearchTotalCountForTest);
                    Assert.Equal("梯度", window.SearchQueryForTest);
                    Assert.True(Assert.IsType<TextBox>(window.FindName("ServerSearchBox")).IsKeyboardFocused);
                    Assert.Equal(new[] { "1", "1" }, handler.SearchRequests.Select(request => request.Page));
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
    public async Task OpeningAnAlreadyStaleBodyHitDoesNotHighlightTheOldSnippet()
    {
        const string currentBody = "反向传播用于训练";
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();
        var note = await store.CreateAsync("过期命中");
        await store.SaveAsync(note.NoteId, note.Title, currentBody);

        var handler = new SearchHandler();
        handler.EnqueuePage(Page(
            query: "梯度",
            items: [Hit(note.NoteId, note.Title, "……梯度……", ("body", "正文", 1))],
            totalCount: 1));

        await using var provider = Services(store, handler, () => Scope(AccountA));
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.IsType<Expander>(window.FindName("ServerSearchExpander")).IsExpanded = true;
                    var results = Assert.IsType<ListBox>(window.FindName("ServerSearchResultsList"));
                    var open = Assert.IsType<Button>(window.FindName("ServerSearchOpenButton"));

                    Assert.Equal(1, await window.SearchForTestAsync("梯度"));
                    results.SelectedIndex = 0;
                    Assert.True(open.IsEnabled);
                    open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => window.CurrentNoteIdForTest == note.NoteId && window.SearchNoticeForTest is not null,
                        "打开已过期的正文命中");

                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("该处已更新", notice, StringComparison.Ordinal);
                    Assert.Contains("未高亮过期位置", notice, StringComparison.Ordinal);
                    var document = Assert.IsType<StackPanel>(window.FindName("DocumentFlowPanel"));
                    var editor = Assert.Single(document.Children.OfType<TextBox>());
                    Assert.Equal(currentBody, editor.Text);
                    Assert.Equal(0, editor.SelectionLength);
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

    /// <summary>
    /// A04-10：放弃的旧查询第 2 页即使带回业务失败，也不得进入当前查询的
    /// 结果、状态、控件或失败日志；新查询仍按完整有序 ID 可继续翻页。
    /// </summary>
    [Fact]
    public async Task LateDomainFailureFromAbandonedPageIsNeitherLoggedNorRendered()
    {
        var oldIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var newIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var handler = new LateSearchHandler(
            oldPageOne: Page(
                query: "旧查询",
                items:
                [
                    Hit(oldIds[0], "旧-01", "旧查询命中", ("body", "正文", 1)),
                    Hit(oldIds[1], "旧-02", "旧查询命中", ("body", "正文", 1)),
                ],
                totalCount: 40,
                totalPages: 2),
            oldPageTwo: Page(
                query: "旧查询",
                items: [],
                page: 2,
                totalCount: 0,
                totalPages: 0,
                failure: new SearchGroupFailure
                {
                    Code = "SEARCH_TEMPORARILY_UNAVAILABLE",
                    CorrelationId = "corr-old-page",
                    Message = "旧查询第 2 页暂时不可用。",
                    Retryable = true,
                }),
            newPageOne: Page(
                query: "新查询",
                items:
                [
                    Hit(newIds[0], "新-01", "新查询命中 A", ("body", "正文", 1)),
                    Hit(newIds[1], "新-02", "新查询命中 B", ("body", "正文", 1)),
                ],
                totalCount: 42,
                totalPages: 3),
            newPageTwo: Page(
                query: "新查询",
                items: [Hit(Guid.NewGuid(), "新-03", "新查询命中 C", ("body", "正文", 1))],
                page: 2,
                totalCount: 42,
                totalPages: 3));

        var (store, _, _, _) = await StoreWithLocalCopiesAsync();
        await using var provider = Services(store, handler, () => Scope(AccountA));
        var previous = SwapServices(provider);
        var journal = new NoteSearchFailureLog(
            Path.Combine(store.Root, "search-failures.jsonl"));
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

                    var box = Assert.IsType<TextBox>(window.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchButton"));
                    var moreButton = Assert.IsType<Button>(
                        window.FindName("ServerSearchMoreButton"));

                    box.Text = "旧查询";
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForStatusAsync(window, "已加载 2 / 40 条");
                    moreButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForRequestCountAsync(handler, 2);

                    box.Text = "新查询";
                    RaiseEnter(window, box);
                    await WaitForStatusAsync(window, "已加载 2 / 42 条");

                    handler.ReleaseOldPageTwo();
                    await WaitForSettledSearchRequestsAsync(window, 3);
                    Assert.Equal(1, window.DiscardedSearchResponsesForTest);
                    Assert.Equal(
                        new[] { newIds[0].ToString("D"), newIds[1].ToString("D") },
                        window.SearchItemsForTest.Select(item => item.Id).ToArray());
                    Assert.Equal(
                        new[] { newIds[0].ToString("D"), newIds[1].ToString("D") },
                        window.SearchResultRowIdsForTest);
                    Assert.Contains(
                        "已加载 2 / 42 条",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    Assert.DoesNotContain(
                        "旧查询",
                        window.SearchStatusForTest,
                        StringComparison.Ordinal);
                    Assert.False(window.SearchRetryVisibleForTest);
                    Assert.Empty(await journal.ReadAsync());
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

    /// <summary>
    /// e139：服务端没有内容编辑时钟时，搜索行必须明示「编辑时间未知」；
    /// 已知编辑时间的行不得误标。
    /// </summary>
    [Fact]
    public async Task SearchRowsShowUnknownEditTimeOnlyWhenServerOmitsUpdatedAt()
    {
        var (store, unknownNote, knownNote, _) = await StoreWithLocalCopiesAsync();
        var handler = new SearchHandler();
        var unknown = Hit(unknownNote, "混排·甲二", "混排词 甲二", ("body", "正文", 1));
        unknown.UpdatedAt = null;
        var known = Hit(knownNote, "混排·甲一", "混排词 甲一", ("body", "正文", 1));
        known.UpdatedAt = DateTimeOffset.Parse("2026-09-18T00:00:00Z");
        handler.EnqueuePage(Page(
            query: "混排词",
            items: [known, unknown],
            totalCount: 2,
            totalPages: 1,
            sort: "recent_edited"));

        await using var provider = Services(store, handler, () => Scope(AccountA));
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

                    Assert.True(
                        await window.SearchForTestAsync("混排词", "all", "recent_edited") == 2,
                        window.SearchStatusForTest);
                    var unknownLabel = window.SearchRowLabelForTest(unknownNote.ToString("D"));
                    var knownLabel = window.SearchRowLabelForTest(knownNote.ToString("D"));
                    Assert.NotNull(unknownLabel);
                    Assert.Contains("编辑时间未知", unknownLabel, StringComparison.Ordinal);
                    Assert.DoesNotContain(
                        "编辑时间未知",
                        knownLabel ?? string.Empty,
                        StringComparison.Ordinal);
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

    /// <summary>
    /// Creates real local notes and returns their local ids; the search hits use
    /// these ids because an already-uploaded note keeps its server identity locally.
    /// The transcription note also carries a recording material so a transcript
    /// hit can land on a real material card.
    /// </summary>
    private async Task<(LocalNoteStore Store, Guid BodyNote, Guid TranscriptNote, Guid SpareNote)>
        StoreWithLocalCopiesAsync()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        await store.EnsureInitializedAsync();

        var body = await store.CreateAsync("甲-正文命中");
        body = await store.SaveAsync(body.NoteId, body.Title, "梯度下降用于训练");

        var transcript = await store.CreateAsync("甲-材料命中");
        transcript = await store.SaveAsync(transcript.NoteId, transcript.Title, "见录音转写");
        await using (var audio = new MemoryStream(RecordingBytes()))
        {
            transcript = await store.AddMaterialsAsync(
                transcript.NoteId,
                [
                    new LocalNoteMaterialInput(
                        audio,
                        "录音-001.wav",
                        LocalNoteMaterialKind.Recording,
                        "audio/wav",
                        DurationMilliseconds: 600_000),
                ]);
        }

        var spare = await store.CreateAsync("甲-第三篇");
        spare = await store.SaveAsync(spare.NoteId, spare.Title, "梯度准备");

        return (store, body.NoteId, transcript.NoteId, spare.NoteId);
    }

    private static byte[] RecordingBytes()
    {
        var bytes = new byte[3200];
        bytes[0] = (byte)'R';
        bytes[1] = (byte)'I';
        bytes[2] = (byte)'F';
        bytes[3] = (byte)'F';
        return bytes;
    }

    private ServiceProvider Services(
        LocalNoteStore store,
        HttpMessageHandler handler,
        Func<CloudNoteAccountScope?> account)
    {
        var api = new ApiClient(() => handler);
        var recording = new WindowsRecordingService(
            store,
            new NoopCaptureFactory(),
            Path.Combine(_root, "recordings"));
        var cloud = new CloudNoteMaterialService(api, store, account);
        return new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .BuildServiceProvider();
    }

    private static CloudNoteAccountScope Scope(string accountId)
        => new("http://127.0.0.1:5858", accountId);

    private static IServiceProvider? SwapServices(IServiceProvider? provider)
    {
        var property = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)property.GetValue(null);
        property.SetValue(null, provider);
        return previous;
    }

    private static void Close(Window window)
    {
        typeof(NativeNotesWindow)
            .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, true);
        window.Close();
    }

    private static SearchResult Hit(
        Guid id,
        string title,
        string snippet,
        (string Field, string Label, int? Index) location)
        => HitSources(id, title, snippet, location);

    private static SearchResult HitSources(
        Guid id,
        string title,
        string snippet,
        params (string Field, string Label, int? Index)[] locations)
        => new()
        {
            Domain = "note",
            FieldLocations = locations
                .Select(location => new SearchFieldLocation
                {
                    Field = location.Field,
                    Index = location.Index,
                    Label = location.Label,
                })
                .ToList(),
            Id = id.ToString("D"),
            MatchedFields = locations.Select(location => location.Field).ToList(),
            ModuleName = "notes",
            Snippet = snippet,
            Title = title,
            Type = "note",
            Url = $"/native-notes?note={id:D}",
        };

    private static void AssertBodyScopeCopy(string text, string state)
    {
        Assert.False(
            string.IsNullOrWhiteSpace(text),
            $"{state}的内容范围说明不能为空。");
        Assert.Contains("Markdown", text, StringComparison.Ordinal);
        Assert.Contains("图片识别文字与手写识别文字", text, StringComparison.Ordinal);
    }

    private static GlobalSearchResultApiResponse Page(
        string query,
        IReadOnlyList<SearchResult> items,
        int page = 1,
        int pageSize = 20,
        int totalCount = 0,
        int totalPages = 1,
        string match = "all",
        string sort = "relevance",
        SearchGroupFailure? failure = null)
    {
        var group = new SearchGroup
        {
            Domain = "note",
            Failure = failure,
            Items = items.ToList(),
            Label = "笔记",
            TotalCount = totalCount,
        };
        return new GlobalSearchResultApiResponse
        {
            Code = 0,
            Data = new GlobalSearchResult
            {
                GeneratedAt = DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
                Groups = [group],
                Items = items.ToList(),
                Match = match,
                Page = page,
                PageSize = pageSize,
                Query = query,
                Scope = "note",
                Sort = sort,
                TotalCount = totalCount,
                TotalPages = totalPages,
            },
            Message = "ok",
            Timestamp = DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
        };
    }

    private static NoteProcessingStatusDto ProcessingStatus(
        Guid noteId,
        Guid versionId,
        Guid taskId)
    {
        var now = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
        return new NoteProcessingStatusDto
        {
            Artifacts = [],
            Asr = new NoteProcessingChainDto
            {
                CompletedItems = 1,
                Errors = [],
                FailedItems = 0,
                HasResult = true,
                Items = [],
                Kind = NoteProcessingTaskKind.Asr,
                State = NoteProcessingChainState.Succeeded,
                TaskCreated = true,
                TaskId = taskId.ToString("D"),
                TotalItems = 1,
            },
            AutoProcessingEnabled = true,
            AutoStarted = true,
            CreatedAt = now,
            Derived = new NoteProcessingChainDto
            {
                CompletedItems = 0,
                Errors = [],
                FailedItems = 0,
                HasResult = false,
                Items = [],
                Kind = NoteProcessingTaskKind.Derived,
                State = NoteProcessingChainState.NotApplicable,
                TaskCreated = false,
                TotalItems = 0,
            },
            IncrementalScopeSupported = false,
            Issues = [],
            ManualStartAvailable = false,
            NoteId = noteId.ToString("D"),
            ProcessingId = Guid.NewGuid().ToString("D"),
            Scope = "note",
            State = NoteProcessingState.Completed,
            UpdatedAt = now,
            VersionId = versionId.ToString("D"),
        };
    }

    private static NoteAsrSegmentsDto Segments(
        params (int Index, string Transcript)[] segments)
        => new()
        {
            Items = segments
                .Select(segment => new NoteAsrSegmentDto
                {
                    Attempts = [],
                    ChunkIndex = 0,
                    Index = segment.Index,
                    RecordingId = Guid.NewGuid().ToString("D"),
                    RecordingOffsetSamples = 0,
                    RecordingSegment = 1,
                    Samples = 16_000,
                    SourceFileIndex = 0,
                    SourceOffsetSamples = 0,
                    SourcePath = "recording.wav",
                    SourceSha256 = Hash(Encoding.UTF8.GetBytes("recording.wav")),
                    Status = "Succeeded",
                    TimelineOffsetSamples = 0,
                    Transcript = segment.Transcript,
                })
                .ToList(),
            Offset = 0,
            Total = segments.Length,
        };

    private sealed class SearchHandler : HttpMessageHandler
    {
        private readonly Queue<Func<Task<HttpResponseMessage>>> _responses = new();
        private readonly Dictionary<Guid, List<NoteMaterialUploadDto>> _versions = [];
        private NoteProcessingStatusDto? _processingStatus;
        private NoteAsrSegmentsDto? _asrSegments;

        public TaskCompletionSource? HeldResponseStarted { get; private set; }

        public List<(string Path, string Scope, string Query, string Match, string Sort, string Page)> Requests
        {
            get;
        } = [];

        public List<(string Path, string Scope, string Query, string Match, string Sort, string Page)> SearchRequests
            => Requests
                .Where(request => request.Path == "/api/v1/search")
                .ToList();

        public List<string> SearchNoteFields { get; } = [];

        public List<(Guid NoteId, Guid VersionId)> ProcessingRequests { get; } = [];

        public List<(Guid TaskId, int Offset, int Limit)> SegmentRequests { get; } = [];

        public void EnqueuePage(GlobalSearchResultApiResponse response)
            => _responses.Enqueue(() => Task.FromResult(Json(response)));

        public TaskCompletionSource EnqueueHeldPage(GlobalSearchResultApiResponse response)
        {
            var started = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            HeldResponseStarted = started;
            _responses.Enqueue(async () =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return Json(response);
            });
            return release;
        }

        public void EnqueueFailure(HttpStatusCode status, string? correlationId = null)
            => _responses.Enqueue(() =>
            {
                var response = new HttpResponseMessage(status);
                if (correlationId is not null)
                {
                    response.Headers.Add("X-Correlation-Id", correlationId);
                }
                return Task.FromResult(response);
            });

        public void EnqueueNetworkFailure()
            => _responses.Enqueue(() =>
                Task.FromException<HttpResponseMessage>(
                    new HttpRequestException("断网测试：无法连接服务器。")));

        public void EnqueueVersions(
            Guid noteId,
            params NoteMaterialUploadDto[] versions)
            => _versions[noteId] = versions.ToList();

        public void EnqueueProcessingStatus(NoteProcessingStatusDto status)
            => _processingStatus = status;

        public void EnqueueAsrSegments(NoteAsrSegmentsDto segments)
            => _asrSegments = segments;

        /// <summary>
        /// A malformed JSON body: exercises the client-side parse failure path
        /// (HTTP 200 but the payload cannot be read).
        /// </summary>
        public void EnqueueRaw(string body)
            => _responses.Enqueue(() => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                }));

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path != "/api/v1/search")
            {
                if (path == "/api/v1/native-notes/processing"
                    && _processingStatus is not null)
                {
                    var processingQuery = ParseQuery(request.RequestUri.Query);
                    if (Guid.TryParse(
                            processingQuery.GetValueOrDefault("noteId"),
                            out var processingNoteId)
                        && Guid.TryParse(
                            processingQuery.GetValueOrDefault("versionId"),
                            out var processingVersionId))
                    {
                        ProcessingRequests.Add(
                            (processingNoteId, processingVersionId));
                    }
                    return Task.FromResult(Json(
                        new NoteProcessingStatusDtoApiResponse
                        {
                            Code = 0,
                            Data = _processingStatus,
                            Message = "ok",
                            Timestamp = DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
                        }));
                }
                if (path.StartsWith(
                        "/api/v1/native-notes/asr-tasks/",
                        StringComparison.Ordinal)
                    && path.EndsWith("/segments", StringComparison.Ordinal)
                    && _asrSegments is not null)
                {
                    const string prefix = "/api/v1/native-notes/asr-tasks/";
                    var segmentTaskPart = path[prefix.Length..^"/segments".Length];
                    var segmentQuery = ParseQuery(request.RequestUri.Query);
                    var segmentOffset = int.TryParse(
                        segmentQuery.GetValueOrDefault("offset"),
                        out var requestedOffset)
                        ? requestedOffset
                        : 0;
                    var segmentLimit = int.TryParse(
                        segmentQuery.GetValueOrDefault("limit"),
                        out var requestedLimit)
                        ? requestedLimit
                        : 10;
                    if (Guid.TryParse(segmentTaskPart, out var segmentTaskId))
                    {
                        SegmentRequests.Add(
                            (segmentTaskId, segmentOffset, segmentLimit));
                    }
                    return Task.FromResult(Json(
                        new NoteAsrSegmentsDtoApiResponse
                        {
                            Code = 0,
                            Data = new NoteAsrSegmentsDto
                            {
                                Items = _asrSegments.Items
                                    .Skip(segmentOffset)
                                    .Take(segmentLimit)
                                    .ToList(),
                                Offset = segmentOffset,
                                Total = _asrSegments.Total,
                            },
                            Message = "ok",
                            Timestamp = DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
                        }));
                }
                if (TryReadVersionsNoteId(path, out var versionNoteId)
                    && _versions.TryGetValue(versionNoteId, out var versions))
                {
                    return Task.FromResult(Json(
                        new NoteMaterialUploadDtoIReadOnlyListApiResponse
                        {
                            Code = 0,
                            Data = versions.ToList(),
                            Message = "ok",
                            Timestamp = DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
                        }));
                }
                // Only the note search is scripted here; other daemon calls must
                // fail fast instead of consuming a queued search response.
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotImplemented));
            }

            var query = ParseQuery(request.RequestUri!.Query);
            SearchNoteFields.Add(query.GetValueOrDefault("noteFields", string.Empty));
            Requests.Add((
                request.RequestUri.AbsolutePath,
                query.GetValueOrDefault("scope", string.Empty),
                query.GetValueOrDefault("q", string.Empty),
                query.GetValueOrDefault("match", string.Empty),
                query.GetValueOrDefault("sort", string.Empty),
                query.GetValueOrDefault("page", string.Empty)));
            var factory = _responses.Count > 0
                ? _responses.Dequeue()
                : () => Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.NotImplemented));
            return factory();
        }

        private static bool TryReadVersionsNoteId(string path, out Guid noteId)
        {
            noteId = default;
            const string prefix = "/api/v1/native-notes/";
            const string suffix = "/versions";
            if (!path.StartsWith(prefix, StringComparison.Ordinal)
                || !path.EndsWith(suffix, StringComparison.Ordinal))
            {
                return false;
            }

            var value = path[prefix.Length..^suffix.Length];
            return Guid.TryParse(value, out noteId) && noteId != Guid.Empty;
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                values[parts[0]] = parts.Length == 2
                    ? Uri.UnescapeDataString(parts[1])
                    : string.Empty;
            }

            return values;
        }

        private static HttpResponseMessage Json<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(
                        value,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    Encoding.UTF8,
                    "application/json"),
            };
    }

    private static async Task MarkUploadedAsync(
        LocalNoteStore store,
        LocalNoteDocument note,
        string accountId)
        => await MarkBindingAsync(
            store,
            note.NoteId,
            accountId,
            note.CurrentVersionId,
            "Uploaded",
            hasConflict: false,
            currentVersionId: note.CurrentVersionId);

    private static async Task MarkBindingAsync(
        LocalNoteStore store,
        Guid noteId,
        string accountId,
        Guid lastVersionId,
        string phase,
        bool hasConflict,
        Guid? currentVersionId = null)
    {
        await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
        {
            NoteId = noteId,
            ServerUrl = Scope(accountId).ServerUrl,
            AccountId = accountId,
            CurrentVersionId = currentVersionId ?? lastVersionId,
            LastVersionId = lastVersionId,
            Phase = phase,
            HasConflict = hasConflict,
            UpdatedAt = DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
        });
    }

    private static NoteMaterialUploadDto ServerVersion(
        Guid noteId,
        Guid versionId,
        bool isCurrent,
        bool hasConflict,
        string phase)
        => new()
        {
            CreatedAt = DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
            CurrentVersionId = isCurrent ? versionId.ToString("D") : null,
            ExpiresAt = DateTimeOffset.Parse("2099-12-01T00:00:00Z"),
            Files = [],
            HasConflict = hasConflict,
            IsCurrent = isCurrent,
            Limits = new NoteMaterialUploadLimitsDto
            {
                MaxFiles = 100,
                MaxMetadataCharacters = 1_000_000,
                MaxPendingVersions = 100,
                MaxUserReservedBytes = 1_000_000_000,
                MaxVersionBytes = 1_000_000_000,
                MaxVersionsPerUser = 100,
                PartSizeBytes = 1_048_576,
                UploadExpiryHours = 24,
            },
            NoteId = noteId.ToString("D"),
            Phase = phase,
            VersionId = versionId.ToString("D"),
        };

    private static LocalNoteServerRestorePackage CreateServerRestorePackage(
        Guid noteId,
        Guid versionId,
        string title,
        string markdown,
        string? accountId,
        DateTimeOffset contentUpdatedAt,
        string? summary = null,
        string? overview = null,
        IReadOnlyList<string>? tags = null)
    {
        var blockId = Guid.NewGuid().ToString("D");
        var createdAt = DateTimeOffset.Parse("2026-11-01T00:00:00Z");
        var noteJson = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["id"] = noteId.ToString("D"),
            ["revision"] = contentUpdatedAt.ToUnixTimeMilliseconds(),
            ["createdAtMillis"] = createdAt.ToUnixTimeMilliseconds(),
            ["updatedAtMillis"] = contentUpdatedAt.ToUnixTimeMilliseconds(),
            ["title"] = title,
            ["blocks"] = new JsonArray(new JsonObject
            {
                ["id"] = blockId,
                ["kind"] = "markdown",
                ["text"] = markdown,
            }),
        };
        if (summary is not null)
        {
            noteJson["summary"] = summary;
        }
        if (overview is not null)
        {
            noteJson["overview"] = overview;
        }
        if (tags is { Count: > 0 })
        {
            noteJson["tags"] = new JsonArray(tags.Select(tag => JsonValue.Create(tag)).ToArray());
        }
        var noteJsonText = noteJson.ToJsonString(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var inputJson = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["id"] = versionId.ToString("D"),
            ["createdAtMillis"] = createdAt.ToUnixTimeMilliseconds(),
            ["note"] = JsonNode.Parse(noteJsonText),
            ["recordings"] = new JsonArray(),
        }.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var noteBytes = Encoding.UTF8.GetBytes(noteJsonText);
        var markdownBytes = Encoding.UTF8.GetBytes(markdown);
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            versionId = versionId.ToString("D"),
            noteId = noteId.ToString("D"),
            revision = contentUpdatedAt.ToUnixTimeMilliseconds(),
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
            noteJsonText,
            markdown,
            [
                new LocalNoteServerSourceBlock(
                    blockId,
                    "markdown",
                    JsonNode.Parse(noteJsonText)!["blocks"]![0]!.ToJsonString(),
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
                    noteJsonText),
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
            ])
        {
            ServerUrl = accountId is null ? null : Scope(accountId).ServerUrl,
            AccountId = accountId,
        };
        return new LocalNoteServerRestorePackage(
            noteId,
            versionId,
            title,
            markdown,
            [],
            source)
        {
            CreatedAt = createdAt,
            ContentUpdatedAt = contentUpdatedAt,
        };
    }

    private static string Hash(byte[] value)
        => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    /// <summary>
    /// 最小化模拟 API 搜索范围。图片和手写识别字段随正文范围选择，与
    /// <c>NoteSearchProvider.IsSelectedField</c> 的映射保持一致。
    /// </summary>
    private sealed class RecognitionAwareSearchHandler(
        Guid noteId,
        string title) : HttpMessageHandler
    {
        private readonly object _sync = new();
        private readonly List<string> _queries = [];

        public string Markdown { get; set; } = string.Empty;

        public string Summary { get; set; } = string.Empty;

        public string Overview { get; set; } = string.Empty;

        public IReadOnlyList<string> Tags { get; set; } = [];

        public List<(string Field, string Text)> RecognitionFields { get; } = [];

        public IReadOnlyList<string> Queries
        {
            get
            {
                lock (_sync)
                {
                    return _queries.ToArray();
                }
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(
                    request.RequestUri!.AbsolutePath,
                    "/api/v1/search",
                    StringComparison.Ordinal))
            {
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.NotImplemented));
            }

            var query = ParseQuery(request.RequestUri.Query);
            var keyword = query.GetValueOrDefault("q", string.Empty);
            var match = query.GetValueOrDefault("match", "all");
            var sort = query.GetValueOrDefault("sort", "relevance");
            var selectedFields = query.TryGetValue("noteFields", out var noteFields)
                ? noteFields.Split(
                    ',',
                    StringSplitOptions.RemoveEmptyEntries
                    | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.Ordinal)
                : null;
            var page = int.TryParse(
                query.GetValueOrDefault("page"),
                out var requestedPage)
                ? requestedPage
                : 1;
            var pageSize = int.TryParse(
                query.GetValueOrDefault("pageSize"),
                out var requestedPageSize)
                ? requestedPageSize
                : 20;
            lock (_sync)
            {
                _queries.Add(keyword);
            }

            var terms = keyword
                .Split(
                    (char[]?)null,
                    StringSplitOptions.RemoveEmptyEntries
                    | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var fields = new List<(string Name, string Label, string Text)>
            {
                ("title", "标题", title),
                ("body", "正文", Markdown),
                ("summary", "总结", Summary),
                ("overview", "概览", Overview),
                ("tags", "标签", string.Join(' ', Tags)),
            };
            fields.AddRange(RecognitionFields.Select(field =>
                (field.Field, field.Field == "image" ? "图片文字" : "手写文字", field.Text)));
            fields = fields.Where(field => selectedFields is null
                    || (field.Name is "image" or "handwriting"
                        ? selectedFields.Contains("body")
                        : selectedFields.Contains(field.Name)))
                .ToList();
            var matched = fields
                .Select(field => (
                    Name: field.Name,
                    Label: field.Label,
                    Hits: terms
                        .Where(term => field.Text.Contains(
                            term,
                            StringComparison.OrdinalIgnoreCase))
                        .ToArray()))
                .Where(field => field.Hits.Length > 0)
                .ToArray();
            var allTermsPresent = terms.All(term => fields.Any(field =>
                field.Text.Contains(term, StringComparison.OrdinalIgnoreCase)));
            var isMatch = match == "any"
                ? matched.Length > 0
                : allTermsPresent;
            var locations = matched
                .Select(field => (
                    Field: field.Name,
                    field.Label,
                    Index: (int?)1))
                .ToArray();
            var snippetText = matched.Length > 0
                ? fields.First(field => field.Name == matched[0].Name).Text
                : Markdown;
            var items = isMatch
                ? new List<SearchResult>
                {
                    HitSources(
                        noteId,
                        title,
                        snippetText,
                        locations),
                }
                : new List<SearchResult>();
            return Task.FromResult(Json(Page(
                keyword,
                items,
                page: page,
                pageSize: pageSize,
                totalCount: items.Count,
                totalPages: items.Count == 0 ? 0 : 1,
                match: match,
                sort: sort)));
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.TrimStart('?').Split(
                         '&',
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                values[parts[0]] = parts.Length == 2
                    ? Uri.UnescapeDataString(parts[1])
                    : string.Empty;
            }

            return values;
        }

        private static HttpResponseMessage Json<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(
                        value,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    Encoding.UTF8,
                    "application/json"),
            };
    }

    private sealed class AccountSwitchSearchHandler(
        GlobalSearchResultApiResponse oldPage,
        GlobalSearchResultApiResponse newPage) : HttpMessageHandler
    {
        private readonly object _sync = new();
        private readonly TaskCompletionSource<HttpResponseMessage> _oldResponseGate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<(string Query, string Authorization)> _requests = [];

        public TaskCompletionSource OldResponseDelivered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<(string Query, string Authorization)> Requests
        {
            get
            {
                lock (_sync)
                {
                    return _requests.ToList();
                }
            }
        }

        public void ReleaseOldResponse()
        {
            OldResponseDelivered.TrySetResult();
            _oldResponseGate.TrySetResult(Json(oldPage));
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(
                    request.RequestUri!.AbsolutePath,
                    "/api/v1/search",
                    StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotImplemented));
            }

            var query = ParseQuery(request.RequestUri!.Query).GetValueOrDefault("q", string.Empty);
            var authorization = request.Headers.Authorization?.Parameter ?? string.Empty;
            lock (_sync)
            {
                _requests.Add((query, authorization));
                return _requests.Count == 1
                    ? _oldResponseGate.Task
                    : Task.FromResult(Json(newPage));
            }
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                values[parts[0]] = parts.Length == 2
                    ? Uri.UnescapeDataString(parts[1])
                    : string.Empty;
            }

            return values;
        }

        private static HttpResponseMessage Json<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(
                        value,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    Encoding.UTF8,
                    "application/json"),
            };
    }

    private static async Task WaitForStatusAsync(NativeNotesWindow window, string status)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            if (window.SearchStatusForTest.Contains(status, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"等待搜索状态“{status}”超时；当前：{window.SearchStatusForTest}");
    }

    private static async Task WaitForRequestCountAsync(
        LateSearchHandler handler,
        int count)
        => await WaitForRequestCountAsync(count, () => handler.Requests.Count);

    private static async Task WaitForRequestCountAsync(
        AccountSwitchSearchHandler handler,
        int count)
        => await WaitForRequestCountAsync(count, () => handler.Requests.Count);

    private static async Task WaitForRequestCountAsync(int count, Func<int> requestCount)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (requestCount() >= count)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"等待搜索请求数 {count} 超时；当前：{requestCount()}");
    }

    private static void ExpandDetails(Expander details)
    {
        details.UpdateLayout();
        var provider = Assert.IsAssignableFrom<IExpandCollapseProvider>(
            new ExpanderAutomationPeer(details).GetPattern(PatternInterface.ExpandCollapse));
        provider.Expand();
        details.UpdateLayout();
    }

    private static async Task PumpAsync(Window window, int milliseconds)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            await Task.Delay(25);
        }
    }

    private static async Task WaitForAsync(
        NativeNotesWindow window,
        Func<bool> condition,
        string description)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException($"等待超时：{description}。");
    }

    /// <summary>
    /// 窗口在 HTTP 完成、反序列化、账号/代次判断与 Apply/丢弃全部走完后
    /// 才递增该计数；迟到旧页必须留下一次 discarded 记录，测试才能确定
    /// 后续断言观察的是“处置完成”而不是“替身已放行”。
    /// </summary>
    private static async Task WaitForSettledSearchRequestsAsync(
        NativeNotesWindow window,
        int count)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            if (window.SettledSearchRequestsForTest >= count)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"等待搜索请求处置完成超时；当前 {window.SettledSearchRequestsForTest}，期望 {count}。");
    }

    private static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                return match;
            }

            if (FindVisualChild<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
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

    private static byte[] PhotoBytes()
        => Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aF9sAAAAASUVORK5CYII=");

    /// <summary>
    /// 旧查询第 2 页先挂起，新查询两页可立即返回；用于验证迟到响应
    /// 不会覆盖新查询的结果、状态与下一页归属。
    /// </summary>
    private sealed class LateSearchHandler(
        GlobalSearchResultApiResponse oldPageOne,
        GlobalSearchResultApiResponse oldPageTwo,
        GlobalSearchResultApiResponse newPageOne,
        GlobalSearchResultApiResponse newPageTwo) : HttpMessageHandler
    {
        private readonly object _sync = new();
        private readonly TaskCompletionSource<HttpResponseMessage> _oldPageTwoGate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<(string Path, string Scope, string Query, string Sort, string Page)>
            _requests = [];

        public TaskCompletionSource OldResponseDelivered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<(string Path, string Scope, string Query, string Sort, string Page)>
            Requests
        {
            get
            {
                lock (_sync)
                {
                    return _requests.ToList();
                }
            }
        }

        public void ReleaseOldPageTwo()
        {
            OldResponseDelivered.TrySetResult();
            _oldPageTwoGate.TrySetResult(Json(oldPageTwo));
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(
                    request.RequestUri!.AbsolutePath,
                    "/api/v1/search",
                    StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotImplemented));
            }

            var query = ParseQuery(request.RequestUri!.Query);
            var recorded = (
                request.RequestUri.AbsolutePath,
                query.GetValueOrDefault("scope", string.Empty),
                query.GetValueOrDefault("q", string.Empty),
                query.GetValueOrDefault("sort", string.Empty),
                query.GetValueOrDefault("page", string.Empty));
            lock (_sync)
            {
                _requests.Add(recorded);
            }

            return recorded.Item3 switch
            {
                "旧查询" when recorded.Item5 == "1"
                    => Task.FromResult(Json(oldPageOne)),
                "旧查询" when recorded.Item5 == "2"
                    => _oldPageTwoGate.Task,
                "新查询" when recorded.Item5 == "1"
                    => Task.FromResult(Json(newPageOne)),
                "新查询" when recorded.Item5 == "2"
                    => Task.FromResult(Json(newPageTwo)),
                _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotImplemented)),
            };
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                values[parts[0]] = parts.Length == 2
                    ? Uri.UnescapeDataString(parts[1])
                    : string.Empty;
            }

            return values;
        }

        private static HttpResponseMessage Json<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(
                        value,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    Encoding.UTF8,
                    "application/json"),
            };
    }

    private sealed class NoopCaptureFactory : IAudioCaptureBackendFactory
    {
        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
            => new NoopCapture();
    }

    private static void RaiseEnter(Window window, TextBox box)
    {
        var source = PresentationSource.FromVisual(window)
            ?? throw new Xunit.Sdk.XunitException("搜索窗口没有输入源，无法触发回车。");
        box.RaiseEvent(new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter)
        {
            RoutedEvent = Keyboard.KeyDownEvent,
        });
    }

    private sealed class NoopCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable
        {
            add { }
            remove { }
        }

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

