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
using Pim.Client.App;
using Pim.Client.Core.Services;
using Xunit;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListView = System.Windows.Controls.ListView;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeFilesWindowTests(WpfApplicationFixture wpf)
{
    private const string FileName = "k03-name-proof.txt";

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
                Assert.Contains("登录", Control<TextBlock>(files, "StatusText").Text);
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
    public async Task WorkbenchFiles_ReadsTwoSameNameItemsFromIsolatedStorage()
    {
        await using var isolated = await IsolatedApiEnvironment.StartAsync(IsolatedApiMode.EmptyAdmin);
        var api = new ApiClient();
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
        await wpf.RunAsync(async () =>
        {
            var workbench = new NativeWorkbenchWindow(auth, api);
            try
            {
                workbench.Show();
                var files = await OpenFiles(workbench);
                var sources = Control<ComboBox>(files, "SourceBox");
                await WaitUntil(() => sources.Items.Count > 0, "可选文件来源");
                sources.SelectedValue = provider.Id;
                var rows = Control<ListView>(files, "EntriesList");
                foreach (var sample in new[] { alpha, beta })
                {
                    await SelectRow(rows, sample.FolderId);
                    Click(files, "OpenButton");
                    await SelectRow(rows, sample.Id);
                    Click(files, "OpenButton");
                    var body = Control<TextBox>(files, "PreviewBody");
                    await WaitUntil(() => body.Text == sample.Text, "所选源文件的预览内容");
                    Assert.Equal(provider.Id, sources.SelectedValue);
                    Assert.Equal(sample.Directory, Control<TextBlock>(files, "DirectoryText").Text);
                    Assert.Equal(sample.Id, rows.SelectedValue);
                    Click(files, "ParentButton");
                    await WaitUntil(() => Control<TextBlock>(files, "DirectoryText").Text == "/", "返回根目录");
                }

                var scope = Control<ComboBox>(files, "SearchScope");
                scope.SelectedIndex = 1; // 当前来源
                var query = Control<TextBox>(files, "QueryBox");
                query.Text = FileName;
                Click(files, "SearchButton");
                await WaitUntil(() => rows.Items.Count == 2, "名称命中的同名条目");
                await SelectRow(rows, beta.Id);
                Click(files, "OpenButton");
                await WaitUntil(() => Control<TextBox>(files, "PreviewBody").Text == beta.Text, "搜索结果 B");
                await SelectRow(rows, alpha.Id);
                Click(files, "OpenButton");
                await WaitUntil(() => Control<TextBox>(files, "PreviewBody").Text == alpha.Text, "搜索结果 A");

                query.Text = beta.Directory + "/";
                Click(files, "SearchButton");
                await WaitUntil(() => rows.Items.Count == 1, "只由父路径命中的文件");
                await SelectRow(rows, beta.Id);
                Click(files, "OpenButton");
                await WaitUntil(() => Control<TextBox>(files, "PreviewBody").Text == beta.Text, "路径命中的原件");

                query.Text = "K03_BODY_ONLY_C7";
                Click(files, "SearchButton");
                await WaitUntil(() => Control<TextBlock>(files, "StatusText").Text.Contains("0 项"), "正文单独命中的空结果");
                Assert.Empty(rows.Items);
                Assert.Empty(Control<TextBox>(files, "PreviewBody").Text);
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
        form.Add(new StringContent(text, Encoding.UTF8, "text/plain"), "file", FileName);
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

    private static async Task<Window> OpenFiles(NativeWorkbenchWindow workbench)
    {
        Click(workbench, "FilesButton");
        await WaitUntil(() => workbench.OwnedWindows.Count == 1, "工作台文件窗口");
        return Assert.Single(workbench.OwnedWindows.Cast<Window>());
    }

    private static async Task SelectRow(ListView rows, string id)
    {
        await WaitUntil(() =>
        {
            rows.SelectedValue = id;
            return Equals(rows.SelectedValue, id) && rows.SelectedIndex >= 0;
        }, "收到并选中指定条目");
    }

    private static T Control<T>(Window owner, string name) where T : FrameworkElement =>
        Assert.IsType<T>(owner.FindName(name));

    private static void Click(Window owner, string name)
    {
        var button = Control<Button>(owner, name);
        Assert.True(button.IsVisible && button.IsEnabled, name);
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static async Task WaitUntil(Func<bool> predicate, string operation)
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
}
