using System.IO;
using Pim.Client.App;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.App.Tests;

public sealed class WindowsRecordingServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-recording-service-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task MissingInputDeviceFailsClearlyWithoutStayingActive()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("空设备");
        var service = new WindowsRecordingService(
            store,
            new FakeCaptureFactory(() => new ThrowingCapture()),
            Path.Combine(_root, "recordings"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.StartAsync(note.NoteId));

        Assert.Contains("未检测到录音输入设备", exception.Message);
        Assert.False(service.IsRecording);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "recordings")));
    }

    [Fact]
    public async Task SyntheticCapturePersistsOriginalPcmAsNoteMaterial()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("合成录音");
        var capture = new SyntheticCapture();
        var service = new WindowsRecordingService(
            store,
            new FakeCaptureFactory(() => capture),
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);
        Assert.True(service.IsRecording);
        capture.Emit([0, 0, 0, 32, 0, 128, 0, 0]);
        var versionBeforeStop = note.CurrentVersionId;

        var result = await service.StopAsync();

        Assert.NotNull(result);
        Assert.Equal(note.NoteId, result.NoteId);
        Assert.Equal(8, result.Wave.DataBytes);
        Assert.True(result.Wave.PeakLevel > 0.49);
        var material = Assert.Single(result.Note.Materials);
        Assert.Equal(LocalNoteMaterialKind.Recording, material.Kind);
        Assert.Equal("audio/wav", material.MediaType);
        Assert.NotNull(material.RecordingId);
        Assert.Equal(1, material.RecordingSegment);
        Assert.Equal(1, material.RecordingChunkIndex);
        Assert.Equal(52, material.Length);
        Assert.False(service.IsRecording);
        Assert.False(File.Exists(result.SourcePath));
        Assert.Equal(versionBeforeStop, result.Note.CurrentVersionId);
        Assert.Equal(
            [versionBeforeStop],
            (await store.ListVersionsAsync(note.NoteId)).Select(version => version.VersionId));
    }

    [Fact]
    public async Task NotificationAndStateHoldNoSessionIdsOrPaths()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("隐私");
        var service = new WindowsRecordingService(
            store,
            new FakeCaptureFactory(() => new SyntheticCapture()),
            Path.Combine(_root, "recordings"));
        var states = new List<WindowsRecordingState>();
        service.StateChanged += (_, state) => states.Add(state);

        await service.StartAsync(note.NoteId);
        Assert.True(service.Suspend());
        service.Resume();
        await service.StopAsync();

        var text = string.Join("\n", states.Select(state =>
            $"{state.NoteId}|{state.RecordingId}|{state.SegmentNumber}|{state.Error}"));
        Assert.DoesNotContain(_root, text, StringComparison.Ordinal);
        Assert.DoesNotContain(".wav", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuspendAndResumeAppendInternalSegmentWithinSameRecordingSession()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("睡眠恢复");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        var states = new List<WindowsRecordingState>();
        service.StateChanged += (_, state) => states.Add(state);

        await service.StartAsync(note.NoteId);
        var recordingId = service.CurrentState.RecordingId;
        Assert.NotNull(recordingId);
        Assert.Equal(WindowsRecordingPhase.Recording, service.CurrentState.Phase);
        Assert.Equal(1, service.CurrentState.SegmentNumber);
        var first = captures.Last;
        first.Emit([0, 0, 0, 32]);

        Assert.True(service.Suspend());
        Assert.True(service.IsRecording);
        Assert.Equal(note.NoteId, service.CurrentNoteId);
        Assert.Equal(WindowsRecordingPhase.Suspended, service.CurrentState.Phase);
        Assert.Equal(recordingId, service.CurrentState.RecordingId);
        var frozenElapsed = service.CurrentState.Elapsed;

        await Task.Delay(200);

        Assert.Equal(frozenElapsed, service.CurrentState.Elapsed);

        service.Resume();

        Assert.Equal(2, captures.CreatedCount);
        Assert.Equal(WindowsRecordingPhase.Resumed, service.CurrentState.Phase);
        Assert.Equal(recordingId, service.CurrentState.RecordingId);
        Assert.Equal(1, service.CurrentState.SegmentNumber);
        Assert.Single(states, state => state.Notice?.Contains(
            "已自动续接",
            StringComparison.Ordinal) == true);
        var resumed = captures.Last;
        resumed.Emit([0, 0, 0, 64, 0, 128, 0, 0]);
        var result = await service.StopAsync();

        Assert.NotNull(result);
        Assert.Equal(recordingId, result.RecordingId);
        Assert.Equal(12, result.Wave.DataBytes);
        Assert.Equal(2, result.Note.Materials.Count);
        Assert.All(result.Note.Materials, material => Assert.Equal(recordingId, material.RecordingId));
        Assert.Equal(
            [LocalNoteMaterialKind.Recording, LocalNoteMaterialKind.RecordingSegment],
            result.Note.Materials.Select(material => material.Kind));
        Assert.Equal([1, 2], result.Note.Materials.Select(material => material.RecordingSegment));
        Assert.Equal(1, service.CurrentState.SegmentNumber);
        Assert.Equal(WindowsRecordingPhase.Completed, service.CurrentState.Phase);
        Assert.False(service.IsRecording);
    }

    [Fact]
    public async Task ResumeFailureEntersInterruptedStateAndAllowsManualContinuation()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("恢复失败");
        var captures = new SyntheticCaptureFactory(failAfter: 1, failOnlyOnce: true);
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        var states = new List<WindowsRecordingState>();
        service.StateChanged += (_, state) => states.Add(state);

        await service.StartAsync(note.NoteId);
        var recordingId = service.CurrentState.RecordingId;
        captures.Last.Emit([0, 0, 0, 32]);
        Assert.True(service.Suspend());

        service.Resume();

        Assert.True(service.IsRecording);
        Assert.Equal(WindowsRecordingPhase.Interrupted, service.CurrentState.Phase);
        Assert.Equal(recordingId, service.CurrentState.RecordingId);
        Assert.Equal(1, service.CurrentState.SegmentNumber);
        Assert.False(service.Pause());
        Assert.Single(states, state => state.Notice?.Contains(
            "已中断",
            StringComparison.Ordinal) == true);

        Assert.True(service.TryContinue());
        Assert.Equal(WindowsRecordingPhase.Recording, service.CurrentState.Phase);
        Assert.Equal(recordingId, service.CurrentState.RecordingId);
        captures.Last.Emit([0, 0, 0, 64]);
        var result = await service.StopAsync();

        Assert.NotNull(result);
        Assert.Equal(recordingId, result.RecordingId);
        Assert.Equal(8, result.Wave.DataBytes);
        Assert.Equal(2, result.Note.Materials.Count);
        Assert.All(result.Note.Materials, material => Assert.Equal(recordingId, material.RecordingId));
        Assert.Equal([1, 2], result.Note.Materials.Select(material => material.RecordingSegment));
    }

    [Fact]
    public async Task PauseAndContinueAppendInternalSegmentWithinSameRecordingSession()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("手动暂停");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);
        var recordingId = service.CurrentState.RecordingId;
        captures.Last.Emit([0, 0, 0, 32]);
        Assert.True(service.Pause());
        Assert.Equal(WindowsRecordingPhase.Suspended, service.CurrentState.Phase);
        var frozenElapsed = service.CurrentState.Elapsed;

        await Task.Delay(200);

        Assert.Equal(frozenElapsed, service.CurrentState.Elapsed);
        Assert.True(service.TryContinue());
        Assert.Equal(WindowsRecordingPhase.Recording, service.CurrentState.Phase);
        Assert.Equal(recordingId, service.CurrentState.RecordingId);
        captures.Last.Emit([0, 0, 0, 64]);
        var result = await service.StopAsync();

        Assert.NotNull(result);
        Assert.Equal(recordingId, result.RecordingId);
        Assert.Equal(12, result.Wave.DataBytes);
        Assert.Equal(2, result.Note.Materials.Count);
        Assert.Equal([1, 2], result.Note.Materials.Select(material => material.RecordingSegment));
        Assert.Equal(1, service.CurrentState.SegmentNumber);
    }

    [Fact]
    public async Task InterruptionNoticeIsPublishedOnlyOnceAcrossFailedContinueAttempts()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("中断提示只出现一次");
        var captures = new SyntheticCaptureFactory(failAfter: 1);
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        var states = new List<WindowsRecordingState>();
        service.StateChanged += (_, state) => states.Add(state);

        await service.StartAsync(note.NoteId);
        captures.Last.Emit([0, 0, 0, 32]);
        Assert.True(service.Suspend());
        service.Resume();

        Assert.False(service.TryContinue());
        Assert.False(service.TryContinue());

        Assert.Equal(WindowsRecordingPhase.Interrupted, service.CurrentState.Phase);
        Assert.True(service.IsRecording);
        Assert.False(service.Pause());
        Assert.Single(
            states,
            state => state.Notice?.Contains("已中断", StringComparison.Ordinal) == true);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task InterruptedSessionWithoutPreSleepAudioCanContinueManually()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("首段无音频后恢复失败");
        var captures = new SyntheticCaptureFactory(failAfter: 1, failOnlyOnce: true);
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);
        var recordingId = service.CurrentState.RecordingId;
        Assert.True(service.Suspend());
        service.Resume();

        Assert.Equal(WindowsRecordingPhase.Interrupted, service.CurrentState.Phase);
        Assert.True(service.IsRecording);
        Assert.True(service.TryContinue());
        captures.Last.Emit([0, 0, 0, 32]);
        var result = await service.StopAsync();

        Assert.NotNull(result);
        Assert.Equal(recordingId, result.RecordingId);
        var material = Assert.Single(result.Note.Materials);
        Assert.Equal(LocalNoteMaterialKind.Recording, material.Kind);
        Assert.Equal(2, material.RecordingSegment);
        Assert.Equal(1, service.CurrentState.SegmentNumber);
    }

    [Fact]
    public async Task StoppingTwoRecordingSessionsDoesNotCreateAPartialWholeNoteVersion()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("整篇结束后统一提交");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        var initialVersionId = note.CurrentVersionId;

        await service.StartAsync(note.NoteId);
        captures.Last.Emit([0, 0, 0, 32]);
        var first = await service.StopAsync();
        Assert.NotNull(first);
        Assert.Equal(initialVersionId, first.Note.CurrentVersionId);

        await service.StartAsync(note.NoteId);
        captures.Last.Emit([0, 0, 0, 64]);
        var second = await service.StopAsync();
        Assert.NotNull(second);
        Assert.Equal(initialVersionId, second.Note.CurrentVersionId);
        Assert.Equal(2, second.Note.Materials.Count);
        Assert.Equal(
            2,
            second.Note.Materials
                .Select(material => material.RecordingId)
                .Distinct()
                .Count());
        Assert.Equal(2, service.CurrentState.SegmentNumber);

        var versionsBeforeFinalize = await store.ListVersionsAsync(note.NoteId);
        Assert.Single(versionsBeforeFinalize);

        var finished = await store.FinalizeAsync(
            note.NoteId,
            second.Note.Title,
            second.Note.Markdown);
        var finishedVersion = await store.LoadVersionAsync(note.NoteId, finished.CurrentVersionId);

        Assert.Equal(LocalNoteCheckpointReason.Finished, finishedVersion.Reason);
        Assert.Equal(2, finishedVersion.MaterialIds.Count);
        Assert.NotEqual(initialVersionId, finished.CurrentVersionId);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task FinishThenRecordAgainKeepsOldSegmentAndAddsNewSegmentToSameNote()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("补录");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);
        captures.Last.Emit([0, 0, 0, 32]);
        var first = await service.StopAsync();
        Assert.NotNull(first);
        var firstMaterialId = Assert.Single(first.Note.Materials).MaterialId;
        var finished = await store.FinalizeAsync(note.NoteId, first.Note.Title, first.Note.Markdown);

        await service.StartAsync(note.NoteId);
        Assert.Equal(2, service.CurrentState.SegmentNumber);
        captures.Last.Emit([0, 0, 0, 64]);
        var second = await service.StopAsync();

        Assert.NotNull(second);
        Assert.Equal(2, second.Note.Materials.Count);
        Assert.Contains(second.Note.Materials, material => material.MaterialId == firstMaterialId);
        var finishedAgain = await store.FinalizeAsync(note.NoteId, second.Note.Title, second.Note.Markdown);
        var version = await store.LoadVersionAsync(note.NoteId, finishedAgain.CurrentVersionId);
        Assert.Equal(LocalNoteCheckpointReason.Finished, version.Reason);
        Assert.Equal(
            second.Note.Materials.Select(material => material.MaterialId),
            version.MaterialIds);
        Assert.NotEqual(finished.CurrentVersionId, finishedAgain.CurrentVersionId);
    }

    [Fact]
    public async Task LateCallbackFromFinishedCaptureCannotWriteToNewRecording()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("迟到回调");
        var capture = new SyntheticCapture();
        var service = new WindowsRecordingService(
            store,
            new FakeCaptureFactory(() => capture),
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);
        capture.Emit([0, 0, 0, 32]);
        var first = await service.StopAsync();
        Assert.NotNull(first);
        Assert.Equal(4, first.Wave.DataBytes);

        await service.StartAsync(note.NoteId);
        capture.Emit([0, 0, 0, 64]);
        var second = await service.StopAsync();

        Assert.NotNull(second);
        Assert.Equal(4, second.Wave.DataBytes);
        Assert.Equal(2, second.Note.Materials.Count);
    }

    [Fact]
    public async Task SegmentNumberCountsUserVisibleSegmentsNotChunkedAudio()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("分片录音");
        var recordingId = Guid.NewGuid();
        await store.AddMaterialsAsync(
            note.NoteId,
            [
                new LocalNoteMaterialInput(
                    new MemoryStream([0, 0, 0, 0]),
                    "录音 1-1.wav",
                    LocalNoteMaterialKind.RecordingSegment,
                    "audio/wav",
                    RecordingId: recordingId,
                    RecordingSegment: 1,
                    RecordingChunkIndex: 1),
                new LocalNoteMaterialInput(
                    new MemoryStream([0, 0, 0, 0]),
                    "录音 1-2.wav",
                    LocalNoteMaterialKind.RecordingSegment,
                    "audio/wav",
                    RecordingId: recordingId,
                    RecordingSegment: 1,
                    RecordingChunkIndex: 2),
            ]);
        var service = new WindowsRecordingService(
            store,
            new FakeCaptureFactory(() => new SyntheticCapture()),
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);

        Assert.Equal(2, service.CurrentState.SegmentNumber);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task StopSavesToStartBoundNoteEvenWhenAnotherNoteIsActive()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var first = await store.CreateAsync("第一页");
        var second = await store.CreateAsync("第二页");
        var capture = new SyntheticCapture();
        var service = new WindowsRecordingService(
            store,
            new FakeCaptureFactory(() => capture),
            Path.Combine(_root, "recordings"));

        await service.StartAsync(first.NoteId);
        capture.Emit([0, 0, 0, 32]);
        var result = await service.StopAsync();

        Assert.NotNull(result);
        Assert.True(result.IsBoundToAnotherNote(second.NoteId));
        Assert.Contains(result.Note.Materials, material => material.Kind == LocalNoteMaterialKind.Recording);
        Assert.All(
            (await store.LoadAsync(second.NoteId)).Materials,
            material => Assert.NotEqual(LocalNoteMaterialKind.Recording, material.Kind));
    }

    [Fact]
    public async Task StopWithoutResumeKeepsSuspendedAudioInTheSameRecordingSession()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("睡眠后直接停止");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);
        var recordingId = service.CurrentState.RecordingId;
        captures.Last.Emit([0, 0, 0, 32]);
        Assert.True(service.Suspend());

        var result = await service.StopAsync();

        Assert.NotNull(result);
        Assert.Equal(recordingId, result.RecordingId);
        Assert.Equal(4, result.Wave.DataBytes);
        var material = Assert.Single(result.Note.Materials);
        Assert.Equal(recordingId, material.RecordingId);
        Assert.Equal(1, material.RecordingSegment);
        Assert.Equal(1, service.CurrentState.SegmentNumber);
        Assert.Equal(WindowsRecordingPhase.Completed, service.CurrentState.Phase);
    }

    [Fact]
    public async Task InternalContinuationDoesNotCreateAnotherUserVisibleRecordingNumber()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("内部续段编号");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);
        var firstRecordingId = service.CurrentState.RecordingId;
        captures.Last.Emit([0, 0, 0, 32]);
        Assert.True(service.Suspend());
        service.Resume();
        captures.Last.Emit([0, 0, 0, 64]);
        var first = await service.StopAsync();
        Assert.NotNull(first);
        await store.FinalizeAsync(note.NoteId, first.Note.Title, first.Note.Markdown);

        await service.StartAsync(note.NoteId);
        var secondRecordingId = service.CurrentState.RecordingId;
        captures.Last.Emit([0, 0, 0, 96]);
        var second = await service.StopAsync();

        Assert.NotNull(second);
        Assert.NotEqual(firstRecordingId, secondRecordingId);
        Assert.Equal(2, service.CurrentState.SegmentNumber);
        Assert.Equal(
            [1, 2],
            second.Note.Materials
                .Select(material => material.RecordingId)
                .Distinct()
                .Select(id => id == firstRecordingId ? 1 : 2)
                .Order());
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

    private sealed class FakeCaptureFactory(Func<IAudioCaptureBackend> create)
        : IAudioCaptureBackendFactory
    {
        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample) => create();
    }

    private sealed class SyntheticCaptureFactory(int? failAfter = null, bool failOnlyOnce = false)
        : IAudioCaptureBackendFactory
    {
        public int CreatedCount { get; private set; }

        public SyntheticCapture Last { get; private set; } = null!;

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            CreatedCount++;
            if (failAfter is { } threshold
                && CreatedCount > threshold
                && (!failOnlyOnce || CreatedCount == threshold + 1))
            {
                throw new InvalidOperationException("唤醒后没有可用的录音设备。");
            }

            Last = new SyntheticCapture();
            return Last;
        }
    }

    private sealed class ThrowingCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable
        {
            add { }
            remove { }
        }

        public void Start() => throw new InvalidOperationException(
            "未检测到录音输入设备。请连接麦克风并检查 Windows 隐私权限。");

        public void Stop()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class SyntheticCapture : IAudioCaptureBackend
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
}
