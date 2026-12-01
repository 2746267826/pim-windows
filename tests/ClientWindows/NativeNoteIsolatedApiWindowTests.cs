using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using MenuItem = System.Windows.Controls.MenuItem;
using Point = System.Windows.Point;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

/// <summary>
/// A04-01/A04-04 的真实隔离读回：同作业临时 API + 真实 <see cref="NativeNotesWindow"/>。
///
/// <para>
/// 数据只用当轮 <c>seed-manifest.json</c> 与 <c>seed-credentials.json</c> 里的身份，
/// 不硬编码任何 noteId/版本/账号。同一窗口切换前后，甲只见「正文定位 + 材料定位」、乙只见「私有笔记」；
/// 打开甲的正文命中后窗口落点块与服务端 <c>field=body,index=n</c> 一致；
/// 再从本机绑定、<c>/current</c> 与服务端清单三处读回同一 <c>noteId/currentVersionId</c>。
/// </para>
/// </summary>
[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteIsolatedApiWindowTests(WpfApplicationFixture wpf, ITestOutputHelper output) : IAsyncLifetime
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

        var offline = false;
        var jiaApi = new ApiClient(() => new IsolatedConnectivityHandler(() => offline));
        var jiaAuth = new AuthService(
            jiaApi,
            Path.Combine(_root, "account-switch-token.json"));
        jiaAuth.ServerUrl = _isolated.ApiBaseUrl;
        var jiaStore = new LocalNoteStore(Path.Combine(_root, "notes-account-switch"));
        await jiaStore.EnsureInitializedAsync();
        Assert.True(
            await jiaAuth.LoginAsync(credentials.Jia!.Username, credentials.Jia.Password),
            "甲无法用当轮凭据登录隔离 API。");
        var jiaAccountId = Assert.IsType<string>(jiaAuth.CurrentUserId);

        await using var jiaServices = Services(jiaStore, jiaApi, auth: jiaAuth);
        var jiaPrevious = SwapServices(jiaServices);
        try
        {
            await wpf.RunAsync(async () =>
            {
                Guid jiaLocalNoteId;
                Guid yiLocalNoteId;
                string yiAccountId;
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
                    var jiaOrder = new[] { jiaBody, jiaMaterial }
                        .OrderByDescending(note => DateTimeOffset.Parse(note.ReadBack!.LastModifiedAt!))
                        .Select(note => note.NoteId).ToArray();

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
                    Assert.Equal(jiaOrder, results.Items.OfType<object>().Select(RowServerNoteId));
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
                        jiaLocalNoteId, _isolated.ApiBaseUrl, jiaAccountId);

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
                    Assert.Equal(jiaBody.NoteId, window.SelectedSearchResultIdForTest);

                    Assert.True(
                        await jiaAuth.LoginAsync(credentials.Yi!.Username, credentials.Yi.Password),
                        "乙无法用当轮凭据登录隔离 API。");
                    yiAccountId = Assert.IsType<string>(jiaAuth.CurrentUserId);
                    Assert.NotEqual(jiaAccountId, yiAccountId);
                    Assert.Empty(window.SearchItemsForTest);
                    Assert.Empty(results.Items);
                    Assert.Null(results.SelectedItem);
                    Assert.Contains("旧搜索结果已清空", window.SearchStatusForTest, StringComparison.Ordinal);
                    Assert.True(searchButton.IsEnabled);
                    Assert.False(openButton.IsEnabled);
                    Assert.False(window.SearchMoreVisibleForTest);
                    Assert.False(window.SearchRetryVisibleForTest);

                    Assert.Equal(query, box.Text);
                    sortBox.SelectedIndex = 2;
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchStatusAsync(window, "已加载 1 / 1 条");

                    var item = Assert.Single(window.SearchItemsForTest);
                    Assert.Equal(yiPrivate.NoteId, item.Id);
                    Assert.Equal(yiPrivate.Title, item.Title);
                    var yiRow = Assert.Single(results.Items.OfType<object>());
                    Assert.Equal(yiPrivate.NoteId, RowServerNoteId(yiRow));
                    Assert.False(openButton.IsEnabled);
                    results.SelectedItem = yiRow;
                    Assert.True(openButton.IsEnabled);
                    Assert.False(window.SearchMoreVisibleForTest);
                    Assert.False(window.SearchRetryVisibleForTest);

                    var yiCurrent = await jiaApi.GetNativeNoteCurrentAsync(
                        Guid.Parse(yiPrivate.NoteId!));
                    Assert.NotNull(yiCurrent);
                    Assert.Equal(yiPrivate.NoteId, yiCurrent!.Data!.Upload.NoteId);
                    Assert.Equal(yiPrivate.ReadBack!.CurrentVersionId, yiCurrent.Data.Upload.VersionId);
                    Assert.True(yiCurrent.Data.Upload.IsCurrent);
                    Assert.True(await window.OpenSearchResultForTestAsync(Guid.Parse(yiPrivate.NoteId!)));
                    yiLocalNoteId = Assert.IsType<Guid>(window.CurrentNoteIdForTest);
                    Assert.NotEqual(jiaLocalNoteId, yiLocalNoteId);

                    IsolatedApiEnvironment.Trace(
                        $"[ISOLATED-ACCOUNT-SWITCH] sameWindow=true query={query} "
                        + $"previousIds={string.Join(',', jiaOrder)} clearedSelection=true clearedRows=true "
                        + $"nextIds={item.Id} selected={window.SelectedSearchResultIdForTest} "
                        + $"currentVersionId={yiCurrent.Data.Upload.VersionId} "
                        + $"status={window.SearchStatusForTest}");
                }
                finally
                {
                    Close(window);
                }

                var reopenedStore = new LocalNoteStore(jiaStore.Root);
                var persisted = await reopenedStore.LoadAsync(yiLocalNoteId);
                var source = Assert.IsType<LocalNoteServerSource>(persisted.ServerSource);
                Assert.Equal(yiAccountId, source.AccountId);
                Assert.Equal(jiaApi.CurrentBaseUrl, source.ServerUrl);
                Assert.Equal(yiPrivate.ReadBack!.CurrentVersionId, source.SourceVersionId.ToString("D"));

                offline = true;
                await using var reopenedServices = Services(reopenedStore, jiaApi, auth: jiaAuth);
                SwapServices(reopenedServices);
                var reopened = new NativeNotesWindow();
                try
                {
                    reopened.Show();
                    await reopened.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    var box = Assert.IsType<TextBox>(reopened.FindName("ServerSearchBox"));
                    var searchButton = Assert.IsType<Button>(reopened.FindName("ServerSearchButton"));
                    var results = Assert.IsType<ListBox>(reopened.FindName("ServerSearchResultsList"));
                    var open = Assert.IsType<Button>(reopened.FindName("ServerSearchOpenButton"));
                    var retry = Assert.IsType<Button>(reopened.FindName("ServerSearchRetryButton"));

                    box.Text = query;
                    searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchStatusAsync(reopened, "已断网 · 仅搜索本机缓存");
                    var cached = Assert.Single(reopened.SearchItemsForTest);
                    Assert.Equal(yiPrivate.NoteId, cached.Id);
                    Assert.Equal("local-cache", cached.SourceState);
                    Assert.Equal(yiPrivate.NoteId, Assert.Single(results.Items.OfType<object>().Select(RowServerNoteId)));
                    Assert.True(reopened.SearchRetryVisibleForTest);
                    results.SelectedIndex = 0;
                    Assert.True(open.IsEnabled);
                    open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchNoticeAsync(reopened);
                    Assert.Equal(yiLocalNoteId, reopened.CurrentNoteIdForTest);
                    Assert.NotEqual(jiaLocalNoteId, reopened.CurrentNoteIdForTest);

                    await reopened.ReturnToSearchForTestAsync();
                    offline = false;
                    retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchStatusAsync(reopened, "命中字段与摘录均由服务器返回");
                    Assert.Contains("已加载 1 / 1 条", reopened.SearchStatusForTest, StringComparison.Ordinal);
                    var online = Assert.Single(reopened.SearchItemsForTest);
                    Assert.Equal(cached.Id, online.Id);
                    Assert.NotEqual("local-cache", online.SourceState);
                    Assert.False(reopened.SearchRetryVisibleForTest);
                    var current = Assert.IsType<NoteMaterialVersionDto>(
                        (await jiaApi.GetNativeNoteCurrentAsync(Guid.Parse(online.Id)))?.Data);
                    Assert.Equal(source.SourceVersionId.ToString("D"), current.Upload.VersionId);
                    IsolatedApiEnvironment.Trace(
                        $"[ISOLATED-CACHE-REOPEN] serverNoteId={online.Id} sourceVersionId={current.Upload.VersionId} "
                        + $"localNoteId={yiLocalNoteId:D} reopened=true offlineScope=yi reconnectSameId=true");
                }
                finally
                {
                    offline = false;
                    Close(reopened);
                    SwapServices(jiaServices);
                }
            });
        }
        finally
        {
            SwapServices(jiaPrevious);
        }
    }

    private sealed class IsolatedConnectivityHandler(Func<bool> isOffline)
        : DelegatingHandler(new HttpClientHandler { UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => isOffline()
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("隔离回环连接已断开。"))
                : base.SendAsync(request, cancellationToken);
    }

    [Fact]
    public async Task IsolatedApiSearchScopesApplyInTheWindowAndChangedResultsRequireANewPageSet()
    {
        var api = new ApiClient();
        var auth = new AuthService(api, Path.Combine(_root, "jia-token-search.json"))
        {
            ServerUrl = _isolated.ApiBaseUrl,
        };
        var credentials = _isolated.Credentials.Jia!;
        Assert.True(await auth.LoginAsync(credentials.Username, credentials.Password));
        var accountId = Assert.IsType<string>(auth.CurrentUserId);
        var store = new LocalNoteStore(Path.Combine(_root, "search-window"));
        await using var provider = Services(store, api, accountId);
        var previous = SwapServices(provider);

        const string pageQuery = "窗口分页修订";
        var clock = new DateTimeOffset(2026, 10, 4, 0, 0, 0, TimeSpan.Zero);
        var publisherStore = new LocalNoteStore(Path.Combine(_root, "search-publisher"), clock: () => clock);
        var publisher = new CloudNoteMaterialService(
            api, publisherStore, () => new CloudNoteAccountScope(_isolated.ApiBaseUrl, accountId));
        var published = new List<LocalNoteDocument>();
        async Task<LocalNoteDocument> PublishAsync(string title)
        {
            clock = clock.AddMinutes(1);
            var note = await publisherStore.CreateAsync(title);
            note = await publisherStore.SaveAsync(note.NoteId, note.Title, pageQuery);
            var sent = await publisher.UploadVersionAsync(note.NoteId, note.CurrentVersionId, userConfirmedStorage: true);
            Assert.Equal("Uploaded", sent.Upload.Phase);
            return note;
        }

        try
        {
            for (var index = 0; index < 41; index++)
            {
                published.Add(await PublishAsync($"分页样例 {index:D2}"));
            }

            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                    var searchButton = Assert.IsType<Button>(window.FindName("ServerSearchButton"));
                    var searchPanel = Assert.IsType<System.Windows.Controls.Expander>(window.FindName("ServerSearchExpander"));
                    if (!searchPanel.IsVisible)
                    {
                        Assert.IsType<Button>(window.FindName("LibraryToggleButton"))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    searchPanel.IsExpanded = true;
                    await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                    Assert.True(searchButton.IsVisible && searchButton.IsEnabled);
                    var box = Assert.IsType<TextBox>(window.FindName("ServerSearchBox"));
                    var match = Assert.IsType<ComboBox>(window.FindName("ServerSearchMatchBox"));
                    var sort = Assert.IsType<ComboBox>(window.FindName("ServerSearchSortBox"));
                    var scopes = Assert.IsType<MenuItem>(window.FindName("ServerSearchFieldOptions"))
                        .Items.OfType<MenuItem>().ToDictionary(item => Assert.IsType<string>(item.Tag));
                    Assert.Equal(NoteSearchCriteria.DefaultNoteFields.Split(','), scopes.Keys);
                    Assert.All(scopes.Values, item => Assert.True(item.IsChecked));

                    var queries = _isolated.Manifest.Queries;
                    var scopeCases = new[]
                    {
                        ("title", queries["titleUnique"]), ("body", queries["bodyUnique"]),
                        ("summary", queries["summaryUnique"]), ("overview", queries["overviewUnique"]),
                        ("tags", queries["tagUnique"]),
                    };
                    foreach (var (field, query) in scopeCases)
                    {
                        SelectScopes(field);
                        await SearchAsync(query, "已加载 1 / 1 条");
                        var hit = Assert.Single(window.SearchItemsForTest);
                        var location = Assert.Single(hit.FieldLocations!);
                        Assert.Equal(field, location.Field);
                        Assert.True(Guid.TryParse(location.VersionId, out var versionId));
                        var current = Assert.IsType<NoteMaterialVersionDto>(
                            (await api.GetNativeNoteCurrentAsync(Guid.Parse(hit.Id)))?.Data);
                        Assert.Equal(versionId.ToString("D"), current.Upload.VersionId);
                        IsolatedApiEnvironment.Trace($"[ISOLATED-SEARCH-SCOPE] field={field} noteId={hit.Id} version={versionId:D}");
                    }

                    var crossFieldQuery = queries["summaryUnique"] + " " + queries["tagUnique"];
                    SelectScopes("summary", "tags");
                    await SearchAsync(crossFieldQuery, "已加载 1 / 1 条");
                    var material = Assert.Single(window.SearchItemsForTest);
                    Assert.Equal(RequireNote(_isolated.Manifest, "jia_material").NoteId, material.Id);
                    Assert.Equal(new[] { "summary", "tags" }, material.FieldLocations!.Select(item => item.Field));
                    scopes["tags"].IsChecked = false;
                    scopes["tags"].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await WaitForSearchStatusAsync(window, "没有找到匹配内容");
                    Assert.Empty(window.SearchItemsForTest);
                    match.SelectedIndex = 1;
                    await SearchAsync(crossFieldQuery, "已加载 1 / 1 条");
                    Assert.Equal("summary", Assert.Single(Assert.Single(window.SearchItemsForTest).FieldLocations!).Field);

                    scopes["summary"].IsChecked = false;
                    scopes["summary"].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await WaitForSearchStatusAsync(window, "没有找到匹配内容");
                    Assert.Empty(window.SearchItemsForTest);

                    SelectScopes("body");
                    match.SelectedIndex = 0;
                    sort.SelectedIndex = 1;
                    await SearchAsync(pageQuery, "已加载 20 / 41 条");
                    var more = Assert.IsType<Button>(window.FindName("ServerSearchMoreButton"));
                    Assert.True(more.IsVisible && more.IsEnabled);
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchStatusAsync(window, "已加载 40 / 41 条");
                    var staleOrder = published.AsEnumerable().Reverse().Take(40)
                        .Select(note => note.NoteId.ToString("D")).ToArray();
                    Assert.Equal(staleOrder, window.SearchResultRowIdsForTest);
                    var results = Assert.IsType<ListBox>(window.FindName("ServerSearchResultsList"));
                    var scroll = Descendants<ScrollViewer>(results).First();
                    results.SelectedIndex = 24;
                    results.ScrollIntoView(results.SelectedItem);
                    await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                    scroll.ScrollToVerticalOffset(scroll.VerticalOffset + SelectedTop() - scroll.ViewportHeight * 0.45);
                    await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                    var selectedId = staleOrder[24];
                    var previousTop = SelectedTop();
                    Assert.InRange(previousTop, scroll.ViewportHeight * 0.35, scroll.ViewportHeight * 0.55);

                    var departed = published[^1];
                    var changed = await publisherStore.SaveAsync(departed.NoteId, departed.Title, "替换原稿");
                    Assert.Equal("Uploaded", (await publisher.UploadVersionAsync(
                        departed.NoteId, changed.CurrentVersionId, userConfirmedStorage: true)).Upload.Phase);
                    var reordered = published[0];
                    clock = clock.AddMinutes(1);
                    changed = await publisherStore.SaveAsync(reordered.NoteId, reordered.Title, pageQuery + " 仍然匹配");
                    Assert.Equal("Uploaded", (await publisher.UploadVersionAsync(
                        reordered.NoteId, changed.CurrentVersionId, userConfirmedStorage: true)).Upload.Phase);
                    var arrived = await PublishAsync("分页新增样例");

                    Assert.True(more.IsVisible && more.IsEnabled);
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchStatusAsync(window, "40901");
                    Assert.Equal(staleOrder, window.SearchResultRowIdsForTest);
                    Assert.Equal(selectedId, window.SelectedSearchResultIdForTest);
                    Assert.InRange(SelectedTop(), previousTop - 5, previousTop + 5);
                    var failure = Assert.Single(await new NoteSearchFailureLog(
                        Path.Combine(store.Root, "search-failures.jsonl")).ReadAsync());
                    Assert.Equal("40901", failure.Code);
                    Assert.False(string.IsNullOrWhiteSpace(failure.CorrelationId));
                    var serverLog = await _isolated.WaitForRequestLogAsync(failure.CorrelationId!);
                    Assert.Equal(409, serverLog.GetProperty("StatusCode").GetInt32());

                    var restart = Assert.IsType<Button>(window.FindName("ServerSearchMoreRetryButton"));
                    Assert.True(restart.IsVisible && restart.IsEnabled);
                    Assert.Equal("重新搜索", restart.Content);
                    restart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(staleOrder, window.SearchResultRowIdsForTest);
                    await WaitForSearchStatusAsync(window, "已加载 40 / 41 条");
                    var expected = new[] { arrived, reordered }.Concat(published.Skip(1).Take(39).Reverse())
                        .Select(note => note.NoteId.ToString("D")).ToArray();
                    Assert.Equal(expected.Take(40), window.SearchResultRowIdsForTest);
                    Assert.Equal(selectedId, window.SelectedSearchResultIdForTest);
                    Assert.InRange(SelectedTop(), previousTop - 5, previousTop + 5);
                    Assert.True(more.IsVisible && more.IsEnabled);
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchStatusAsync(window, "已加载 41 / 41 条");
                    Assert.Equal(expected, window.SearchResultRowIdsForTest);
                    Assert.Equal(selectedId, window.SelectedSearchResultIdForTest);
                    Assert.Equal(pageQuery, box.Text);
                    Assert.Equal(1, sort.SelectedIndex);
                    Assert.Equal(0, match.SelectedIndex);
                    Assert.Equal(new[] { "body" }, scopes.Where(pair => pair.Value.IsChecked).Select(pair => pair.Key));
                    Assert.Equal(failure, Assert.Single(await new NoteSearchFailureLog(
                        Path.Combine(store.Root, "search-failures.jsonl")).ReadAsync()));
                    IsolatedApiEnvironment.Trace($"[ISOLATED-SEARCH-RESTART] correlationId={failure.CorrelationId} selected={selectedId}"
                        + $" departed={departed.NoteId:D} moved={reordered.NoteId:D} arrived={arrived.NoteId:D}"
                        + $" viewportTop={previousTop:F1}/{SelectedTop():F1} ids={string.Join(',', expected)}");

                    double SelectedTop()
                    {
                        var row = Assert.IsAssignableFrom<FrameworkElement>(
                            results.ItemContainerGenerator.ContainerFromItem(results.SelectedItem));
                        return row.TranslatePoint(new Point(), scroll).Y;
                    }

                    void SelectScopes(params string[] fields)
                    {
                        foreach (var (field, scope) in scopes)
                        {
                            scope.IsChecked = fields.Contains(field, StringComparer.Ordinal);
                        }
                    }

                    async Task SearchAsync(string query, string status)
                    {
                        box.Text = query;
                        searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await WaitForSearchStatusAsync(window, status);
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

    /// <summary>
    /// e139 混排三篇：同一查询下，窗口搜索控件按最近编辑应得甲一、甲二、甲三，
    /// 按最近创建应得甲二、甲三、甲一；甲二没有内容编辑时钟，行内必须显示
    /// 「编辑时间未知」。打开甲二后 <c>/current</c> 与当轮版本一致，新建本机存储
    /// 读回的副本保留服务端创建时间和未知编辑状态。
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
                    var reopenedStore = new LocalNoteStore(Path.Combine(_root, "notes-jia-e139"));
                    var reopened = await reopenedStore.LoadAsync(localId.Value);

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
                            serverCreatedAt = jia2Item.CreatedAt,
                            importedCreatedAt = reopened.CreatedAt,
                            importedUpdatedAt = reopened.UpdatedAt,
                        }));
                    Assert.Equal(jia2Item.CreatedAt, reopened.CreatedAt);
                    Assert.Null(reopened.UpdatedAt);
                    var localRows = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var localRow = Assert.Single(localRows.Items.OfType<NativeNoteListRow>(),
                        row => row.Note.NoteId == localId.Value);
                    Assert.Equal("编辑时间未知", localRow.UpdatedText);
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
    public async Task RealSearchFailureKeepsItsCorrelationIdAfterWindowRetry()
    {
        var server = _isolated.Manifest;
        var query = server.Queries["shared"];
        var expectedIds = new[] { server.Notes["jia_body"].NoteId, server.Notes["jia_material"].NoteId };
        SearchFaultHandler? handler = null;
        var api = new ApiClient(() => handler = new SearchFaultHandler());
        var auth = new AuthService(api, Path.Combine(_root, "jia-token-search-retry.json"))
        {
            ServerUrl = _isolated.ApiBaseUrl,
        };
        var wire = Assert.IsType<SearchFaultHandler>(handler);
        var credentials = _isolated.Credentials.Jia!;
        Assert.True(await auth.LoginAsync(credentials.Username, credentials.Password));
        var accountId = Assert.IsType<string>(auth.CurrentUserId);
        Assert.Equal(server.Accounts["jia"].Id, accountId);

        var store = new LocalNoteStore(Path.Combine(_root, "search-retry"));
        var journal = new NoteSearchFailureLog(Path.Combine(store.Root, "search-failures.jsonl"));
        await using var provider = Services(store, api, accountId);
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    var input = Assert.IsType<TextBox>(window.FindName("ServerSearchBox"));
                    var sort = Assert.IsType<ComboBox>(window.FindName("ServerSearchSortBox"));
                    var search = Assert.IsType<Button>(window.FindName("ServerSearchButton"));
                    var retry = Assert.IsType<Button>(window.FindName("ServerSearchRetryButton"));
                    input.Text = query;
                    sort.SelectedIndex = 1;
                    search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchStatusAsync(window, "400");
                    Assert.Equal(Visibility.Visible, retry.Visibility);
                    Assert.True(retry.IsEnabled);
                    var failureStatus = window.SearchStatusForTest;
                    var failure = Assert.Single(await journal.ReadAsync());

                    retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSearchStatusAsync(window, "已加载 2 / 2 条");
                    Assert.Equal(query, input.Text);
                    Assert.Equal(1, sort.SelectedIndex);
                    Assert.True(expectedIds.ToHashSet().SetEquals(window.SearchItemsForTest.Select(item => item.Id)));
                    Assert.Equal(Visibility.Collapsed, retry.Visibility);
                    Assert.Equal(failure, Assert.Single(await journal.ReadAsync()));

                    Assert.Equal(HttpStatusCode.BadRequest, wire.Status);
                    Assert.False(string.IsNullOrWhiteSpace(wire.CorrelationId));
                    var serverLog = await _isolated.WaitForRequestLogAsync(wire.CorrelationId!);
                    Assert.Equal("/api/v1/search", serverLog.GetProperty("RequestPath").GetString());
                    Assert.Equal(400, serverLog.GetProperty("StatusCode").GetInt32());
                    var trace = "[ISOLATED-SEARCH-RETRY] " + JsonSerializer.Serialize(new
                    {
                        accountId, wire.Status, wire.CorrelationId, failure, failureStatus,
                        idsAfterRetry = window.SearchItemsForTest.Select(item => item.Id),
                    });
                    IsolatedApiEnvironment.Trace(trace);
                    Assert.True(failure.CorrelationId == wire.CorrelationId, trace);
                    Assert.Equal("40001", failure.Code);
                    Assert.Equal("HTTP 400", failure.HttpStatus);
                    Assert.Contains(wire.CorrelationId!, failureStatus, StringComparison.Ordinal);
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

    private sealed class SearchFaultHandler() : DelegatingHandler(new HttpClientHandler { UseProxy = false })
    {
        private bool _rejectFirstSearch = true;
        public HttpStatusCode? Status { get; private set; }
        public string? CorrelationId { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri;
            if (!_rejectFirstSearch || uri?.AbsolutePath.TrimEnd('/') != "/api/v1/search")
            {
                return await base.SendAsync(request, cancellationToken);
            }

            _rejectFirstSearch = false;
            request.RequestUri = new UriBuilder(uri)
            {
                Query = uri!.Query.Replace("sort=recent_edited", "sort=invalid-for-fixture", StringComparison.Ordinal),
            }.Uri;
            var response = await base.SendAsync(request, cancellationToken);
            Status = response.StatusCode;
            if (response.Headers.TryGetValues("X-Correlation-Id", out var values))
            {
                CorrelationId = values.Single();
            }
            return response;
        }
    }

    [Fact]
    public async Task IsolatedApiRetriesMissingPhotoUploadPartsFromTheOriginalRowAfterReopen()
    {
        const string query = "固定版补传词";
        const string originalBody = query + " 原正文";
        var clock = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var createdAt = clock;
        var storeRoot = Path.Combine(_root, "upload-notes");
        var store = new LocalNoteStore(storeRoot, clock: () => clock);
        var note = await store.CreateAsync("甲·窗口照片补传");
        clock = new DateTimeOffset(2026, 11, 3, 2, 0, 0, TimeSpan.Zero);
        await store.SaveAsync(note.NoteId, note.Title, originalBody);
        var photoPath = Path.Combine(_root, "板书.png");
        await File.WriteAllBytesAsync(photoPath, NativeNoteMaterialSaveWindowTests.OnePixelPng);
        var photoSavedAt = new DateTimeOffset(2026, 11, 20, 3, 0, 0, TimeSpan.Zero);
        var wire = new UploadWire();
        var api = new ApiClient(wire.CreateHandler);
        var auth = new AuthService(api, Path.Combine(_root, "jia-token-upload.json"))
        {
            ServerUrl = _isolated.ApiBaseUrl,
        };
        var credentials = _isolated.Credentials.Jia!;
        Assert.True(await auth.LoginAsync(credentials.Username, credentials.Password));
        var accountId = Assert.IsType<string>(auth.CurrentUserId);
        Assert.Equal(_isolated.Manifest.Accounts["jia"].Id, accountId);

        await using var provider = Services(store, api, accountId);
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
                    var body = Assert.Single(Descendants<TextBox>(
                        (FrameworkElement)window.FindName("DocumentFlowPanel")));
                    body.CaretIndex = body.Text.Length;
                    clock = photoSavedAt;
                    await window.ImportFilesForTestAsync([photoPath], LocalNoteMaterialKind.Photo);
                }
                finally
                {
                    Close(window);
                }
            });

            var photoNote = await store.LoadAsync(note.NoteId);
            Assert.Equal(createdAt, photoNote.CreatedAt);
            Assert.Equal(photoSavedAt, photoNote.UpdatedAt);
            var photo = Assert.Single(photoNote.Materials);
            var version = photoNote.CurrentVersionId;
            var noteIdText = note.NoteId.ToString("D");
            var versionText = version.ToString("D");
            var bundle = await new ServerNoteMaterialBundleBuilder(store).BuildAsync(note.NoteId, version);
            var photoFile = Assert.Single(bundle.Files, file => file.Kind == "Photo");
            Assert.Equal(photo.ContentSha256, photoFile.Sha256);
            Assert.Equal($"assets/{photo.MaterialId:D}.png", photoFile.Path);
            Assert.NotNull(photoFile.BlockId);
            var versionPath = Path.Combine(storeRoot, "notes", note.NoteId.ToString("N"), "versions",
                version.ToString("N") + ".json");
            var beforeVersion = await File.ReadAllBytesAsync(versionPath);

            // A newer local body is deliberately left pending while the earlier photo snapshot is retried.
            clock = photoSavedAt.AddDays(4);
            var newer = await store.SaveAsync(note.NoteId, note.Title, photoNote.Markdown + "\n本机新编辑");
            Assert.NotEqual(version, newer.CurrentVersionId);
            var notePath = Path.Combine(storeRoot, "notes", note.NoteId.ToString("N"), "note.json");
            var beforeNote = await File.ReadAllBytesAsync(notePath);
            var begin = await api.BeginNoteMaterialUploadAsync(new BeginNoteMaterialUploadRequest
            {
                NoteId = noteIdText,
                VersionId = versionText,
                InputJson = bundle.InputJson,
                ManifestJson = bundle.ManifestJson,
                StorageConsent = true,
            });
            Assert.Equal(0, begin?.Code);
            var session = Assert.IsType<NoteMaterialUploadDto>(begin!.Data);
            Assert.Equal(versionText, session.VersionId);
            Assert.Equal("Uploading", session.Phase);
            var missingPhoto = session.Files.Single(file => file.Path == photoFile.Path);
            Assert.Equal(1, missingPhoto.PartCount);
            var stagedFiles = session.Files.Where(file => file.Index != missingPhoto.Index).ToArray();
            Assert.Equal(new[] { "document.md", "note.json" }, stagedFiles.Select(file => file.Path).Order());
            foreach (var stagedFile in stagedFiles)
            {
                Assert.Equal(1, stagedFile.PartCount);
                await using var document = bundle.Files[stagedFile.Index].OpenRead();
                var part = await api.UploadNoteMaterialPartAsync(
                    version, stagedFile.Index, 0, stagedFile.Sha256, document);
                Assert.Equal(0, part?.Code);
            }

            await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
            {
                NoteId = note.NoteId,
                ServerUrl = _isolated.ApiBaseUrl,
                AccountId = accountId,
                LastVersionId = version,
                Phase = session.Phase,
                UpdatedAt = session.CreatedAt,
            });
            wire.FailPartPath = $"/api/v1/native-notes/versions/{version:D}/files/{missingPhoto.Index}/parts/0";
            wire.Parts.Clear();
            LocalNoteCloudBinding? failedBinding = null;

            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    var row = await WaitForUploadRowAsync(window, note.NoteId, "上传：上次上传中断");
                    Assert.Equal(version, row.RetryUploadVersionId);
                    await ClickUploadButtonAsync(window, row, "重试上传");
                    row = await WaitForUploadRowAsync(window, note.NoteId, "上传：上传失败");
                    Assert.Equal(version, row.RetryUploadVersionId);
                    Assert.Equal(Visibility.Visible, row.UploadRetryVisibility);
                    failedBinding = Assert.IsType<LocalNoteCloudBinding>(
                        await store.LoadCloudBindingAsync(note.NoteId, _isolated.ApiBaseUrl, accountId));

                    var heldPart = wire.HoldNextPhotoPartAsync();
                    await ClickUploadButtonAsync(window, row, "重试上传");
                    await heldPart.WaitAsync(TimeSpan.FromSeconds(20));
                    row = await WaitForUploadRowAsync(window, note.NoteId, "上传：上传中");
                    Assert.Equal(Visibility.Visible, row.UploadCancelVisibility);
                    var active = Assert.IsType<LocalNoteCloudBinding>(
                        await store.LoadCloudBindingAsync(note.NoteId, _isolated.ApiBaseUrl, accountId));
                    Assert.Equal("Uploading", active.Phase);
                    Assert.Equal(version, active.LastVersionId);
                    Assert.NotEqual(failedBinding.UploadAttemptId, active.UploadAttemptId);

                    await ClickUploadButtonAsync(window, row, "取消上传");
                    row = await WaitForUploadRowAsync(window, note.NoteId, "上传：已取消");
                    Assert.Equal(version, row.RetryUploadVersionId);
                    Assert.Equal(Visibility.Visible, row.UploadRetryVisibility);
                    var cancelled = Assert.IsType<LocalNoteCloudBinding>(
                        await store.LoadCloudBindingAsync(note.NoteId, _isolated.ApiBaseUrl, accountId));
                    Assert.Equal("Cancelled", cancelled.Phase);
                    Assert.Equal(active.UploadAttemptId, cancelled.UploadAttemptId);
                    Assert.Equal(version, cancelled.LastVersionId);
                    Assert.Null(cancelled.CurrentVersionId);
                    Assert.Single(wire.Parts);
                    Assert.Empty(wire.Completions);
                    IsolatedApiEnvironment.Trace("[ISOLATED-UPLOAD-CANCELLED] " + JsonSerializer.Serialize(new
                    {
                        accountId, noteId = noteIdText, version,
                        cancelled.UploadAttemptId, cancelled.Phase, missingPart = wire.FailPartPath,
                    }));
                }
                finally
                {
                    Close(window);
                }
            });

            var failure = Assert.Single(wire.Parts, part => part.Status == HttpStatusCode.BadRequest);
            Assert.Equal(wire.FailPartPath, failure.Path);
            Assert.NotEqual(failure.SentDigest, failure.BodyDigest);
            Assert.Equal(photoFile.Sha256, failure.BodyDigest);
            Assert.False(string.IsNullOrWhiteSpace(failure.CorrelationId));
            Assert.Equal(40001, failure.Code);
            Assert.Equal(failure, Assert.Single(wire.Parts));
            Assert.Empty(wire.Completions);
            var persistedFailure = Assert.IsType<LocalNoteCloudBinding>(failedBinding);
            Assert.Equal("Failed", persistedFailure.Phase);
            Assert.Equal(version, persistedFailure.LastVersionId);
            Assert.Null(persistedFailure.CurrentVersionId);
            Assert.Equal(beforeNote, await File.ReadAllBytesAsync(notePath));
            Assert.Equal(beforeVersion, await File.ReadAllBytesAsync(versionPath));

            wire.Parts.Clear();
            var reopenedStore = new LocalNoteStore(storeRoot);
            await using var reopenedProvider = Services(reopenedStore, api, accountId);
            SwapServices(reopenedProvider);
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    var row = await WaitForUploadRowAsync(window, note.NoteId, "上传：已取消");
                    Assert.Equal(version, row.RetryUploadVersionId);
                    await ClickUploadButtonAsync(window, row, "重试上传");
                    row = await WaitForUploadRowAsync(window, note.NoteId, "上传：有未上传修改", wire);
                    Assert.Equal(newer.CurrentVersionId, row.Note.CurrentVersionId);
                    Assert.Equal(newer.UpdatedAt, row.Note.UpdatedAt);
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var reopenedBundle = await new ServerNoteMaterialBundleBuilder(reopenedStore)
                        .BuildAsync(note.NoteId, version);
                    Assert.Equal(bundle.InputJson, reopenedBundle.InputJson);
                    Assert.Equal(bundle.ManifestJson, reopenedBundle.ManifestJson);
                    var reopenedVersion = await reopenedStore.LoadVersionAsync(note.NoteId, version);
                    await NativeNoteMaterialSaveWindowTests.TraceFrozenBundleAsync(
                        output, "photo-window-reopen", reopenedBundle, reopenedVersion, createdAt);
                }
                finally
                {
                    Close(window);
                }
            });

            var retried = Assert.Single(wire.Parts);
            Assert.Equal(wire.FailPartPath, retried.Path);
            Assert.Equal(HttpStatusCode.OK, retried.Status);
            Assert.Equal(photoFile.Sha256, retried.SentDigest);
            Assert.Equal(photoFile.Sha256, retried.BodyDigest);
            var complete = Assert.Single(wire.Completions);
            Assert.Equal($"/api/v1/native-notes/versions/{version:D}/complete", complete.Path);
            Assert.Equal(HttpStatusCode.OK, complete.Status);
            Assert.Equal(0, complete.Code);
            Assert.Equal(noteIdText, complete.NoteId);
            Assert.Equal(versionText, complete.VersionId);
            Assert.Equal("Uploaded", complete.Phase);
            var current = Assert.IsType<NoteMaterialVersionDto>((await api.GetNativeNoteCurrentAsync(note.NoteId))?.Data);
            Assert.Equal(noteIdText, current.Upload.NoteId);
            Assert.Equal(versionText, current.Upload.VersionId);
            Assert.Equal("Uploaded", current.Upload.Phase);
            Assert.True(current.Upload.IsCurrent);
            Assert.Equal(bundle.InputJson, current.InputJson);
            Assert.Equal(bundle.ManifestJson, current.ManifestJson);
            var binding = Assert.IsType<LocalNoteCloudBinding>(
                await reopenedStore.LoadCloudBindingAsync(note.NoteId, _isolated.ApiBaseUrl, accountId));
            Assert.Equal(version, binding.CurrentVersionId);
            Assert.Equal("Uploaded", binding.Phase);
            Assert.Equal(beforeNote, await File.ReadAllBytesAsync(notePath));
            Assert.Equal(beforeVersion, await File.ReadAllBytesAsync(versionPath));

            var search = Assert.IsType<GlobalSearchResult>(
                (await api.SearchAsync(query, sort: "recent_edited"))?.Data);
            var hit = Assert.Single(search.Items);
            Assert.Equal(noteIdText, hit.Id);
            Assert.Equal(createdAt, hit.CreatedAt);
            Assert.Equal(photoSavedAt, hit.UpdatedAt);
            using var listClient = new HttpClient(new HttpClientHandler { UseProxy = false });
            listClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", auth.CurrentAccessToken);
            using var list = JsonDocument.Parse(await listClient.GetStringAsync(
                $"{_isolated.ApiBaseUrl}/api/v1/native-notes?offset=0&limit=50&sort=recent_edited"));
            var listed = Assert.Single(list.RootElement.GetProperty("data").GetProperty("items").EnumerateArray(),
                row => row.GetProperty("noteId").GetString() == noteIdText);
            Assert.Equal(versionText, listed.GetProperty("currentVersionId").GetString());
            Assert.Equal(createdAt, listed.GetProperty("createdAt").GetDateTimeOffset());
            Assert.Equal(photoSavedAt, listed.GetProperty("lastModifiedAt").GetDateTimeOffset());
            var serverLog = await _isolated.WaitForRequestLogAsync(failure.CorrelationId);
            Assert.Equal(failure.Path, serverLog.GetProperty("RequestPath").GetString());
            Assert.Equal(400, serverLog.GetProperty("StatusCode").GetInt32());

            var result = "[ISOLATED-UPLOAD] " + JsonSerializer.Serialize(new
            {
                accountId, noteId = noteIdText, version, newerLocalVersion = newer.CurrentVersionId,
                photo.MaterialId, photoFile.Path, photoFile.BlockId, photoFile.Sha256, photoFile.SizeBytes,
                failed = failure, retry = retried, alreadyUploaded = stagedFiles.Select(file => file.Path),
                complete, completedVersion = current.Upload.VersionId, current.Upload.Phase,
                createdAt, photoSavedAt, uploadAcceptedAt = session.CreatedAt, binding.UpdatedAt,
                listVersion = listed.GetProperty("currentVersionId").GetString(),
                searchUpdatedAt = hit.UpdatedAt, apiFailureStatus = serverLog.GetProperty("StatusCode").GetInt32(),
                clientFailure = persistedFailure.UploadError,
            });
            IsolatedApiEnvironment.Trace(result);
            Assert.True(persistedFailure.UploadCorrelationId == failure.CorrelationId, result);
            Assert.Contains("HTTP 400", persistedFailure.UploadError ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("40001", persistedFailure.UploadError ?? string.Empty, StringComparison.Ordinal);

            await _isolated.RunProcessingClockProbeAsync(note.NoteId, version, query);
            var processing = Assert.IsType<NoteProcessingStatusDto>(
                (await api.GetNoteProcessingStatusAsync(note.NoteId, version))?.Data);
            Assert.Equal(NoteProcessingState.Completed, processing.State);
            Assert.Equal(NoteProcessingChainState.Succeeded, processing.Derived.State);
            Assert.Equal(noteIdText, processing.NoteId);
            Assert.Equal(versionText, processing.VersionId);
            Assert.Equal(beforeNote, await File.ReadAllBytesAsync(notePath));
            Assert.Equal(beforeVersion, await File.ReadAllBytesAsync(versionPath));
        }
        finally
        {
            SwapServices(previous);
        }
    }

    [Fact]
    public async Task IsolatedApiUploadsReopenedWindowRecordingWithoutChangingEitherContentClock()
    {
        const string query = "录音首存取证词";
        const int sampleRate = 16_000;
        const int seconds = 35;
        const long expectedSamples = (long)sampleRate * seconds;
        var createdAt = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var bodyEditedAt = new DateTimeOffset(2026, 11, 3, 2, 0, 0, TimeSpan.Zero);
        var recordingSavedAt = new DateTimeOffset(2026, 11, 20, 3, 0, 0, TimeSpan.Zero);
        var finishedAt = recordingSavedAt.AddDays(1);
        var reopenedAt = finishedAt.AddDays(3);
        var clock = createdAt;
        var storeRoot = Path.Combine(_root, "audio-notes");
        var store = new LocalNoteStore(storeRoot, clock: () => clock);
        var note = await store.CreateAsync("甲·WPF 录音首存");
        clock = bodyEditedAt;
        var body = await store.SaveAsync(note.NoteId, note.Title, query);
        var api = new ApiClient();
        var auth = new AuthService(api, Path.Combine(_root, "jia-token-recording.json"))
        {
            ServerUrl = _isolated.ApiBaseUrl,
        };
        var credentials = _isolated.Credentials.Jia!;
        Assert.True(await auth.LoginAsync(credentials.Username, credentials.Password));
        var accountId = Assert.IsType<string>(auth.CurrentUserId);
        Assert.Equal(_isolated.Manifest.Accounts["jia"].Id, accountId);

        var capture = new NativeNoteMaterialSaveWindowTests.WindowCaptureFactory();
        await using var provider = Services(store, api, accountId, capture);
        var previous = SwapServices(provider);
        var recordingMaterialId = Guid.Empty;
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var editor = Assert.Single(Descendants<TextBox>(
                        (FrameworkElement)window.FindName("DocumentFlowPanel")));
                    editor.CaretIndex = editor.Text.Length;
                    clock = recordingSavedAt;
                    await window.ToggleRecordingAsync();
                    Assert.True(provider.GetRequiredService<WindowsRecordingService>().IsRecording);
                    var pcm = new byte[sampleRate * sizeof(short)];
                    for (var sample = 0; sample < sampleRate; sample++)
                    {
                        var amplitude = (short)(Math.Sin(sample * 2 * Math.PI * 440 / sampleRate) * 8000);
                        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(sample * sizeof(short)), amplitude);
                    }
                    for (var second = 0; second < seconds; second++)
                    {
                        capture.Last.Emit(pcm);
                    }
                    await window.ToggleRecordingAsync();

                    var draft = await store.LoadAsync(note.NoteId);
                    Assert.Equal(createdAt, draft.CreatedAt);
                    Assert.Equal(recordingSavedAt, draft.UpdatedAt);
                    Assert.Equal(body.CurrentVersionId, draft.CurrentVersionId);
                    Assert.StartsWith(query, draft.Markdown, StringComparison.Ordinal);
                    var recorded = Assert.Single(draft.Materials);
                    recordingMaterialId = recorded.MaterialId;
                    Assert.Equal(LocalNoteMaterialKind.Recording, recorded.Kind);
                    Assert.Equal(seconds * 1000L, recorded.DurationMilliseconds);
                    clock = finishedAt;
                    await window.FinishCurrentNoteAsync();
                }
                finally
                {
                    Close(window);
                }
            });

            var frozenNote = await store.LoadAsync(note.NoteId);
            Assert.NotEqual(body.CurrentVersionId, frozenNote.CurrentVersionId);
            Assert.Equal(createdAt, frozenNote.CreatedAt);
            Assert.Equal(recordingSavedAt, frozenNote.UpdatedAt);
            var material = Assert.Single(frozenNote.Materials);
            Assert.Equal(recordingMaterialId, material.MaterialId);
            var versionId = frozenNote.CurrentVersionId;
            var version = await store.LoadVersionAsync(note.NoteId, versionId);
            Assert.Equal(LocalNoteCheckpointReason.Finished, version.Reason);
            Assert.Equal(finishedAt, version.CreatedAt);
            Assert.Equal(recordingSavedAt, version.ContentUpdatedAt);
            Assert.Contains(material.MaterialId, version.MaterialIds);
            var recordingId = Assert.IsType<Guid>(material.RecordingId);
            var original = await new ServerNoteMaterialBundleBuilder(store).BuildAsync(note.NoteId, versionId);

            var reopened = new LocalNoteStore(storeRoot, clock: () => reopenedAt);
            await using var reopenedProvider = Services(reopened, api, accountId);
            SwapServices(reopenedProvider);
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var reread = await reopened.LoadAsync(note.NoteId);
                    Assert.Equal(recordingId, Assert.Single(reread.Materials).RecordingId);
                    Assert.Equal(recordingSavedAt, reread.UpdatedAt);
                    Assert.Equal(versionId, reread.CurrentVersionId);
                    var bundle = await new ServerNoteMaterialBundleBuilder(reopened)
                        .BuildAsync(note.NoteId, versionId);
                    Assert.Equal(original.InputJson, bundle.InputJson);
                    Assert.Equal(original.ManifestJson, bundle.ManifestJson);
                    var audio = Assert.Single(bundle.Files, file => file.Kind == "AudioChunk");
                    Assert.Equal(material.ContentSha256, audio.Sha256);
                    Assert.Equal(recordingId.ToString("D"), audio.RecordingId);
                    Assert.Equal(expectedSamples, audio.Samples);
                    using var manifest = JsonDocument.Parse(bundle.ManifestJson);
                    var audioEntry = Assert.Single(manifest.RootElement.GetProperty("files").EnumerateArray(),
                        file => file.GetProperty("path").GetString() == audio.Path);
                    Assert.Equal(expectedSamples, audioEntry.GetProperty("samples").GetInt64());
                    await using var wave = audio.OpenRead();
                    var header = new byte[44];
                    await wave.ReadExactlyAsync(header);
                    Assert.True(header.AsSpan(36, 4).SequenceEqual("data"u8));
                    Assert.Equal(expectedSamples * sizeof(short), (long)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40)));
                    Assert.Equal(header.Length + expectedSamples * sizeof(short), wave.Length);
                    wave.Position = 0;
                    Assert.Equal(audio.Sha256, Convert.ToHexString(await SHA256.HashDataAsync(wave)).ToLowerInvariant());
                    var cloud = reopenedProvider.GetRequiredService<CloudNoteMaterialService>();
                    var first = await cloud.UploadVersionAsync(note.NoteId, versionId, userConfirmedStorage: true);
                    Assert.Equal("Uploaded", first.Upload.Phase);
                    Assert.Equal(versionId, first.Binding.CurrentVersionId);
                    Assert.True(first.Upload.CreatedAt > reopenedAt);
                    var repeated = await cloud.UploadVersionAsync(note.NoteId, versionId, userConfirmedStorage: true);
                    Assert.Equal(first.Upload.CreatedAt, repeated.Upload.CreatedAt);
                    Assert.Equal(first.Upload.VersionId, repeated.Upload.VersionId);
                    var row = await WaitForUploadRowAsync(window, note.NoteId, "上传：已上传");
                    Assert.Equal(recordingSavedAt, row.Note.UpdatedAt);

                    var evidence = "[ISOLATED-RECORDING-UPLOAD] " + JsonSerializer.Serialize(new
                    {
                        note.NoteId, versionId, recordingId, material.MaterialId, audio.Sha256, audio.SizeBytes,
                        samples = audio.Samples, createdAt, bodyEditedAt, recordingSavedAt,
                        finishedAt, reopenedAt, uploadAcceptedAt = first.Upload.CreatedAt,
                    });
                    output.WriteLine(evidence);
                    IsolatedApiEnvironment.Trace(evidence);
                }
                finally
                {
                    Close(window);
                }
            });

            await _isolated.RunProcessingClockProbeAsync(note.NoteId, versionId, query, recordingId);
            var status = Assert.IsType<NoteProcessingStatusDto>(
                (await api.GetNoteProcessingStatusAsync(note.NoteId, versionId))?.Data);
            Assert.Equal(NoteProcessingState.Completed, status.State);
            Assert.Equal(NoteProcessingChainState.Succeeded, status.Asr.State);
            Assert.Equal(NoteProcessingChainState.Succeeded, status.Derived.State);
            Assert.Equal(versionId.ToString("D"), status.VersionId);
            var after = await reopened.LoadAsync(note.NoteId);
            Assert.Equal(createdAt, after.CreatedAt);
            Assert.Equal(recordingSavedAt, after.UpdatedAt);
            Assert.Equal(versionId, after.CurrentVersionId);
            var current = Assert.IsType<NoteMaterialVersionDto>((await api.GetNativeNoteCurrentAsync(note.NoteId))?.Data);
            Assert.Equal(original.InputJson, current.InputJson);
            Assert.Equal(original.ManifestJson, current.ManifestJson);
        }
        finally
        {
            SwapServices(previous);
        }
    }

    private static async Task<NativeNoteListRow> WaitForUploadRowAsync(
        NativeNotesWindow window, Guid noteId, string status, UploadWire? wire = null)
    {
        var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
        for (var attempt = 0; attempt < 320; attempt++)
        {
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            var row = list.Items.OfType<NativeNoteListRow>().SingleOrDefault(item => item.Note.NoteId == noteId);
            if (row?.UploadStatusText == status)
            {
                return row;
            }
            await Task.Delay(50);
        }

        throw new XunitException($"笔记 {noteId} 未到达「{status}」。当前："
            + string.Join(", ", list.Items.OfType<NativeNoteListRow>()
                .Select(row => $"{row.UploadStatusText} ({row.UploadErrorText})"))
            + $"；分片和完成回执：{JsonSerializer.Serialize(new { parts = wire?.Parts, completions = wire?.Completions })}");
    }

    private static async Task ClickUploadButtonAsync(NativeNotesWindow window, NativeNoteListRow previousRow, string label)
    {
        var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
        var libraryToggle = Assert.IsType<Button>(window.FindName("LibraryToggleButton"));
        var saveState = Assert.IsType<TextBlock>(window.FindName("SaveStateText"));
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            // Opening the first note finishes asynchronously and may collapse the narrow library.
            if (!list.IsVisible && saveState.Text == "已加载固定版本")
            {
                libraryToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
            }

            // A list refresh can recreate the row while the test reads the persisted upload state.
            var row = list.Items.OfType<NativeNoteListRow>().SingleOrDefault(candidate =>
                candidate.Note.NoteId == previousRow.Note.NoteId
                && candidate.RetryUploadVersionId == previousRow.RetryUploadVersionId
                && candidate.UploadStatusText == previousRow.UploadStatusText);
            if (row is not null)
            {
                list.ScrollIntoView(row);
                window.UpdateLayout();
                if (list.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement container
                    && Descendants<Button>(container).SingleOrDefault(candidate =>
                        candidate.IsVisible && candidate.IsEnabled && Equals(candidate.Content, label)) is { } button)
                {
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    return;
                }
            }
            await Task.Delay(50);
        }

        throw new XunitException($"未在笔记 {previousRow.Note.NoteId} 的「{previousRow.UploadStatusText}」行找到「{label}」按钮。"
            + $" 列表可见={list.IsVisible}，编辑区={saveState.Text}。");
    }

    private sealed record UploadPart(
        string Path, string SentDigest, string BodyDigest, HttpStatusCode Status, string CorrelationId, int? Code);

    private sealed record UploadComplete(
        string Path, HttpStatusCode Status, int? Code, string? NoteId, string? VersionId, string? Phase);

    private sealed class UploadWire
    {
        private int _faultStillPending = 1;
        private int _holdNextPhotoPart;
        private readonly TaskCompletionSource _photoPartHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? FailPartPath { get; set; }
        public ConcurrentQueue<UploadPart> Parts { get; } = new();
        public ConcurrentQueue<UploadComplete> Completions { get; } = new();

        public HttpMessageHandler CreateHandler() => new Observer(this);

        public Task HoldNextPhotoPartAsync()
        {
            Interlocked.Exchange(ref _holdNextPhotoPart, 1);
            return _photoPartHeld.Task;
        }

        private sealed class Observer(UploadWire wire)
            : DelegatingHandler(new HttpClientHandler { UseProxy = false })
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri is not { } uri)
                {
                    return await base.SendAsync(request, cancellationToken);
                }

                if (request.Method == HttpMethod.Post && uri.AbsolutePath.EndsWith("/complete", StringComparison.Ordinal))
                {
                    var response = await base.SendAsync(request, cancellationToken);
                    using var receiptJson = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
                    var envelope = receiptJson.RootElement;
                    int? completionCode = envelope.TryGetProperty("code", out var resultCode) ? resultCode.GetInt32() : null;
                    var data = envelope.TryGetProperty("data", out var resultData) && resultData.ValueKind == JsonValueKind.Object
                        ? resultData.Deserialize<NoteMaterialUploadDto>() : null;
                    var complete = new UploadComplete(uri.AbsolutePath, response.StatusCode, completionCode,
                        data?.NoteId, data?.VersionId, data?.Phase);
                    wire.Completions.Enqueue(complete);
                    IsolatedApiEnvironment.Trace("[ISOLATED-COMPLETE] " + JsonSerializer.Serialize(complete));
                    return response;
                }

                if (request.Method != HttpMethod.Put || !uri.AbsolutePath.Contains("/parts/", StringComparison.Ordinal))
                {
                    return await base.SendAsync(request, cancellationToken);
                }

                var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                var bodyDigest = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
                var sentDigest = uri.Query["?sha256=".Length..];
                if (uri.AbsolutePath == wire.FailPartPath && Interlocked.Exchange(ref wire._faultStillPending, 0) == 1)
                {
                    sentDigest = new string('0', 64);
                    request.RequestUri = new UriBuilder(uri) { Query = "sha256=" + sentDigest }.Uri;
                }
                if (uri.AbsolutePath == wire.FailPartPath && Interlocked.Exchange(ref wire._holdNextPhotoPart, 0) == 1)
                {
                    wire._photoPartHeld.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                var result = await base.SendAsync(request, cancellationToken);
                var correlation = result.Headers.TryGetValues("X-Correlation-Id", out var ids)
                    ? ids.Single()
                    : string.Empty;
                using var receipt = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync(cancellationToken));
                int? code = receipt.RootElement.TryGetProperty("code", out var value) ? value.GetInt32() : null;
                var part = new UploadPart(uri.AbsolutePath, sentDigest, bodyDigest, result.StatusCode, correlation, code);
                wire.Parts.Enqueue(part);
                IsolatedApiEnvironment.Trace("[ISOLATED-PART] " + JsonSerializer.Serialize(part));
                return result;
            }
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

    private ServiceProvider Services(
        LocalNoteStore store, ApiClient api, string accountId = "isolation",
        IAudioCaptureBackendFactory? captureFactory = null,
        AuthService? auth = null)
    {
        var recording = new WindowsRecordingService(
            store,
            captureFactory ?? new NoopCaptureFactory(),
            Path.Combine(_root, "recordings"));
        var cloud = auth is null
            ? new CloudNoteMaterialService(api, store, () => new CloudNoteAccountScope(_isolated.ApiBaseUrl, accountId))
            : new CloudNoteMaterialService(api, auth, store);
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
