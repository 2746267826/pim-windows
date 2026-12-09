using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;
using ComboBox = System.Windows.Controls.ComboBox;
using ListView = System.Windows.Controls.ListView;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class FirstUploadWindowValidation(WpfApplicationFixture wpf, ITestOutputHelper output)
{
    private const string Text = "原生窗口 · UTF-8 读回 🍵\r\n第二行\r\n";
    private const string Mime = "text/plain; charset=utf-8";
    private const string ExpectedHash = "453c3ac3d598eb3735a820f25527c32900d599971f609d33e09e076b3458c169";
    private const string DirectoryPath = "/k03-first";
    private const string SampleName = "original.txt";
    private const string SamplePath = DirectoryPath + "/" + SampleName;

    [Fact]
    public async Task FreshOrdinaryUserFirstOpensOriginalUploadInTheWorkbench()
    {
        var evidence = new PreviewReceipt();
        try
        {
            evidence.Stage = "input";
            var original = new UTF8Encoding(false, true).GetBytes(Text);
            evidence.Digest("input", original);
            PreviewReceipt.Require(original.Length == 46 && PreviewReceipt.Hash(original) == ExpectedHash,
                "Original UTF-8 sample length or SHA-256 differs before upload.");
            await using var server = await IsolatedApiEnvironment.StartFirstUploadPackageAsync(evidence);
            await using var relay = await PreviewTraffic.StartAsync(server.ApiBaseUrl, evidence);
            var api = new ApiClient();
            api.SetBaseUrl(relay.BaseAddress);
            var auth = new AuthService(api, Path.Combine(server.Root, "owner-token.json"));
            evidence.Stage = "owner-login";
            PreviewReceipt.Require(await auth.LoginAsync(server.PreviewOwner, server.PreviewPassword), "Ordinary user login failed.");
            evidence.Set("ownerId", auth.CurrentUserId!);

            // These fixture calls create the original upload, directly on the real API. There is
            // no preview lookup, content request, download or subsequent write in this setup.
            using var setup = new HttpClient(ApiClient.CreateDefaultHandler()) { BaseAddress = new Uri(server.ApiBaseUrl) };
            setup.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.CurrentAccessToken);
            var sources = await setup.GetFromJsonAsync<FileProviderDtoIReadOnlyListApiResponse>("/api/v1/files/providers");
            var source = sources!.Data!.Single(p => p.Provider == "local" && p.Status == "connected");
            evidence.Set("providerId", source.Id);
            evidence.Stage = "create-test-directory";
            using var folderReply = await setup.PostAsJsonAsync("/api/v1/files/folders", new { providerId = source.Id, path = DirectoryPath });
            var folder = await ReadItem(folderReply);
            evidence.Stage = "original-multipart-upload";
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(source.Id), "providerId");
            form.Add(new StringContent(SamplePath), "path");
            var part = new ByteArrayContent(original);
            part.Headers.ContentType = MediaTypeHeaderValue.Parse(Mime);
            form.Add(part, "file", SampleName);
            using var reply = await setup.PostAsync("/api/v1/files/items/upload", form);
            evidence.Set("uploadHttp", (int)reply.StatusCode);
            var uploaded = await ReadItem(reply);
            evidence.Set("uploadId", uploaded.Id);
            evidence.Set("uploadMime", uploaded.MimeType!);
            PreviewReceipt.Require(Guid.TryParse(uploaded.Id, out _) && uploaded.ProviderId == source.Id
                && uploaded.Path == SamplePath && uploaded.MimeType == Mime && uploaded.Size == original.Length,
                "The original upload receipt does not match its source, path, MIME or size.");

            await wpf.RunAsync(async () =>
            {
                evidence.Stage = "workbench-collection-files";
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await NativeFilesWindowTests.OpenFiles(workbench);
                    evidence.Set("entry", "原生主工作区 → 收集 → 文件");
                    var choices = NativeFilesWindowTests.Control<ComboBox>(files, "SourceBox");
                    var rows = NativeFilesWindowTests.Control<ListView>(files, "EntriesList");
                    await NativeFilesWindowTests.WaitUntil(() => choices.Items.Count > 0, "built-in file source");
                    choices.SelectedIndex = -1;
                    choices.SelectedValue = source.Id;
                    PreviewReceipt.Require(Equals(choices.SelectedValue, source.Id), "Selected source differs from the uploaded source.");
                    evidence.Set("selectedProviderId", choices.SelectedValue);
                    evidence.Stage = "visible-folder-and-file";
                    await NativeFilesWindowTests.SelectVisibleRow(rows, folder.Name, DirectoryPath);
                    PreviewReceipt.Require(Equals(rows.SelectedValue, folder.Id), "Visible directory ID differs.");
                    await NativeFilesWindowTests.ClickAsync(files, "OpenButton");
                    await NativeFilesWindowTests.SelectVisibleRow(rows, SampleName, SamplePath);
                    var row = rows.SelectedItem!;
                    var item = TypeDescriptor.GetProperties(row)["Item"]?.GetValue(row) as FileItemDto;
                    PreviewReceipt.Require(item is not null, "Selected WPF row has no file item.");
                    evidence.Set("listedId", item!.Id);
                    evidence.Set("listedMime", item.MimeType!);
                    evidence.Set("selectedRowId", rows.SelectedValue!);
                    evidence.Set("selectedPath", item.Path);
                    PreviewReceipt.Require(item.Id == uploaded.Id && Equals(rows.SelectedValue, uploaded.Id)
                        && item.MimeType == Mime && item.ProviderId == source.Id && item.Path == SamplePath,
                        "The visible file's identity or media type differs from the upload.");

                    evidence.Stage = "window-first-open";
                    relay.Arm(uploaded.Id);
                    await NativeFilesWindowTests.ClickAsync(files, "OpenButton");
                    var body = NativeFilesWindowTests.Control<TextBox>(files, "PreviewBody");
                    var status = NativeFilesWindowTests.Control<TextBlock>(files, "StatusText");
                    await NativeFilesWindowTests.WaitUntil(() => body.IsVisible || status.Text.Contains("失败")
                        || status.Text.Contains("已取得") || status.Text == "文件为空。", "first window preview outcome");
                    var content = relay.VerifyFirstRead(uploaded.Id);
                    evidence.Stage = "compare-same-window";
                    var rendered = new UTF8Encoding(false, true).GetBytes(body.Text);
                    evidence.Digest("visibleUtf8", rendered);
                    evidence.Set("visible", body.IsVisible && files.IsVisible);
                    evidence.Set("expectedUtf16Units", Text.Length);
                    evidence.Set("visibleUtf16Units", body.Text.Length);
                    evidence.Set("textOrdinalEqual", string.Equals(body.Text, Text, StringComparison.Ordinal));
                    evidence.Set("inputEqualsStream", original.SequenceEqual(content));
                    evidence.Set("streamEqualsVisibleUtf8", content.SequenceEqual(rendered));
                    PreviewReceipt.Require(ReferenceEquals(files, workbench.OwnedWindows.Cast<System.Windows.Window>().Single())
                        && files.IsVisible && body.IsVisible && Equals(rows.SelectedValue, uploaded.Id),
                        "The displayed body is not in the original window and selected row.");
                    PreviewReceipt.Require(body.Text == Text && original.SequenceEqual(content) && content.SequenceEqual(rendered),
                        "Input, actual returned stream or visible first-open preview differs.");
                    evidence.Set("sameWindow", true);
                }
                finally { workbench.Close(); }
            });
            evidence.Stage = "completed";
            evidence.Set("result", "PASS");
        }
        catch (Exception ex)
        {
            evidence.Set("result", "FAIL");
            evidence.Set("firstDifference", ex is PreviewValidationException ? ex.Message : ex.GetType().Name);
            throw new XunitException($"First-upload validation failed at {evidence.Stage}: "
                + (ex is PreviewValidationException ? ex.Message : ex.GetType().Name));
        }
        finally
        {
            // Only approved scalars, independent hashes and IDs. HTTP bodies, URLs, tickets,
            // bootstrap material and user credentials are never serialized into the receipt.
            output.WriteLine("[K03-FIRST-UPLOAD] " + evidence.Json());
        }
    }

    private static async Task<FileItemDto> ReadItem(HttpResponseMessage reply)
    {
        PreviewReceipt.Require(reply.StatusCode == HttpStatusCode.OK, "Fixture write must return 200.");
        using var json = JsonDocument.Parse(await reply.Content.ReadAsStreamAsync());
        PreviewReceipt.Require(json.RootElement.GetProperty("code").GetInt32() == 0, "Fixture write returned a business error.");
        return json.RootElement.GetProperty("data").Deserialize<FileItemDto>()!;
    }
}

