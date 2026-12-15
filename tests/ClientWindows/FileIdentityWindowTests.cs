using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;
using ListView = System.Windows.Controls.ListView;
using TextBox = System.Windows.Controls.TextBox;
using static Pim.Client.App.Tests.NativeFilesWindowTests;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class FileIdentityWindowTests(WpfApplicationFixture wpf, FileIdentityFixture fixture)
    : IClassFixture<FileIdentityFixture>
{
    public enum FolderChange { Empty, Moved, Replaced, ReplacedDuringRead, ForeignPageBeforeRestore }

    [Theory]
    [InlineData(FolderChange.Empty)]
    [InlineData(FolderChange.Moved)]
    [InlineData(FolderChange.Replaced)]
    [InlineData(FolderChange.ReplacedDuringRead)]
    [InlineData(FolderChange.ForeignPageBeforeRestore)]
    public async Task OnlyTheSelectedFolderMayPublishChildrenOrEmptyState(FolderChange change)
    {
        var path = "/k03-folder-" + change;
        var original = await fixture.CreateFolderAsync(path);
        var away = await fixture.CreateFolderAsync(path + "-away");
        var observer = fixture.Observe(path);
        FileItemDto? replacement = null;
        async Task ReplaceFolder()
        {
            await fixture.MoveAsync(original, away.Path);
            replacement = await fixture.CreateFolderAsync(path);
            Assert.NotEqual(original.Id, replacement.Id);
            Assert.NotEqual(original.ExternalFileId, replacement.ExternalFileId);
            var foreign = await fixture.UploadAsync(path + "/only-in-G.txt", "text/plain", "G only"u8.ToArray());
            Assert.Equal(replacement.ExternalFileId, foreign.ParentExternalFileId);
        }

        await wpf.RunAsync(async () =>
        {
            var workbench = new NativeWorkbenchWindow(fixture.Auth, fixture.Api);
            try
            {
                workbench.Show();
                var files = await OpenFiles(workbench);
                var rows = Control<ListView>(files, "EntriesList");
                await SelectVisibleRow(rows, original.Name, path);
                Assert.Equal(original.Id, rows.SelectedValue);
                var changes = (INotifyCollectionChanged)rows.Items;
                var published = 0;
                changes.CollectionChanged += (_, e) => published += e.NewItems?.Count ?? 0;

                switch (change)
                {
                    case FolderChange.Moved:
                        await fixture.MoveAsync(original, away.Path);
                        break;
                    case FolderChange.Replaced:
                        await ReplaceFolder();
                        break;
                    case FolderChange.ReplacedDuringRead:
                        // F was empty when the server produced this page. Hold delivery until G owns its path.
                        observer.AfterChildren = ReplaceFolder;
                        break;
                    case FolderChange.ForeignPageBeforeRestore:
                        // G provides distinguishable children but F is back in place by delivery.
                        observer.BeforeChildren = ReplaceFolder;
                        observer.AfterChildren = async () =>
                        {
                            await fixture.RenameAsync(replacement!, original.Name + "-G");
                            await fixture.MoveAsync(original, "/");
                        };
                        break;
                }
                await ClickAsync(files, "OpenButton");
                var status = Control<TextBlock>(files, "StatusText");
                await WaitUntil(() => status.Text.StartsWith("已载入") || status.Text.Contains("失败"),
                    "读取选中目录 F 的最终状态");
                Assert.Equal(path, Control<TextBlock>(files, "DirectoryText").Text);
                if (change is FolderChange.ReplacedDuringRead or FolderChange.ForeignPageBeforeRestore)
                    Assert.True(observer.Intercepted);
                IsolatedApiEnvironment.Trace($"[K03-DIRECTORY] scenario={change} source={original.ProviderId} "
                    + $"path={path} selected={original.Id} replacement={replacement?.Id ?? "none"} "
                    + $"published={published} rows={rows.Items.Count} status={status.Text}");
                if (change == FolderChange.Empty)
                    Assert.Equal("已载入 0 项，共 0 项。", status.Text);
                else if (change == FolderChange.ReplacedDuringRead)
                    // Pinned service evaluates the guarded read while F still owns the path:
                    // the same response carries F's matching folderId and its true-empty page,
                    // so F's own empty state may publish even though G replaced F during delivery.
                    Assert.Equal("已载入 0 项，共 0 项。", status.Text);
                else if (change == FolderChange.ForeignPageBeforeRestore)
                    // Replacement completes before the guarded read, so at read time the
                    // expected folder exists elsewhere and the pinned service rejects it with
                    // 409/40901; the client must surface the replacement and publish nothing.
                    Assert.True(status.Text.Contains("替换"),
                        $"Expected a same-path replacement notice for {change}; actual={status.Text}, published={published}.");
                else
                    Assert.True(status.Text.Contains("移动") || status.Text.Contains("删除")
                        || status.Text.Contains("替换"),
                        $"Expected a moved/deleted or replacement notice for {change}; actual={status.Text}, published={published}.");
                Assert.Equal(0, published);
                Assert.Empty(rows.Items);
                if (change == FolderChange.Replaced)
                {
                    await ClickAsync(files, "RefreshButton");
                    await WaitUntil(() => status.Text.Contains("移动") || status.Text.Contains("删除")
                        || status.Text.Contains("替换"),
                        "刷新仍保留原选中目录 F 的身份");
                    Assert.Equal(0, published);
                    Assert.Empty(rows.Items);
                }
                if (change != FolderChange.Empty)
                {
                    await ClickAsync(files, "ParentButton");
                    await SelectVisibleRow(rows, away.Name, away.Path);
                    Assert.Equal(away.Id, rows.SelectedValue);
                    if (change == FolderChange.Replaced)
                    {
                        await SelectVisibleRow(rows, original.Name, path);
                        Assert.Equal(replacement!.Id, rows.SelectedValue);
                        await ClickAsync(files, "OpenButton");
                        await SelectVisibleRow(rows, "only-in-G.txt", path + "/only-in-G.txt");
                    }
                }
            }
            finally { workbench.Close(); }
        });
    }

    [Fact]
    public async Task WindowReadsUtf8WhenListedMimeHasCharsetAndKeepsNonTextSeparate()
    {
        const string text = "原生窗口 · UTF-8 读回 🍵\r\n第二行\r\n";
        const string mime = "text/plain; charset=utf-8";
        var folder = await fixture.CreateFolderAsync("/k03-mime");
        var image = await fixture.UploadAsync(folder.Path + "/pixel.png", "image/png", Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a8X8AAAAASUVORK5CYII="));
        var originalBytes = Encoding.UTF8.GetBytes(text);
        var sample = await fixture.UploadAsync(folder.Path + "/参数化.txt", mime, originalBytes);
        Assert.Equal(mime, sample.MimeType);
        var observer = fixture.Observe(folder.Path);
        async Task<FileItemDto> ReadIndexedItem()
        {
            var listing = await fixture.Api.GetFileItemsAsync(Guid.Parse(folder.ProviderId), folder.Path);
            var row = Assert.Single(listing!.Data!.Result.Items, i => i.Id == sample.Id);
            Assert.Equal((sample.ProviderId, sample.Path, mime), (row.ProviderId, row.Path, row.MimeType));
            return row;
        }

        var originalRow = await ReadIndexedItem();
        using var rawGrant = await fixture.Http.GetAsync($"/api/v1/files/items/{sample.Id}/preview-url");
        using var grantJson = JsonDocument.Parse(await rawGrant.Content.ReadAsStreamAsync());
        var rawCode = grantJson.RootElement.GetProperty("code").GetInt32();
        var direct = rawGrant.IsSuccessStatusCode && rawCode == 0;
        string? rawLink;
        if (direct)
            rawLink = grantJson.RootElement.GetProperty("data").GetProperty("url").GetString();
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, rawGrant.StatusCode);
            Assert.Equal(5333, rawCode);
            // The rejected preview cannot supply original bytes. Use the isolated download
            // capability for this evidence only, before modifying any fixture content.
            using var download = await fixture.Http.GetAsync($"/api/v1/files/items/{sample.Id}/download-url");
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            var data = await download.Content.ReadFromJsonAsync<FileLinkDtoApiResponse>();
            rawLink = data?.Data?.Url;
        }
        var rawBytes = await fixture.ReadLocalGrantBytesAsync(rawLink);
        Assert.Equal(originalBytes, rawBytes);
        var digest = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();
        IsolatedApiEnvironment.Trace($"[K03-CHARSET-SOURCE] rawUploadStatus={(int)rawGrant.StatusCode} apiCode={rawCode} "
            + $"receiptId={sample.Id} listedId={originalRow.Id} source={originalRow.ProviderId} "
            + $"bytes={rawBytes.Length} sha256={digest} mime={originalRow.MimeType}");
        if (!direct)
        {
            // The fixture's normal text save canonicalizes the stored content type but
            // leaves the PIM ID, listing MIME and bytes intact. The product never does this.
            using var saved = await fixture.Http.PutAsJsonAsync($"/api/v1/files/items/{sample.Id}/text", new { content = text });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        var indexed = await ReadIndexedItem();
        var available = await fixture.Api.GetFilePreviewUrlAsync(Guid.Parse(sample.Id));
        var previewBytes = await fixture.ReadLocalGrantBytesAsync(available?.Data?.Url);
        Assert.Equal(rawBytes, previewBytes);
        observer.PreviewId = null;
        await wpf.RunAsync(async () =>
        {
            var workbench = new NativeWorkbenchWindow(fixture.Auth, fixture.Api);
            try
            {
                workbench.Show();
                var files = await OpenFiles(workbench);
                var rows = Control<ListView>(files, "EntriesList");
                var status = Control<TextBlock>(files, "StatusText");
                var body = Control<TextBox>(files, "PreviewBody");
                await SelectVisibleRow(rows, folder.Name, folder.Path);
                await ClickAsync(files, "OpenButton");
                await SelectVisibleRow(rows, image.Name, image.Path);
                await ClickAsync(files, "OpenButton");
                await WaitUntil(() => status.Text.Contains("已取得所选文件的预览链接"), "非文本显示链接回执");
                Assert.Equal(image.Id, observer.PreviewId);
                Assert.Empty(body.Text);

                await SelectVisibleRow(rows, sample.Name, sample.Path);
                Assert.Equal(sample.Id, rows.SelectedValue);
                await ClickAsync(files, "OpenButton");
                await WaitUntil(() => status.Text.Contains("已读取") || status.Text.Contains("已取得")
                    || status.Text.Contains("失败"), "所选 charset 文件的最终预览状态");
                Assert.Equal(sample.Id, observer.PreviewId);
                IsolatedApiEnvironment.Trace($"[K03-CHARSET] mime={indexed.MimeType} source={sample.ProviderId} "
                    + $"path={sample.Path} receiptId={sample.Id} listedId={rows.SelectedValue} requestId={observer.PreviewId} "
                    + $"expectedChars={text.Length} displayedChars={body.Text.Length} status={status.Text}");
                Assert.Equal(text, body.Text);
                Assert.True(body.IsVisible);
                var renderedBytes = Encoding.UTF8.GetBytes(body.Text);
                Assert.Equal(previewBytes, renderedBytes);
                IsolatedApiEnvironment.Trace($"[K03-CHARSET-CONTENT] directUpload={direct} receiptId={sample.Id} "
                    + $"bytes={renderedBytes.Length} sha256={Convert.ToHexString(SHA256.HashData(renderedBytes)).ToLowerInvariant()}");
            }
            finally { workbench.Close(); }
        });
    }
}

