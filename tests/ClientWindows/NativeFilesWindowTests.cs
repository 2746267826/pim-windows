using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Xunit;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListView = System.Windows.Controls.ListView;
using ListViewItem = System.Windows.Controls.ListViewItem;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeFilesWindowTests(WpfApplicationFixture wpf)
{
    private const string FileName = "k03-name-proof.txt";

    [Fact]
    public void LocalTextPreview_AcceptsOnlyTheSelectedDeploymentsContentGrant()
    {
        const string server = "https://pim.invalid/tenant/api/v1";
        var grant = LocalFileTextPreview.ResolveLocalGrant(server, "/tenant/api/v1/files/local/content?ticket=sample");
        Assert.Equal("pim.invalid", grant.Host);
        Assert.Equal("/tenant/api/v1/files/local/content", grant.AbsolutePath);
        foreach (var other in new[]
        {
            "/another/api/v1/files/local/content?ticket=sample",
            "https://another.invalid/tenant/api/v1/files/local/content?ticket=sample",
            "/tenant/api/v1/files/local/content?ticket=sample&other=1",
        })
            Assert.Throws<FileViewException>(() => LocalFileTextPreview.ResolveLocalGrant(server, other));
    }

    [Fact]
    public async Task WorkbenchFiles_OpensSignedOutWithoutSendingFileRequests()
    {
        await wpf.RunAsync(async () =>
        {
            var api = new ApiClient(() => new RejectRequests());
            var auth = new AuthService(api);
            var workbench = new NativeWorkbenchWindow(auth, api);
            try
            {
                workbench.Show();
                var files = await OpenFiles(workbench);
                await WaitUntil(() => Control<TextBlock>(files, "StatusText").Text.Contains("登录"), "未登录提示");
                Assert.Empty(Control<ListView>(files, "EntriesList").Items);
                Assert.False(Control<Button>(files, "OpenButton").IsEnabled);
            }
            finally
            {
                workbench.Close();
            }
        });
    }

    [Fact]
    public async Task WorkbenchFiles_SwitchingSourcesIgnoresLateDirectoryResponse()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-switch-");
        using var wire = new SwitchingFilesHandler();
        try
        {
            var api = new ApiClient(() => wire);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var sources = Control<ComboBox>(files, "SourceBox");
                    var rows = Control<ListView>(files, "EntriesList");
                    await SelectVisibleRow(rows, "同名目录", "/同名目录");
                    Assert.Equal(SwitchingFilesHandler.AlphaFolder, rows.SelectedValue);
                    await ClickAsync(files, "OpenButton");
                    await wire.AlphaStarted.Task.WaitAsync(TimeSpan.FromSeconds(12));

                    sources.SelectedIndex = 1;
                    await SelectVisibleRow(rows, "同名目录", "/同名目录");
                    Assert.Equal(SwitchingFilesHandler.BetaFolder, rows.SelectedValue);
                    Assert.Equal("/", Control<TextBlock>(files, "DirectoryText").Text);
                    await ClickAsync(files, "OpenButton");
                    await SelectVisibleRow(rows, FileName, "/同名目录/" + FileName);
                    Assert.Equal(SwitchingFilesHandler.BetaFile, rows.SelectedValue);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => Control<TextBlock>(files, "StatusText").Text.Contains("已取得所选文件的预览链接"), "来源预览回执");
                    Assert.Equal(SwitchingFilesHandler.BetaFile, wire.PreviewId);
                    Assert.Empty(Control<TextBox>(files, "PreviewBody").Text);

                    wire.ReleaseAlpha.TrySetResult();
                    await wire.AlphaReturned.Task.WaitAsync(TimeSpan.FromSeconds(12));
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Assert.Single(rows.Items.Cast<object>());
                    Assert.Equal(SwitchingFilesHandler.BetaFile, rows.SelectedValue);
                    Assert.Equal(SwitchingFilesHandler.BetaSource, sources.SelectedValue);
                }
                finally
                {
                    wire.ReleaseAlpha.TrySetResult();
                    workbench.Close();
                }
            });
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task WorkbenchFiles_ReadsTwoSameNameItemsFromIsolatedStorage()
    {
        await using var isolated = await IsolatedApiEnvironment.StartAsync(IsolatedApiMode.EmptyAdmin);
        var failNextDirectory = 0;
        string? requestedPreviewId = null;
        var api = new ApiClient(() => new FixtureFileHandler(
            () => Interlocked.Exchange(ref failNextDirectory, 0) == 1,
            id => Volatile.Write(ref requestedPreviewId, id)));
        api.SetBaseUrl(isolated.ApiBaseUrl);
        var auth = new AuthService(api, Path.Combine(isolated.Root, "files-token.json"))
        {
            ServerUrl = isolated.ApiBaseUrl,
        };
        Assert.True(await auth.LoginAsync(isolated.AdminUsername, isolated.AdminPassword));
        var provider = Assert.Single((await api.GetFileProvidersAsync())!.Data!, item => item.Provider == "local");
        using var fixture = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(isolated.ApiBaseUrl),
        };
        fixture.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.CurrentAccessToken);

        var alpha = await SeedFile(fixture, provider.Id, "/k03-path-alpha", 'A');
        var beta = await SeedFile(fixture, provider.Id, "/k03-path-beta", 'B');
        Assert.NotEqual(alpha.Id, beta.Id);
        var sourceId = Guid.Parse(provider.Id);
        var first = (await api.SearchFilesAsync(FileName, sourceId, pageSize: 1))!.Data!;
        var next = (await api.SearchFilesAsync(FileName, sourceId, page: 2, pageSize: 1))!.Data!;
        Assert.Equal(2, first.TotalCount);
        Assert.Equal(2, next.TotalPages);
        Assert.Equal(new[] { alpha.Id, beta.Id }.Order(), new[] { Assert.Single(first.Items).Id, Assert.Single(next.Items).Id }.Order());
        // Observe upstream matching without making the existing MIME / multi-term differences a client requirement.
        var mimeOnly = (await api.SearchFilesAsync("text/plain", sourceId))!.Data!;
        var separateTerms = (await api.SearchFilesAsync("k03-path-alpha k03-name-proof", sourceId))!.Data!;
        IsolatedApiEnvironment.Trace($"[K03-SEARCH] filenameTotal={first.TotalCount} filenamePages={next.TotalPages} "
            + $"mimeOnlyTotal={mimeOnly.TotalCount} separateTermsTotal={separateTerms.TotalCount}");
        await wpf.RunAsync(async () =>
        {
            var workbench = new NativeWorkbenchWindow(auth, api);
            try
            {
                workbench.Show();
                var files = await OpenFiles(workbench);
                var sources = Control<ComboBox>(files, "SourceBox");
                await WaitUntil(() => sources.Items.Count > 0, "可选文件来源");
                sources.SelectedIndex = 0;
                Assert.Equal(provider.Id, sources.SelectedValue);
                var rows = Control<ListView>(files, "EntriesList");
                foreach (var sample in new[] { alpha, beta })
                {
                    await SelectVisibleRow(rows, sample.Directory.TrimStart('/'), sample.Directory);
                    Assert.Equal(sample.FolderId, rows.SelectedValue);
                    if (sample == alpha) Interlocked.Exchange(ref failNextDirectory, 1);
                    await ClickAsync(files, "OpenButton");
                    if (sample == alpha)
                    {
                        await WaitUntil(() => Control<TextBlock>(files, "StatusText").Text.Contains("503"), "目录读取失败原因");
                        Assert.Empty(rows.Items);
                        await ClickAsync(files, "RefreshButton");
                    }
                    await SelectVisibleRow(rows, FileName, sample.Directory + "/" + FileName);
                    await ClickAsync(files, "OpenButton");
                    var body = Control<TextBox>(files, "PreviewBody");
                    await WaitUntil(() => body.Text == sample.Text, "所选源文件的预览内容");
                    Assert.Equal(provider.Id, sources.SelectedValue);
                    Assert.Equal(sample.Directory, Control<TextBlock>(files, "DirectoryText").Text);
                    Assert.Equal(sample.Id, rows.SelectedValue);
                    var observedId = Volatile.Read(ref requestedPreviewId);
                    Assert.Equal(sample.Id, observedId);
                    IsolatedApiEnvironment.Trace($"[K03-WORKBENCH] route=原生主工作区/收集/文件 "
                        + $"provider={sources.SelectedValue} directory={Control<TextBlock>(files, "DirectoryText").Text} "
                        + $"expectedId={sample.Id} listedId={rows.SelectedValue} actualRequestId={observedId} preview=exact-text");
                    await ClickAsync(files, "ParentButton");
                    await WaitUntil(() => Control<TextBlock>(files, "DirectoryText").Text == "/", "返回根目录");
                }

                var scope = Control<ComboBox>(files, "SearchScope");
                scope.SelectedIndex = 1; // 当前来源
                var query = Control<TextBox>(files, "QueryBox");
                query.Text = FileName;
                await ClickAsync(files, "SearchButton");
                await WaitUntil(() => rows.Items.Count == 2, "名称命中的同名条目");
                await SelectVisibleRow(rows, FileName, beta.Directory + "/" + FileName);
                await ClickAsync(files, "OpenButton");
                await WaitUntil(() => Control<TextBox>(files, "PreviewBody").Text == beta.Text, "搜索结果 B");
                await SelectVisibleRow(rows, FileName, alpha.Directory + "/" + FileName);
                await ClickAsync(files, "OpenButton");
                await WaitUntil(() => Control<TextBox>(files, "PreviewBody").Text == alpha.Text, "搜索结果 A");

                query.Text = beta.Directory + "/";
                await ClickAsync(files, "SearchButton");
                await WaitUntil(() => rows.Items.Count == 1, "只由父路径命中的文件");
                await SelectVisibleRow(rows, FileName, beta.Directory + "/" + FileName);
                Assert.Equal(beta.Id, rows.SelectedValue);
                await ClickAsync(files, "OpenButton");
                await WaitUntil(() => Control<TextBox>(files, "PreviewBody").Text == beta.Text, "路径命中的原件");

                query.Text = "k03-path-alpha k03-name-proof";
                await ClickAsync(files, "SearchButton");
                await SelectVisibleRow(rows, FileName, alpha.Directory + "/" + FileName);
                Assert.Equal(alpha.Id, rows.SelectedValue);
                Assert.Single(rows.Items.Cast<object>());
                query.Text = "text/plain";
                await ClickAsync(files, "SearchButton");
                await WaitUntil(() => Control<TextBlock>(files, "StatusText").Text == "已找到 0 项。", "排除仅 MIME 命中");
                Assert.Empty(rows.Items);

                query.Text = "K03_BODY_ONLY_C7";
                await ClickAsync(files, "SearchButton");
                await WaitUntil(() => Control<TextBlock>(files, "StatusText").Text.Contains("0 项"), "正文单独命中的空结果");
                Assert.Empty(rows.Items);
                Assert.Empty(Control<TextBox>(files, "PreviewBody").Text);
                api.SetBaseUrl(isolated.ApiBaseUrl + "/changed-scope");
                await WaitUntil(() => sources.Items.Count == 0, "服务器切换清除来源");
                Assert.False(Control<Button>(files, "OpenButton").IsEnabled);
            }
            finally
            {
                workbench.Close();
            }
        });

        foreach (var sample in new[] { alpha, beta })
        {
            var hash = await ReadDownloadToDisk(fixture, isolated.Root, sample);
            IsolatedApiEnvironment.Trace($"[K03-FILES] provider={provider.Id} path={sample.Directory}/{FileName} "
                + $"id={sample.Id} preview=exact-text downloadProbeBytes=33 sha256={hash}");
        }
    }

    private sealed record Sample(string Directory, string FolderId, string Id, string Text);

    private static async Task<Sample> SeedFile(HttpClient fixture, string providerId, string directory, char marker)
    {
        // Fixture setup only. Neither operation is offered by the read-only Windows client.
        using var folder = await fixture.PostAsJsonAsync("/api/v1/files/folders", new { providerId, path = directory });
        var folderId = await ReadItemId(folder);
        var text = $"K03 preview {marker}\r\nK03_BODY_ONLY_C7\r\n";
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(providerId), "providerId");
        form.Add(new StringContent(directory + "/" + FileName), "path");
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", FileName);
        using var uploaded = await fixture.PostAsync("/api/v1/files/items/upload", form);
        return new Sample(directory, folderId, await ReadItemId(uploaded), text);
    }

    private static async Task<string> ReadItemId(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        return json.RootElement.GetProperty("data").GetProperty("id").GetGuid().ToString("D");
    }

    private static async Task<string> ReadDownloadToDisk(HttpClient fixture, string root, Sample sample)
    {
        // Probe the published JSON download capability separately from the Windows UI.
        using var receipt = await fixture.GetAsync($"/api/v1/files/items/{sample.Id}/download-url");
        Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        using var json = JsonDocument.Parse(await receipt.Content.ReadAsStreamAsync());
        var link = json.RootElement.GetProperty("data").GetProperty("url").GetString();
        Assert.True(link?.StartsWith("/api/v1/files/local/content?ticket=", StringComparison.Ordinal) == true);
        var target = new Uri(fixture.BaseAddress!, link!);
        Assert.True(target.IsLoopback && target.Authority == fixture.BaseAddress!.Authority
            && target.AbsolutePath == "/api/v1/files/local/content");
        using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        using var bytes = await anonymous.GetAsync(target, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, bytes.StatusCode);
        var destination = Path.Combine(root, sample.Id + ".txt");
        await using (var saved = File.Create(destination))
            await bytes.Content.CopyToAsync(saved);
        var actual = await File.ReadAllBytesAsync(destination);
        Assert.Equal(Encoding.UTF8.GetBytes(sample.Text), actual);
        return Convert.ToHexString(SHA256.HashData(actual)).ToLowerInvariant();
    }

    internal static async Task<Window> OpenFiles(NativeWorkbenchWindow workbench)
    {
        var group = Control<System.Windows.Controls.GroupBox>(workbench, "CollectionGroup");
        Assert.Equal("收集", group.Header);
        var entry = Control<Button>(workbench, "FilesButton");
        DependencyObject? ancestor = LogicalTreeHelper.GetParent(entry);
        while (ancestor is not null && ancestor is not System.Windows.Controls.GroupBox)
            ancestor = LogicalTreeHelper.GetParent(ancestor);
        Assert.Same(group, ancestor);
        Assert.Equal("文件", entry.Content);
        await ClickAsync(workbench, "FilesButton");
        await WaitUntil(() => workbench.OwnedWindows.Count == 1, "工作台文件窗口");
        return Assert.Single(workbench.OwnedWindows.Cast<Window>());
    }

    internal static Task SelectVisibleRow(ListView rows, string name, string path) => WaitUntil(() =>
    {
        foreach (var item in rows.Items)
        {
            rows.ScrollIntoView(item);
            rows.UpdateLayout();
            if (rows.ItemContainerGenerator.ContainerFromItem(item) is not ListViewItem row) continue;
            var cells = VisibleCellText(row).ToHashSet(StringComparer.Ordinal);
            if (!cells.Contains(name) || !cells.Contains(path)) continue;
            row.IsSelected = true;
            Assert.Same(item, rows.SelectedItem);
            Assert.Single(rows.SelectedItems.Cast<object>());
            return true;
        }
        return false;
    }, "按可见名称及路径选择文件条目");

    private static IEnumerable<string> VisibleCellText(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock text)
            {
                if (text.IsVisible) yield return text.Text;
            }
            else
            {
                foreach (var value in VisibleCellText(child)) yield return value;
            }
        }
    }

    internal static T Control<T>(Window owner, string name) where T : FrameworkElement =>
        Assert.IsType<T>(owner.FindName(name));

    internal static async Task ClickAsync(Window owner, string name)
    {
        var button = Control<Button>(owner, name);
        // Rows can render before the enclosing async read re-enables the open command.
        // Drive the actual button only when available, with exactly the row the user selected.
        var rows = name == "OpenButton" ? Control<ListView>(owner, "EntriesList") : null;
        var selected = rows?.SelectedItem;
        await WaitUntil(() => button.IsVisible && button.IsEnabled, $"{name} 按钮可见且可操作");
        if (rows is not null)
        {
            Assert.NotNull(selected);
            Assert.Same(selected, Assert.Single(rows.SelectedItems.Cast<object>()));
        }
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        // WPF posts Invoke to the dispatcher. Let the click handler consume the current
        // selection before the test tries to select a row from the next directory.
        await Dispatcher.Yield(DispatcherPriority.Background);
    }

    internal static async Task WaitUntil(Func<bool> predicate, string operation)
    {
        var elapsed = Stopwatch.StartNew();
        while (!predicate())
        {
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(12), operation);
            await Task.Delay(20);
        }
    }

    private sealed class RejectRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("未登录时不应发送文件请求。");
    }

    private sealed class FixtureFileHandler(Func<bool> failNextDirectory, Action<string> observedPreview)
        : DelegatingHandler(ApiClient.CreateDefaultHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/api/v1/files/items" && failNextDirectory())
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request });
            if (uri.AbsolutePath.StartsWith("/api/v1/files/items/", StringComparison.Ordinal)
                && uri.AbsolutePath.EndsWith("/preview-url", StringComparison.Ordinal))
                observedPreview(uri.Segments[^2].TrimEnd('/'));
            return base.SendAsync(request, ct);
        }
    }

    private sealed class SwitchingFilesHandler : HttpMessageHandler
    {
        private const string AlphaSource = "aaaaaaaa-0000-0000-0000-000000000001";
        public const string BetaSource = "bbbbbbbb-0000-0000-0000-000000000001";
        public const string AlphaFolder = "aaaaaaaa-0000-0000-0000-000000000002";
        public const string BetaFolder = "bbbbbbbb-0000-0000-0000-000000000002";
        public const string BetaFile = "bbbbbbbb-0000-0000-0000-000000000003";
        private const string AlphaFile = "aaaaaaaa-0000-0000-0000-000000000003";
        private const string Stamp = "2026-12-09T00:00:00Z";
        public TaskCompletionSource AlphaStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseAlpha { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AlphaReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? PreviewId { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            object data;
            switch (uri.AbsolutePath)
            {
                case "/api/v1/auth/login":
                    data = new
                    {
                        accessToken = "synthetic-access", refreshToken = "synthetic-refresh", expiresAt = "2099-01-01T00:00:00Z",
                        user = new { id = AlphaSource, username = "files-fixture", displayName = "Files fixture", role = "user" },
                    };
                    break;
                case "/api/v1/files/providers":
                    data = new[] { Source(AlphaSource, true), Source(BetaSource, false) };
                    break;
                case "/api/v1/files/items":
                    var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                    var providerId = query["providerId"];
                    Assert.True(providerId == AlphaSource || providerId == BetaSource);
                    var folder = query["path"] == "/";
                    var alpha = providerId == AlphaSource;
                    if (!folder && alpha)
                    {
                        AlphaStarted.TrySetResult();
                        // The remote reply can outlive the user's switch even if cancellation was requested.
                        await ReleaseAlpha.Task.WaitAsync(TimeSpan.FromSeconds(15));
                        AlphaReturned.TrySetResult();
                    }
                    var item = new
                    {
                        id = folder ? (alpha ? AlphaFolder : BetaFolder) : (alpha ? AlphaFile : BetaFile),
                        providerId, externalFileId = folder ? "folder-" + providerId : "file-" + providerId,
                        parentExternalFileId = folder ? "root" : "folder-" + providerId, itemType = folder ? "folder" : "file",
                        name = folder ? "同名目录" : FileName, path = folder ? "/同名目录" : "/同名目录/" + FileName,
                        indexStatus = "indexed", isDeleted = false, createdAt = Stamp, modifiedAt = Stamp, syncedAt = Stamp,
                    };
                    data = new { result = new { items = new[] { item }, page = 1, pageSize = 100, totalCount = 1, totalPages = 1 } };
                    break;
                case "/api/v1/files/items/" + BetaFile + "/preview-url":
                    PreviewId = uri.Segments[^2].TrimEnd('/');
                    data = new { url = "https://preview.invalid/synthetic" };
                    break;
                default:
                    throw new InvalidOperationException("Unexpected synthetic file request");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = JsonContent.Create(new { code = 0, data, message = "", timestamp = Stamp }),
            };
        }

        private static object Source(string id, bool isDefault) => new
        {
            id, provider = "onedrive", status = "connected", isDefault,
            accountName = isDefault ? "测试来源 A" : "测试来源 B", createdAt = Stamp, updatedAt = Stamp,
        };
    }
}
