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

    [Fact]
    public async Task OtherRecordingSaveKeepsRecoveredRecordingContinuableFromWindow()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("同篇另一条录音保存后继续原录音");
        var recordingId = Guid.NewGuid();
        var recordings = Path.Combine(_root, "recordings");
        var recoveredWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "coexisting-recovery.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(200));
        RecordingRecoveryTestArtifacts.WriteManifest(
            recoveredWave,
            note.NoteId,
            recordingId);
        var recoveryCaptures = new WindowCaptureFactory();
        Guid? otherRecordingId;
        await using (var recovery = new WindowsRecordingService(
            store,
            recoveryCaptures,
            recordings))
        {
            Assert.Equal(
                1,
                (await recovery.RecoverInterruptedRecordingsAsync()).RecoveredCount);
            await recovery.StartAsync(note.NoteId);
            otherRecordingId = recovery.CurrentState.RecordingId;
            recoveryCaptures.Last!.Emit(
                RecordingRecoveryTestArtifacts.PcmSamples(300));
            var savedOther = await recovery.StopAsync();
            Assert.NotNull(savedOther);
            Assert.NotNull(otherRecordingId);
            Assert.NotEqual(recordingId, otherRecordingId.Value);
        }

        var readStore = new LocalNoteStore(store.Root);
        var readBack = await readStore.LoadAsync(note.NoteId);
        Assert.Equal(2, readBack.Materials.Count(IsRecordingMaterial));
        Assert.Equal(
            recordingId,
            Assert.IsType<LocalNoteInterruptedRecording>(
                readBack.InterruptedRecording).RecordingId);
        Assert.Contains(
            readBack.Materials,
            material => material.RecordingId == recordingId);
        Assert.Contains(
            readBack.Materials,
            material => material.RecordingId == otherRecordingId);

        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(readStore, captures, recordings);
        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            readStore,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(readStore)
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
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    var recordButton = Assert.IsType<Button>(
                        window.FindName("RecordButton"));
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);

                    continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Recording,
                        "保存同篇另一条录音后，仍应通过窗口继续原录音");
                    Assert.Equal(recordingId, recording.CurrentState.RecordingId);
                    Assert.Equal(1, recording.CurrentState.SegmentNumber);
                    Assert.Contains("录音 1", statusText.Text, StringComparison.Ordinal);

                    captures.Last!.Emit(
                        RecordingRecoveryTestArtifacts.PcmSamples(100));
                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => !recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Completed,
                        "继续后的停止按钮应保存原录音的新内部段");

                    var saved = await readStore.LoadAsync(note.NoteId);
                    var originalMaterials = saved.Materials
                        .Where(material => material.RecordingId == recordingId)
                        .OrderBy(material => material.RecordingSegment)
                        .ToArray();
                    Assert.Equal(
                        [1, 2],
                        originalMaterials.Select(
                            material => material.RecordingSegment.GetValueOrDefault()));
                    Assert.Null(saved.InterruptedRecording);
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task UnrecoveredOriginalArtifactsShowPendingRecoveryInsteadOfRecoveredAudio()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("损坏录音尚未恢复");
        var recordings = Path.Combine(_root, "recordings");
        var corruptWave = RecordingRecoveryTestArtifacts.WriteCorruptWave(
            recordings,
            "unrecovered-corrupt.wav");
        RecordingRecoveryTestArtifacts.WriteManifest(
            corruptWave,
            note.NoteId,
            Guid.NewGuid());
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
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    Assert.Empty((await store.LoadAsync(note.NoteId)).Materials);
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);
                    Assert.Contains("尚未恢复", statusText.Text, StringComparison.Ordinal);
                    Assert.Contains("保留原件", statusText.Text, StringComparison.Ordinal);
                    Assert.DoesNotContain(
                        "已恢复本机材料",
                        statusText.Text,
                        StringComparison.Ordinal);
                }
                finally
                {
                    CloseWindow(window);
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

    private static bool IsRecordingMaterial(LocalNoteMaterial material)
        => material.Kind is LocalNoteMaterialKind.Recording
            or LocalNoteMaterialKind.RecordingSegment;

    private static void CloseWindow(NativeNotesWindow window)
    {
        typeof(NativeNotesWindow)
            .GetField(
                "_allowClose",
                BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, true);
        window.Close();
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
