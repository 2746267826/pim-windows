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
using TextBlock = System.Windows.Controls.TextBlock;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNotesRecoveryWindowTests(WpfApplicationFixture wpf) : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-notes-recovery-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RecoveredNoteShowsListMarkerAndContinuesSameRecordingFromWindow()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("重启后的窗口继续");
        var recordingId = Guid.NewGuid();
        var recordings = Path.Combine(_root, "recordings");
        var wavPath = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "window-recovery.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(3_200));
        RecordingRecoveryTestArtifacts.WriteManifest(
            wavPath,
            note.NoteId,
            recordingId);
        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(store, captures, recordings);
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
                    var notesList = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var summary = Assert.IsType<LocalNoteSummary>(notesList.Items[0]);
                    Assert.Contains(
                        "录音已中断",
                        summary.ListDisplayTitle,
                        StringComparison.Ordinal);
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    var recordButton = Assert.IsType<Button>(
                        window.FindName("RecordButton"));
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);
                    Assert.Contains("已中断", statusText.Text, StringComparison.Ordinal);

                    continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Recording,
                        "重启恢复后的继续按钮应重新打开采集");
                    Assert.Equal(recordingId, recording.CurrentState.RecordingId);
                    Assert.Equal(1, recording.CurrentState.SegmentNumber);
                    Assert.NotNull(captures.Last);

                    captures.Last!.Emit(
                        RecordingRecoveryTestArtifacts.PcmSamples(1_600));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Elapsed
                            == TimeSpan.FromMilliseconds(300),
                        "恢复材料与新样本应按 PCM 样本累计时长");

                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => !recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Completed
                            && statusText.Text.Contains(
                                "已保存",
                                StringComparison.Ordinal),
                        "停止按钮应把续录追加到原录音并清除中断状态");

                    var saved = await store.LoadAsync(note.NoteId);
                    Assert.Null(saved.InterruptedRecording);
                    Assert.Equal(2, saved.Materials.Count);
                    Assert.All(
                        saved.Materials,
                        material => Assert.Equal(recordingId, material.RecordingId));
                    Assert.Equal(
                        [1, 2],
                        saved.Materials.Select(material => material.RecordingSegment));
                    Assert.Equal(
                        9_600L,
                        saved.Materials.Sum(material => material.Length - 44));
                    var refreshed = Assert.Single(await store.ListAsync());
                    Assert.DoesNotContain(
                        "录音已中断",
                        refreshed.ListDisplayTitle,
                        StringComparison.Ordinal);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);
                    Assert.Equal("● 开始录音", recordButton.Content?.ToString());
                }
                finally
                {
                    typeof(NativeNotesWindow)
                        .GetField(
                            "_allowClose",
                            BindingFlags.Instance | BindingFlags.NonPublic)!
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

    private sealed class WindowCaptureFactory : IAudioCaptureBackendFactory
    {
        public WindowCapture? Last { get; private set; }

        public IAudioCaptureBackend Create(
            int sampleRate,
            short channels,
            short bitsPerSample)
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

        public void Stop()
        {
        }

        public void Dispose()
        {
        }

        public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("本用例不访问网络。");
    }
}