// This class owns a single disposable API/DB/storage instance. Each case uses a distinct
// directory in the same test account. Product code uses only the four locked GETs.
public sealed class FileIdentityFixture : IAsyncLifetime
{
    private IsolatedApiEnvironment _environment = null!;
    private string _providerId = null!;
    internal HttpClient Http { get; private set; } = null!;

    private ReadObserver _observer = null!;
    internal AuthService Auth { get; private set; } = null!;
    internal ApiClient Api { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        _environment = await IsolatedApiEnvironment.StartAsync(IsolatedApiMode.EmptyAdmin);
        Api = new ApiClient(() => _observer = new ReadObserver());
        Api.SetBaseUrl(_environment.ApiBaseUrl);
        Auth = new AuthService(Api, Path.Combine(_environment.Root, "file-identity-token.json"));
        Assert.True(await Auth.LoginAsync(_environment.AdminUsername, _environment.AdminPassword));
        _providerId = Assert.Single((await Api.GetFileProvidersAsync())!.Data!, s => s.Provider == "local").Id;
        Http = new HttpClient(ApiClient.CreateDefaultHandler()) { BaseAddress = new Uri(_environment.ApiBaseUrl) };
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Auth.CurrentAccessToken);
    }

    internal ReadObserver Observe(string directory)
    {
        _observer.Reset(directory);
        return _observer;
    }

    internal async Task<FileItemDto> CreateFolderAsync(string path)
    {
        using var reply = await Http.PostAsJsonAsync("/api/v1/files/folders", new { providerId = _providerId, path });
        return await ReadItem(reply);
    }

    internal async Task<byte[]> ReadLocalGrantBytesAsync(string? link)
    {
        Assert.True(!string.IsNullOrEmpty(link), "Expected a signed built-in content grant.");
        var target = LocalFileTextPreview.ResolveLocalGrant(Api.CurrentBaseUrl, link!);
        Assert.True(target.IsLoopback);
        using var anonymous = new HttpClient(ApiClient.CreateDefaultHandler());
        using var response = await anonymous.GetAsync(target);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync();
    }

    internal async Task<FileItemDto> UploadAsync(string path, string mime, byte[] bytes)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(_providerId), "providerId");
        form.Add(new StringContent(path), "path");
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = MediaTypeHeaderValue.Parse(mime);
        form.Add(part, "file", Path.GetFileName(path));
        using var reply = await Http.PostAsync("/api/v1/files/items/upload", form);
        return await ReadItem(reply);
    }

    internal async Task MoveAsync(FileItemDto item, string destinationPath)
    {
        using var reply = await Http.PostAsJsonAsync($"/api/v1/files/items/{item.Id}/move", new { destinationPath });
        var moved = await ReadItem(reply);
        Assert.Equal((item.Id, destinationPath.TrimEnd('/') + "/" + item.Name), (moved.Id, moved.Path));
    }

    internal async Task RenameAsync(FileItemDto item, string name)
    {
        using var reply = await Http.PostAsJsonAsync($"/api/v1/files/items/{item.Id}/rename", new { name });
        var renamed = await ReadItem(reply);
        Assert.Equal((item.Id, name), (renamed.Id, renamed.Name));
    }

    private static async Task<FileItemDto> ReadItem(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        Assert.Equal(0, json.RootElement.GetProperty("code").GetInt32());
        return json.RootElement.GetProperty("data").Deserialize<FileItemDto>()!;
    }

    // Actual authenticated loopback requests. The transaction hooks affect only the selected
    // child page, never the independent parent-directory reads used for identity validation.
    internal sealed class ReadObserver : DelegatingHandler
    {
        private string? _directory;
        public ReadObserver() : base(ApiClient.CreateDefaultHandler()) { }
        public void Reset(string directory)
        {
            _directory = directory;
            BeforeChildren = null;
            AfterChildren = null;
            Intercepted = false;
            PreviewId = null;
        }
        public Func<Task>? BeforeChildren { get; set; }
        public Func<Task>? AfterChildren { get; set; }
        public bool Intercepted { get; private set; }
        public volatile string? PreviewId;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/preview-url", StringComparison.Ordinal))
                PreviewId = uri.Segments[^2].TrimEnd('/');
            if (Intercepted || (BeforeChildren is null && AfterChildren is null)
                || uri.AbsolutePath != "/api/v1/files/items"
                || System.Web.HttpUtility.ParseQueryString(uri.Query)["path"] != _directory)
                return await base.SendAsync(request, token);
            Intercepted = true;
            if (BeforeChildren is not null) await BeforeChildren();
            var response = await base.SendAsync(request, token);
            try
            {
                await response.Content.LoadIntoBufferAsync();
                if (AfterChildren is not null) await AfterChildren();
                return response;
            }
            catch { response.Dispose(); throw; }
        }
    }

    public async Task DisposeAsync()
    {
        Http?.Dispose();
        if (_environment is not null) await _environment.DisposeAsync();
    }
}
