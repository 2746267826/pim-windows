using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Xunit.Sdk;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

/// <summary>
/// A02-01 / A02-02 / A04-03（e139 旧笔记未知编辑时间）：真实笔记窗口与真实排序控件。
/// 甲一 9/1 创建、9/18 保存正文；甲二 9/14 创建、可读旧格式缺编辑值；甲三 9/5 创建、
/// 9/12 保存正文、9/20 只补传同一固定版本。最近编辑顺序应为甲一、甲二、甲三，
/// 最近创建顺序应为甲二、甲三、甲一；甲二显示「编辑时间未知」，关闭后用新 store
/// 和新窗口重开仍保持身份、未知态与顺序，文件修改时刻不得被显示或排序使用。
/// </summary>
[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteLegacyEditTimeWindowTests(WpfApplicationFixture wpf) : IDisposable
{
    private const string Query = "梯度";
    private const string AccountId = "11111111-1111-1111-1111-111111111111";
    private const string ServerUrl = "http://127.0.0.1:5858";

    private static readonly DateTimeOffset Jia1Created =
        new(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia1Edited =
        new(2026, 9, 18, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia2Created =
        new(2026, 9, 14, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia3Created =
        new(2026, 9, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia3Edited =
        new(2026, 9, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia3Uploaded =
        new(2026, 9, 20, 11, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia2FileMtime =
        new(2026, 9, 15, 1, 2, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jia2BodyEditedAt =
        new(2026, 10, 1, 3, 0, 0, TimeSpan.Zero);

    private static readonly Guid Jia2NoteId =
        Guid.Parse("dddddddd-4444-4444-8444-dddddddddddd");
    private static readonly Guid Jia2VersionId =
        Guid.Parse("eeeeeeee-5555-4555-8555-eeeeeeeeeeee");

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-legacy-edit-time-window-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LegacyUnknownEditTimeSurvivesTheRealSortControlAndAWindowReopen()
    {
        var notesRoot = Path.Combine(_root, "notes");
        var now = Jia1Created;
        var store = new LocalNoteStore(notesRoot, clock: () => now);

        var jia1 = await store.CreateAsync("甲一 · 梯度");
        now = Jia1Edited;
        jia1 = await store.SaveAsync(jia1.NoteId, jia1.Title, "甲一 梯度下降 正文");

        now = Jia3Created;
        var jia3 = await store.CreateAsync("甲三 · 梯度");
        now = Jia3Edited;
        jia3 = await store.SaveAsync(jia3.NoteId, jia3.Title, "甲三 梯度 正文");
        now = Jia3Uploaded;
        await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
        {
            NoteId = jia3.NoteId,
            ServerUrl = ServerUrl,
            AccountId = AccountId,
            CurrentVersionId = jia3.CurrentVersionId,
            LastVersionId = jia3.CurrentVersionId,
            Phase = "Uploaded",
            UpdatedAt = Jia3Uploaded,
        });

        WriteLegacyNote(notesRoot);
        var legacyNotePath = Path.Combine(
            notesRoot,
            "notes",
            Jia2NoteId.ToString("N"),
            "note.json");
        File.SetLastWriteTimeUtc(legacyNotePath, Jia2FileMtime.UtcDateTime);
        var legacyBytesBefore = await File.ReadAllBytesAsync(legacyNotePath);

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
                    Assert.True(window.IsLoaded);

                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var sort = Assert.IsType<ComboBox>(window.FindName("NotesSortBox"));
                    var search = Assert.IsType<TextBox>(window.FindName("SearchBox"));

                    await WaitForOrderAsync(
                        window,
                        new[] { jia1.NoteId, Jia2NoteId, jia3.NoteId },
                        "首次读取 · 最近编辑");
                    AssertRowTimes(list, jia1.NoteId, jia3.NoteId, jia1.CreatedAt, Jia1Edited);
                    AssertUnknownJia2(list);

                    // 本机缓存搜索使用同一组时间判据：同词三篇都被命中，顺序不变。
                    search.Text = Query;
                    await WaitForOrderAsync(
                        window,
                        new[] { jia1.NoteId, Jia2NoteId, jia3.NoteId },
                        "首次读取 · 本机搜索最近编辑");
                    Assert.Equal(3, Rows(list).Count);
                    AssertUnknownJia2(list);

                    sort.SelectedIndex = 1;
                    await WaitForOrderAsync(
                        window,
                        new[] { Jia2NoteId, jia3.NoteId, jia1.NoteId },
                        "首次读取 · 最近创建");
                    AssertUnknownJia2(list);

                    // 甲二按原 noteId 打开：窗口加载的是这篇旧格式笔记。
                    Assert.True(await window.OpenNoteForTestAsync(Jia2NoteId));
                    var title = Assert.IsType<TextBox>(window.FindName("TitleBox"));
                    Assert.Equal("甲二 · 梯度", title.Text);
                    AssertUnknownJia2(list);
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

        // 读取与排序只读旧文件：未知态未被回落值写回。
        Assert.Equal(legacyBytesBefore, await File.ReadAllBytesAsync(legacyNotePath));
        Assert.Equal(Jia2FileMtime, new DateTimeOffset(
            File.GetLastWriteTimeUtc(legacyNotePath),
            TimeSpan.Zero));

        var reopened = new LocalNoteStore(notesRoot);
        await using var reopenedProvider = Services(reopened);
        SwapServices(reopenedProvider);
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
                    Assert.True(window.IsLoaded);

                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    await WaitForOrderAsync(
                        window,
                        new[] { jia1.NoteId, Jia2NoteId, jia3.NoteId },
                        "新 store 与新窗口重开 · 最近编辑");
                    AssertUnknownJia2(list);

                    var sort = Assert.IsType<ComboBox>(window.FindName("NotesSortBox"));
                    sort.SelectedIndex = 1;
                    await WaitForOrderAsync(
                        window,
                        new[] { Jia2NoteId, jia3.NoteId, jia1.NoteId },
                        "新 store 与新窗口重开 · 最近创建");
                    AssertUnknownJia2(list);

                    Assert.True(await window.OpenNoteForTestAsync(Jia2NoteId));
                    AssertUnknownJia2(list);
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

        // 甲二经真实正文编辑后推进编辑时钟；创建值保持不变且未知标签消失。
        var editing = new LocalNoteStore(notesRoot, clock: () => Jia2BodyEditedAt);
        await using var editingProvider = Services(editing);
        SwapServices(editingProvider);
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
                    Assert.True(window.IsLoaded);
                    Assert.True(await window.OpenNoteForTestAsync(Jia2NoteId));

                    var editor = BodyEditor(window);
                    editor.Text = "甲二 梯度 正文已编辑";
                    editor.CaretIndex = editor.Text.Length;
                    await WaitForAsync(
                        window,
                        async () => (await editing.LoadAsync(Jia2NoteId)).Markdown
                            == "甲二 梯度 正文已编辑",
                        "甲二正文保存推进编辑时钟");

                    var saved = await editing.LoadAsync(Jia2NoteId);
                    Assert.Equal(Jia2Created, saved.CreatedAt);
                    Assert.Equal(Jia2BodyEditedAt, saved.UpdatedAt);
                    var row = Assert.Single(
                        Rows(Assert.IsType<ListBox>(window.FindName("NotesList"))),
                        candidate => candidate.Note.NoteId == Jia2NoteId);
                    Assert.Equal($"创建 {Format(Jia2Created)}", row.CreatedText);
                    Assert.Equal($"最后编辑 {Format(Jia2BodyEditedAt)}", row.UpdatedText);
                    Assert.False(row.Presentation.IsReadFailure);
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

        using var persisted = JsonDocument.Parse(
            await File.ReadAllTextAsync(legacyNotePath));
        Assert.Equal(
            Jia2Created,
            persisted.RootElement.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(
            Jia2BodyEditedAt,
            persisted.RootElement.GetProperty("updatedAt").GetDateTimeOffset());
    }

    private static void AssertRowTimes(
        ListBox list,
        Guid jia1NoteId,
        Guid jia3NoteId,
        DateTimeOffset jia1Created,
        DateTimeOffset jia1Edited)
    {
        var jia1 = Assert.Single(
            Rows(list),
            row => row.Note.NoteId == jia1NoteId);
        Assert.Equal($"创建 {Format(jia1Created)}", jia1.CreatedText);
        Assert.Equal($"最后编辑 {Format(jia1Edited)}", jia1.UpdatedText);
        var jia3 = Assert.Single(
            Rows(list),
            row => row.Note.NoteId == jia3NoteId);
        Assert.Equal($"创建 {Format(Jia3Created)}", jia3.CreatedText);
        Assert.Equal($"最后编辑 {Format(Jia3Edited)}", jia3.UpdatedText);
    }

    private static void AssertUnknownJia2(ListBox list)
    {
        var jia2 = Assert.Single(Rows(list), row => row.Note.NoteId == Jia2NoteId);
        Assert.Equal("甲二 · 梯度", jia2.Note.Title);
        Assert.Equal($"创建 {Format(Jia2Created)}", jia2.CreatedText);
        if (jia2.UpdatedText != "编辑时间未知")
        {
            throw new XunitException(
                $"甲二的编辑时间文本应为「编辑时间未知」，实际「{jia2.UpdatedText}」。");
        }

        Assert.False(jia2.Presentation.IsReadFailure);
    }

    private static async Task WaitForOrderAsync(
        Window window,
        IReadOnlyList<Guid> expected,
        string description)
    {
        for (var attempt = 0; attempt < 80; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
            var actual = Rows(list).Select(row => row.Note.NoteId).ToArray();
            if (actual.SequenceEqual(expected))
            {
                return;
            }

            await Task.Delay(50);
        }

        var finalList = Assert.IsType<ListBox>(window.FindName("NotesList"));
        throw new XunitException(
            $"{description}未在预期时间内完成；实际顺序 "
            + string.Join(", ", Rows(finalList).Select(row => row.Note.Title))
            + "。");
    }

    private static async Task WaitForAsync(
        Window window,
        Func<Task<bool>> condition,
        string description)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            if (await condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new XunitException($"等待超时：{description}");
    }

    private static List<NativeNoteListRow> Rows(ListBox list)
        => list.Items.Cast<NativeNoteListRow>().ToList();

    private static TextBox BodyEditor(Window window)
    {
        var flow = Assert.IsType<StackPanel>(window.FindName("DocumentFlowPanel"));
        return Assert.IsType<TextBox>(flow.Children.OfType<TextBox>().First());
    }

    private static string Format(DateTimeOffset value)
        => value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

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

    private static void Close(Window window)
    {
        typeof(NativeNotesWindow)
            .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, true);
        window.Close();
    }

    private void WriteLegacyNote(string notesRoot)
    {
        var noteDirectory = Path.Combine(notesRoot, "notes", Jia2NoteId.ToString("N"));
        Directory.CreateDirectory(Path.Combine(noteDirectory, "versions"));
        const string title = "甲二 · 梯度";
        const string markdown = "甲二 梯度 旧格式正文";
        var noteJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            noteId = Jia2NoteId.ToString("D"),
            createdAt = Jia2Created,
            currentVersionId = Jia2VersionId.ToString("D"),
            title,
            markdown,
            materials = Array.Empty<object>(),
        }, WebOptions);
        var versionJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            noteId = Jia2NoteId.ToString("D"),
            versionId = Jia2VersionId.ToString("D"),
            parentVersionId = (Guid?)null,
            createdAt = Jia2Created,
            reason = "Initial",
            title,
            markdown,
            documentSha256 = Hash(title, markdown),
            materialIds = Array.Empty<string>(),
            materials = Array.Empty<object>(),
        }, WebOptions);
        File.WriteAllText(Path.Combine(noteDirectory, "note.json"), noteJson);
        File.WriteAllText(
            Path.Combine(noteDirectory, "versions", Jia2VersionId.ToString("N") + ".json"),
            versionJson);
    }

    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

    private static string Hash(string title, string markdown)
        => Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(title + "\n" + markdown)))
            .ToLowerInvariant();

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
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
