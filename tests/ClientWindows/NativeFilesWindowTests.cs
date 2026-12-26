using System.Diagnostics;
using System.Collections.Specialized;
using System.Globalization;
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
using Pim.Client.App.Services;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using ListView = System.Windows.Controls.ListView;
using ListViewItem = System.Windows.Controls.ListViewItem;
using ProgressBar = System.Windows.Controls.ProgressBar;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeFilesWindowTests(WpfApplicationFixture wpf)
{
    private const string FileName = "k03-name-proof.txt";

    private static bool ContainsBytes(byte[] haystack, string value)
        => haystack.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)) >= 0;

    private sealed class TestTokenProtector(bool canProtect = true) : ITokenProtector
    {
        public bool CanProtect => canProtect;
        public bool ShouldMigratePlaintext => false;
        public byte[] Protect(byte[] plaintext) => Transform(plaintext);
        public byte[] Unprotect(byte[] payload) => Transform(payload);

        private static byte[] Transform(byte[] value)
        {
            var result = new byte[value.Length];
            for (var index = 0; index < value.Length; index++)
                result[index] = (byte)(value[index] ^ 0xA5);
            return result;
        }
    }

    [Theory]
    [InlineData("10485760-", 10485760L)]
    [InlineData("bytes=0-10485759", 10485760L)]
    [InlineData("bytes=0-0", 1L)]
    public void FileTransfer_ParsesProviderUploadOffsets(string range, long expectedOffset)
    {
        Assert.Equal(expectedOffset, FileTransferClient.ParseNextOffset(range));
    }

    [Fact]
    public void FileTransfer_GoogleMissingRangeMeansNoBytesConfirmed()
    {
        Assert.Equal(0, FileTransferClient.ParseGoogleUploadOffset(null));
        Assert.Equal(0, FileTransferClient.ParseGoogleUploadOffset(""));
    }

    [Fact]
    public async Task StorageCapacityWindow_ListsEverySourceAndRetainsConfirmedDataAfterRefreshFailure()
    {
        var serverSource = Guid.NewGuid();
        var cloudSource = Guid.NewGuid();
        var handler = new StorageCapacityHandler(serverSource, cloudSource);
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("https://storage.example.test");
        api.SetAccessToken("synthetic-storage-access-token");
        var providers = new[]
        {
            StorageProvider(serverSource, "local", "内置存储（服务器）"),
            StorageProvider(cloudSource, "onedrive", "学习账号"),
        };

        await wpf.RunAsync(async () =>
        {
            var window = new StorageCapacityWindow(api, providers);
            try
            {
                window.Show();
                var sources = Control<ListBox>(window, "SourcesList");
                await WaitUntil(
                    () => VisibleCellText(sources).Contains("2.00 GiB / 10.00 GiB"),
                    "所有来源显示已读取的容量");
                Assert.Contains("内置存储（服务器）", VisibleCellText(sources));
                Assert.Contains("OneDrive · 学习账号", VisibleCellText(sources));

                var remaining = Control<TextBlock>(window, "RemainingText");
                var allocatable = Control<TextBlock>(window, "AllocatableText");
                Assert.Equal("剩余：待核对", remaining.Text);
                Assert.Equal("可分配：待核对", allocatable.Text);
                Assert.Equal(Visibility.Collapsed, Control<ProgressBar>(window, "UsageProgress").Visibility);

                sources.SelectedIndex = 1;
                await WaitUntil(
                    () => Control<TextBlock>(window, "UsageText").Text.Contains("2.00 GiB"),
                    "所选云盘显示其已确认容量");
                await ClickAsync(window, "RefreshSelectedButton");
                await WaitUntil(
                    () => Control<TextBlock>(window, "WarningText").Text.Contains("HTTP 503"),
                    "刷新失败原因显示在来源明细中");
                Assert.Contains("2.00 GiB", Control<TextBlock>(window, "UsageText").Text);
                Assert.Equal("最后成功刷新：" + handler.ConfirmedAt.ToLocalTime()
                    .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture),
                    Control<TextBlock>(window, "RefreshedText").Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task FileTransferQueue_ProtectsRecoveryMetadataAndCapabilityUrls()
    {
        var root = Directory.CreateTempSubdirectory("pim-transfer-queue-");
        try
        {
            var path = Path.Combine(root.FullName, "queue.bin");
            var store = new FileTransferQueueStore(path, new TestTokenProtector());
            var task = new NativeFileTransfer(
                Guid.NewGuid(), NativeFileTransferKind.Upload,
                "https://pim.example.test", "private-account-id", Guid.NewGuid(), "local",
                "/folder", "proof.txt", "C:\\private\\proof.txt", null, 12,
                DateTime.UtcNow, new string('a', 64), 4,
                "https://upload.example.test/session?ticket=private-capability",
                DateTimeOffset.UtcNow.AddHours(1), null, NativeFileTransferState.Uploading, null, 2)
            {
                RequiresReconciliation = true,
            };

            await store.SaveAsync([task]);

            var protectedBytes = await File.ReadAllBytesAsync(path);
            Assert.False(ContainsBytes(protectedBytes, "private-account-id"));
            Assert.False(ContainsBytes(protectedBytes, "private-capability"));
            Assert.Equal(task, Assert.Single(await store.LoadAsync()));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FileTransferQueue_RecoversOlderUploadAttemptsBeforeRetrying()
    {
        var root = Directory.CreateTempSubdirectory("pim-transfer-legacy-queue-");
        try
        {
            var store = new FileTransferQueueStore(
                Path.Combine(root.FullName, "queue.bin"), new TestTokenProtector());
            var task = new NativeFileTransfer(
                Guid.NewGuid(), NativeFileTransferKind.Upload,
                "https://pim.example.test", "account", Guid.NewGuid(), "local",
                "/", "proof.txt", "C:\\proof.txt", null, 12,
                DateTime.MinValue, new string('a', 64), 8,
                "https://upload.example.test/session?ticket=private-capability",
                DateTimeOffset.UtcNow.AddHours(1), null, NativeFileTransferState.Paused, null, 2);

            await store.SaveAsync([task]);

            var restored = Assert.Single(await store.LoadAsync());
            Assert.True(restored.RequiresReconciliation);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FileTransferQueue_RefusesPlaintextWhenProtectionIsUnavailable()
    {
        var root = Directory.CreateTempSubdirectory("pim-transfer-queue-no-protection-");
        try
        {
            var path = Path.Combine(root.FullName, "queue.bin");
            var store = new FileTransferQueueStore(path, new TestTokenProtector(canProtect: false));

            await Assert.ThrowsAsync<PlatformNotSupportedException>(() => store.SaveAsync([]));

            Assert.False(File.Exists(path));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void FileTransferQueue_ShowsSafeFailureReasonAndSuppressesCapabilityUrls()
    {
        var task = new NativeFileTransfer(
            Guid.NewGuid(), NativeFileTransferKind.Download, "https://pim.example.test", "account",
            Guid.NewGuid(), "local", "/", "proof.txt", "C:\\proof.txt", Guid.NewGuid(),
            12, DateTime.MinValue, null, 0, null, null, null, NativeFileTransferState.Failed,
            "下载内容长度不一致", 1);
        var unsafeTask = task with { Error = "传输地址 https://cdn.example.test/file?ticket=secret" };

        Assert.Contains("下载内容长度不一致", task.StatusText);
        Assert.False(unsafeTask.StatusText.Contains("cdn.example.test", StringComparison.OrdinalIgnoreCase));
        Assert.False(unsafeTask.StatusText.Contains("ticket=secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FileTransferCancellation_PreservesReconciliationAndQueueStateNumbers()
    {
        var task = new NativeFileTransfer(
            Guid.NewGuid(), NativeFileTransferKind.Upload, "https://pim.example.test", "account",
            Guid.NewGuid(), "local", "/", "proof.txt", "C:\\proof.txt", null, 12,
            DateTime.MinValue, new string('a', 64), 8,
            "https://upload.example.test/session?ticket=private-capability",
            DateTimeOffset.UtcNow.AddHours(1), null, NativeFileTransferState.Uploading, null, 2)
        {
            RequiresReconciliation = true,
        };

        var canceled = NativeFilesWindow.CreateCanceledTransfer(task);

        Assert.Equal(NativeFileTransferState.Canceled, canceled.State);
        Assert.True(canceled.RequiresReconciliation);
        Assert.Equal(task.UploadUrl, canceled.UploadUrl);
        Assert.Equal(task.ConfirmedBytes, canceled.ConfirmedBytes);
        Assert.Contains("核对远端结果", canceled.Error ?? string.Empty);
        Assert.True(NativeFilesWindow.CanRetry(canceled));
        Assert.Equal(10, (int)NativeFileTransferState.Completed);
        Assert.Equal(11, (int)NativeFileTransferState.Skipped);
        Assert.Equal(12, (int)NativeFileTransferState.Canceled);

        var canceledDownload = NativeFilesWindow.CreateCanceledTransfer(task with
        {
            Kind = NativeFileTransferKind.Download,
            State = NativeFileTransferState.Downloading,
        });
        Assert.Equal(0, canceledDownload.ConfirmedBytes);
    }

    [Fact]
    public void FileTransferQueue_ResumesWaitingTasksWhenNetworkIsAvailableAfterRestart()
    {
        var now = DateTimeOffset.UtcNow;
        var task = new NativeFileTransfer(
            Guid.NewGuid(), NativeFileTransferKind.Upload, "https://pim.example.test", "account",
            Guid.NewGuid(), "local", "/", "proof.txt", "C:\\proof.txt", null, 12,
            DateTime.MinValue, new string('a', 64), 4, null, null, null,
            NativeFileTransferState.WaitingForNetwork, "等待联网", 1)
        {
            NextRetryAt = now.AddMinutes(2),
        };

        Assert.False(NativeFilesWindow.CanResumeWaitingTransfer(task, networkAvailable: false));
        Assert.True(NativeFilesWindow.CanResumeWaitingTransfer(task, networkAvailable: true));
        Assert.InRange(
            NativeFilesWindow.GetRemainingTransferRetryDelay(task, now),
            TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
        Assert.Equal(TimeSpan.Zero,
            NativeFilesWindow.GetRemainingTransferRetryDelay(task, now.AddMinutes(2)));
        Assert.False(NativeFilesWindow.CanResumeWaitingTransfer(
            task with { State = NativeFileTransferState.Completed }, networkAvailable: true));
    }

    [Fact]
    public void FileTransfer_AutomaticRetryUsesBackoffAndValidatesCompletionReceipt()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), NativeFilesWindow.GetAutomaticTransferRetryDelay(1,
            new FileTransferRetryException(HttpStatusCode.ServiceUnavailable, null)));
        Assert.Equal(TimeSpan.FromSeconds(23), NativeFilesWindow.GetAutomaticTransferRetryDelay(2,
            new FileTransferRetryException(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(23))));
        Assert.Equal(NativeFileTransferState.WaitingForNetwork,
            NativeFilesWindow.ClassifyTransferFailure(new TaskCanceledException(), download: true,
                hasUploadSession: false).State);

        var providerId = Guid.NewGuid();
        var task = new NativeFileTransfer(
            Guid.NewGuid(), NativeFileTransferKind.Upload, "https://pim.example.test", "account",
            providerId, "local", "/folder", "proof.txt", "C:\\proof.txt", null, 4,
            DateTime.UtcNow, new string('a', 64), 0, null, null, null, NativeFileTransferState.Uploading, null, 1);
        var item = new FileItemDto
        {
            Id = Guid.NewGuid().ToString("D"),
            ProviderId = providerId.ToString("D"),
            ExternalFileId = "remote-proof",
            Path = "/folder/proof.txt",
            Name = "proof.txt",
            ItemType = "file",
            Size = 4,
            IsDeleted = false,
            CreatedAt = DateTimeOffset.UtcNow,
            ModifiedAt = DateTimeOffset.UtcNow,
            SyncedAt = DateTimeOffset.UtcNow,
            IndexStatus = "not_indexed"
        };

        NativeFilesWindow.ValidateUploadReceipt(task, item);
        item.Path = "/other/proof.txt";
        Assert.Throws<IOException>(() => NativeFilesWindow.ValidateUploadReceipt(task, item));
        item.Path = "/folder/proof.txt";
        item.ContentHash = new string('b', 64);
        Assert.Throws<IOException>(() => NativeFilesWindow.ValidateUploadReceipt(task, item));
    }

    [Theory]
    [InlineData("https://files.example/download", "https://cdn.example/signed", "https")]
    [InlineData("http://127.0.0.1:5858/files/local/download", "/files/local/content?ticket=local", "http")]
    public void FileTransfer_AllowsSecureCapabilityRedirects(string current, string location, string expectedScheme)
    {
        var resolved = FileTransferClient.ResolveRedirectUri(new Uri(current), new Uri(location, UriKind.RelativeOrAbsolute));

        Assert.True(resolved.IsAbsoluteUri);
        Assert.Equal(expectedScheme, resolved.Scheme);
    }

    [Theory]
    [InlineData("https://files.example/download", "http://cdn.example/file")]
    [InlineData("https://files.example/download", "http://files.example/file")]
    [InlineData("https://files.example/download", "https://user@cdn.example/file")]
    public void FileTransfer_RejectsUnsafeCapabilityRedirects(string current, string location)
    {
        Assert.Throws<InvalidOperationException>(() =>
            FileTransferClient.ResolveRedirectUri(new Uri(current), new Uri(location, UriKind.RelativeOrAbsolute)));
    }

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
    public async Task FileTransfer_UploadsSmallAndChunkedFilesThenDownloadsExactBytes()
    {
        await using var isolated = await IsolatedApiEnvironment.StartAsync(IsolatedApiMode.EmptyAdmin);
        var scratch = Directory.CreateTempSubdirectory("pim-file-transfer-");
        try
        {
            var api = new ApiClient();
            api.SetBaseUrl(isolated.ApiBaseUrl);
            var auth = new AuthService(api, Path.Combine(scratch.FullName, "files-token.json"))
            {
                ServerUrl = isolated.ApiBaseUrl,
            };
            Assert.True(await auth.LoginAsync(isolated.AdminUsername, isolated.AdminPassword));
            var provider = Assert.Single((await api.GetFileProvidersAsync())!.Data!, item => item.Provider == "local");
            var providerId = Guid.Parse(provider.Id);

            var smallBytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4096);
            var smallPath = Path.Combine(scratch.FullName, "small-upload.bin");
            await File.WriteAllBytesAsync(smallPath, smallBytes);
            var smallItem = await FileTransferClient.UploadAsync(api, providerId, "/", smallPath);
            Assert.Equal((long?)smallBytes.Length, smallItem.Size);
            await using (var downloaded = new MemoryStream())
            {
                await FileTransferClient.DownloadAsync(api, Guid.Parse(smallItem.Id), downloaded, smallBytes.Length);
                Assert.Equal(System.Security.Cryptography.SHA256.HashData(smallBytes),
                    System.Security.Cryptography.SHA256.HashData(downloaded.ToArray()));
            }
            await using (var rejectedDownload = new MemoryStream())
            {
                await Assert.ThrowsAsync<IOException>(() => FileTransferClient.DownloadAsync(
                    api, Guid.Parse(smallItem.Id), rejectedDownload, smallBytes.Length,
                    expectedSha256: new string('0', 64)));
            }

            var largeBytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(10 * 1024 * 1024 + 37);
            var largePath = Path.Combine(scratch.FullName, "large-upload.bin");
            await File.WriteAllBytesAsync(largePath, largeBytes);
            var largeItem = await FileTransferClient.UploadAsync(api, providerId, "/", largePath);
            Assert.Equal((long?)largeBytes.Length, largeItem.Size);
            await using (var downloaded = new MemoryStream())
            {
                await FileTransferClient.DownloadAsync(api, Guid.Parse(largeItem.Id), downloaded, largeBytes.Length);
                Assert.Equal(System.Security.Cryptography.SHA256.HashData(largeBytes),
                    System.Security.Cryptography.SHA256.HashData(downloaded.ToArray()));
            }
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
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

    [Fact]
    public async Task WorkbenchFiles_PinsSelectedFolderIdAcrossEmptyPagingReturnAndRetry()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-empty-");
        using var handler = new FolderIdentityHandler { OriginalIsEmpty = true };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");

                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    Assert.Equal(FolderIdentityHandler.FolderId, rows.SelectedValue);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text == "已载入 0 项，共 0 项。", "F 首屏空态");
                    Assert.Empty(rows.Items);
                    var first = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(first, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        200, 0, FolderIdentityHandler.FolderId, 0);
                    TraceFolderStep("first-page", first, files, rows, status);

                    var beforeRetry = first;
                    await ClickAsync(files, "RefreshButton");
                    await WaitUntil(() => handler.LastPage is { } next
                        && !ReferenceEquals(beforeRetry, next)
                        && status.Text == "已载入 0 项，共 0 项。", "F 重试空态");
                    Assert.Empty(rows.Items);
                    var retry = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(retry, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        200, 0, FolderIdentityHandler.FolderId, 0);
                    TraceFolderStep("retry", retry, files, rows, status);

                    await ClickAsync(files, "ParentButton");
                    await WaitUntil(() => rows.Items.Count == 1, "返回根目录");
                    var rootPage = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(rootPage, null, "/", 1, 200, 0, null, 1);
                    TraceFolderStep("root", rootPage, files, rows, status);

                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    Assert.Equal(FolderIdentityHandler.FolderId, rows.SelectedValue);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text == "已载入 0 项，共 0 项。", "返回后重读空态");
                    Assert.Empty(rows.Items);
                    var returned = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(returned, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        200, 0, FolderIdentityHandler.FolderId, 0);
                    TraceFolderStep("returned", returned, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_RejectsExplicitForeignFolderIdOnEmptyPage()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-foreign-empty-");
        using var handler = new FolderIdentityHandler
        {
            OriginalIsEmpty = true,
            ReturnExplicitForeignFolderId = true,
        };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text.Contains("失败"), "显式错 folderId 空页拒绝");
                    Assert.DoesNotContain("已载入 0 项，共 0 项。", status.Text);
                    Assert.Empty(rows.Items);
                    var page = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    Assert.Equal(FolderIdentityHandler.FolderId, page.ExpectedFolderId);
                    Assert.Equal(FolderIdentityHandler.ReplacementId, page.ResponseFolderId);
                    Assert.Equal(0, page.ItemCount);
                    TraceFolderStep("explicit-foreign-empty-page", page, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_RejectsExplicitForeignFolderIdOnNonEmptyPage()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-foreign-nonempty-");
        using var handler = new FolderIdentityHandler
        {
            OriginalIsEmpty = false,
            ReturnExplicitForeignFolderId = true,
        };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text.Contains("失败"), "显式错 folderId 非空页拒绝");
                    Assert.Empty(rows.Items);
                    var page = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    Assert.Equal(FolderIdentityHandler.FolderId, page.ExpectedFolderId);
                    Assert.Equal(FolderIdentityHandler.ReplacementId, page.ResponseFolderId);
                    Assert.Equal(1, page.ItemCount);
                    TraceFolderStep("explicit-foreign-nonempty-page", page, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_RejectsUnparseableFolderIdOnEmptyPage()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-badid-empty-");
        using var handler = new FolderIdentityHandler
        {
            OriginalIsEmpty = true,
            ReturnExplicitUnparseableFolderId = true,
        };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text.Contains("失败"), "不可解析 folderId 空页拒绝");
                    Assert.DoesNotContain("已载入 0 项，共 0 项。", status.Text);
                    Assert.Empty(rows.Items);
                    var page = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    Assert.Equal(FolderIdentityHandler.FolderId, page.ExpectedFolderId);
                    Assert.Equal("not-a-guid", page.ResponseFolderId);
                    Assert.Equal(0, page.ItemCount);
                    TraceFolderStep("unparseable-empty-page", page, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_RejectsUnparseableFolderIdOnNonEmptyPage()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-badid-nonempty-");
        using var handler = new FolderIdentityHandler
        {
            OriginalIsEmpty = false,
            ReturnExplicitUnparseableFolderId = true,
        };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text.Contains("失败"), "不可解析 folderId 非空页拒绝");
                    Assert.Empty(rows.Items);
                    var page = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    Assert.Equal(FolderIdentityHandler.FolderId, page.ExpectedFolderId);
                    Assert.Equal("not-a-guid", page.ResponseFolderId);
                    Assert.Equal(1, page.ItemCount);
                    TraceFolderStep("unparseable-nonempty-page", page, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_RejectsReplacedFolderAndRestoresTheSameId()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-replaced-");
        using var handler = new FolderIdentityHandler { OriginalIsEmpty = true, ReplacementIsEmpty = true };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    Assert.Equal(FolderIdentityHandler.FolderId, rows.SelectedValue);

                    // F was selected, then an empty G took the same path before the read.
                    handler.CurrentOwner = FolderIdentityHandler.Owner.Replacement;
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text.Contains("40901"), "同路径 G 的 40901");
                    Assert.Contains("409", status.Text);
                    Assert.Empty(rows.Items);
                    var conflict = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(conflict, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        409, 40901, null, 0);
                    TraceFolderStep("replacement", conflict, files, rows, status);

                    var beforeRetry = conflict;
                    await ClickAsync(files, "RefreshButton");
                    await WaitUntil(() => handler.LastPage is { } next
                        && !ReferenceEquals(beforeRetry, next) && status.Text.Contains("40901"), "重试仍为 40901");
                    Assert.Empty(rows.Items);
                    var retriedConflict = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(retriedConflict, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        409, 40901, null, 0);
                    TraceFolderStep("retry-conflict", retriedConflict, files, rows, status);

                    // Restoring F makes the same internal ID succeed again.
                    handler.CurrentOwner = FolderIdentityHandler.Owner.Original;
                    await ClickAsync(files, "RefreshButton");
                    await WaitUntil(() => status.Text == "已载入 0 项，共 0 项。", "恢复 F 后重读");
                    Assert.Empty(rows.Items);
                    var restored = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(restored, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        200, 0, FolderIdentityHandler.FolderId, 0);
                    TraceFolderStep("restored", restored, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_RejectsOmittedFolderIdEmptyPageAfterConfirmingTheFolder()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-omitted-empty-");
        using var handler = new FolderIdentityHandler
        {
            OmitFolderId = true,
            ReplacementIsEmpty = true,
            RestoreOwnerAfterOmittedEmptyPage = true,
        };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");
                    await WaitUntil(() => rows.Items.Count == 1, "根目录中的 F");
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    Assert.Equal(FolderIdentityHandler.FolderId, rows.SelectedValue);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => rows.Items.Count == 1
                        && status.Text == "已载入 1 项，共 1 项。", "F 最初有子项");
                    var initial = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(initial, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        200, 0, null, 1);
                    TraceFolderStep("initial-child", initial, files, rows, status);
                    await ClickAsync(files, "ParentButton");
                    await WaitUntil(() => rows.Items.Count == 1
                        && Control<TextBlock>(files, "DirectoryText").Text == "/", "返回根目录");

                    // F has a child. An empty G temporarily owns the same path and answers
                    // without folderId; the handler restores F before the parent listing runs.
                    // Acceptable outcomes are a freshly confirmed F child page, or an
                    // explicit ownership failure with cleared rows; never a false empty state.
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    handler.CurrentOwner = FolderIdentityHandler.Owner.Replacement;
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text.Contains("目录归属未确认")
                        || status.Text == "已载入 0 项，共 0 项。"
                        || status.Text == "已载入 1 项，共 1 项。", "缺 folderId 空页结果");
                    var confirmation = handler.LastConfirmation;
                    Assert.NotNull(confirmation);
                    Assert.True(
                        string.Equals(FolderIdentityHandler.FolderName, confirmation.Query,
                            StringComparison.OrdinalIgnoreCase),
                        $"confirmation query was {confirmation.Query}");
                    Assert.Equal(1, confirmation.ItemCount);
                    Assert.DoesNotContain("已载入 0 项，共 0 项。", status.Text);
                    Assert.Contains("目录归属未确认", status.Text);
                    var rejected = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    Assert.Empty(rows.Items);
                    TraceFolderStep("omitted-empty-page", rejected, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_FirstEntryOmittedFolderIdEmptyPageAfterReplacementRestoreDoesNotPublishFalseEmpty()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-first-omitted-empty-");
        using var handler = new FolderIdentityHandler
        {
            OmitFolderId = true,
            ReplacementIsEmpty = true,
            RestoreOwnerAfterOmittedEmptyPage = true,
        };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");

                    // First entry only: the window has seen the F row at root, but has not
                    // yet read F children. Empty G owns the path for this first page; the
                    // handler restores F before the parent listing can confirm.
                    await WaitUntil(() => rows.Items.Count == 1, "根目录中的 F");
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    Assert.Equal(FolderIdentityHandler.FolderId, rows.SelectedValue);
                    handler.CurrentOwner = FolderIdentityHandler.Owner.Replacement;
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text.Contains("目录归属未确认")
                        || status.Text == "已载入 0 项，共 0 项。"
                        || status.Text == "已载入 1 项，共 1 项。", "首次缺 folderId 空页结果");

                    var confirmation = handler.LastConfirmation;
                    Assert.NotNull(confirmation);
                    Assert.True(
                        string.Equals(FolderIdentityHandler.FolderName, confirmation.Query,
                            StringComparison.OrdinalIgnoreCase),
                        $"confirmation query was {confirmation.Query}");
                    Assert.Equal(1, confirmation.ItemCount);
                    Assert.DoesNotContain("已载入 0 项，共 0 项。", status.Text);
                    Assert.Contains("目录归属未确认", status.Text);
                    Assert.Empty(rows.Items);
                    var page = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    Assert.Equal(FolderIdentityHandler.FolderId, page.ExpectedFolderId);
                    Assert.Equal(FolderIdentityHandler.FolderPath, page.Path);
                    Assert.Equal(1, page.Page);
                    Assert.Equal(200, page.Status);
                    Assert.Equal(0, page.Code);
                    Assert.Null(page.ResponseFolderId);
                    TraceFolderStep("first-omitted-empty-page", page, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_OmittedFolderIdDoubleSwapEmptyPagesNeverPublishAsFEmpty()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-double-swap-");
        using var handler = new FolderIdentityHandler
        {
            OmitFolderId = true,
            ReplacementIsEmpty = true,
            SwapOwnerOnSecondOmittedEmptyPage = true,
        };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");
                    await WaitUntil(() => rows.Items.Count == 1, "根目录中的 F");
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    Assert.Equal(FolderIdentityHandler.FolderId, rows.SelectedValue);
                    handler.CurrentOwner = FolderIdentityHandler.Owner.Replacement;
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text.Contains("目录归属未确认")
                        || status.Text == "已载入 0 项，共 0 项。", "四段换位空页结果");
                    Assert.DoesNotContain("已载入 0 项，共 0 项。", status.Text);
                    Assert.Contains("目录归属未确认", status.Text);
                    Assert.Empty(rows.Items);
                    // The strict threshold stops after the first confirmation: the page
                    // without folderId offers no same-read ownership evidence, so the
                    // window does not issue the second page read or second confirmation.
                    // On the pre-fix 839a717 code all four swapped responses were consumed
                    // and the second empty page was published as F's true-empty state.
                    AssertRequest(handler.LastPage!, FolderIdentityHandler.FolderId,
                        FolderIdentityHandler.FolderPath, 1, 200, 0, null, 0);
                    TraceFolderStep("double-swap-empty-page", handler.LastPage!, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_OmittedFolderIdEmptyPageAfterLastChildRemovedRequiresConfirmation()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-emptied-omitted-");
        using var handler = new FolderIdentityHandler
        {
            OmitFolderId = true,
            OriginalIsEmpty = false,
        };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");
                    await WaitUntil(() => rows.Items.Count == 1, "根目录中的 F");
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    Assert.Equal(FolderIdentityHandler.FolderId, rows.SelectedValue);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => rows.Items.Count == 1
                        && status.Text == "已载入 1 项，共 1 项。", "F 删除前有子项");
                    var initial = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(initial, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        200, 0, null, 1);
                    TraceFolderStep("emptied-initial-child", initial, files, rows, status);
                    await ClickAsync(files, "ParentButton");
                    await WaitUntil(() => rows.Items.Count == 1
                        && Control<TextBlock>(files, "DirectoryText").Text == "/", "返回根目录");

                    // The same F (same internal ID, external ID and path) loses its last
                    // child. Under the strict threshold a legacy empty page without
                    // folderId carries no same-read ownership evidence, so it must enter
                    // the unconfirmed state instead of publishing a true-empty state.
                    handler.OriginalIsEmpty = true;
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    Assert.Equal(FolderIdentityHandler.FolderId, rows.SelectedValue);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text == "已载入 0 项，共 0 项。"
                        || status.Text.Contains("目录归属未确认"), "F 清空后的真空态");
                    Assert.Contains("目录归属未确认", status.Text);
                    Assert.Empty(rows.Items);
                    var confirmation = handler.LastConfirmation;
                    Assert.NotNull(confirmation);
                    Assert.Equal(1, confirmation.ItemCount);
                    var emptied = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(emptied, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        200, 0, null, 0);
                    TraceFolderStep("emptied-empty-page", emptied, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_KeepsRootRowsWhenLaterPageReturnsPlainNotFound()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-root-404-");
        using var handler = new FolderIdentityHandler { RootPages = 2 };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");
                    await WaitUntil(() => status.Text == "已载入 1 项，共 2 项。", "根目录第一页");
                    var first = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(first, null, "/", 1, 200, 0, null, 1);
                    TraceFolderStep("root-page-1", first, files, rows, status);

                    handler.RootFailureStatus = HttpStatusCode.NotFound;
                    handler.RootFailureCode = 5304;
                    handler.RootFailurePage = 2;
                    handler.RootFailureCorrelationId = "k03-root-page-2-404";
                    await ClickAsync(files, "MoreButton");
                    await WaitUntil(() => status.Text.Contains("失败"), "根目录第二页 404");
                    Assert.Contains("文件或目录已移动或删除", status.Text);
                    Assert.DoesNotContain("目录已移动、删除或被替换", status.Text);
                    Assert.Single(rows.Items);
                    Assert.Equal("/", Control<TextBlock>(files, "DirectoryText").Text);
                    Assert.Equal(Visibility.Visible, Control<Button>(files, "MoreButton").Visibility);
                    var failed = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(failed, null, "/", 2, 404, 5304, null, 0);
                    TraceFolderStep("root-page-2-404", failed, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_KeepsRootRowsWhenLaterPageReturnsPlainConflict()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-root-409-");
        using var handler = new FolderIdentityHandler { RootPages = 2 };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");
                    await WaitUntil(() => status.Text == "已载入 1 项，共 2 项。", "根目录第一页");
                    var first = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(first, null, "/", 1, 200, 0, null, 1);
                    TraceFolderStep("root-page-1", first, files, rows, status);

                    handler.RootFailureStatus = HttpStatusCode.Conflict;
                    handler.RootFailureCode = 40901;
                    handler.RootFailurePage = 2;
                    handler.RootFailureCorrelationId = "k03-root-page-2-409";
                    await ClickAsync(files, "MoreButton");
                    await WaitUntil(() => status.Text.Contains("失败"), "根目录第二页 409");
                    Assert.Contains("文件服务返回 HTTP 409", status.Text);
                    Assert.DoesNotContain("同路径", status.Text);
                    Assert.DoesNotContain("已清除不可信条目", status.Text);
                    Assert.Single(rows.Items);
                    Assert.Equal("/", Control<TextBlock>(files, "DirectoryText").Text);
                    Assert.Equal(Visibility.Visible, Control<Button>(files, "MoreButton").Visibility);
                    var failed = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(failed, null, "/", 2, 409, 40901, null, 0);
                    TraceFolderStep("root-page-2-409", failed, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_SendsSelectedFolderIdOnLaterPagesAndAfterReturn()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-pages-");
        using var handler = new FolderIdentityHandler { FolderPages = 2 };
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    Assert.Equal(FolderIdentityHandler.FolderId, rows.SelectedValue);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text.Contains("共 2 项"), "F 第一页");
                    var pageOne = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(pageOne, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        200, 0, FolderIdentityHandler.FolderId, 1);
                    TraceFolderStep("page-1", pageOne, files, rows, status);

                    await ClickAsync(files, "MoreButton");
                    await WaitUntil(() => rows.Items.Count == 2, "F 下一页");
                    var pageTwo = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(pageTwo, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 2,
                        200, 0, FolderIdentityHandler.FolderId, 1);
                    TraceFolderStep("page-2", pageTwo, files, rows, status);

                    await ClickAsync(files, "ParentButton");
                    await WaitUntil(() => rows.Items.Count == 1, "返回根目录");
                    var rootPage = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(rootPage, null, "/", 1, 200, 0, null, 1);
                    TraceFolderStep("root", rootPage, files, rows, status);

                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => handler.LastPage is { Path: FolderIdentityHandler.FolderPath, Page: 1 }
                        && status.Text.Contains("共 2 项"), "返回后第一页");
                    var returned = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(returned, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        200, 0, FolderIdentityHandler.FolderId, 1);
                    TraceFolderStep("returned-page-1", returned, files, rows, status);
                }
                finally
                {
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
    public async Task WorkbenchFiles_RejectsForeignChildrenAndLateOldPages()
    {
        var root = Directory.CreateTempSubdirectory("pim-files-folder-late-");
        using var handler = new FolderIdentityHandler();
        try
        {
            var api = new ApiClient(() => handler);
            var auth = new AuthService(api, Path.Combine(root.FullName, "token.json"));
            Assert.True(await auth.LoginAsync("files-fixture", "synthetic-password"));
            await wpf.RunAsync(async () =>
            {
                var workbench = new NativeWorkbenchWindow(auth, api);
                try
                {
                    workbench.Show();
                    var files = await OpenFiles(workbench);
                    var rows = Control<ListView>(files, "EntriesList");
                    var status = Control<TextBlock>(files, "StatusText");

                    handler.IncludeWrongParent = true;
                    await SelectVisibleRow(rows, FolderIdentityHandler.FolderName, FolderIdentityHandler.FolderPath);
                    await ClickAsync(files, "OpenButton");
                    await WaitUntil(() => status.Text.Contains("失败"), "错父子项拒绝");
                    Assert.Empty(rows.Items);
                    var foreign = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(foreign, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        200, 0, FolderIdentityHandler.FolderId, 1);
                    TraceFolderStep("foreign-child", foreign, files, rows, status);

                    handler.IncludeWrongParent = false;
                    await ClickAsync(files, "RefreshButton");
                    await WaitUntil(() => rows.Items.Count == 1, "错父修复后的 F 子项");
                    var repaired = Assert.IsType<FolderIdentityHandler.FolderRequest>(handler.LastPage);
                    AssertRequest(repaired, FolderIdentityHandler.FolderId, FolderIdentityHandler.FolderPath, 1,
                        200, 0, FolderIdentityHandler.FolderId, 1);
                    TraceFolderStep("repaired", repaired, files, rows, status);

                    // Hold the next page of F, switch to root, then let the old reply land.
                    handler.HoldNextPage = true;
                    await ClickAsync(files, "RefreshButton");
                    await handler.HeldStarted.Task.WaitAsync(TimeSpan.FromSeconds(12));
                    await ClickAsync(files, "ParentButton");
                    await WaitUntil(() => Control<TextBlock>(files, "DirectoryText").Text == "/"
                        && rows.Items.Count == 1, "迟到响应前返回根目录");
                    var rootStatus = status.Text;
                    var published = 0;
                    ((INotifyCollectionChanged)rows.Items).CollectionChanged += (_, e) => published += e.NewItems?.Count ?? 0;
                    handler.ReleaseHeld.TrySetResult();
                    await Task.Delay(300);
                    Assert.Equal(0, published);
                    Assert.Single(rows.Items);
                    Assert.Equal("/", Control<TextBlock>(files, "DirectoryText").Text);
                    Assert.Equal(rootStatus, status.Text);
                    TraceFolderStep("late-old-page", handler.LastPage!, files, rows, status);
                }
                finally
                {
                    handler.ReleaseHeld.TrySetResult();
                    workbench.Close();
                }
            });
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static void AssertRequest(
        FolderIdentityHandler.FolderRequest request,
        string? expectedFolderId,
        string path,
        int page,
        int status,
        int? code,
        string? responseFolderId,
        int itemCount)
    {
        Assert.Equal(path, request.Path);
        Assert.Equal(expectedFolderId, request.ExpectedFolderId);
        Assert.Equal(page, request.Page);
        Assert.Equal(status, request.Status);
        Assert.Equal(code, request.Code);
        Assert.Equal(responseFolderId, request.ResponseFolderId);
        Assert.Equal(itemCount, request.ItemCount);
    }

    private static void TraceFolderStep(
        string step, FolderIdentityHandler.FolderRequest request, Window files, ListView rows, TextBlock status)
        => IsolatedApiEnvironment.Trace(
            $"[K03-FOLDER] step={step} path={request.Path} expectedFolderId={request.ExpectedFolderId ?? "none"} "
            + $"page={request.Page} http={request.Status} apiCode={request.Code?.ToString() ?? "none"} "
            + $"responseFolderId={request.ResponseFolderId ?? "null"} items={request.ItemCount} "
            + $"displayPath={Control<TextBlock>(files, "DirectoryText").Text} rows={rows.Items.Count} "
            + $"status={status.Text}");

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
        var groupHeader = Control<TextBlock>(workbench, "CollectionGroupHeader");
        Assert.Equal("收集", groupHeader.Text);
        var navigationItems = Control<System.Windows.Controls.StackPanel>(workbench, "NavigationItemsPanel");
        var entry = Control<Button>(workbench, "FilesButton");
        Assert.Same(navigationItems, LogicalTreeHelper.GetParent(groupHeader));
        Assert.Same(navigationItems, LogicalTreeHelper.GetParent(entry));
        Assert.True(
            navigationItems.Children.IndexOf(groupHeader)
                < navigationItems.Children.IndexOf(entry));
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

    private static FileProviderDto StorageProvider(Guid id, string provider, string accountName) => new()
    {
        Id = id.ToString("D"),
        Provider = provider,
        AccountName = accountName,
        Status = "connected",
        IsDefault = provider == "local",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private sealed class StorageCapacityHandler(Guid serverSource, Guid cloudSource) : HttpMessageHandler
    {
        private int _cloudRequests;
        public DateTimeOffset ConfirmedAt { get; } = DateTimeOffset.UtcNow.AddHours(-1);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var providerId = Guid.Parse(path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^2]);
            if (providerId == cloudSource && Interlocked.Increment(ref _cloudRequests) > 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    RequestMessage = request,
                });

            var snapshot = providerId == serverSource
                ? new StorageSnapshotDto
                {
                    ProviderId = providerId.ToString("D"),
                    Provider = "local",
                    AccountName = "内置存储（服务器）",
                    MeasurementScope = "pim-server-account",
                    UsedBytes = 10L * 1024 * 1024 * 1024,
                    QuotaBytes = 20L * 1024 * 1024 * 1024,
                    RemainingBytes = 10L * 1024 * 1024 * 1024,
                    ReservedBytes = 1024,
                    AllocatableBytes = 9L * 1024 * 1024 * 1024,
                    ObjectCount = 3,
                    ObjectQuota = 100_000,
                    RefreshedAt = ConfirmedAt,
                    State = "stale",
                    VerificationIssue = null,
                    Breakdown = new StorageUsageBreakdown
                    {
                        FileBytes = 0, NoteBytes = 0, RecycledBytes = 0, ShareBytes = 0,
                        SharedBytes = 10L * 1024 * 1024 * 1024, TransferBytes = 0,
                        LegacyNoteBytes = 0, OtherBytes = 0,
                    },
                }
                : new StorageSnapshotDto
                {
                    ProviderId = providerId.ToString("D"),
                    Provider = "onedrive",
                    AccountName = "学习账号",
                    MeasurementScope = "onedrive-drive-personal",
                    UsedBytes = 2L * 1024 * 1024 * 1024,
                    QuotaBytes = 10L * 1024 * 1024 * 1024,
                    RemainingBytes = 8L * 1024 * 1024 * 1024,
                    ReservedBytes = null,
                    AllocatableBytes = 8L * 1024 * 1024 * 1024,
                    ObjectCount = null,
                    ObjectQuota = null,
                    RefreshedAt = ConfirmedAt,
                    State = "connected",
                    VerificationIssue = null,
                    Breakdown = null,
                };

            var response = new StorageSnapshotDtoApiResponse
            {
                Code = 0,
                Data = snapshot,
                Message = "ok",
                Timestamp = DateTimeOffset.UtcNow,
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(response),
                RequestMessage = request,
            });
        }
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

    /// <summary>
    /// Synthetic v26.12.1801 directory reader. Every page carries the expectedFolderId it
    /// received and the folderId it returned so the window evidence can be checked step by step.
    /// </summary>
    private sealed class FolderIdentityHandler : HttpMessageHandler
    {
        public enum Owner { Original, Replacement, Missing }

        public const string FolderName = "K03-F";
        public const string FolderPath = "/k03-f";
        public const string FolderId = "dddddddd-0000-0000-0000-000000000010";
        public const string ReplacementId = "dddddddd-0000-0000-0000-000000000020";
        private const string ProviderId = "dddddddd-0000-0000-0000-000000000001";
        private const string FolderExternalId = "folder-F-ext";
        private const string ReplacementExternalId = "folder-G-ext";
        private const string FirstFileId = "dddddddd-0000-0000-0000-000000000011";
        private const string SecondFileId = "dddddddd-0000-0000-0000-000000000012";
        private const string ReplacementFileId = "dddddddd-0000-0000-0000-000000000021";
        private const string WrongParentFileId = "dddddddd-0000-0000-0000-000000000013";
        private const string Timestamp = "2026-12-13T00:00:00Z";

        private readonly object _gate = new();
        private readonly List<FolderRequest> _requests = [];
        private int _swapStep;

        public Owner CurrentOwner { get; set; } = Owner.Original;
        public int FolderPages { get; set; } = 1;
        public int RootPages { get; set; } = 1;
        public bool IncludeWrongParent { get; set; }
        public bool OriginalIsEmpty { get; set; }
        public bool ReplacementIsEmpty { get; set; }
        public bool OmitFolderId { get; set; }
        public bool RestoreOwnerAfterOmittedEmptyPage { get; set; }
        public bool SwapOwnerOnSecondOmittedEmptyPage { get; set; }
        public bool ReturnExplicitForeignFolderId { get; set; }
        public bool ReturnExplicitUnparseableFolderId { get; set; }
        public bool HoldNextPage { get; set; }
        public HttpStatusCode? RootFailureStatus { get; set; }
        public int? RootFailureCode { get; set; }
        public int RootFailurePage { get; set; } = 2;
        public string? RootFailureCorrelationId { get; set; }
        public TaskCompletionSource HeldStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FolderRequest? LastPage
        {
            get
            {
                lock (_gate)
                {
                    return _requests.LastOrDefault(request => !request.Confirmation);
                }
            }
        }

        public FolderRequest? LastConfirmation
        {
            get
            {
                lock (_gate)
                {
                    return _requests.LastOrDefault(request => request.Confirmation);
                }
            }
        }

        public sealed record FolderRequest(
            string Path,
            string? ExpectedFolderId,
            string? Query,
            bool Confirmation,
            int Page,
            int Status,
            int? Code,
            string? ResponseFolderId,
            int ItemCount);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            switch (uri.AbsolutePath)
            {
                case "/api/v1/auth/login":
                    return Success(new
                    {
                        accessToken = "synthetic-access",
                        refreshToken = "synthetic-refresh",
                        expiresAt = "2099-01-01T00:00:00Z",
                        user = new
                        {
                            id = ProviderId,
                            username = "files-fixture",
                            displayName = "Files fixture",
                            role = "user",
                        },
                    });
                case "/api/v1/files/providers":
                    return Success(new[]
                    {
                        new
                        {
                            id = ProviderId,
                            provider = "local",
                            status = "connected",
                            isDefault = true,
                            accountName = "K03 folder fixture",
                            createdAt = Timestamp,
                            updatedAt = Timestamp,
                        },
                    });
                case "/api/v1/files/items":
                    var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                    var path = query["path"] ?? "/";
                    var expected = query["expectedFolderId"];
                    var keyword = query["q"];
                    var type = query["type"];
                    var page = int.TryParse(query["page"], out var parsedPage) ? parsedPage : 1;
                    if (!string.IsNullOrEmpty(keyword) && type == "folder" && path == "/")
                        return Confirmation(keyword, page);
                    if (path == "/")
                        return RootPage(page);
                    if (path == FolderPath)
                        return await FolderPage(expected, page);
                    throw new InvalidOperationException("Unexpected synthetic directory path");
                default:
                    throw new InvalidOperationException("Unexpected synthetic file request");
            }
        }

        private HttpResponseMessage RootPage(int page)
        {
            if (RootFailureStatus is { } failureStatus && page == RootFailurePage)
            {
                lock (_gate)
                {
                    _requests.Add(new FolderRequest(
                        "/", null, null, false, page, (int)failureStatus, RootFailureCode, null, 0));
                }
                var failure = Failure(failureStatus, RootFailureCode ?? 0, "root page failed");
                if (RootFailureCorrelationId is not null)
                    failure.Headers.Add("X-Correlation-Id", RootFailureCorrelationId);
                return failure;
            }

            object[] items;
            int pages;
            int total;
            if (RootPages > 1)
            {
                if (page == 2)
                    items = [RootFileItem()];
                else
                    items = CurrentOwner == Owner.Missing ? [] : [FolderItem(CurrentOwner)];
                pages = 2;
                total = 2;
            }
            else
            {
                items = CurrentOwner == Owner.Missing ? [] : [FolderItem(CurrentOwner)];
                pages = 1;
                total = items.Length;
            }
            return Page("/", null, null, false, page, null, items, pages, total);
        }

        private HttpResponseMessage Confirmation(string keyword, int page)
        {
            object[] items = CurrentOwner == Owner.Missing
                || !string.Equals(keyword, FolderName, StringComparison.OrdinalIgnoreCase)
                ? []
                : [FolderItem(CurrentOwner)];
            var response = Page("/", null, keyword, true, page, null, items);
            if (SwapOwnerOnSecondOmittedEmptyPage && _swapStep == 1 && items.Length == 1)
            {
                _swapStep = 2;
                CurrentOwner = Owner.Replacement;
            }
            return response;
        }

        private async Task<HttpResponseMessage> FolderPage(string? expected, int page)
        {
            if (ReturnExplicitForeignFolderId)
                return Page(FolderPath, expected, null, false, page, ReplacementId, OriginalItems(page));
            if (ReturnExplicitUnparseableFolderId)
                return Page(FolderPath, expected, null, false, page, "not-a-guid", OriginalItems(page));
            if (OmitFolderId)
            {
                // Pre-folderId deployment: expectedFolderId is ignored and folderId is absent.
                object[] items = CurrentOwner switch
                {
                    Owner.Original => OriginalItems(page),
                    Owner.Replacement => ReplacementItems(page),
                    _ => Array.Empty<object>(),
                };
                if (SwapOwnerOnSecondOmittedEmptyPage && _swapStep == 0
                    && CurrentOwner == Owner.Replacement && items.Length == 0)
                {
                    _swapStep = 1;
                    CurrentOwner = Owner.Original;
                }
                else if (SwapOwnerOnSecondOmittedEmptyPage && _swapStep == 2
                    && CurrentOwner == Owner.Replacement && items.Length == 0)
                {
                    _swapStep = 3;
                    CurrentOwner = Owner.Original;
                }
                else if (RestoreOwnerAfterOmittedEmptyPage && CurrentOwner == Owner.Replacement && items.Length == 0)
                    CurrentOwner = Owner.Original;
                return Page(FolderPath, expected, null, false, page, null, items);
            }

            if (expected == FolderId)
            {
                if (CurrentOwner == Owner.Replacement) return Conflict(expected, page, ReplacementItems(page).Length);
                if (CurrentOwner == Owner.Missing) return Missing(expected, page);
                if (HoldNextPage)
                {
                    HoldNextPage = false;
                    HeldStarted.TrySetResult();
                    // Deliberately ignore ct: the old reply can still be delivered after
                    // the user navigated away. The window must discard it.
                    await ReleaseHeld.Task.WaitAsync(TimeSpan.FromSeconds(15));
                }
                return Page(FolderPath, expected, null, false, page, FolderId, OriginalItems(page));
            }

            if (expected == ReplacementId)
            {
                if (CurrentOwner == Owner.Missing) return Missing(expected, page);
                if (CurrentOwner == Owner.Replacement)
                    return Page(FolderPath, expected, null, false, page, ReplacementId, ReplacementItems(page));
                return Conflict(expected, page);
            }

            return Conflict(expected, page);
        }

        private object[] OriginalItems(int page)
        {
            if (IncludeWrongParent)
                return [FileItem(WrongParentFileId, "wrong-parent.txt", ReplacementExternalId)];
            if (OriginalIsEmpty) return [];
            if (FolderPages > 1)
                return page == 2
                    ? [FileItem(SecondFileId, "f2.txt", FolderExternalId)]
                    : [FileItem(FirstFileId, "f.txt", FolderExternalId)];
            return [FileItem(FirstFileId, "f.txt", FolderExternalId)];
        }

        private object[] ReplacementItems(int page)
        {
            if (ReplacementIsEmpty) return [];
            if (FolderPages > 1 && page == 2) return [];
            return [FileItem(ReplacementFileId, "g.txt", ReplacementExternalId)];
        }

        private HttpResponseMessage Page(
            string path,
            string? expectedFolderId,
            string? keyword,
            bool confirmation,
            int page,
            string? responseFolderId,
            object[] items,
            int? totalPages = null,
            int? totalCount = null)
        {
            var pages = totalPages ?? (FolderPages > 1 && !confirmation && path == FolderPath ? 2 : 1);
            var total = totalCount ?? Total(path, items);
            lock (_gate)
            {
                _requests.Add(new FolderRequest(
                    path, expectedFolderId, keyword, confirmation, page, 200, 0, responseFolderId, items.Length));
            }
            return Success(new
            {
                result = new
                {
                    folderId = responseFolderId,
                    items,
                    page,
                    pageSize = 100,
                    totalCount = total,
                    totalPages = pages,
                },
            });
        }

        private int Total(string path, object[] items)
        {
            if (path != FolderPath) return items.Length;
            if (FolderPages > 1) return 2;
            return items.Length;
        }

        private HttpResponseMessage Conflict(string? expectedFolderId, int page, int itemCount = 0)
        {
            lock (_gate)
            {
                _requests.Add(new FolderRequest(
                    FolderPath, expectedFolderId, null, false, page, 409, 40901, null, itemCount));
            }
            return Failure(HttpStatusCode.Conflict, 40901, "folder replaced");
        }

        private HttpResponseMessage Missing(string? expectedFolderId, int page)
        {
            lock (_gate)
            {
                _requests.Add(new FolderRequest(
                    FolderPath, expectedFolderId, null, false, page, 404, 5304, null, 0));
            }
            return Failure(HttpStatusCode.NotFound, 5304, "folder missing");
        }

        private static HttpResponseMessage Success(object data) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { code = 0, data, message = "", timestamp = Timestamp }),
        };

        private static HttpResponseMessage Failure(HttpStatusCode status, int code, string message) =>
            new(status)
            {
                Content = JsonContent.Create(new
                {
                    code,
                    data = (object?)null,
                    message,
                    timestamp = Timestamp,
                }),
            };

        private static object FolderItem(Owner owner)
        {
            var original = owner == Owner.Original;
            return new
            {
                id = original ? FolderId : ReplacementId,
                providerId = ProviderId,
                externalFileId = original ? FolderExternalId : ReplacementExternalId,
                parentExternalFileId = "root",
                itemType = "folder",
                name = FolderName,
                path = FolderPath,
                indexStatus = "indexed",
                isDeleted = false,
                createdAt = Timestamp,
                modifiedAt = Timestamp,
                syncedAt = Timestamp,
            };
        }

        private static object FileItem(string id, string name, string parentExternalFileId) => new
        {
            id,
            providerId = ProviderId,
            externalFileId = "file-" + id,
            parentExternalFileId,
            itemType = "file",
            name,
            path = FolderPath + "/" + name,
            mimeType = "text/plain",
            size = 33L,
            indexStatus = "indexed",
            isDeleted = false,
            createdAt = Timestamp,
            modifiedAt = Timestamp,
            syncedAt = Timestamp,
        };

        private static object RootFileItem() => new
        {
            id = "dddddddd-0000-0000-0000-000000000030",
            providerId = ProviderId,
            externalFileId = "file-root",
            parentExternalFileId = "root",
            itemType = "file",
            name = "k03-root.txt",
            path = "/k03-root.txt",
            mimeType = "text/plain",
            size = 33L,
            indexStatus = "indexed",
            isDeleted = false,
            createdAt = Timestamp,
            modifiedAt = Timestamp,
            syncedAt = Timestamp,
        };
    }
}
