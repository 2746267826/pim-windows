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
using ListBox = System.Windows.Controls.ListBox;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNotesRecordingWindowTests(WpfApplicationFixture wpf) : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-notes-recording-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RecordingRowShowsTheCumulativeTimeAndFreezesItWhilePaused()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("两次已完成录音");
        var other = await store.CreateAsync("未录音");
        using var first = new MemoryStream([0, 0]);
        using var second = new MemoryStream([0, 1]);
        note = await store.AddMaterialsAsync(note.NoteId,
        [
            new(first, "45 分钟.wav", LocalNoteMaterialKind.Recording, "audio/wav",
                DurationMilliseconds: 45 * 60 * 1000, RecordingId: Guid.NewGuid()),
            new(second, "20 分钟.wav", LocalNoteMaterialKind.Recording, "audio/wav",
                DurationMilliseconds: 20 * 60 * 1000, RecordingId: Guid.NewGuid()),
        ]);
        var capture = new WindowCaptureFactory();
        await using var recording = new WindowsRecordingService(store, capture, Path.Combine(_root, "recordings"));
        var api = new ApiClient(() => new ThrowingHandler());
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(new CloudNoteMaterialService(api, store, () => null))
            .AddSingleton(api)
            .BuildServiceProvider();
        var appServices = typeof(App).GetProperty(nameof(App.Services), BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow { Width = 1280 };
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var row = Assert.Single(list.Items.OfType<NativeNoteListRow>(), item => item.Note.NoteId == note.NoteId);
                    var otherRow = Assert.Single(list.Items.OfType<NativeNoteListRow>(), item => item.Note.NoteId == other.NoteId);
                    Assert.Equal("累计录音 1:05:00 · 2 段", row.RecordingText);
                    Assert.Equal("无录音", otherRow.RecordingText);
                    var created = row.CreatedText;
                    var edited = row.UpdatedText;
                    await window.ToggleRecordingAsync();
                    capture.Last.Emit([0, 0, 0, 32]);
                    Assert.Contains("录音中", row.RecordingText, StringComparison.Ordinal);

                    var pause = Assert.IsType<Button>(window.FindName("PauseRecordingButton"));
                    Assert.Equal(Visibility.Visible, pause.Visibility);
                    pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var paused = recording.CurrentState;
                    var pausedText = row.RecordingText;
                    Assert.Equal(WindowsRecordingPhase.Suspended, paused.Phase);
                    await Task.Delay(1100);
                    Assert.Equal(paused.Elapsed, recording.CurrentState.Elapsed);
                    Assert.Equal(pausedText, row.RecordingText);
                    var resume = Assert.IsType<Button>(window.FindName("ContinueRecordingButton"));
                    Assert.Equal(Visibility.Visible, resume.Visibility);
                    resume.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(1100);
                    Assert.Equal(paused.RecordingId, recording.CurrentState.RecordingId);
                    Assert.True(recording.CurrentState.Elapsed > paused.Elapsed);
                    Assert.Contains("录音中", row.RecordingText, StringComparison.Ordinal);
                    Assert.Equal(created, row.CreatedText);
                    Assert.Equal(edited, row.UpdatedText);
                    Assert.Equal(note.UpdatedAt, (await store.LoadAsync(note.NoteId)).UpdatedAt);
                    Assert.Equal("无录音", otherRow.RecordingText);
                    Assert.Contains("已暂停", pausedText, StringComparison.Ordinal);
                    IsolatedApiEnvironment.Trace($"[RECORDING-ROW] note={note.NoteId:D} "
                        + $"saved=45m+20m paused={pausedText} resumed={row.RecordingText} "
                        + $"creation={created} edit={edited} other={otherRow.RecordingText}");
                }
                finally
                {
                    typeof(NativeNotesWindow).GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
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
        var api = new ApiClient(() => new ThrowingHandler());
        var cloud = new CloudNoteMaterialService(
            api,
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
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
        var api = new ApiClient(() => new ThrowingHandler());
        var cloud = new CloudNoteMaterialService(
            api,
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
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

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            Last = new WindowCapture();
            return Last;
        }
    }

    private sealed class WindowCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable;

        public void Start()
        {
        }

        public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);

        public void Stop()
        {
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
