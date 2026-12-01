using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNotesRecordingWindowTests(WpfApplicationFixture wpf) : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-notes-recording-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task StoppingWhileAnotherNoteHasAnUnsavedDraftSavesThatDraftAndKeepsTheRecordingOnItsBoundNote()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var first = await store.CreateAsync("录音绑定的笔记");
        first = await store.SaveAsync(first.NoteId, first.Title, "A 的正文");
        var second = await store.CreateAsync("当前显示的笔记");
        second = await store.SaveAsync(second.NoteId, second.Title, "B 已保存的正文");
        var captureFactory = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captureFactory,
            Path.Combine(_root, "recordings"));
        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .BuildServiceProvider();
        var appServices = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, provider);

        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    Assert.True(await window.OpenNoteForTestAsync(first.NoteId));
                    await window.ToggleRecordingAsync();
                    Assert.True(recording.IsRecording);
                    captureFactory.Last.Emit([0, 0, 0, 32]);

                    Assert.True(await window.OpenNoteForTestAsync(second.NoteId));
                    var flow = Assert.IsType<StackPanel>(window.FindName("DocumentFlowPanel"));
                    var editor = Assert.IsType<TextBox>(flow.Children
                        .OfType<TextBox>()
                        .FirstOrDefault(box => box.Text == "B 已保存的正文"));
                    editor.Text = "B 在自动保存窗口内的未保存正文";

                    var timer = (DispatcherTimer)typeof(NativeNotesWindow)
                        .GetField("_saveTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(window)!;
                    Assert.True(timer.IsEnabled);

                    await window.ToggleRecordingAsync();

                    Assert.False(recording.IsRecording);
                    Assert.False(timer.IsEnabled);
                    Assert.Equal("B 在自动保存窗口内的未保存正文", editor.Text);
                    var savedSecond = await store.LoadAsync(second.NoteId);
                    Assert.Equal("B 在自动保存窗口内的未保存正文", savedSecond.Markdown);
                    Assert.DoesNotContain(
                        savedSecond.Materials,
                        material => material.Kind is LocalNoteMaterialKind.Recording
                            or LocalNoteMaterialKind.RecordingSegment);

                    var savedFirst = await store.LoadAsync(first.NoteId);
                    Assert.Contains(
                        savedFirst.Materials,
                        material => material.Kind == LocalNoteMaterialKind.Recording);
                    Assert.Contains(
                        "pim-material:",
                        savedFirst.Markdown,
                        StringComparison.Ordinal);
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
            appServices.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task StopFailureKeepsStopButtonRetryableAndRetryPersistsOneRecordingWithoutNewVersion()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("录音停止失败重试");
        var captureFactory = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captureFactory,
            Path.Combine(_root, "recordings"));
        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .BuildServiceProvider();
        var appServices = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, provider);

        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    await window.ToggleRecordingAsync();
                    Assert.True(recording.IsRecording);
                    captureFactory.Last.Emit([0, 0, 0, 32]);
                    var recordingId = recording.CurrentState.RecordingId;
                    var versionCount = (await store.ListVersionsAsync(note.NoteId)).Count;
                    var recordingsRoot = Path.Combine(_root, "recordings");
                    var notePath = Path.Combine(
                        store.Root,
                        "notes",
                        note.NoteId.ToString("N"),
                        "note.json");
                    var noteBackup = notePath + ".stop-failure";

                    File.Move(notePath, noteBackup);
                    try
                    {
                        await window.ToggleRecordingAsync();
                    }
                    finally
                    {
                        if (File.Exists(noteBackup) && !File.Exists(notePath))
                        {
                            File.Move(noteBackup, notePath);
                        }
                    }

                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);

                    Assert.Equal(WindowsRecordingPhase.StopFailed, recording.CurrentState.Phase);
                    Assert.True(recording.IsRecording);
                    var recordButton = Assert.IsType<Button>(window.FindName("RecordButton"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    Assert.True(recordButton.IsEnabled);
                    Assert.Contains(
                        "重试保存录音",
                        recordButton.Content?.ToString() ?? string.Empty,
                        StringComparison.Ordinal);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);
                    Assert.Single(Directory.EnumerateFiles(recordingsRoot, "*.wav"));

                    await window.ToggleRecordingAsync();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);

                    Assert.False(recording.IsRecording);
                    Assert.Equal(WindowsRecordingPhase.Completed, recording.CurrentState.Phase);
                    var saved = await store.LoadAsync(note.NoteId);
                    var material = Assert.Single(saved.Materials);
                    Assert.Equal(recordingId, material.RecordingId);
                    Assert.Contains("pim-material:", saved.Markdown, StringComparison.Ordinal);
                    Assert.Equal(
                        versionCount,
                        (await store.ListVersionsAsync(note.NoteId)).Count);
                    Assert.Empty(Directory.EnumerateFiles(recordingsRoot, "*.wav"));
                    Assert.Equal("● 开始录音", recordButton.Content?.ToString());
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
            appServices.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task WindowButtonsPauseAndContinueTheSameRecordingWithSampleTimedReadBack()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("窗口暂停与继续");
        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .BuildServiceProvider();
        var appServices = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, provider);

        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var recordButton = Assert.IsType<Button>(window.FindName("RecordButton"));
                    var pauseButton = Assert.IsType<Button>(
                        window.FindName("PauseRecordingButton"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    Assert.Equal(Visibility.Collapsed, pauseButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);

                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.IsRecording
                            && recording.CurrentState.Phase == WindowsRecordingPhase.Recording,
                        "开始按钮应启动录音");
                    var recordingId = recording.CurrentState.RecordingId;
                    Assert.NotNull(recordingId);
                    Assert.Equal(note.NoteId, recording.CurrentNoteId);
                    Assert.Equal(Visibility.Visible, pauseButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);

                    var firstCapture = captures.Last;
                    firstCapture.Emit(PcmSamples(1_600));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Elapsed == TimeSpan.FromMilliseconds(100),
                        "首段样本应形成 100 ms 时长");

                    pauseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Phase == WindowsRecordingPhase.Suspended,
                        "暂停按钮应进入暂停状态");
                    var frozenElapsed = recording.CurrentState.Elapsed;
                    Assert.Equal(TimeSpan.FromMilliseconds(100), frozenElapsed);
                    Assert.Equal(1, firstCapture.StopCount);
                    Assert.Equal(Visibility.Collapsed, pauseButton.Visibility);
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);
                    Assert.Contains("已暂停", statusText.Text, StringComparison.Ordinal);

                    await Task.Delay(250);
                    firstCapture.Emit(PcmSamples(1_600));

                    Assert.Equal(frozenElapsed, recording.CurrentState.Elapsed);
                    Assert.Equal(recordingId, recording.CurrentState.RecordingId);
                    Assert.Equal(note.NoteId, recording.CurrentNoteId);

                    continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Phase == WindowsRecordingPhase.Recording,
                        "继续按钮应恢复同一录音");
                    Assert.Equal(2, captures.CreatedCount);
                    Assert.Equal(recordingId, recording.CurrentState.RecordingId);
                    Assert.Equal(note.NoteId, recording.CurrentNoteId);
                    Assert.Equal(frozenElapsed, recording.CurrentState.Elapsed);
                    Assert.Equal(0, captures.Last.StopCount);
                    Assert.Equal(Visibility.Visible, pauseButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);

                    await Task.Delay(250);

                    Assert.Equal(frozenElapsed, recording.CurrentState.Elapsed);

                    captures.Last.Emit(PcmSamples(3_200));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Elapsed == TimeSpan.FromMilliseconds(300),
                        "续录只累计新有效样本");

                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => !recording.IsRecording
                            && recording.CurrentState.Phase == WindowsRecordingPhase.Completed
                            && recordButton.Content?.ToString() == "● 开始录音"
                            && statusText.Text.Contains("已保存", StringComparison.Ordinal),
                        "停止按钮应保存并回到空闲状态");

                    Assert.Equal(TimeSpan.FromMilliseconds(300), recording.CurrentState.Elapsed);
                    Assert.Equal(Visibility.Collapsed, pauseButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);

                    var saved = await store.LoadAsync(note.NoteId);
                    Assert.Equal(2, saved.Materials.Count);
                    Assert.All(
                        saved.Materials,
                        material => Assert.Equal(recordingId, material.RecordingId));
                    Assert.Equal(
                        [1, 2],
                        saved.Materials.Select(material => material.RecordingSegment));

                    var readBackBytes = 0L;
                    var readBackDuration = TimeSpan.Zero;
                    foreach (var material in saved.Materials)
                    {
                        var file = await store.ResolveMaterialFileAsync(
                            note.NoteId,
                            material.MaterialId);
                        var bytes = await File.ReadAllBytesAsync(file.AbsolutePath);
                        var dataBytes = BitConverter.ToInt32(bytes, 40);
                        Assert.Equal(44 + dataBytes, bytes.Length);
                        readBackBytes += dataBytes;
                        readBackDuration += TimeSpan.FromTicks(
                            dataBytes * TimeSpan.TicksPerSecond / (16_000 * 2));
                    }

                    Assert.Equal(9_600, readBackBytes);
                    Assert.Equal(TimeSpan.FromMilliseconds(300), readBackDuration);
                    Assert.Empty(Directory.EnumerateFiles(
                        Path.Combine(_root, "recordings"),
                        "*.wav"));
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
            appServices.SetValue(null, previous);
        }
    }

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

    private sealed class WindowCaptureFactory : IAudioCaptureBackendFactory
    {
        public WindowCapture Last { get; private set; } = null!;

        public int CreatedCount { get; private set; }

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            CreatedCount++;
            Last = new WindowCapture();
            return Last;
        }
    }

    private static async Task WaitForWindowAsync(
        Window window,
        Func<bool> condition,
        string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.Background);
            await Task.Delay(20);
        }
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

    private sealed class WindowCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable;

        public int StopCount { get; private set; }

        public void Start()
        {
        }

        public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);

        public void Stop()
        {
            StopCount++;
        }

        public void Dispose()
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
}
