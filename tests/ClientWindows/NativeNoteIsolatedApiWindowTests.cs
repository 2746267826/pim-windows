using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Xunit.Sdk;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

/// <summary>
/// A04-01/A04-04 的真实隔离读回：同作业临时 API + 真实 <see cref="NativeNotesWindow"/>。
///
/// <para>
/// 数据只用当轮 <c>seed-manifest.json</c> 与 <c>seed-credentials.json</c> 里的身份，
/// 不硬编码任何 noteId/版本/账号。断言覆盖：甲只见「正文定位 + 材料定位」、乙只见「私有笔记」；
/// 打开甲的正文命中后窗口落点块与服务端 <c>field=body,index=n</c> 一致；
/// 再从本机绑定、<c>/current</c> 与服务端清单三处读回同一 <c>noteId/currentVersionId</c>。
/// </para>
/// </summary>
[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteIsolatedApiWindowTests(WpfApplicationFixture wpf) : IAsyncLifetime
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-w70-isolated-wpf-" + Guid.NewGuid().ToString("N"));

    private IsolatedApiEnvironment _isolated = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _isolated = await IsolatedApiEnvironment.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_isolated is not null)
        {
            await _isolated.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception)
            {
            }
        }
    }

    [Fact]
    public async Task IsolatedApiSearchIsAccountScopedAndOpeningBodyHitReadsBackSameVersion()
    {
        var manifest = _isolated.Manifest;
        var credentials = _isolated.Credentials;
        var query = manifest.Queries["shared"];
        var jiaBody = RequireNote(manifest, "jia_body");
        var jiaMaterial = RequireNote(manifest, "jia_material");
        var yiPrivate = RequireNote(manifest, "yi_private");

        Assert.Equal("梯度", query);
        Assert.NotNull(jiaBody.NoteId);
        Assert.NotNull(jiaBody.ReadBack?.CurrentVersionId);
        Assert.NotNull(yiPrivate.ReadBack?.CurrentVersionId);

        // ---- 甲：真实窗口 + 真实 HTTP 搜索 ----
        var jiaAuth = new AuthService(
            new ApiClient(),
            Path.Combine(_root, "jia-token.json"));
        jiaAuth.ServerUrl = _isolated.ApiBaseUrl;
        var jiaStore = new LocalNoteStore(Path.Combine(_root, "notes-jia"));
        await jiaStore.EnsureInitializedAsync();
        var jiaApi = (ApiClient)jiaAuth.GetType()
            .GetField("_apiClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(jiaAuth)!;
        Assert.True(
            await jiaAuth.LoginAsync(credentials.Jia!.Username, credentials.Jia.Password),
            "甲无法用当轮凭据登录隔离 API。");

        await using var jiaServices = Services(jiaStore, jiaApi);
        var jiaPrevious = SwapServices(jiaServices);
        try
        {
            await wpf.RunAsync(async () =>
            {
                Guid jiaLocalNoteId;
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);

                    // 真实控件入口：文本框填关键词、排序选「最近编辑」、点「搜索服务器」。
                    var box = Assert.IsType<TextBox>(window.FindName("ServerSearchBox"));
                    var sortBox = Assert.IsType<ComboBox>(window.FindName("ServerSearchSortBox"));
                    var searchButton = Assert.IsType<Button>(window.FindName("ServerSearchButton"));
                    box.Text = query;
                    sortBox.SelectedIndex = 1;
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchStatusAsync(window, "已加载 2 / 2 条");

                    Assert.Equal(2, window.SearchTotalCountForTest);

                    var items = window.SearchItemsForTest;
                    var ids = items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                    Assert.Contains(jiaBody.NoteId!, ids);
                    Assert.Contains(jiaMaterial.NoteId!, ids);
                    Assert.DoesNotContain(yiPrivate.NoteId!, ids);
                    Assert.Contains("已加载 2 / 2 条", window.SearchStatusForTest, StringComparison.Ordinal);
                    Assert.False(window.SearchRetryVisibleForTest);

                    var bodyItem = Assert.Single(
                        items,
                        item => string.Equals(item.Id, jiaBody.NoteId, StringComparison.Ordinal));
                    var bodyLocation = Assert.Single(
                        bodyItem.FieldLocations ?? [],
                        location => string.Equals(location.Field, "body", StringComparison.Ordinal));
                    Assert.True(
                        bodyLocation.Index is >= 1,
                        $"正文命中缺少块序号：field=body index={bodyLocation.Index}");
                    var bodyIndex = bodyLocation.Index!.Value;
                    Assert.Equal(1, bodyIndex);
                    IsolatedApiEnvironment.Trace(
                        $"[ISOLATED-ACTION] search#1 account=甲 query={query} sort=recent_edited "
                        + $"items={items.Count} titles=[{string.Join(", ", items.Select(i => i.Title))}] "
                        + $"bodyHit=noteId:{jiaBody.NoteId} field=body index={bodyIndex} "
                        + $"status={window.SearchStatusForTest}");

                    // 真实控件入口：在结果列表里选中正文命中行（按钮随之可用）。
                    // 「打开所选结果」在空本机库上会弹 YesNo 系统确认框，无交互会话无法自动应答，
                    // 因此打开动作走同一条 OpenServerSearchRowAsync 的确认替身入口；
                    // 选择结果行本身仍由真实 ListBox/SelectionChanged 完成。
                    var results = Assert.IsType<ListBox>(window.FindName("ServerSearchResultsList"));
                    var openButton = Assert.IsType<Button>(window.FindName("ServerSearchOpenButton"));
                    results.SelectedItem = results.Items
                        .OfType<object>()
                        .First(row => RowServerNoteId(row) == jiaBody.NoteId);
                    Assert.True(openButton.IsEnabled, "选中正文命中后「打开所选结果」应可用。");
                    Assert.True(
                        await window.OpenSearchResultForTestAsync(Guid.Parse(jiaBody.NoteId!)),
                        "打开甲的正文命中失败。");
                    await WaitForSearchNoticeAsync(window);
                    var notice = Assert.IsType<string>(window.SearchNoticeForTest);
                    Assert.Contains("正文", notice, StringComparison.Ordinal);
                    Assert.Contains(
                        $"服务端第 {bodyIndex} 块",
                        notice,
                        StringComparison.Ordinal);
                    Assert.True(window.SearchReturnVisibleForTest);

                    var localId = await jiaStore.FindLocalNoteIdByServerNoteIdAsync(
                        Guid.Parse(jiaBody.NoteId!));
                    Assert.True(localId is not null, "打开后本机没有对应服务器笔记的副本。");
                    jiaLocalNoteId = localId!.Value;

                    var document = await jiaStore.LoadAsync(jiaLocalNoteId);
                    Assert.Equal(jiaBody.Title, document.Title);
                    Assert.NotNull(document.ServerSource);
                    Assert.Equal(jiaBody.NoteId, document.ServerSource!.SourceNoteId.ToString("D"));
                    Assert.Equal(
                        jiaBody.ReadBack!.CurrentVersionId,
                        document.ServerSource.SourceVersionId.ToString("D"));

                    // 服务端 index 是 blocks 数组的 1 基位置；用本机 note.json 把序号映射成块身份，
                    // 再核窗口实际定位的段落文本，防止“序号与落点各说各话”。
                    var blockText = BlockTextAt(document.ServerSource.NoteJson, bodyIndex);
                    Assert.True(
                        jiaBody.BlockIds!.Contains(BlockIdAt(document.ServerSource.NoteJson, bodyIndex)),
                        "服务端正文块序号不在当轮清单的块身份里。");
                    Assert.Contains("梯度", blockText, StringComparison.Ordinal);
                    var shortened = blockText.Length > 90
                        ? blockText[..90] + "…"
                        : blockText;
                    Assert.Contains(shortened, notice, StringComparison.Ordinal);

                    // 控件落点：正文编辑区里必须真的选中了当轮块中的同一个词，
                    // 而不是只在提示条上复述服务端编号。
                    var landed = FlowEditorSelections(window)
                        .Where(selection => selection.Selected.Contains("梯度", StringComparison.Ordinal))
                        .ToList();
                    Assert.True(
                        landed.Count > 0,
                        "打开正文命中后，窗口正文编辑区没有选中「梯度」；"
                        + $"实际选中：{string.Join(" | ", FlowEditorSelections(window).Select(s => s.Selected))}");
                    // 窗口把一个笔记的多个块放进同一个编辑框（块之间有空行），
                    // 所以落点用「编辑框文本包含当轮块」+「选中词落在块内位置」判定。
                    Assert.Contains(
                        landed,
                        selection => selection.Text.Contains(blockText, StringComparison.Ordinal)
                                     && selection.SelectedStart >= selection.Text.IndexOf(
                                         blockText, StringComparison.Ordinal)
                                     && selection.SelectedStart < selection.Text.IndexOf(
                                         blockText, StringComparison.Ordinal) + blockText.Length);

                    // 打开服务器搜索结果的恢复路径只导入只读本机副本，不写 cloud-bindings.json；
                    // 这里记录实际状态，不把「有无绑定」当成验收断言。
                    var binding = await jiaStore.LoadCloudBindingAsync(
                        jiaLocalNoteId, _isolated.ApiBaseUrl, "isolation");

                    var current = await jiaApi.GetNativeNoteCurrentAsync(
                        Guid.Parse(jiaBody.NoteId!));
                    Assert.NotNull(current);
                    Assert.Equal(jiaBody.NoteId, current!.Data!.Upload.NoteId);
                    Assert.Equal(jiaBody.ReadBack.CurrentVersionId, current.Data.Upload.VersionId);
                    Assert.True(current.Data.Upload.IsCurrent);

                    IsolatedApiEnvironment.Trace(
                        "[ISOLATED-READBACK] "
                        + JsonSerializer.Serialize(new
                        {
                            account = "甲",
                            serverNoteId = jiaBody.NoteId,
                            serverCurrentVersionId = current.Data.Upload.VersionId,
                            serverPhase = current.Data.Upload.Phase,
                            serverIsCurrent = current.Data.Upload.IsCurrent,
                            manifestCurrentVersionId = jiaBody.ReadBack.CurrentVersionId,
                            localNoteId = jiaLocalNoteId.ToString("D"),
                            localTitle = document.Title,
                            localServerSourceNoteId = document.ServerSource.SourceNoteId.ToString("D"),
                            localServerSourceVersionId = document.ServerSource.SourceVersionId.ToString("D"),
                            bindingPresent = binding is not null,
                            bindingPhase = binding?.Phase,
                            bodyIndex,
                            bodyBlockId = BlockIdAt(document.ServerSource.NoteJson, bodyIndex),
                            bodyBlockText = blockText,
                            landedSelection = landed.First().Selected,
                            notice,
                        }));

                    await window.ReturnToSearchForTestAsync();
                    Assert.Equal(2, window.SearchItemsForTest.Count);
                    Assert.Equal(query, window.SearchQueryForTest);
                }
                finally
                {
                    Close(window);
                }
            });
        }
        finally
        {
            SwapServices(jiaPrevious);
        }

        // ---- 乙：同一隔离 API，只应见自己的私有笔记 ----
        var yiAuth = new AuthService(
            new ApiClient(),
            Path.Combine(_root, "yi-token.json"));
        yiAuth.ServerUrl = _isolated.ApiBaseUrl;
        var yiStore = new LocalNoteStore(Path.Combine(_root, "notes-yi"));
        await yiStore.EnsureInitializedAsync();
        var yiApi = (ApiClient)yiAuth.GetType()
            .GetField("_apiClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(yiAuth)!;
        Assert.True(
            await yiAuth.LoginAsync(credentials.Yi!.Username, credentials.Yi.Password),
            "乙无法用当轮凭据登录隔离 API。");

        await using var yiServices = Services(yiStore, yiApi);
        var yiPrevious = SwapServices(yiServices);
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

                    // 真实控件入口：同一关键词，排序切到「最近创建」，点「搜索服务器」。
                    var box = Assert.IsType<TextBox>(window.FindName("ServerSearchBox"));
                    var sortBox = Assert.IsType<ComboBox>(window.FindName("ServerSearchSortBox"));
                    var searchButton = Assert.IsType<Button>(window.FindName("ServerSearchButton"));
                    box.Text = query;
                    sortBox.SelectedIndex = 2;
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchStatusAsync(window, "已加载 1 / 1 条");

                    var item = Assert.Single(window.SearchItemsForTest);
                    Assert.Equal(yiPrivate.NoteId, item.Id);
                    Assert.Equal(yiPrivate.Title, item.Title);
                    Assert.DoesNotContain(jiaBody.NoteId!, window.SearchItemsForTest.Select(i => i.Id));
                    Assert.DoesNotContain(jiaMaterial.NoteId!, window.SearchItemsForTest.Select(i => i.Id));

                    var current = await yiApi.GetNativeNoteCurrentAsync(
                        Guid.Parse(yiPrivate.NoteId!));
                    Assert.NotNull(current);
                    Assert.Equal(yiPrivate.NoteId, current!.Data!.Upload.NoteId);
                    Assert.Equal(yiPrivate.ReadBack!.CurrentVersionId, current.Data.Upload.VersionId);
                    Assert.True(current.Data.Upload.IsCurrent);

                    IsolatedApiEnvironment.Trace(
                        "[ISOLATED-ACTION] search#2 account=乙 query=" + query
                        + $" sort=recent_created items=1 titles=[{item.Title}] "
                        + $"currentVersionId={current.Data.Upload.VersionId} "
                        + $"status={window.SearchStatusForTest}");
                }
                finally
                {
                    Close(window);
                }
            });
        }
        finally
        {
            SwapServices(yiPrevious);
        }
    }

    /// <summary>
    /// e139 混排三篇：同一查询下，窗口搜索控件按最近编辑应得甲一、甲二、甲三，
    /// 按最近创建应得甲二、甲三、甲一；甲二没有内容编辑时钟，行内必须显示
    /// 「编辑时间未知」。打开甲二后 <c>/current</c> 与当轮版本一致，本机导入副本
    /// 的 note.json 不补写 <c>updatedAtMillis</c>（导入时钟另记，属上游恢复路径）。
    /// </summary>
    [Fact]
    public async Task IsolatedApiE139MixedOrderAndUnknownEditTimeAreVisibleInSearchRows()
    {
        var trio = _isolated.E139Trio
            ?? throw new XunitException("当轮 e139 混排夹具没有产出清单。");
        var jia1 = trio.Notes["jia1"];
        var jia2 = trio.Notes["jia2"];
        var jia3 = trio.Notes["jia3"];
        var expectedEdited = new[] { jia1.NoteId, jia2.NoteId, jia3.NoteId };
        var expectedCreated = new[] { jia2.NoteId, jia3.NoteId, jia1.NoteId };

        Assert.True(trio.List["recent_edited"].MatchesExpected,
            $"服务端列表最近编辑序不符：{string.Join(",", trio.List["recent_edited"].Order)}");
        Assert.True(trio.List["recent_created"].MatchesExpected,
            $"服务端列表最近创建序不符：{string.Join(",", trio.List["recent_created"].Order)}");
        Assert.True(trio.Search["recent_edited"].MatchesExpected,
            $"服务端搜索最近编辑序不符：{string.Join(",", trio.Search["recent_edited"].Order)}");
        Assert.True(trio.Search["recent_created"].MatchesExpected,
            $"服务端搜索最近创建序不符：{string.Join(",", trio.Search["recent_created"].Order)}");
        Assert.True(trio.Unknown.UpdatedAtIsNull, "服务端甲二的编辑时间应为 null。");
        Assert.True(trio.Unknown.SortKeyFallsBackToCreated,
            $"甲二排序键未按创建时间回落：{trio.Unknown.SortKey}");
        Assert.True(trio.Unknown.ReopenListIsNull && trio.Unknown.ReopenSearchIsNull,
            "服务端重开读回后甲二仍应为未知。");
        Assert.True(trio.Paging.ListOrderMatches, "服务端列表分页合并后三篇顺序不符。");
        Assert.True(trio.Paging.SearchOrderMatches, "服务端搜索分页合并后三篇顺序不符。");
        Assert.True(trio.Paging.ListMatchesFullOrder, "服务端列表分页与整表顺序不一致。");
        Assert.Equal(jia3.RepackageVersionId, trio.Current["jia3"].VersionId);

        var credentials = _isolated.Credentials;
        var jiaApi = new ApiClient();
        var jiaAuth = new AuthService(jiaApi, Path.Combine(_root, "jia-token-e139.json"));
        jiaAuth.ServerUrl = _isolated.ApiBaseUrl;
        var jiaStore = new LocalNoteStore(Path.Combine(_root, "notes-jia-e139"));
        await jiaStore.EnsureInitializedAsync();
        Assert.True(
            await jiaAuth.LoginAsync(credentials.Jia!.Username, credentials.Jia.Password),
            "甲无法用当轮凭据登录隔离 API。");

        await using var jiaServices = Services(jiaStore, jiaApi);
        var previous = SwapServices(jiaServices);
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
                    var sortBox = Assert.IsType<ComboBox>(window.FindName("ServerSearchSortBox"));
                    var searchButton = Assert.IsType<Button>(window.FindName("ServerSearchButton"));
                    box.Text = trio.Query;
                    sortBox.SelectedIndex = 1;
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchOrderAsync(window, expectedEdited);

                    Assert.Equal(3, window.SearchTotalCountForTest);
                    Assert.Equal(expectedEdited, window.SearchItemsForTest.Select(item => item.Id));
                    var jia2Item = Assert.Single(
                        window.SearchItemsForTest,
                        item => string.Equals(item.Id, jia2.NoteId, StringComparison.Ordinal));
                    Assert.Null(jia2Item.UpdatedAt);
                    var jia2Label = window.SearchRowLabelForTest(jia2.NoteId);
                    Assert.NotNull(jia2Label);
                    Assert.Contains("编辑时间未知", jia2Label, StringComparison.Ordinal);

                    // 真实排序控件：切到「最近创建」后再次点击搜索。
                    sortBox.SelectedIndex = 2;
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchOrderAsync(window, expectedCreated);
                    Assert.Equal(expectedCreated, window.SearchItemsForTest.Select(item => item.Id));
                    Assert.Contains(
                        "编辑时间未知",
                        window.SearchRowLabelForTest(jia2.NoteId) ?? string.Empty,
                        StringComparison.Ordinal);

                    // 真实结果行选择 + 既有确认替身入口打开甲二。
                    var results = Assert.IsType<ListBox>(window.FindName("ServerSearchResultsList"));
                    results.SelectedItem = results.Items
                        .OfType<object>()
                        .First(row => RowServerNoteId(row) == jia2.NoteId);
                    Assert.True(
                        await window.OpenSearchResultForTestAsync(Guid.Parse(jia2.NoteId)),
                        "打开甲的甲二命中失败。");
                    await WaitForSearchNoticeAsync(window);

                    var current = await jiaApi.GetNativeNoteCurrentAsync(Guid.Parse(jia2.NoteId));
                    Assert.NotNull(current);
                    Assert.Equal(jia2.NoteId, current!.Data!.Upload.NoteId);
                    Assert.Equal(jia2.VersionId, current.Data.Upload.VersionId);
                    Assert.Equal(trio.Current["jia2"].VersionId, current.Data.Upload.VersionId);
                    Assert.True(current.Data.Upload.IsCurrent);

                    var localId = await jiaStore.FindLocalNoteIdByServerNoteIdAsync(
                        Guid.Parse(jia2.NoteId));
                    Assert.True(localId is not null, "打开甲二后本机没有对应服务器笔记的副本。");
                    var document = await jiaStore.LoadAsync(localId!.Value);
                    Assert.NotNull(document.ServerSource);
                    Assert.Equal(
                        jia2.NoteId,
                        document.ServerSource!.SourceNoteId.ToString("D"));
                    Assert.Equal(
                        jia2.VersionId,
                        document.ServerSource.SourceVersionId.ToString("D"));
                    Assert.DoesNotContain(
                        "updatedAtMillis",
                        document.ServerSource.NoteJson,
                        StringComparison.Ordinal);

                    IsolatedApiEnvironment.Trace(
                        "[E139-WPF] "
                        + JsonSerializer.Serialize(new
                        {
                            account = "甲",
                            query = trio.Query,
                            recentEdited = expectedEdited,
                            recentCreated = expectedCreated,
                            unknownNoteId = jia2.NoteId,
                            unknownUpdatedAtIsNull = jia2Item.UpdatedAt is null,
                            unknownRowLabel = jia2Label,
                            serverSortKey = trio.Unknown.SortKey,
                            listPageOfNote = trio.Paging.ListPageOfNote,
                            serverCurrentVersionId = current.Data.Upload.VersionId,
                            fixtureCurrentVersionId = trio.Current["jia2"].VersionId,
                            sourceNoteJsonHasUpdatedAtMillis = document.ServerSource.NoteJson
                                .Contains("updatedAtMillis", StringComparison.Ordinal),
                            importedCreatedAt = document.CreatedAt.ToString("O"),
                            importedUpdatedAt = document.UpdatedAt?.ToString("O"),
                            cloudReopenShowsUnknown = document.UpdatedAt is null,
                        }));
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

    private static SeedNote RequireNote(SeedManifest manifest, string key)
        => manifest.Notes.TryGetValue(key, out var note) && note.NoteId is not null
            ? note
            : throw new XunitException($"当轮 seed-manifest 缺少 {key} 的 noteId。");

    /// <summary>结果行是窗口私有记录；按反射读它携带的服务器 noteId，只用于选中真实行。</summary>
    private static string? RowServerNoteId(object row)
    {
        var item = row.GetType().GetProperty("Item")?.GetValue(row);
        return item?.GetType().GetProperty("Id")?.GetValue(item) as string;
    }

    private static async Task WaitForSearchStatusAsync(NativeNotesWindow window, string expected)
    {
        for (var attempt = 0; attempt < 320; attempt++)
        {
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var status = window.SearchStatusForTest;
            if (status.Contains(expected, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new XunitException(
            $"等待搜索状态「{expected}」超时；当前：{window.SearchStatusForTest}");
    }

    private static async Task WaitForSearchNoticeAsync(NativeNotesWindow window)
    {
        for (var attempt = 0; attempt < 320; attempt++)
        {
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (window.SearchNoticeForTest is not null)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new XunitException("等待打开正文命中后的定位提示超时。");
    }

    private static async Task WaitForSearchOrderAsync(
        NativeNotesWindow window,
        IReadOnlyList<string> expected)
    {
        for (var attempt = 0; attempt < 320; attempt++)
        {
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (window.SearchItemsForTest.Select(item => item.Id).SequenceEqual(expected))
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new XunitException(
            $"等待搜索顺序 [{string.Join(",", expected)}] 超时；"
            + $"当前 [{string.Join(",", window.SearchItemsForTest.Select(item => item.Id))}]；"
            + $"状态：{window.SearchStatusForTest}");
    }

    /// <summary>窗口正文编辑区实际选中的文字：用来核控件落点，而不只看提示文案。</summary>
    private static IReadOnlyList<(string Text, string Selected, int SelectedStart)> FlowEditorSelections(
        NativeNotesWindow window)
    {
        var selections = new List<(string, string, int)>();
        var panel = window.FindName("DocumentFlowPanel") as FrameworkElement;
        if (panel is null)
        {
            return selections;
        }

        foreach (var editor in Descendants<TextBox>(panel))
        {
            selections.Add((editor.Text, editor.SelectedText, editor.SelectionStart));
        }

        return selections;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in Descendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private static string BlockIdAt(string noteJson, int index)
    {
        using var document = JsonDocument.Parse(noteJson);
        // 服务器包里的 note.json 就是笔记对象本身（BuildRestorePackageAsync 会与 input.note 逐字节比对）。
        var blocks = document.RootElement.GetProperty("blocks");
        if (index < 1 || index > blocks.GetArrayLength())
        {
            throw new XunitException($"服务端正文块序号 {index} 超出 blocks 长度 {blocks.GetArrayLength()}。");
        }

        return blocks[index - 1].GetProperty("id").GetString() ?? string.Empty;
    }

    private static string BlockTextAt(string noteJson, int index)
    {
        using var document = JsonDocument.Parse(noteJson);
        var blocks = document.RootElement.GetProperty("blocks");
        if (index < 1 || index > blocks.GetArrayLength())
        {
            throw new XunitException($"服务端正文块序号 {index} 超出 blocks 长度 {blocks.GetArrayLength()}。");
        }

        return blocks[index - 1].GetProperty("text").GetString() ?? string.Empty;
    }

    private ServiceProvider Services(LocalNoteStore store, ApiClient api)
    {
        var recording = new WindowsRecordingService(
            store,
            new NoopCaptureFactory(),
            Path.Combine(_root, "recordings"));
        var cloud = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope(_isolated.ApiBaseUrl, "isolation"));
        return new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .BuildServiceProvider();
    }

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

    private sealed class NoopCaptureFactory : IAudioCaptureBackendFactory
    {
        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
            => new NoopCapture();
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