internal sealed class PreviewReceipt
{
    private readonly ConcurrentDictionary<string, object> _values = new();
    internal string Stage { get; set; } = "initial";
    internal void Set(string key, object value) => _values[key] = value;
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal void Digest(string label, byte[] bytes)
    {
        Set(label + "Bytes", bytes.Length);
        Set(label + "Sha256", Hash(bytes));
    }
    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new PreviewValidationException(message);
    }
    internal string Json()
    {
        Set("stage", Stage);
        return JsonSerializer.Serialize(_values);
    }
}

internal sealed class PreviewValidationException(string message) : Exception(message) { }

// Observe the same two requests used by the unmodified product, including its separate
// anonymous content HttpClient. Every permitted request is forwarded once to the pinned server.
// No response is synthesized on the success path and no second GET is needed for observation.
internal sealed class PreviewTraffic : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly HttpClient _backend;
    private readonly PreviewReceipt _receipt;
    private volatile string? _expectedId;
    private volatile string? _grant;
    private volatile byte[]? _stream;
    private int _signCount, _streamCount, _signStatus, _businessCode = -1, _streamStatus;
    internal string BaseAddress => _app.Urls.Single();

    private PreviewTraffic(WebApplication app, Uri api, PreviewReceipt receipt)
    {
        _app = app;
        _backend = new HttpClient(ApiClient.CreateDefaultHandler()) { BaseAddress = api };
        _receipt = receipt;
    }

    internal static async Task<PreviewTraffic> StartAsync(string endpoint, PreviewReceipt receipt)
    {
        var api = new Uri(endpoint);
        PreviewReceipt.Require(api.IsLoopback && api.Scheme == "http", "The fixture API must be on loopback.");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var relay = new PreviewTraffic(app, api, receipt);
        app.Run(relay.Forward);
        await app.StartAsync();
        return relay;
    }

    internal void Arm(string selectedId)
    {
        _receipt.Set("signRequestsBeforeFileClick", Volatile.Read(ref _signCount));
        _receipt.Set("contentRequestsBeforeFileClick", Volatile.Read(ref _streamCount));
        PreviewReceipt.Require(_expectedId is null && _signCount == 0 && _streamCount == 0,
            "The first preview request must belong to the original file click.");
        _expectedId = selectedId;
    }

    private async Task Forward(HttpContext ctx)
    {
        try
        {
            var path = ctx.Request.Path.Value!;
            var sign = path.StartsWith("/api/v1/files/items/", StringComparison.Ordinal) && path.EndsWith("/preview-url", StringComparison.Ordinal);
            var content = path == "/api/v1/files/local/content";
            var allowed = ctx.Request.Method == "GET" && (sign || content || path == "/api/v1/files/providers" || path == "/api/v1/files/items")
                || ctx.Request.Method == "POST" && path == "/api/v1/auth/login";
            PreviewReceipt.Require(allowed, "The observer received a request outside the first-open path.");
            var target = ctx.Features.Get<IHttpRequestFeature>()!.RawTarget;
            if (sign)
            {
                var count = Interlocked.Increment(ref _signCount);
                _receipt.Set("signRequests", count);
                var segments = path.Split('/');
                PreviewReceipt.Require(segments.Length == 7 && Guid.TryParse(segments[5], out _), "Malformed signing request.");
                _receipt.Set("firstPreviewRequestId", segments[5]);
                PreviewReceipt.Require(count == 1 && segments[5] == _expectedId, "Unexpected signing count or file ID.");
            }
            if (content)
            {
                var count = Interlocked.Increment(ref _streamCount);
                _receipt.Set("contentRequests", count);
                var sameGrant = _grant is not null && target == _grant;
                var anonymous = !ctx.Request.Headers.ContainsKey("Authorization") && !ctx.Request.Headers.ContainsKey("Cookie");
                _receipt.Set("contentUsedFirstGrant", sameGrant);
                _receipt.Set("contentAnonymous", anonymous);
                PreviewReceipt.Require(count == 1 && sameGrant && anonymous, "Content request must use the first grant without credentials.");
            }
            // Build the target on the fixed loopback origin; never accept an absolute request target.
            PreviewReceipt.Require(target.StartsWith(path + "?", StringComparison.Ordinal) || target == path,
                "Unexpected proxy request target.");
            using var request = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), target);
            if (ctx.Request.Method == "POST")
            {
                request.Content = new StreamContent(ctx.Request.Body);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(ctx.Request.ContentType!);
            }
            if (ctx.Request.Headers.TryGetValue("Authorization", out var auth))
                request.Headers.TryAddWithoutValidation("Authorization", auth.ToString());
            using var reply = await _backend.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
            var bytes = await reply.Content.ReadAsByteArrayAsync(ctx.RequestAborted);
            if (sign)
            {
                _signStatus = (int)reply.StatusCode;
                _receipt.Set("signHttp", _signStatus);
                using var json = JsonDocument.Parse(bytes);
                _businessCode = json.RootElement.GetProperty("code").GetInt32();
                _receipt.Set("signCode", _businessCode);
                if (_signStatus == 200 && _businessCode == 0)
                    _grant = json.RootElement.GetProperty("data").GetProperty("url").GetString();
            }
            if (content)
            {
                _streamStatus = (int)reply.StatusCode;
                _receipt.Set("streamHttp", _streamStatus);
                _receipt.Set("streamMime", reply.Content.Headers.ContentType?.ToString() ?? "");
                _stream = bytes;
                _receipt.Digest("stream", bytes);
            }
            ctx.Response.StatusCode = (int)reply.StatusCode;
            foreach (var header in reply.Headers.Concat(reply.Content.Headers))
            {
                if (header.Key is "Transfer-Encoding" or "Connection" or "Content-Length") continue;
                ctx.Response.Headers[header.Key] = header.Value.ToArray();
            }
            ctx.Response.ContentLength = bytes.Length;
            await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
        }
        catch (Exception ex)
        {
            _receipt.Set("observerFailure", ex is PreviewValidationException ? ex.Message : ex.GetType().Name);
            if (!ctx.Response.HasStarted) ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
        }
    }

    internal byte[] VerifyFirstRead(string selectedId)
    {
        PreviewReceipt.Require(_signCount == 1 && _expectedId == selectedId && _signStatus == 200 && _businessCode == 0,
            "Expected the window's first signing request to return HTTP 200 / code 0.");
        var bytes = _stream;
        PreviewReceipt.Require(_streamCount == 1 && _streamStatus == 200 && bytes is not null,
            "Expected one HTTP 200 response to the actual first-grant content request.");
        return bytes!;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _backend.Dispose();
        _grant = null;
    }
}
