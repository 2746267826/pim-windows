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

                    var count = await window.SearchForTestAsync(query, "all", "recent_edited");
                    Assert.Equal(2, count);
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
                    IsolatedApiEnvironment.Trace(
                        $"[ISOLATED-ACTION] search#1 account=甲 query={query} sort=recent_edited "
                        + $"items={items.Count} titles=[{string.Join(", ", items.Select(i => i.Title))}] "
                        + $"bodyHit=noteId:{jiaBody.NoteId} field=body index={bodyIndex} "
                        + $"status={window.SearchStatusForTest}");

                    Assert.True(
                        await window.OpenSearchResultForTestAsync(Guid.Parse(jiaBody.NoteId!)),
                        "打开甲的正文命中失败。");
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

                    var count = await window.SearchForTestAsync(query, "all", "recent_created");
                    Assert.Equal(1, count);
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

    private static SeedNote RequireNote(SeedManifest manifest, string key)
        => manifest.Notes.TryGetValue(key, out var note) && note.NoteId is not null
            ? note
            : throw new XunitException($"当轮 seed-manifest 缺少 {key} 的 noteId。");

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
