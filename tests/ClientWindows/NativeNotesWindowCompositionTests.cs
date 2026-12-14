using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Models;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Border = System.Windows.Controls.Border;
using Button = System.Windows.Controls.Button;
using Expander = System.Windows.Controls.Expander;
using Point = System.Windows.Point;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using WrapPanel = System.Windows.Controls.WrapPanel;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNotesWindowCompositionTests(WpfApplicationFixture wpf)
{
    /// <summary>
    /// Uses the daemon's real <see cref="Startup.ConfigureServices"/> graph so a
    /// missing production registration fails here instead of only in the app.
    /// </summary>
    [Fact]
    public async Task RealStartupGraphCanOpenTheNotesWindow()
    {
        var provider = Startup.ConfigureServices();
        await using var asyncDisposable = Assert.IsAssignableFrom<IAsyncDisposable>(provider);
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                Assert.NotNull(provider.GetRequiredService<ApiClient>());
                Assert.NotNull(provider.GetRequiredService<LocalNoteStore>());
                Assert.NotNull(provider.GetRequiredService<CloudNoteMaterialService>());
                Assert.NotNull(provider.GetRequiredService<WindowsRecordingService>());

                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    Assert.True(window.IsLoaded);
                    await window.AwaitInitializationForTestAsync();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    var list = Assert.IsType<System.Windows.Controls.ListBox>(
                        window.FindName("NotesList"));
                    Assert.NotNull(list);
                    var searchButton = Assert.IsType<System.Windows.Controls.Button>(
                        window.FindName("ServerSearchButton"));
                    Assert.True(searchButton.IsEnabled);

                    var library = Assert.IsType<Border>(window.FindName("NoteLibraryPanel"));
                    var libraryToggle = Assert.IsType<Button>(window.FindName("LibraryToggleButton"));
                    var libraryClicks = 0;
                    var stableTicks = 0;
                    for (var attempt = 0; attempt < 200; attempt++)
                    {
                        await window.Dispatcher.InvokeAsync(
                            () => { },
                            DispatcherPriority.ApplicationIdle);
                        if (library.Visibility != Visibility.Visible)
                        {
                            libraryToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            libraryClicks++;
                        }
                        window.UpdateLayout();
                        stableTicks = library.IsVisible ? stableTicks + 1 : 0;
                        if (stableTicks >= 60)
                        {
                            break;
                        }

                        await Task.Delay(50);
                    }
                    Assert.True(
                        library.IsVisible && stableTicks >= 60,
                        $"显示笔记列表：window={window.IsVisible}/{window.Visibility} "
                        + $"library={library.IsVisible}/{library.Visibility} "
                        + $"clicks={libraryClicks} stable={stableTicks} "
                        + $"size={window.ActualWidth}x{window.ActualHeight}");
                    var expander = Assert.IsType<Expander>(window.FindName("ServerSearchExpander"));
                    expander.IsExpanded = true;
                    library.Width = 224;
                    var input = Assert.IsType<TextBox>(window.FindName("ServerSearchBox"));
                    var prompt = Assert.IsType<TextBlock>(window.FindName("ServerSearchPrompt"));
                    input.Clear();
                    await WaitForAsync(
                        window,
                        () => prompt.IsVisible,
                        () => $"显示全文搜索占位：window={window.IsVisible}/{window.Visibility} "
                            + $"active={window.IsActive} state={window.WindowState} "
                            + $"library={library.IsVisible}/{library.Visibility} "
                            + $"expander={expander.IsExpanded}/{expander.IsVisible}/{expander.Visibility} "
                            + $"input={(input.Text is null ? "<null>" : input.Text.Length.ToString())} "
                            + $"prompt={prompt.Visibility}/{prompt.IsVisible} "
                            + $"parent={prompt.Parent?.GetType().Name ?? "<null>"} "
                            + $"templated={prompt.TemplatedParent?.GetType().Name ?? "<null>"} "
                            + $"size={window.ActualWidth}x{window.ActualHeight}");
                    Assert.Contains("空格", prompt.Text, StringComparison.Ordinal);
                    input.Text = "梯度";
                    Assert.Equal(Visibility.Collapsed, prompt.Visibility);
                    input.Clear();
                    Assert.Equal(Visibility.Visible, prompt.Visibility);

                    var filters = Assert.IsType<WrapPanel>(window.FindName("ServerSearchControls"));
                    var match = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("ServerSearchMatchBox"));
                    var sort = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("ServerSearchSortBox"));
                    Assert.Same(match.Style, sort.Style);
                    var matchTop = match.TranslatePoint(new Point(), filters).Y;
                    var searchTop = searchButton.TranslatePoint(new Point(), filters).Y;
                    Assert.True(searchTop > matchTop);
                    foreach (var control in new[] { match, sort, searchButton })
                    {
                        var left = control.TranslatePoint(new Point(), filters).X;
                        Assert.True(left >= 0 && left + control.ActualWidth <= filters.ActualWidth + 0.5);
                    }
                    IsolatedApiEnvironment.Trace("[SEARCH-TOOLBAR] 搜索词占位随输入隐藏，筛选与搜索在窄侧栏内换行");
                }
                finally
                {
                    typeof(NativeNotesWindow)
                        .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    window.Close();
                }
            });
        }
        finally
        {
            SwapServices(previous);
        }
    }

    [Fact]
    public async Task TrayExitSealsActiveRecordingAndPreservesTheOriginalWindowInput()
    {
        await RunRecordingExitAsync(async (window, context) =>
        {
            await window.ToggleRecordingAsync();
            Assert.True(context.Recording.IsRecording);
            context.Captures.Last.Emit(PcmSamples(3_200));
            var recordingId = context.Recording.CurrentState.RecordingId!.Value;
            var title = "M04 退出封口";
            var titleBox = Assert.IsType<TextBox>(window.FindName("TitleBox"));
            titleBox.Text = title;

            await context.App.PrepareExplicitExitAsync();

            Assert.False(context.Recording.IsRecording);
            Assert.Equal(WindowsRecordingPhase.Completed, context.Recording.CurrentState.Phase);
            Assert.Null(await context.Recording.StopAsync());
            Assert.Equal(1, context.Captures.Last.StopCount);
            Assert.Equal(title, titleBox.Text);
            Assert.True(window.IsVisible);
            await AssertSealedRecordingAsync(context, recordingId, title, 3_200, 1);
        });
    }

    [Fact]
    public async Task TrayExitRecordingCaptureStopFailureKeepsTheSessionRetryableInPlace()
    {
        await RunRecordingExitAsync(async (window, context) =>
        {
            await window.ToggleRecordingAsync();
            context.Captures.Last.Emit(PcmSamples(3_200));
            var recordingId = context.Recording.CurrentState.RecordingId!.Value;
            var title = "M04 采集停止失败";
            var titleBox = Assert.IsType<TextBox>(window.FindName("TitleBox"));
            titleBox.Text = title;
            context.Captures.Last.FailNextStop = true;

            var firstError = await Assert.ThrowsAsync<InvalidOperationException>(
                () => context.App.PrepareExplicitExitAsync());

            Assert.Contains("录音封口", firstError.Message, StringComparison.Ordinal);
            Assert.Equal(WindowsRecordingPhase.StopFailed, context.Recording.CurrentState.Phase);
            Assert.True(context.Recording.IsRecording);
            Assert.Equal(recordingId, context.Recording.CurrentState.RecordingId);
            Assert.Equal(title, titleBox.Text);
            Assert.True(window.IsVisible);
            Assert.True(window.IsEnabled);
            Assert.Equal(1, context.Captures.Last.StopCount);
            Assert.Empty((await context.Store.LoadAsync(context.NoteId)).Materials);

            await context.App.PrepareExplicitExitAsync();

            Assert.Equal(WindowsRecordingPhase.Completed, context.Recording.CurrentState.Phase);
            Assert.Equal(1, context.Captures.Last.StopCount);
            Assert.Equal(title, titleBox.Text);
            Assert.Null(await context.Recording.StopAsync());
            await AssertSealedRecordingAsync(context, recordingId, title, 3_200, 1);
        });
    }

    [Fact]
    public async Task TrayExitRecordingWriterSealFailureKeepsSamplesRetryableInPlace()
    {
        await RunRecordingExitAsync(async (window, context) =>
        {
            context.Recording.RecordingWriterDecorator = writer =>
                new ExitCompleteFaultWriter(writer, context.CompleteFault);
            await window.ToggleRecordingAsync();
            context.Captures.Last.Emit(PcmSamples(3_200));
            var recordingId = context.Recording.CurrentState.RecordingId!.Value;
            var title = "M04 封口失败";
            var titleBox = Assert.IsType<TextBox>(window.FindName("TitleBox"));
            titleBox.Text = title;

            var firstError = await Assert.ThrowsAsync<InvalidOperationException>(
                () => context.App.PrepareExplicitExitAsync());

            Assert.Contains("录音封口", firstError.Message, StringComparison.Ordinal);
            Assert.Equal(WindowsRecordingPhase.StopFailed, context.Recording.CurrentState.Phase);
            Assert.True(context.Recording.IsRecording);
            Assert.Equal(recordingId, context.Recording.CurrentState.RecordingId);
            Assert.Equal(title, titleBox.Text);
            Assert.True(window.IsVisible);
            Assert.True(window.IsEnabled);
            Assert.Equal(1, context.Captures.Last.StopCount);
            Assert.Empty((await context.Store.LoadAsync(context.NoteId)).Materials);

            await context.App.PrepareExplicitExitAsync();

            Assert.Equal(WindowsRecordingPhase.Completed, context.Recording.CurrentState.Phase);
            Assert.Equal(1, context.Captures.Last.StopCount);
            Assert.Equal(title, titleBox.Text);
            Assert.Null(await context.Recording.StopAsync());
            await AssertSealedRecordingAsync(context, recordingId, title, 3_200, 1);
        });
    }

    [Fact]
    public async Task TrayExitAfterRecordingSealRetriesOnlyTheRemainingSteps()
    {
        await RunRecordingExitAsync(async (window, context) =>
        {
            var previousRegistration = NativeTrackerService.TestHookRegistration;
            var previousUnhook = NativeTrackerService.TestUnhook;
            var firstHook = new IntPtr(101);
            var secondHook = new IntPtr(202);
            var secondAttempts = 0;
            NativeTrackerService.TestHookRegistration = () => (firstHook, secondHook);
            NativeTrackerService.TestUnhook = handle =>
                handle != secondHook || Interlocked.Increment(ref secondAttempts) > 1;
            try
            {
                context.Tracker.UseExitOutbox(Path.Combine(context.Root, "outbox"), () => null);
                context.Tracker.Start();
                await WaitForHookAsync(
                    () => context.Tracker.HookActive,
                    "Windows 采集钩子已经登记。");

                await window.ToggleRecordingAsync();
                context.Captures.Last.Emit(PcmSamples(3_200));
                var recordingId = context.Recording.CurrentState.RecordingId!.Value;
                var title = "M04 封口后重试";
                var titleBox = Assert.IsType<TextBox>(window.FindName("TitleBox"));
                titleBox.Text = title;

                var firstError = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => context.App.PrepareExplicitExitAsync());

                Assert.Contains("窗口采集", firstError.Message, StringComparison.Ordinal);
                Assert.Equal(title, titleBox.Text);
                Assert.True(window.IsVisible);
                Assert.True(window.IsEnabled);
                Assert.Equal(1, context.Captures.Last.StopCount);
                await AssertSealedRecordingAsync(context, recordingId, title, 3_200, 1);

                NativeTrackerService.TestUnhook = _ => true;
                await context.App.PrepareExplicitExitAsync();

                Assert.Equal(1, context.Captures.Last.StopCount);
                Assert.Null(await context.Recording.StopAsync());
                await AssertSealedRecordingAsync(context, recordingId, title, 3_200, 1);
            }
            finally
            {
                NativeTrackerService.TestHookRegistration = previousRegistration;
                NativeTrackerService.TestUnhook = previousUnhook;
            }
        });
    }

    private async Task RunRecordingExitAsync(
        Func<NativeNotesWindow, RecordingExitContext, Task> scenario)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "pim-m04-recording-exit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LocalNoteStore(Path.Combine(root, "notes"));
            var note = await store.CreateAsync("M04 录音退出");
            var captures = new ExitCaptureFactory();
            var recording = new WindowsRecordingService(
                store,
                captures,
                Path.Combine(root, "recordings"),
                useOpus: true);
            var api = new ApiClient(() => new ThrowingHandler());
            var cloud = new CloudNoteMaterialService(api, store, () => null);
            var tracker = new NativeTrackerService(
                api,
                new TrackerConfig
                {
                    BrowserBridgePort = FreePort(),
                    PollIntervalSeconds = 60,
                    UploadIntervalSeconds = 60,
                    HealthReportIntervalSeconds = 60,
                },
                stateManager: new TrackerStateManager(
                    Path.Combine(root, "tracker-state.json")));
            var collector = new KeyStatsCollectorService(api);
            var processManager = new KeyStatsProcessManager();
            await using var provider = new ServiceCollection()
                .AddSingleton(store)
                .AddSingleton(recording)
                .AddSingleton(cloud)
                .AddSingleton(api)
                .AddSingleton(tracker)
                .AddSingleton(collector)
                .AddSingleton(processManager)
                .BuildServiceProvider();
            var previousServices = SwapServices(provider);
            try
            {
                await wpf.RunAsync(async () =>
                {
                    var window = new NativeNotesWindow();
                    try
                    {
                        window.Show();
                        Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                        var app = CreateExitApp(window.Dispatcher);
                        RegisterExitWindow(app, window);
                        await scenario(
                            window,
                            new RecordingExitContext(
                                app,
                                note.NoteId,
                                root,
                                store,
                                recording,
                                captures,
                                tracker,
                                new CompleteFaultGate()));
                    }
                    finally
                    {
                        typeof(NativeNotesWindow)
                            .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .SetValue(window, true);
                        window.Close();
                    }
                });
            }
            finally
            {
                SwapServices(previousServices);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static App CreateExitApp(Dispatcher dispatcher)
    {
        var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(DispatcherObject).GetField("_dispatcher", flags)!.SetValue(app, dispatcher);
        typeof(App).GetField("_startupComplete", flags)!.SetValue(app, true);
        typeof(App).GetField("_workspaceScopes", flags)!.SetValue(
            app,
            new Dictionary<Window, string>());
        typeof(App).GetField("_lastPages", flags)!.SetValue(
            app,
            new Dictionary<string, string>(StringComparer.Ordinal));
        typeof(App).GetField("_shutdown", flags)!.SetValue(
            app,
            new CancellationTokenSource());
        return app;
    }

    private static void RegisterExitWindow(App app, Window window)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var windows = typeof(System.Windows.Application)
            .GetProperty("WindowsInternal", flags)!
            .GetValue(app)!;
        windows.GetType().GetMethod("Add", flags)!.Invoke(windows, [window]);
    }

    private static async Task AssertSealedRecordingAsync(
        RecordingExitContext context,
        Guid recordingId,
        string expectedTitle,
        int expectedSamples,
        int expectedMaterials)
    {
        var note = await context.Store.LoadAsync(context.NoteId);
        Assert.Equal(expectedTitle, note.Title);
        var materials = note.Materials
            .Where(material => material.RecordingId == recordingId)
            .OrderBy(material => material.RecordingChunkIndex)
            .ToArray();
        Assert.Equal(expectedMaterials, materials.Length);
        Assert.All(materials, material =>
        {
            Assert.Equal("audio/ogg", material.MediaType);
            Assert.True(material.Length > 0);
        });
        Assert.Equal(
            expectedSamples,
            materials.Sum(material => (int)(material.RecordingSamples ?? 0)));
        var decoded = new List<int>();
        foreach (var material in materials)
        {
            var file = await context.Store.ResolveMaterialFileAsync(
                context.NoteId,
                material.MaterialId);
            var bytes = await File.ReadAllBytesAsync(file.AbsolutePath);
            var inspection = OpusOggInspector.Inspect(bytes);
            Assert.True(inspection.HasEos);
            Assert.Single(inspection.Pages, page => page.Eos);
            decoded.Add(OpusRecordingProbe.Decode(bytes).Samples.Length);
        }

        Assert.Equal(expectedSamples, decoded.Sum());
    }

    private static async Task WaitForHookAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(50);
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static byte[] PcmSamples(int sampleCount)
    {
        var pcm = new byte[sampleCount * 2];
        for (var index = 0; index < sampleCount; index++)
        {
            var sample = (short)(index % 200 - 100);
            pcm[index * 2] = (byte)sample;
            pcm[index * 2 + 1] = (byte)(sample >> 8);
        }

        return pcm;
    }

    private sealed record RecordingExitContext(
        App App,
        Guid NoteId,
        string Root,
        LocalNoteStore Store,
        WindowsRecordingService Recording,
        ExitCaptureFactory Captures,
        NativeTrackerService Tracker,
        CompleteFaultGate CompleteFault);

    private sealed class ExitCaptureFactory : IAudioCaptureBackendFactory
    {
        public ExitCapture Last { get; private set; } = null!;

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            Last = new ExitCapture();
            return Last;
        }
    }

    private sealed class ExitCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable;

        public int StopCount { get; private set; }

        public bool FailNextStop { get; set; }

        public void Start()
        {
        }

        public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);

        public void Stop()
        {
            StopCount++;
            if (!FailNextStop)
            {
                return;
            }

            FailNextStop = false;
            throw new IOException("M04 注入采集停止失败。");
        }

        public void Dispose()
        {
        }
    }

    private sealed class CompleteFaultGate
    {
        private int _remaining = 1;

        public bool FailOnce() => Interlocked.Exchange(ref _remaining, 0) == 1;
    }

    private sealed class ExitCompleteFaultWriter(
        IRecordingWriter inner,
        CompleteFaultGate gate) : IRecordingWriter
    {
        public string Path => inner.Path;

        public long DataBytes => inner.DataBytes;

        public double PeakLevel => inner.PeakLevel;

        public long SourceSamples => inner.SourceSamples;

        public int RecordingSegment => inner.RecordingSegment;

        public int ChunkIndex => inner.ChunkIndex;

        public long StartSourceSample => inner.StartSourceSample;

        public string MediaType => inner.MediaType;

        public bool NeedsRollover => inner.NeedsRollover;

        public void Append(ReadOnlySpan<byte> pcm) => inner.Append(pcm);

        public WavePcmResult Complete() => gate.FailOnce()
            ? throw new IOException("M04 注入 Ogg writer Complete 失败。")
            : inner.Complete();

        public ReadOnlyMemory<byte> TakeOverflow() => inner.TakeOverflow();

        public void Dispose() => inner.Dispose();
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("本用例不访问网络。");
    }

    private static async Task WaitForAsync(
        NativeNotesWindow window,
        Func<bool> condition,
        Func<string> describe)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException($"等待超时：{describe()}。");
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
}
