using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Xunit.Abstractions;
using Button = System.Windows.Controls.Button;
using Forms = System.Windows.Forms;
using Panel = System.Windows.Controls.Panel;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Pim.Client.App.Tests;

public sealed class WindowsRecordingServiceTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-recording-service-tests-" + Guid.NewGuid().ToString("N"));

    public WindowsRecordingServiceTests(ITestOutputHelper output)
    {
        _output = output;
    }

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
    public async Task MicrophonePreflightRefusalDoesNotCreateCaptureOrRecordingArtifacts()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("麦克风预检");
        var captures = new PreflightCaptureFactory(
            WindowsMicrophonePreflightResult.Failure("麦克风隐私设置未允许访问。"));
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(store, captures, recordingsRoot);

        try
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.StartAsync(note.NoteId));

            Assert.Contains("麦克风隐私设置", exception.Message, StringComparison.Ordinal);
            Assert.False(service.IsRecording);
            Assert.True(service.CurrentState.NeedsMicrophonePrivacySettings);
            Assert.Equal(0, captures.CreatedCount);
            Assert.False(Directory.Exists(recordingsRoot));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task MicrophonePreflightRefusalBlocksManualContinuationAndPreservesRecording()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("继续录音时检查麦克风");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        var microphoneReady = true;
        var states = new List<WindowsRecordingState>();
        service.StateChanged += (_, state) => states.Add(state);
        service.MicrophonePreflight = () => microphoneReady
            ? WindowsMicrophonePreflightResult.Ready
            : WindowsMicrophonePreflightResult.Failure("麦克风隐私设置未允许访问。");

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            captures.Last.Emit([0, 0, 0, 32]);
            Assert.True(service.Pause());
            var recordedFiles = Directory.EnumerateFiles(
                Path.Combine(_root, "recordings"),
                "*.wav").ToArray();
            Assert.NotEmpty(recordedFiles);

            microphoneReady = false;
            Assert.False(service.TryContinue());

            var blocked = service.CurrentState;
            Assert.Equal(WindowsRecordingPhase.Interrupted, blocked.Phase);
            Assert.Equal(recordingId, blocked.RecordingId);
            Assert.True(blocked.NeedsMicrophonePrivacySettings);
            Assert.Contains(
                states,
                state => state.Notice?.Contains(
                    "麦克风隐私设置",
                    StringComparison.Ordinal) == true);
            Assert.Equal(1, captures.CreatedCount);
            Assert.Equal(recordedFiles, Directory.EnumerateFiles(
                Path.Combine(_root, "recordings"),
                "*.wav").ToArray());

            microphoneReady = true;
            Assert.True(service.TryContinue());
            Assert.False(service.CurrentState.NeedsMicrophonePrivacySettings);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            Assert.Equal(2, captures.CreatedCount);
            Assert.NotNull(await service.StopAsync());
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task MicrophonePreflightRefusalBlocksAutomaticWakeContinuationUntilManualRetry()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("唤醒后检查麦克风");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        var microphoneReady = true;
        var states = new List<WindowsRecordingState>();
        service.StateChanged += (_, state) => states.Add(state);
        service.MicrophonePreflight = () => microphoneReady
            ? WindowsMicrophonePreflightResult.Ready
            : WindowsMicrophonePreflightResult.Failure("麦克风隐私设置未允许访问。");

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            captures.Last.Emit([0, 0, 0, 32]);
            Assert.True(service.Suspend());

            microphoneReady = false;
            service.Resume();

            var blocked = service.CurrentState;
            Assert.Equal(WindowsRecordingPhase.Interrupted, blocked.Phase);
            Assert.Equal(recordingId, blocked.RecordingId);
            Assert.True(blocked.NeedsMicrophonePrivacySettings);
            Assert.Contains(
                states,
                state => state.Notice?.Contains(
                    "麦克风隐私设置",
                    StringComparison.Ordinal) == true);
            Assert.Equal(1, captures.CreatedCount);

            microphoneReady = true;
            Assert.True(service.TryContinue());
            Assert.False(service.CurrentState.NeedsMicrophonePrivacySettings);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            Assert.Equal(2, captures.CreatedCount);
            Assert.NotNull(await service.StopAsync());
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task RestoredContinuationPreflightRefusalKeepsInterruptedIdentityUntilExplicitRetry()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("重启恢复后继续录音");
        var recordingId = Guid.NewGuid();
        var existingAudio = new byte[] { 0, 8, 0, 16, 0, 24, 0, 32 };
        await store.AddMaterialsAsync(
            note.NoteId,
            [
                new LocalNoteMaterialInput(
                    new MemoryStream(existingAudio),
                    "录音 4-1.wav",
                    LocalNoteMaterialKind.Recording,
                    "audio/wav",
                    RecordingId: recordingId,
                    RecordingSegment: 1,
                    RecordingChunkIndex: 1,
                    RecordingSamples: existingAudio.Length / sizeof(short)),
            ]);
        await store.UpsertInterruptedRecordingAsync(
            note.NoteId,
            new LocalNoteInterruptedRecording(
                recordingId,
                RecordingNumber: 4,
                NextRecordingSegment: 2,
                InterruptedAt: DateTimeOffset.UtcNow,
                Reason: "test restored interruption"));
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(store, captures, recordingsRoot);
        var microphoneReady = false;
        var preflightChecks = 0;
        var states = new List<WindowsRecordingState>();
        service.StateChanged += (_, state) => states.Add(state);
        service.MicrophonePreflight = () =>
        {
            Interlocked.Increment(ref preflightChecks);
            return microphoneReady
                ? WindowsMicrophonePreflightResult.Ready
                : WindowsMicrophonePreflightResult.Failure(
                    "麦克风隐私设置未允许访问，返回后请再次点击继续录音。");
        };

        try
        {
            Assert.False(await service.ContinueInterruptedRecordingAsync(note.NoteId, recordingId));

            var blocked = service.CurrentState;
            Assert.True(blocked.IsRecording);
            Assert.Equal(note.NoteId, blocked.NoteId);
            Assert.Equal(recordingId, blocked.RecordingId);
            Assert.Equal(WindowsRecordingPhase.Interrupted, blocked.Phase);
            Assert.True(blocked.NeedsMicrophonePrivacySettings);
            Assert.Contains("麦克风隐私设置", blocked.Error, StringComparison.Ordinal);
            Assert.Contains(
                states,
                state => state.NeedsMicrophonePrivacySettings
                    && state.Notice?.Contains(
                        "返回后请再次点击继续录音",
                        StringComparison.Ordinal) == true);
            Assert.Equal(1, Volatile.Read(ref preflightChecks));
            Assert.Equal(0, captures.CreatedCount);
            Assert.False(Directory.Exists(recordingsRoot));

            var persisted = await store.LoadAsync(note.NoteId);
            Assert.Contains(
                persisted.EffectiveInterruptedRecordings,
                interrupted => interrupted.RecordingId == recordingId);
            var originalMaterial = Assert.Single(
                persisted.Materials,
                material => material.RecordingId == recordingId);
            var originalFile = await store.ResolveMaterialFileAsync(
                note.NoteId,
                originalMaterial.MaterialId);
            Assert.Equal(
                existingAudio,
                await File.ReadAllBytesAsync(originalFile.AbsolutePath));

            microphoneReady = true;
            Assert.True(service.TryContinue());
            Assert.Equal(2, Volatile.Read(ref preflightChecks));
            Assert.Equal(1, captures.CreatedCount);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            Assert.False(service.CurrentState.NeedsMicrophonePrivacySettings);

            captures.Last.Emit([0, 0, 0, 32]);
            var result = await service.StopAsync();
            Assert.NotNull(result);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.DoesNotContain(
                (await store.LoadAsync(note.NoteId)).EffectiveInterruptedRecordings,
                interrupted => interrupted.RecordingId == recordingId);
            var final = await store.LoadAsync(note.NoteId);
            var retainedMaterial = Assert.Single(
                final.Materials,
                material => material.MaterialId == originalMaterial.MaterialId);
            var retainedFile = await store.ResolveMaterialFileAsync(
                note.NoteId,
                retainedMaterial.MaterialId);
            Assert.Equal(
                existingAudio,
                await File.ReadAllBytesAsync(retainedFile.AbsolutePath));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public void OpenMicrophonePrivacySettingsUsesSettingsUri()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var service = new WindowsRecordingService(
            store,
            new SyntheticCaptureFactory(),
            Path.Combine(_root, "recordings"));
        System.Diagnostics.ProcessStartInfo? captured = null;
        service.MicrophonePrivacyLauncher = startInfo => captured = startInfo;

        service.OpenMicrophonePrivacySettings();

        Assert.NotNull(captured);
        Assert.Equal("ms-settings:privacy-microphone", captured!.FileName);
        Assert.True(captured.UseShellExecute);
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
    public async Task SynchronousFirstPacketDuringStartIsPersisted()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("启动同步首包");
        var captures = new SynchronousStartCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        try
        {
            await service.StartAsync(note.NoteId);
            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(4, result.Wave.DataBytes);
            Assert.Single(result.Note.Materials);
            Assert.Equal(2L, result.Note.Materials[0].RecordingSamples);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task CaptureFailureAfterSuccessfulSealCanBeStoppedAndSavedImmediately()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("采集故障后直接保存");
        var capture = new CaptureFailureSource();
        var service = new WindowsRecordingService(
            store,
            new FakeCaptureFactory(() => capture),
            Path.Combine(_root, "recordings"));

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            capture.Emit(PcmSamples(4_000));
            capture.Fail(new IOException("injected nonrecoverable capture failure"));

            Assert.True(SpinWait.SpinUntil(
                () => service.CurrentState.Phase == WindowsRecordingPhase.Interrupted,
                TimeSpan.FromSeconds(10)));

            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(8_000L, result.Wave.DataBytes);
            Assert.Equal(WindowsRecordingPhase.Completed, service.CurrentState.Phase);
            var material = Assert.Single(result.Note.Materials);
            Assert.Equal(recordingId, material.RecordingId);
            Assert.Equal(4_000L, material.RecordingSamples);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task RecoverableCaptureFailureDoesNotAutoContinueWhenTrayNotificationIsUnavailable()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("通知不可见时手动续接");
        var capture = new CaptureFailureSource();
        var service = new WindowsRecordingService(
            store,
            new FakeCaptureFactory(() => capture),
            Path.Combine(_root, "recordings"));
        service.RecordingNotificationAvailability = () => false;
        var interruptionPublished = new TaskCompletionSource<WindowsRecordingState>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.StateChanged += (_, state) =>
        {
            if (state.Phase == WindowsRecordingPhase.Interrupted
                && state.Notice is not null)
            {
                interruptionPublished.TrySetResult(state);
            }
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            capture.Emit(PcmSamples(4_000));
            capture.Fail(
                new IOException("injected recoverable capture failure"),
                recoverable: true);

            var interrupted = await interruptionPublished.Task.WaitAsync(
                TimeSpan.FromSeconds(10));
            Assert.Equal(recordingId, interrupted.RecordingId);
            Assert.Equal(WindowsRecordingPhase.Interrupted, interrupted.Phase);
            Assert.Equal(1, capture.StartCount);
            Assert.Contains("手动继续", interrupted.Notice, StringComparison.Ordinal);

            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(8_000L, result.Wave.DataBytes);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task ThreeHourBoundaryStartsNextInternalSegmentWithSameRecordingIdentity()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("三小时边界续段");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        service.RecordingSegmentSampleLimit = 8;

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            captures.Last.Emit(PcmSamples(10));

            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(recordingId, result.RecordingId);
            var materials = result.Note.Materials
                .Where(material => material.Kind is LocalNoteMaterialKind.Recording
                    or LocalNoteMaterialKind.RecordingSegment)
                .OrderBy(material => material.RecordingSegment)
                .ToArray();
            Assert.Equal(2, materials.Length);
            Assert.Equal(
                [LocalNoteMaterialKind.Recording, LocalNoteMaterialKind.RecordingSegment],
                materials.Select(material => material.Kind));
            Assert.Equal([1, 2], materials.Select(
                material => material.RecordingSegment!.Value));
            Assert.Equal([8L, 2L], materials.Select(
                material => material.RecordingSamples!.Value));
            Assert.All(materials, material => Assert.Equal(recordingId, material.RecordingId));
            Assert.Equal(1, NoteRecordingMetrics.CountRecordings(materials));
            Assert.Equal(1L, NoteRecordingMetrics.GetTotalDurationMilliseconds(materials));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusRecordingRollsAtSixtySecondsWithoutAddingAUserVisibleSegment()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("六十分钟片");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);

        try
        {
            await service.StartAsync(note.NoteId);
            captures.Last.Emit(PcmSamples(60 * 16_000 + 4_000));
            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(964_000L * 2, result.Wave.DataBytes);
            Assert.Equal(TimeSpan.FromSeconds(60.25), result.Wave.Duration);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingChunkIndex)
                .ToArray();
            Assert.Equal(2, materials.Length);
            Assert.All(materials, material =>
            {
                Assert.Equal("audio/ogg", material.MediaType);
                Assert.Equal(1, material.RecordingSegment);
                Assert.True(material.DisplayName.EndsWith(".opus", StringComparison.Ordinal));
            });
            Assert.Equal(LocalNoteMaterialKind.Recording, materials[0].Kind);
            Assert.Equal(LocalNoteMaterialKind.RecordingSegment, materials[1].Kind);
            Assert.Equal([1, 2], materials.Select(
                material => material.RecordingChunkIndex!.Value));
            Assert.Equal(
                [960_000L, 4_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            Assert.Single(materials.Select(material => material.RecordingId).Distinct());
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot, "*.wav"));
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot, "*.pcm"));
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot, "*.json"));
            Assert.Equal(2, (await store.LoadAsync(note.NoteId)).Materials.Count);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusSuccessorAppendFailureResumesAtAcceptedPrefixSampleAndChunk()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("后继片追加失败后续接样本位置");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var createdWriters = new List<(int ChunkIndex, long StartSourceSample)>();
        service.RecordingWriterDecorator = writer =>
        {
            createdWriters.Add((writer.ChunkIndex, writer.StartSourceSample));
            return writer.ChunkIndex == 2
                ? new AppendFaultWriter(writer)
                : writer;
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(PcmSamples(60 * 16_000 + 4_000));

            Assert.True(SpinWait.SpinUntil(
                () => service.CurrentState.Phase == WindowsRecordingPhase.Interrupted,
                TimeSpan.FromSeconds(10)));

            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(964_000L * sizeof(short), result.Wave.DataBytes);
            Assert.Equal(
                [(1, 0L), (2, 960_000L), (3, 962_000L)],
                createdWriters);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingChunkIndex)
                .ToArray();
            Assert.Equal(3, materials.Length);
            Assert.Equal(
                [1, 2, 3],
                materials.Select(material => material.RecordingChunkIndex!.Value));
            Assert.Equal(
                [960_000L, 2_000L, 2_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            Assert.All(materials, material =>
                Assert.Equal(recordingId, material.RecordingId));

            var decodedSampleCounts = new List<int>();
            foreach (var material in materials)
            {
                var file = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                var decoded = OpusRecordingProbe.Decode(
                    await File.ReadAllBytesAsync(file.AbsolutePath));
                decodedSampleCounts.Add(decoded.Samples.Length);
            }

            Assert.Equal([960_000, 2_000, 2_000], decodedSampleCounts);
            Assert.Equal(964_000, decodedSampleCounts.Sum());
            Assert.Null(await service.StopAsync());
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusChunksKeepSampleMappingAndSha256AcrossUploadBundleAndNoteExport()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("Ogg 上传与导出");
        var recordingId = Guid.NewGuid();
        var recordingsRoot = Path.Combine(_root, "recordings");
        Directory.CreateDirectory(recordingsRoot);
        var sourceChunks = new List<(string Path, long StartSample, int Samples, string Sha256)>();
        foreach (var (chunkIndex, startSample, sampleCount) in new[]
                 { (1, 0L, 8_000), (2, 8_000L, 4_000) })
        {
            var path = Path.Combine(recordingsRoot, $"source-{chunkIndex:D6}.opus");
            using (var writer = new OpusOggWriter(
                       path,
                       note.NoteId,
                       recordingId,
                       recordingNumber: 1,
                       recordingSegment: 1,
                       chunkIndex: chunkIndex,
                       startSourceSample: startSample))
            {
                writer.Append(PcmSamples(sampleCount));
                Assert.Equal(checked((long)sampleCount * sizeof(short)), writer.Complete().DataBytes);
            }

            Assert.True(RecordingRecoveryFiles.TryReadManifest(
                path + RecordingRecoveryFiles.ManifestSuffix,
                out var recordingManifest,
                out var manifestError), manifestError);
            Assert.NotNull(recordingManifest);
            var bytes = await File.ReadAllBytesAsync(path);
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var inspection = OpusOggInspector.Inspect(bytes);
            Assert.True(inspection.HasEos);
            Assert.Equal((long)sampleCount, inspection.ValidSamples);
            Assert.Equal(startSample, recordingManifest.SourceStartSample);
            Assert.Equal((long)sampleCount, recordingManifest.SourceSamples);
            Assert.Equal(sha256, recordingManifest.Sha256);
            sourceChunks.Add((path, startSample, sampleCount, sha256));
        }

        await using var firstStream = File.OpenRead(sourceChunks[0].Path);
        await using var secondStream = File.OpenRead(sourceChunks[1].Path);
        note = await store.AddMaterialsAsync(note.NoteId,
        [
            new LocalNoteMaterialInput(
                firstStream,
                "录音-001-c000001.opus",
                LocalNoteMaterialKind.Recording,
                "audio/ogg",
                RecordingId: recordingId,
                RecordingSegment: 1,
                RecordingChunkIndex: 1,
                RecordingSamples: sourceChunks[0].Samples),
            new LocalNoteMaterialInput(
                secondStream,
                "录音-001-c000002.opus",
                LocalNoteMaterialKind.RecordingSegment,
                "audio/ogg",
                RecordingId: recordingId,
                RecordingSegment: 1,
                RecordingChunkIndex: 2,
                RecordingSamples: sourceChunks[1].Samples),
        ]);

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, note.CurrentVersionId);
        using var inputJson = JsonDocument.Parse(bundle.InputJson);
        var recording = Assert.Single(
            inputJson.RootElement.GetProperty("recordings").EnumerateArray());
        var chunks = recording.GetProperty("chunks").EnumerateArray().ToArray();
        Assert.Equal([8_000L, 4_000L], chunks.Select(chunk =>
            chunk.GetProperty("samples").GetInt64()));
        Assert.Equal([1, 1], chunks.Select(chunk => chunk.GetProperty("segment").GetInt32()));
        Assert.Equal([1, 2], chunks.Select(chunk => chunk.GetProperty("index").GetInt32()));
        Assert.All(chunks, chunk =>
        {
            Assert.Equal("opus", chunk.GetProperty("format").GetString());
            Assert.Equal("audio/ogg", chunk.GetProperty("mimeType").GetString());
        });

        var audioFiles = bundle.Files
            .Where(file => file.Kind == "AudioChunk")
            .OrderBy(file => file.ChunkIndex)
            .ToArray();
        using var serverManifest = JsonDocument.Parse(bundle.ManifestJson);
        var manifestAudioFiles = serverManifest.RootElement.GetProperty("files")
            .EnumerateArray()
            .Where(file => file.GetProperty("kind").GetString() == "AudioChunk")
            .OrderBy(file => file.GetProperty("chunkIndex").GetInt32())
            .ToArray();
        Assert.Equal(2, audioFiles.Length);
        Assert.Equal(2, manifestAudioFiles.Length);
        Assert.Equal([8_000L, 4_000L], audioFiles.Select(file => file.Samples!.Value));
        for (var index = 0; index < audioFiles.Length; index++)
        {
            var file = audioFiles[index];
            Assert.EndsWith($"s0001-c{index + 1:D6}.opus", file.Path, StringComparison.Ordinal);
            Assert.Equal(file.Path, manifestAudioFiles[index].GetProperty("path").GetString());
            Assert.Equal(file.Sha256, manifestAudioFiles[index].GetProperty("sha256").GetString());
            Assert.Equal(file.SizeBytes, manifestAudioFiles[index].GetProperty("sizeBytes").GetInt64());
            Assert.Equal(sourceChunks[index].Sha256, file.Sha256);
            Assert.Equal(new FileInfo(sourceChunks[index].Path).Length, file.SizeBytes);
            using var content = file.OpenRead();
            Assert.Equal(
                sourceChunks[index].Sha256,
                Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());
        }

        var exportPath = Path.Combine(_root, "exports", "recording.zip");
        await store.ExportAsync(note.NoteId, note.CurrentVersionId, exportPath);
        using var archive = ZipFile.OpenRead(exportPath);
        var exportedAudio = archive.Entries
            .Where(entry => entry.FullName.EndsWith(".opus", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.Equal(2, exportedAudio.Length);
        var exportedHashes = new List<string>();
        foreach (var entry in exportedAudio)
        {
            await using var content = entry.Open();
            exportedHashes.Add(
                Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());
        }

        Assert.Equal(
            sourceChunks.Select(chunk => chunk.Sha256).OrderBy(sha256 => sha256, StringComparer.Ordinal),
            exportedHashes.OrderBy(sha256 => sha256, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpusWritePageFaultRetriesSameFileWithoutSequenceGapOrDuplicateEos(
        bool failAfterFlush)
    {
        var failStage = failAfterFlush
            ? OpusPageWriteStage.AfterFlushBeforeStateCommit
            : OpusPageWriteStage.AfterWriteBeforeFlush;
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("写页故障同进程重试");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failPage = 1;
        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (eos
                && stage == failStage
                && Interlocked.Exchange(ref failPage, 0) == 1)
            {
                throw new IOException(
                    $"C12 injected Ogg page failure at {stage}.");
            }
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(PcmSamples(8_000));

            var firstFailure = await Assert.ThrowsAsync<IOException>(
                () => service.StopAsync());

            Assert.Contains("重试保存", firstFailure.Message, StringComparison.Ordinal);
            Assert.Equal(WindowsRecordingPhase.StopFailed, service.CurrentState.Phase);
            Assert.True(service.IsRecording);
            Assert.Equal(note.NoteId, service.CurrentNoteId);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            var retainedPath = Assert.Single(
                Directory.EnumerateFiles(recordingsRoot, "*.opus"));
            var retained = OpusOggInspector.Inspect(
                await ReadSharedBytesAsync(retainedPath));
            Assert.DoesNotContain(retained.Pages, page => page.Eos);

            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(16_000L, result.Wave.DataBytes);
            var material = Assert.Single(result.Note.Materials);
            var saved = await store.ResolveMaterialFileAsync(
                note.NoteId,
                material.MaterialId);
            var savedBytes = await File.ReadAllBytesAsync(saved.AbsolutePath);
            var inspection = OpusOggInspector.Inspect(savedBytes);
            var decoded = OpusRecordingProbe.Decode(savedBytes);

            Assert.Equal(
                Enumerable.Range(0, inspection.Pages.Count).ToArray(),
                inspection.Pages.Select(page => page.Sequence).ToArray());
            var eosPage = Assert.Single(inspection.Pages, page => page.Eos);
            Assert.Equal(inspection.Pages[^1].Sequence, eosPage.Sequence);
            Assert.All(inspection.Pages, page =>
                Assert.InRange(page.SourceEndSample, 0, 8_000));
            Assert.Equal(8_000L, inspection.ValidSamples);
            Assert.Equal(8_000, decoded.Samples.Length);
            Assert.Equal(8_000L, material.RecordingSamples);
            Assert.Equal(
                material.ContentSha256,
                Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
            _output.WriteLine(
                $"C12-PAGE-RETRY note={note.NoteId} recording={recordingId} "
                + $"material={material.MaterialId} stage={failStage} "
                + $"pages={inspection.Pages.Count} samples={decoded.Samples.Length} "
                + $"sha256={material.ContentSha256}");

            Assert.Null(await service.StopAsync());
            Assert.Single((await store.LoadAsync(note.NoteId)).Materials);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusOrdinaryPageFaultRetriesBufferedFrameWithoutReorderingSignals()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("普通页写入故障信号连续");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failOrdinaryPage = 1;
        var armed = 0;
        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (Volatile.Read(ref armed) == 1
                && !eos
                && stage == OpusPageWriteStage.AfterWriteBeforeFlush
                && Interlocked.Exchange(ref failOrdinaryPage, 0) == 1)
            {
                throw new IOException(
                    "C12 injected ordinary Ogg page failure.");
            }
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            Volatile.Write(ref armed, 1);

            captures.Last.Emit(SinePcmSamples(16_000, 200));
            captures.Last.Emit(
                SinePcmSamples(160, 1_000)
                    .Concat(SinePcmSamples(160, 1_000, 3_000))
                    .ToArray());
            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(16_320L * sizeof(short), result.Wave.DataBytes);
            var material = Assert.Single(result.Note.Materials);
            Assert.Equal(LocalNoteMaterialKind.Recording, material.Kind);
            Assert.Equal(recordingId, material.RecordingId);
            Assert.Equal(16_320L, material.RecordingSamples);
            Assert.Equal("audio/ogg", material.MediaType);

            var saved = await store.ResolveMaterialFileAsync(
                note.NoteId,
                material.MaterialId);
            var savedBytes = await File.ReadAllBytesAsync(saved.AbsolutePath);
            var inspection = OpusOggInspector.Inspect(savedBytes);
            var decoded = OpusRecordingProbe.Decode(savedBytes);

            Assert.Equal(
                Enumerable.Range(0, inspection.Pages.Count).ToArray(),
                inspection.Pages.Select(page => page.Sequence).ToArray());
            Assert.All(inspection.Pages, page =>
                Assert.Equal(inspection.Serial, page.Serial));
            var eosPage = Assert.Single(inspection.Pages, page => page.Eos);
            Assert.Equal(inspection.Pages[^1].Sequence, eosPage.Sequence);
            var previousEnd = 0L;
            foreach (var page in inspection.Pages)
            {
                Assert.Equal(previousEnd, page.SourceStartSample);
                Assert.InRange(page.SourceEndSample, previousEnd, 16_320);
                previousEnd = page.SourceEndSample;
            }

            Assert.True(inspection.HasEos);
            Assert.Equal(16_320L, inspection.ValidSamples);
            Assert.Equal(16_320, decoded.Samples.Length);
            var beforeCrossings = CountSignChanges(
                decoded.Samples,
                0,
                16_000);
            var afterHeadCrossings = CountSignChanges(
                decoded.Samples,
                16_000,
                216);
            var beforeRms = RootMeanSquare(decoded.Samples, 0, 16_000);
            var afterRms = RootMeanSquare(decoded.Samples, 16_000, 320);
            var afterTailRms = RootMeanSquare(
                decoded.Samples,
                16_216,
                104);
            Assert.True(
                beforeCrossings > 300,
                $"pre-fault signal had {beforeCrossings} crossings, expected the 200 Hz input.");
            Assert.True(
                afterHeadCrossings > 15,
                $"post-fault head had {afterHeadCrossings} crossings; the retry replayed the old 200 Hz frame before the new tail.");
            Assert.True(
                beforeRms > 3_000 && afterRms > 3_000,
                $"pre/post RMS was {beforeRms:F0}/{afterRms:F0}; the retry lost the audio signal.");
            Assert.True(
                afterTailRms < beforeRms * 0.5,
                $"post-fault tail RMS was {afterTailRms:F0} versus pre-fault {beforeRms:F0}; the retry replayed the old frame into the real tail.");
            Assert.Equal(
                material.ContentSha256,
                Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
            _output.WriteLine(
                $"C12-ORDINARY-PAGE-SIGNAL note={note.NoteId} recording={recordingId} "
                + $"material={material.MaterialId} pages={inspection.Pages.Count} "
                + $"samples={decoded.Samples.Length} beforeCrossings={beforeCrossings} "
                + $"afterHeadCrossings={afterHeadCrossings} beforeRms={beforeRms:F0} "
                + $"afterRms={afterRms:F0} afterTailRms={afterTailRms:F0} "
                + $"sha256={material.ContentSha256}");

            Assert.Null(await service.StopAsync());
            Assert.Single((await store.LoadAsync(note.NoteId)).Materials);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusOrdinaryPageFaultPreservesCrossCallbackPcmOrder()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("普通页故障跨回调顺序");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failOrdinaryPage = 1;
        var armed = 0;
        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (Volatile.Read(ref armed) == 1
                && !eos
                && stage == OpusPageWriteStage.AfterWriteBeforeFlush
                && Interlocked.Exchange(ref failOrdinaryPage, 0) == 1)
            {
                throw new IOException(
                    "C12 injected cross-callback ordinary Ogg page failure.");
            }
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            Volatile.Write(ref armed, 1);

            captures.Last.Emit(
                SinePcmSamples(16_000, 200)
                    .Concat(SinePcmSamples(320, 600))
                    .ToArray());
            captures.Last.Emit(SinePcmSamples(320, 1_000));
            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(16_640L * sizeof(short), result.Wave.DataBytes);
            var material = Assert.Single(result.Note.Materials);
            Assert.Equal(LocalNoteMaterialKind.Recording, material.Kind);
            Assert.Equal(recordingId, material.RecordingId);
            Assert.Equal(16_640L, material.RecordingSamples);
            Assert.Equal("audio/ogg", material.MediaType);

            var saved = await store.ResolveMaterialFileAsync(
                note.NoteId,
                material.MaterialId);
            var savedBytes = await File.ReadAllBytesAsync(saved.AbsolutePath);
            var inspection = OpusOggInspector.Inspect(savedBytes);
            var decoded = OpusRecordingProbe.Decode(savedBytes);

            Assert.Equal(
                Enumerable.Range(0, inspection.Pages.Count).ToArray(),
                inspection.Pages.Select(page => page.Sequence).ToArray());
            Assert.All(inspection.Pages, page =>
                Assert.Equal(inspection.Serial, page.Serial));
            var eosPage = Assert.Single(inspection.Pages, page => page.Eos);
            Assert.Equal(inspection.Pages[^1].Sequence, eosPage.Sequence);
            var previousEnd = 0L;
            foreach (var page in inspection.Pages)
            {
                Assert.Equal(previousEnd, page.SourceStartSample);
                Assert.InRange(page.SourceEndSample, previousEnd, 16_640);
                previousEnd = page.SourceEndSample;
            }

            Assert.True(inspection.HasEos);
            Assert.Equal(16_640L, inspection.ValidSamples);
            Assert.Equal(16_640, decoded.Samples.Length);
            var frame200 = CountSignChanges(decoded.Samples, 49 * 320, 320);
            var frame600 = CountSignChanges(decoded.Samples, 50 * 320, 320);
            var frame1000 = CountSignChanges(decoded.Samples, 51 * 320, 320);
            var frame200Rms = RootMeanSquare(decoded.Samples, 49 * 320, 320);
            var frame600Rms = RootMeanSquare(decoded.Samples, 50 * 320, 320);
            var frame1000Rms = RootMeanSquare(decoded.Samples, 51 * 320, 320);
            Assert.InRange(frame200, 4, 13);
            Assert.InRange(frame600, 16, 32);
            Assert.InRange(frame1000, 32, 50);
            Assert.True(
                frame600 < frame1000 - 6,
                $"frames 50/51 had {frame600}/{frame1000} crossings; the 600 Hz input was skipped and the 1000 Hz tail was repeated.");
            Assert.True(
                frame200Rms > 3_000
                    && frame600Rms > 3_000
                    && frame1000Rms > 3_000,
                $"frame RMS was {frame200Rms:F0}/{frame600Rms:F0}/{frame1000Rms:F0}; a received PCM segment was lost.");
            Assert.Equal(
                material.ContentSha256,
                Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
            _output.WriteLine(
                $"C12-ORDINARY-PAGE-CROSS-CALLBACK note={note.NoteId} "
                + $"recording={recordingId} material={material.MaterialId} "
                + $"pages={inspection.Pages.Count} samples={decoded.Samples.Length} "
                + $"frame200={frame200} frame600={frame600} frame1000={frame1000} "
                + $"rms={frame200Rms:F0}/{frame600Rms:F0}/{frame1000Rms:F0} "
                + $"sha256={material.ContentSha256}");

            Assert.Null(await service.StopAsync());
            Assert.Single((await store.LoadAsync(note.NoteId)).Materials);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusWinMmSizedRetriesPreserveCrossCallbackPcmOrder()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("WinMM 回调跨页重试顺序");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failuresRemaining = 2;
        var armed = 0;
        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (Volatile.Read(ref armed) == 1
                && !eos
                && stage == OpusPageWriteStage.AfterWriteBeforeFlush
                && Interlocked.Decrement(ref failuresRemaining) >= 0)
            {
                throw new IOException(
                    "C12 injected repeated WinMM-sized ordinary Ogg page failure.");
            }
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            Volatile.Write(ref armed, 1);

            captures.Last.Emit(SinePcmSamples(4_000, 200));
            captures.Last.Emit(SinePcmSamples(4_000, 400));
            captures.Last.Emit(SinePcmSamples(4_000, 600));
            captures.Last.Emit(SinePcmSamples(4_000, 800));
            captures.Last.Emit(SinePcmSamples(4_000, 1_000));
            captures.Last.Emit(SinePcmSamples(4_000, 1_200));
            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(24_000L * sizeof(short), result.Wave.DataBytes);
            var material = Assert.Single(result.Note.Materials);
            Assert.Equal(LocalNoteMaterialKind.Recording, material.Kind);
            Assert.Equal(recordingId, material.RecordingId);
            Assert.Equal(24_000L, material.RecordingSamples);
            Assert.Equal("audio/ogg", material.MediaType);

            var saved = await store.ResolveMaterialFileAsync(
                note.NoteId,
                material.MaterialId);
            var savedBytes = await File.ReadAllBytesAsync(saved.AbsolutePath);
            var inspection = OpusOggInspector.Inspect(savedBytes);
            var decoded = OpusRecordingProbe.Decode(savedBytes);

            Assert.Equal(
                Enumerable.Range(0, inspection.Pages.Count).ToArray(),
                inspection.Pages.Select(page => page.Sequence).ToArray());
            Assert.All(inspection.Pages, page =>
                Assert.Equal(inspection.Serial, page.Serial));
            var eosPage = Assert.Single(inspection.Pages, page => page.Eos);
            Assert.Equal(inspection.Pages[^1].Sequence, eosPage.Sequence);
            var previousEnd = 0L;
            foreach (var page in inspection.Pages)
            {
                Assert.Equal(previousEnd, page.SourceStartSample);
                Assert.InRange(page.SourceEndSample, previousEnd, 24_000);
                previousEnd = page.SourceEndSample;
            }

            Assert.True(inspection.HasEos);
            Assert.Equal(24_000L, inspection.ValidSamples);
            Assert.Equal(24_000, decoded.Samples.Length);
            var crossings = new int[6];
            var rms = new double[6];
            for (var index = 0; index < crossings.Length; index++)
            {
                crossings[index] = CountSignChanges(
                    decoded.Samples,
                    index * 4_000,
                    4_000);
                rms[index] = RootMeanSquare(
                    decoded.Samples,
                    index * 4_000,
                    4_000);
            }

            Assert.InRange(crossings[0], 60, 140);
            Assert.InRange(crossings[1], 150, 250);
            Assert.InRange(crossings[2], 240, 360);
            Assert.InRange(crossings[3], 330, 470);
            Assert.InRange(crossings[4], 420, 580);
            Assert.InRange(crossings[5], 520, 680);
            Assert.True(
                crossings[4] < 580,
                $"segment 5 had {crossings[4]} crossings; the retry skipped the 1000 Hz input and replayed a later segment.");
            Assert.All(rms, value => Assert.True(
                value > 3_000,
                $"segment RMS was {value:F0}; a received PCM segment was lost."));
            Assert.Equal(
                material.ContentSha256,
                Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
            _output.WriteLine(
                $"C12-WINMM-CROSS-CALLBACK note={note.NoteId} "
                + $"recording={recordingId} material={material.MaterialId} "
                + $"pages={inspection.Pages.Count} samples={decoded.Samples.Length} "
                + $"crossings={string.Join(",", crossings)} "
                + $"rms={string.Join(",", rms.Select(value => value.ToString("F0")))} "
                + $"sha256={material.ContentSha256}");

            Assert.Null(await service.StopAsync());
            Assert.Single((await store.LoadAsync(note.NoteId)).Materials);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusRolloverSealFaultRetainsAll964000SamplesAndOriginalIdentity()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("换片封口故障保全溢出");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failComplete = 1;
        service.RecordingWriterDecorator = writer => new CompleteFaultWriter(
            writer,
            () => Interlocked.Exchange(ref failComplete, 0) == 1);

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(PcmSamples(60 * 16_000 + 4_000));

            Assert.Equal(
                TimeSpan.FromSeconds(60.25),
                service.CurrentState.Elapsed);
            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(964_000L * sizeof(short), result.Wave.DataBytes);
            Assert.Equal(TimeSpan.FromSeconds(60.25), result.Wave.Duration);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingChunkIndex)
                .ToArray();
            Assert.Equal(2, materials.Length);
            Assert.All(materials, material =>
                Assert.Equal(recordingId, material.RecordingId));
            Assert.Equal(
                [1, 2],
                materials.Select(material => material.RecordingChunkIndex!.Value));
            Assert.Equal(
                [960_000L, 4_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            var decoded = new List<int>();
            foreach (var material in materials)
            {
                var file = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                decoded.Add(OpusRecordingProbe.Decode(
                    await File.ReadAllBytesAsync(file.AbsolutePath)).Samples.Length);
            }

            Assert.Equal([960_000, 4_000], decoded);
            Assert.Equal(964_000, decoded.Sum());
            _output.WriteLine(
                $"C12-ROLLOVER-SEAL-RETRY note={note.NoteId} recording={recordingId} "
                + $"materials={string.Join(",", materials.Select(material => material.MaterialId))} "
                + $"sha256={string.Join(",", materials.Select(material => material.ContentSha256))}");

            Assert.Null(await service.StopAsync());
            Assert.Equal(2, (await store.LoadAsync(note.NoteId)).Materials.Count);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusInCallbackEosFaultRetainsOverflowWhenStopFollowsWithoutAnotherCallback()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("采集内 EOS 故障后立即停止");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failEos = 1;
        var eosFailures = 0;
        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (eos
                && stage == OpusPageWriteStage.AfterFlushBeforeStateCommit
                && Interlocked.Exchange(ref failEos, 0) == 1)
            {
                Interlocked.Increment(ref eosFailures);
                throw new IOException(
                    "C12 injected in-callback Ogg EOS failure.");
            }
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);

            captures.Last.Emit(
                SinePcmSamples(960_000, 200)
                    .Concat(SinePcmSamples(4_000, 1_000))
                    .ToArray());
            Assert.Equal(1, Volatile.Read(ref eosFailures));
            Assert.True(service.IsRecording);
            Assert.Equal(note.NoteId, service.CurrentNoteId);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);

            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(964_000L * sizeof(short), result.Wave.DataBytes);
            Assert.Equal(TimeSpan.FromSeconds(60.25), result.Wave.Duration);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingChunkIndex)
                .ToArray();
            Assert.Equal(2, materials.Length);
            Assert.Equal(
                [1, 2],
                materials.Select(material => material.RecordingChunkIndex!.Value));
            Assert.Equal(
                [960_000L, 4_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            Assert.All(materials, material =>
            {
                Assert.Equal(recordingId, material.RecordingId);
                Assert.Equal(1, material.RecordingSegment);
                Assert.Equal("audio/ogg", material.MediaType);
                Assert.True(material.DisplayName.EndsWith(
                    ".opus",
                    StringComparison.Ordinal));
            });
            Assert.Equal(LocalNoteMaterialKind.Recording, materials[0].Kind);
            Assert.Equal(LocalNoteMaterialKind.RecordingSegment, materials[1].Kind);

            var decodedChunks = new List<short[]>();
            for (var index = 0; index < materials.Length; index++)
            {
                var material = materials[index];
                var saved = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                var savedBytes = await File.ReadAllBytesAsync(saved.AbsolutePath);
                var inspection = OpusOggInspector.Inspect(savedBytes);
                var decoded = OpusRecordingProbe.Decode(savedBytes);

                Assert.Equal(
                    Enumerable.Range(0, inspection.Pages.Count).ToArray(),
                    inspection.Pages.Select(page => page.Sequence).ToArray());
                Assert.All(inspection.Pages, page =>
                    Assert.Equal(inspection.Serial, page.Serial));
                var eosPage = Assert.Single(inspection.Pages, page => page.Eos);
                Assert.Equal(inspection.Pages[^1].Sequence, eosPage.Sequence);
                var expectedSamples = index == 0 ? 960_000L : 4_000L;
                var previousEnd = 0L;
                foreach (var page in inspection.Pages)
                {
                    Assert.Equal(previousEnd, page.SourceStartSample);
                    Assert.InRange(
                        page.SourceEndSample,
                        previousEnd,
                        expectedSamples);
                    previousEnd = page.SourceEndSample;
                }

                Assert.True(inspection.HasEos);
                Assert.Equal(expectedSamples, inspection.ValidSamples);
                Assert.Equal(inspection.ValidSamples, decoded.Samples.Length);
                Assert.Equal(
                    material.ContentSha256,
                    Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
                decodedChunks.Add(decoded.Samples);
                _output.WriteLine(
                    $"C12-IN-CALLBACK-EOS note={note.NoteId} recording={recordingId} "
                    + $"chunk={index + 1} material={material.MaterialId} "
                    + $"pages={inspection.Pages.Count} eosSequence={eosPage.Sequence} "
                    + $"granule={eosPage.Granule} samples={decoded.Samples.Length} "
                    + $"sha256={material.ContentSha256}");
            }

            Assert.Equal(964_000, decodedChunks.Sum(chunk => chunk.Length));
            var firstCrossings = CountSignChanges(
                decodedChunks[0],
                0,
                decodedChunks[0].Length);
            var overflowCrossings = CountSignChanges(
                decodedChunks[1],
                0,
                decodedChunks[1].Length);
            var firstRms = RootMeanSquare(
                decodedChunks[0],
                0,
                decodedChunks[0].Length);
            var overflowRms = RootMeanSquare(
                decodedChunks[1],
                0,
                decodedChunks[1].Length);
            Assert.True(
                firstCrossings > 300,
                $"first chunk had {firstCrossings} crossings, expected the 200 Hz input.");
            Assert.True(
                overflowCrossings > 300,
                $"overflow chunk had {overflowCrossings} crossings; the 4000 samples accepted by the failed callback were lost or reordered.");
            Assert.True(
                firstRms > 3_000 && overflowRms > 3_000,
                $"first/overflow RMS was {firstRms:F0}/{overflowRms:F0}; the failed callback lost the audio signal.");
            _output.WriteLine(
                $"C12-IN-CALLBACK-EOS-SIGNAL firstCrossings={firstCrossings} "
                + $"overflowCrossings={overflowCrossings} firstRms={firstRms:F0} "
                + $"overflowRms={overflowRms:F0}");

            Assert.Null(await service.StopAsync());
            Assert.Equal(2, (await store.LoadAsync(note.NoteId)).Materials.Count);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusInCallbackEosFaultRetryOnNextCallbackPreservesOverflowOrder()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("采集内 EOS 故障后继续采集");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failEos = 1;
        var eosFailures = 0;
        var eosAttempts = 0;
        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (writer.ChunkIndex == 1
                && eos
                && stage == OpusPageWriteStage.AfterFlushBeforeStateCommit)
            {
                Interlocked.Increment(ref eosAttempts);
                if (Interlocked.Exchange(ref failEos, 0) == 1)
                {
                    Interlocked.Increment(ref eosFailures);
                    throw new IOException(
                        "C12 injected in-callback Ogg EOS failure.");
                }
            }
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(
                SinePcmSamples(960_000, 200)
                    .Concat(SinePcmSamples(4_000, 1_000))
                    .ToArray());
            Assert.Equal(1, Volatile.Read(ref eosFailures));
            Assert.True(service.IsRecording);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            var attemptsBeforeRetry = Volatile.Read(ref eosAttempts);

            captures.Last.Emit(SinePcmSamples(4_000, 1_200));
            var eosRetryAttempts = Volatile.Read(ref eosAttempts) - attemptsBeforeRetry;
            _output.WriteLine(
                $"C12-IN-CALLBACK-EOS-CONTINUE-RETRY retryAttempts={eosRetryAttempts} "
                + $"totalAttempts={Volatile.Read(ref eosAttempts)}");
            Assert.Equal(1, eosRetryAttempts);
            Assert.True(service.IsRecording);
            Assert.Equal(note.NoteId, service.CurrentNoteId);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            Assert.Equal(TimeSpan.FromSeconds(60.5), service.CurrentState.Elapsed);

            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(968_000L * sizeof(short), result.Wave.DataBytes);
            Assert.Equal(TimeSpan.FromSeconds(60.5), result.Wave.Duration);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingChunkIndex)
                .ToArray();
            Assert.Equal(2, materials.Length);
            Assert.Equal(
                [1, 2],
                materials.Select(material => material.RecordingChunkIndex!.Value));
            Assert.Equal(
                [960_000L, 8_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            Assert.All(materials, material =>
            {
                Assert.Equal(recordingId, material.RecordingId);
                Assert.Equal(1, material.RecordingSegment);
                Assert.Equal("audio/ogg", material.MediaType);
            });

            var expectedSamples = new long[] { 960_000L, 8_000L };
            var decodedChunks = new List<short[]>();
            for (var index = 0; index < materials.Length; index++)
            {
                var material = materials[index];
                var saved = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                var savedBytes = await File.ReadAllBytesAsync(saved.AbsolutePath);
                var inspection = OpusOggInspector.Inspect(savedBytes);
                var decoded = OpusRecordingProbe.Decode(savedBytes);

                Assert.Equal(
                    Enumerable.Range(0, inspection.Pages.Count).ToArray(),
                    inspection.Pages.Select(page => page.Sequence).ToArray());
                Assert.All(inspection.Pages, page =>
                    Assert.Equal(inspection.Serial, page.Serial));
                var eosPage = Assert.Single(inspection.Pages, page => page.Eos);
                Assert.Equal(inspection.Pages[^1].Sequence, eosPage.Sequence);
                var previousEnd = 0L;
                foreach (var page in inspection.Pages)
                {
                    Assert.Equal(previousEnd, page.SourceStartSample);
                    Assert.InRange(
                        page.SourceEndSample,
                        previousEnd,
                        expectedSamples[index]);
                    previousEnd = page.SourceEndSample;
                }

                Assert.True(inspection.HasEos);
                Assert.Equal(expectedSamples[index], inspection.ValidSamples);
                Assert.Equal(inspection.ValidSamples, decoded.Samples.Length);
                Assert.Equal(
                    material.ContentSha256,
                    Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
                decodedChunks.Add(decoded.Samples);
                _output.WriteLine(
                    $"C12-IN-CALLBACK-EOS-CONTINUE note={note.NoteId} recording={recordingId} "
                    + $"chunk={index + 1} material={material.MaterialId} "
                    + $"pages={inspection.Pages.Count} eosSequence={eosPage.Sequence} "
                    + $"granule={eosPage.Granule} samples={decoded.Samples.Length} "
                    + $"sha256={material.ContentSha256}");
            }

            Assert.Equal(968_000, decodedChunks.Sum(chunk => chunk.Length));
            var firstOverflowCrossings = CountSignChanges(decodedChunks[1], 0, 4_000);
            var secondOverflowCrossings = CountSignChanges(decodedChunks[1], 4_000, 4_000);
            var firstOverflowRms = RootMeanSquare(decodedChunks[1], 0, 4_000);
            var secondOverflowRms = RootMeanSquare(decodedChunks[1], 4_000, 4_000);
            Assert.InRange(firstOverflowCrossings, 400, 600);
            Assert.InRange(secondOverflowCrossings, 500, 700);
            Assert.True(
                secondOverflowCrossings > firstOverflowCrossings + 40,
                $"overflow crossings were {firstOverflowCrossings}/{secondOverflowCrossings}; the 1000 Hz block was not followed by the 1200 Hz block in receive order.");
            Assert.True(
                firstOverflowRms > 3_000 && secondOverflowRms > 3_000,
                $"overflow RMS was {firstOverflowRms:F0}/{secondOverflowRms:F0}; the failed callback lost the audio signal.");
            _output.WriteLine(
                $"C12-IN-CALLBACK-EOS-CONTINUE-SIGNAL firstOverflowCrossings={firstOverflowCrossings} "
                + $"secondOverflowCrossings={secondOverflowCrossings} "
                + $"firstOverflowRms={firstOverflowRms:F0} secondOverflowRms={secondOverflowRms:F0}");

            Assert.Null(await service.StopAsync());
            Assert.Equal(2, (await store.LoadAsync(note.NoteId)).Materials.Count);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusInCallbackEosFaultStopSealsBackloggedRolloverChunks()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("采集内 EOS 故障后停止多片保全");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failEos = 1;
        var eosFailures = 0;
        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (eos
                && stage == OpusPageWriteStage.AfterFlushBeforeStateCommit
                && Interlocked.Exchange(ref failEos, 0) == 1)
            {
                Interlocked.Increment(ref eosFailures);
                throw new IOException(
                    "C12 injected in-callback Ogg EOS failure.");
            }
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(
                SinePcmSamples(960_000, 200)
                    .Concat(SinePcmSamples(4_000, 1_000))
                    .ToArray());
            Assert.Equal(1, Volatile.Read(ref eosFailures));

            var frequencies = new[] { 200, 400, 600, 800, 1_000, 1_200 };
            for (var index = 0; index < 240; index++)
            {
                captures.Last.Emit(
                    SinePcmSamples(4_000, frequencies[index % frequencies.Length]));
            }

            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(1_924_000L * sizeof(short), result.Wave.DataBytes);
            Assert.Equal(TimeSpan.FromSeconds(120.25), result.Wave.Duration);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingChunkIndex)
                .ToArray();
            Assert.Equal(3, materials.Length);
            Assert.Equal(
                [1, 2, 3],
                materials.Select(material => material.RecordingChunkIndex!.Value));
            Assert.Equal(
                [960_000L, 960_000L, 4_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            Assert.All(materials, material =>
            {
                Assert.Equal(recordingId, material.RecordingId);
                Assert.Equal(1, material.RecordingSegment);
                Assert.Equal("audio/ogg", material.MediaType);
            });

            var expectedSamples = new long[] { 960_000L, 960_000L, 4_000L };
            var decodedChunks = new List<short[]>();
            for (var index = 0; index < materials.Length; index++)
            {
                var material = materials[index];
                var saved = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                var savedBytes = await File.ReadAllBytesAsync(saved.AbsolutePath);
                var inspection = OpusOggInspector.Inspect(savedBytes);
                var decoded = OpusRecordingProbe.Decode(savedBytes);

                Assert.Equal(
                    Enumerable.Range(0, inspection.Pages.Count).ToArray(),
                    inspection.Pages.Select(page => page.Sequence).ToArray());
                Assert.All(inspection.Pages, page =>
                    Assert.Equal(inspection.Serial, page.Serial));
                var eosPage = Assert.Single(inspection.Pages, page => page.Eos);
                Assert.Equal(inspection.Pages[^1].Sequence, eosPage.Sequence);
                var previousEnd = 0L;
                foreach (var page in inspection.Pages)
                {
                    Assert.Equal(previousEnd, page.SourceStartSample);
                    Assert.InRange(
                        page.SourceEndSample,
                        previousEnd,
                        expectedSamples[index]);
                    previousEnd = page.SourceEndSample;
                }

                Assert.True(inspection.HasEos);
                Assert.Equal(expectedSamples[index], inspection.ValidSamples);
                Assert.Equal(inspection.ValidSamples, decoded.Samples.Length);
                Assert.Equal(
                    material.ContentSha256,
                    Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
                decodedChunks.Add(decoded.Samples);
                _output.WriteLine(
                    $"C12-IN-CALLBACK-EOS-STOP-MULTI note={note.NoteId} recording={recordingId} "
                    + $"chunk={index + 1} material={material.MaterialId} "
                    + $"pages={inspection.Pages.Count} eosSequence={eosPage.Sequence} "
                    + $"granule={eosPage.Granule} samples={decoded.Samples.Length} "
                    + $"sha256={material.ContentSha256}");
            }

            Assert.Equal([960_000, 960_000, 4_000], decodedChunks.Select(chunk => chunk.Length));
            Assert.Equal(1_924_000, decodedChunks.Sum(chunk => chunk.Length));
            var secondChunkFirstCrossings = CountSignChanges(decodedChunks[1], 0, 4_000);
            var secondChunkSecondCrossings = CountSignChanges(decodedChunks[1], 4_000, 4_000);
            var secondChunkLastCrossings = CountSignChanges(
                decodedChunks[1],
                960_000 - 4_000,
                4_000);
            var thirdChunkCrossings = CountSignChanges(decodedChunks[2], 0, 4_000);
            var secondChunkFirstRms = RootMeanSquare(decodedChunks[1], 0, 4_000);
            var thirdChunkRms = RootMeanSquare(decodedChunks[2], 0, 4_000);
            Assert.InRange(secondChunkFirstCrossings, 400, 600);
            Assert.InRange(secondChunkSecondCrossings, 60, 140);
            Assert.InRange(secondChunkLastCrossings, 420, 580);
            Assert.InRange(thirdChunkCrossings, 520, 680);
            Assert.True(
                secondChunkFirstRms > 3_000 && thirdChunkRms > 3_000,
                $"RMS was {secondChunkFirstRms:F0}/{thirdChunkRms:F0}; a backlogged segment was lost.");
            _output.WriteLine(
                $"C12-IN-CALLBACK-EOS-STOP-MULTI-SIGNAL secondChunkFirst={secondChunkFirstCrossings} "
                + $"secondChunkSecond={secondChunkSecondCrossings} "
                + $"secondChunkLast={secondChunkLastCrossings} thirdChunk={thirdChunkCrossings}");

            Assert.Null(await service.StopAsync());
            Assert.Equal(3, (await store.LoadAsync(note.NoteId)).Materials.Count);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusInCallbackEosFaultPausePreservesBackloggedOverflow()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("采集内 EOS 故障后暂停保全");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failEos = 1;
        var eosFailures = 0;
        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (eos
                && stage == OpusPageWriteStage.AfterFlushBeforeStateCommit
                && Interlocked.Exchange(ref failEos, 0) == 1)
            {
                Interlocked.Increment(ref eosFailures);
                throw new IOException(
                    "C12 injected in-callback Ogg EOS failure.");
            }
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(
                SinePcmSamples(960_000, 200)
                    .Concat(SinePcmSamples(4_000, 1_000))
                    .ToArray());
            Assert.Equal(1, Volatile.Read(ref eosFailures));
            captures.Last.Emit(SinePcmSamples(4_000, 1_200));

            Assert.True(service.Pause());
            Assert.Equal(WindowsRecordingPhase.Suspended, service.CurrentState.Phase);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);

            var pausedFiles = Directory.EnumerateFiles(recordingsRoot, "*.opus")
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            var pausedInspections = new List<OpusOggInspection>();
            foreach (var pausedFile in pausedFiles)
            {
                pausedInspections.Add(OpusOggInspector.Inspect(
                    await File.ReadAllBytesAsync(pausedFile)));
            }

            var pausedSamples = pausedInspections.Sum(inspection => inspection.ValidSamples);
            _output.WriteLine(
                $"C12-IN-CALLBACK-EOS-PAUSE-AT-PAUSE files={pausedFiles.Length} "
                + $"pausedSamples={pausedSamples} "
                + $"serials={string.Join(",", pausedInspections.Select(inspection => inspection.Serial))}");
            Assert.Equal(968_000L, pausedSamples);
            Assert.Equal(2, pausedFiles.Length);
            foreach (var pausedFile in pausedFiles)
            {
                Assert.True(OpusOggInspector.Inspect(
                    await File.ReadAllBytesAsync(pausedFile)).HasEos);
                Assert.True(
                    RecordingRecoveryFiles.TryReadManifest(
                        pausedFile + RecordingRecoveryFiles.ManifestSuffix,
                        out var pausedManifest,
                        out var manifestError),
                    manifestError);
                Assert.NotNull(pausedManifest);
                Assert.True(pausedManifest.Finalized);
            }

            Assert.Equal(TimeSpan.FromSeconds(60.5), service.CurrentState.Elapsed);
            Assert.True(service.TryContinue());
            Assert.Equal(WindowsRecordingPhase.Recording, service.CurrentState.Phase);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            captures.Last.Emit(SinePcmSamples(4_000, 1_400));

            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(972_000L * sizeof(short), result.Wave.DataBytes);
            Assert.Equal(TimeSpan.FromSeconds(60.75), result.Wave.Duration);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingSegment)
                .ThenBy(material => material.RecordingChunkIndex)
                .ToArray();
            Assert.Equal(3, materials.Length);
            Assert.Equal(
                [1, 1, 2],
                materials.Select(material => material.RecordingSegment!.Value));
            Assert.Equal(
                [1, 2, 1],
                materials.Select(material => material.RecordingChunkIndex!.Value));
            Assert.Equal(
                [960_000L, 8_000L, 4_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            Assert.All(materials, material =>
            {
                Assert.Equal(recordingId, material.RecordingId);
                Assert.Equal("audio/ogg", material.MediaType);
            });

            var expectedSamples = new long[] { 960_000L, 8_000L, 4_000L };
            var decodedChunks = new List<short[]>();
            var serials = new List<int>();
            for (var index = 0; index < materials.Length; index++)
            {
                var material = materials[index];
                var saved = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                var savedBytes = await File.ReadAllBytesAsync(saved.AbsolutePath);
                var inspection = OpusOggInspector.Inspect(savedBytes);
                var decoded = OpusRecordingProbe.Decode(savedBytes);

                Assert.Equal(
                    Enumerable.Range(0, inspection.Pages.Count).ToArray(),
                    inspection.Pages.Select(page => page.Sequence).ToArray());
                Assert.All(inspection.Pages, page =>
                    Assert.Equal(inspection.Serial, page.Serial));
                var eosPage = Assert.Single(inspection.Pages, page => page.Eos);
                Assert.Equal(inspection.Pages[^1].Sequence, eosPage.Sequence);
                var previousEnd = 0L;
                foreach (var page in inspection.Pages)
                {
                    Assert.Equal(previousEnd, page.SourceStartSample);
                    Assert.InRange(
                        page.SourceEndSample,
                        previousEnd,
                        expectedSamples[index]);
                    previousEnd = page.SourceEndSample;
                }

                Assert.True(inspection.HasEos);
                Assert.Equal(expectedSamples[index], inspection.ValidSamples);
                Assert.Equal(inspection.ValidSamples, decoded.Samples.Length);
                Assert.Equal(
                    material.ContentSha256,
                    Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
                serials.Add(inspection.Serial);
                decodedChunks.Add(decoded.Samples);
                _output.WriteLine(
                    $"C12-IN-CALLBACK-EOS-PAUSE note={note.NoteId} recording={recordingId} "
                    + $"segment={material.RecordingSegment} chunk={material.RecordingChunkIndex} "
                    + $"material={material.MaterialId} serial={inspection.Serial} "
                    + $"pages={inspection.Pages.Count} eosSequence={eosPage.Sequence} "
                    + $"granule={eosPage.Granule} samples={decoded.Samples.Length} "
                    + $"sha256={material.ContentSha256}");
            }

            Assert.Equal(3, serials.Distinct().Count());
            Assert.Equal(972_000, decodedChunks.Sum(chunk => chunk.Length));
            var overflow1000Crossings = CountSignChanges(decodedChunks[1], 0, 4_000);
            var overflow1200Crossings = CountSignChanges(decodedChunks[1], 4_000, 4_000);
            var resumed1400Crossings = CountSignChanges(decodedChunks[2], 0, 4_000);
            var overflow1000Rms = RootMeanSquare(decodedChunks[1], 0, 4_000);
            var overflow1200Rms = RootMeanSquare(decodedChunks[1], 4_000, 4_000);
            var resumed1400Rms = RootMeanSquare(decodedChunks[2], 0, 4_000);
            Assert.InRange(overflow1000Crossings, 400, 600);
            Assert.InRange(overflow1200Crossings, 500, 700);
            Assert.InRange(resumed1400Crossings, 560, 840);
            Assert.True(
                overflow1200Crossings > overflow1000Crossings + 40,
                $"paused overflow crossings were {overflow1000Crossings}/{overflow1200Crossings}; the 1000 Hz block was not followed by the 1200 Hz block in receive order.");
            Assert.True(
                overflow1000Rms > 3_000
                    && overflow1200Rms > 3_000
                    && resumed1400Rms > 3_000,
                $"RMS was {overflow1000Rms:F0}/{overflow1200Rms:F0}/{resumed1400Rms:F0}; the paused overflow was lost.");
            _output.WriteLine(
                $"C12-IN-CALLBACK-EOS-PAUSE-SIGNAL overflow1000={overflow1000Crossings} "
                + $"overflow1200={overflow1200Crossings} resumed1400={resumed1400Crossings}");

            Assert.Null(await service.StopAsync());
            Assert.Equal(3, (await store.LoadAsync(note.NoteId)).Materials.Count);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusPauseBacklogAndSealFailureRetryPreservesBothChunksAcrossContinuationAndStop()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("暂停积压与续录再失败所有权");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failEos = 1;
        var eosFailures = 0;
        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (eos
                && stage == OpusPageWriteStage.AfterFlushBeforeStateCommit
                && Interlocked.Exchange(ref failEos, 0) == 1)
            {
                Interlocked.Increment(ref eosFailures);
                throw new IOException(
                    "C12 injected in-callback Ogg EOS failure.");
            }
        };
        var failChunk1Complete = 1;
        var failChunk2Complete = 1;
        service.RecordingWriterDecorator = writer => new CompleteFaultWriter(
            writer,
            () =>
            {
                if (writer.ChunkIndex == 1
                    && Interlocked.Exchange(ref failChunk1Complete, 0) == 1)
                {
                    return true;
                }

                return writer.ChunkIndex == 2
                    && Interlocked.Exchange(ref failChunk2Complete, 0) == 1;
            });

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(
                SinePcmSamples(960_000, 200)
                    .Concat(SinePcmSamples(4_000, 1_000))
                    .ToArray());
            Assert.Equal(1, Volatile.Read(ref eosFailures));
            Assert.True(service.IsRecording);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);

            // Pause must first move the 4,000 overflow samples into the
            // chunk-2 pending queue, then fail sealing chunk 1. The service
            // now holds both the failed chunk-1 writer and the queue.
            Assert.False(service.Pause());
            Assert.Equal(WindowsRecordingPhase.Interrupted, service.CurrentState.Phase);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            // Elapsed counts samples already sealed plus every writer or
            // queued piece still retained for retry. Chunk 1 (960,000) and
            // the queued 4,000 overflow samples must both be included.
            var pausedElapsed = service.CurrentState.Elapsed;
            _output.WriteLine(
                $"C12-PAUSE-CONTINUE-SEAL-FAIL atPause elapsed={pausedElapsed}");
            Assert.Equal(TimeSpan.FromSeconds(60.25), pausedElapsed);

            // Continuation first seals the queued chunk 2; make that seal
            // fail once too. Both failed writers must stay retryable.
            Assert.False(service.TryContinue());
            Assert.Equal(WindowsRecordingPhase.Interrupted, service.CurrentState.Phase);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            var continuedElapsed = service.CurrentState.Elapsed;
            _output.WriteLine(
                $"C12-PAUSE-CONTINUE-SEAL-FAIL atContinue elapsed={continuedElapsed}");
            Assert.Equal(TimeSpan.FromSeconds(60.25), continuedElapsed);
            var retainedFiles = Directory.EnumerateFiles(recordingsRoot, "*.opus")
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            _output.WriteLine(
                $"C12-PAUSE-CONTINUE-SEAL-FAIL atPauseAndContinue retainedFiles={retainedFiles.Length} "
                + $"elapsed={continuedElapsed}");
            Assert.Equal(2, retainedFiles.Length);

            // With faults cleared, a plain stop must retry every retained
            // writer, not only chunk 1.
            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(964_000L * sizeof(short), result.Wave.DataBytes);
            Assert.Equal(TimeSpan.FromSeconds(60.25), result.Wave.Duration);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingChunkIndex)
                .ToArray();
            _output.WriteLine(
                $"C12-PAUSE-CONTINUE-SEAL-FAIL result materials={materials.Length} "
                + $"dataBytes={result.Wave.DataBytes} "
                + $"samples={string.Join(",", materials.Select(material => material.RecordingSamples))}");
            Assert.Equal(2, materials.Length);
            Assert.Equal(
                [1, 2],
                materials.Select(material => material.RecordingChunkIndex!.Value));
            Assert.Equal(
                [960_000L, 4_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            Assert.All(materials, material =>
            {
                Assert.Equal(recordingId, material.RecordingId);
                Assert.Equal(1, material.RecordingSegment);
                Assert.Equal("audio/ogg", material.MediaType);
            });
            Assert.Equal(
                LocalNoteMaterialKind.Recording,
                materials[0].Kind);
            Assert.Equal(
                LocalNoteMaterialKind.RecordingSegment,
                materials[1].Kind);

            var expectedSamples = new long[] { 960_000L, 4_000L };
            var decodedChunks = new List<short[]>();
            var serials = new List<int>();
            for (var index = 0; index < materials.Length; index++)
            {
                var material = materials[index];
                var saved = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                var savedBytes = await File.ReadAllBytesAsync(saved.AbsolutePath);
                var inspection = OpusOggInspector.Inspect(savedBytes);
                var decoded = OpusRecordingProbe.Decode(savedBytes);

                Assert.Equal(
                    Enumerable.Range(0, inspection.Pages.Count).ToArray(),
                    inspection.Pages.Select(page => page.Sequence).ToArray());
                Assert.All(inspection.Pages, page =>
                    Assert.Equal(inspection.Serial, page.Serial));
                var eosPage = Assert.Single(inspection.Pages, page => page.Eos);
                Assert.Equal(inspection.Pages[^1].Sequence, eosPage.Sequence);
                var previousEnd = 0L;
                foreach (var page in inspection.Pages)
                {
                    Assert.Equal(previousEnd, page.SourceStartSample);
                    Assert.InRange(
                        page.SourceEndSample,
                        previousEnd,
                        expectedSamples[index]);
                    previousEnd = page.SourceEndSample;
                }

                Assert.True(inspection.HasEos);
                Assert.Equal(expectedSamples[index], inspection.ValidSamples);
                Assert.Equal(inspection.ValidSamples, decoded.Samples.Length);
                Assert.Equal(
                    material.ContentSha256,
                    Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
                serials.Add(inspection.Serial);
                decodedChunks.Add(decoded.Samples);
                _output.WriteLine(
                    $"C12-PAUSE-CONTINUE-SEAL-FAIL note={note.NoteId} recording={recordingId} "
                    + $"chunk={index + 1} material={material.MaterialId} serial={inspection.Serial} "
                    + $"pages={inspection.Pages.Count} eosSequence={eosPage.Sequence} "
                    + $"granule={eosPage.Granule} samples={decoded.Samples.Length} "
                    + $"sha256={material.ContentSha256}");
            }

            Assert.Equal(2, serials.Distinct().Count());
            Assert.Equal([960_000, 4_000], decodedChunks.Select(chunk => chunk.Length));
            Assert.Equal(964_000, decodedChunks.Sum(chunk => chunk.Length));
            var chunk1Crossings = CountSignChanges(decodedChunks[0], 0, 960_000);
            var chunk2Crossings = CountSignChanges(decodedChunks[1], 0, 4_000);
            var chunk1Rms = RootMeanSquare(decodedChunks[0], 0, 960_000);
            var chunk2Rms = RootMeanSquare(decodedChunks[1], 0, 4_000);
            _output.WriteLine(
                $"C12-PAUSE-CONTINUE-SEAL-FAIL-SIGNAL chunk1Crossings={chunk1Crossings} "
                + $"chunk2Crossings={chunk2Crossings} chunk1Rms={chunk1Rms:F0} chunk2Rms={chunk2Rms:F0}");
            Assert.InRange(chunk1Crossings, 20_000, 28_000);
            Assert.InRange(chunk2Crossings, 400, 600);
            Assert.True(
                chunk1Rms > 3_000 && chunk2Rms > 3_000,
                $"RMS was {chunk1Rms:F0}/{chunk2Rms:F0}; a retained chunk was lost.");

            Assert.Null(await service.StopAsync());
            Assert.Equal(2, (await store.LoadAsync(note.NoteId)).Materials.Count);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusRolloverWriterCreationFaultRetainsOverflowSamples()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("换片新 writer 创建故障");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failCreation = 1;
        service.RecordingWriterCreationFault = (recordingId, segment, chunk) =>
            chunk == 2 && Interlocked.Exchange(ref failCreation, 0) == 1
                ? new IOException("C12 injected second writer creation failure.")
                : null;

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(PcmSamples(60 * 16_000 + 4_000));

            Assert.Equal(
                TimeSpan.FromSeconds(60.25),
                service.CurrentState.Elapsed);
            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(964_000L * sizeof(short), result.Wave.DataBytes);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingChunkIndex)
                .ToArray();
            Assert.Equal(2, materials.Length);
            Assert.Equal(
                [1, 2],
                materials.Select(material => material.RecordingChunkIndex!.Value));
            Assert.Equal(
                [960_000L, 4_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            Assert.All(materials, material =>
                Assert.Equal(recordingId, material.RecordingId));
            var decoded = new List<int>();
            foreach (var material in materials)
            {
                var file = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                decoded.Add(OpusRecordingProbe.Decode(
                    await File.ReadAllBytesAsync(file.AbsolutePath)).Samples.Length);
            }

            Assert.Equal([960_000, 4_000], decoded);
            _output.WriteLine(
                $"C12-ROLLOVER-CREATE-RETRY note={note.NoteId} recording={recordingId} "
                + $"materials={string.Join(",", materials.Select(material => material.MaterialId))} "
                + $"samples={string.Join("+", decoded)}=964000");
            Assert.Null(await service.StopAsync());
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusStopFailedRetrySealsPendingRolloverAfterTwoCreationFailures()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("停止重试后继队列");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var creationAttempts = 0;
        service.RecordingWriterCreationFault = (recordingId, segment, chunk) =>
            chunk == 2 && Interlocked.Increment(ref creationAttempts) <= 2
                ? new IOException("C12 controlled successor writer creation failure.")
                : null;

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(
                SinePcmSamples(960_000, 200)
                    .Concat(SinePcmSamples(4_000, 1_000))
                    .ToArray());
            Assert.Equal(1, Volatile.Read(ref creationAttempts));
            _output.WriteLine(
                $"C12-STOPFAILED-QUEUE afterCallback attempts={Volatile.Read(ref creationAttempts)} "
                + $"elapsed={service.CurrentState.Elapsed}");
            Assert.Equal(TimeSpan.FromSeconds(60.25), service.CurrentState.Elapsed);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);

            await Assert.ThrowsAsync<IOException>(() => service.StopAsync());
            Assert.Equal(2, Volatile.Read(ref creationAttempts));
            Assert.Equal(WindowsRecordingPhase.StopFailed, service.CurrentState.Phase);
            Assert.Equal(TimeSpan.FromSeconds(60.25), service.CurrentState.Elapsed);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            _output.WriteLine(
                $"C12-STOPFAILED-QUEUE afterFirstStop attempts={Volatile.Read(ref creationAttempts)} "
                + $"phase={service.CurrentState.Phase} elapsed={service.CurrentState.Elapsed}");

            var result = await service.StopAsync();

            Assert.Equal(3, Volatile.Read(ref creationAttempts));
            _output.WriteLine(
                $"C12-STOPFAILED-QUEUE afterRetry attempts={Volatile.Read(ref creationAttempts)} "
                + $"result={(result is null ? "null" : result.Wave.DataBytes.ToString())}");
            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(1_928_000L, result.Wave.DataBytes);
            Assert.Equal(TimeSpan.FromSeconds(60.25), result.Wave.Duration);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingChunkIndex)
                .ToArray();
            Assert.Equal(2, materials.Length);
            Assert.Equal(
                [960_000L, 4_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            Assert.All(materials, material =>
            {
                Assert.Equal(note.NoteId, result.NoteId);
                Assert.Equal(recordingId, material.RecordingId);
                Assert.Equal("audio/ogg", material.MediaType);
            });
            var decodedChunks = new List<short[]>();
            var serials = new List<int>();
            foreach (var material in materials)
            {
                var file = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                var savedBytes = await File.ReadAllBytesAsync(file.AbsolutePath);
                var inspection = OpusOggInspector.Inspect(savedBytes);
                decodedChunks.Add(OpusRecordingProbe.Decode(savedBytes).Samples);
                Assert.Equal(
                    Enumerable.Range(0, inspection.Pages.Count).ToArray(),
                    inspection.Pages.Select(page => page.Sequence).ToArray());
                Assert.All(inspection.Pages, page =>
                    Assert.Equal(inspection.Serial, page.Serial));
                var eosPage = Assert.Single(inspection.Pages, page => page.Eos);
                Assert.Equal(inspection.Pages[^1].Sequence, eosPage.Sequence);
                Assert.True(inspection.HasEos);
                var expectedChunkSamples = material.RecordingSamples!.Value;
                var previousEnd = 0L;
                var previousGranule = 0L;
                foreach (var page in inspection.Pages)
                {
                    Assert.Equal(previousEnd, page.SourceStartSample);
                    Assert.InRange(
                        page.SourceEndSample,
                        previousEnd,
                        expectedChunkSamples);
                    Assert.True(
                        page.Granule >= previousGranule,
                        $"page {page.Sequence} granule regressed.");
                    previousGranule = page.Granule;
                    previousEnd = page.SourceEndSample;
                }

                Assert.Equal(expectedChunkSamples, previousEnd);
                Assert.Equal(
                    material.RecordingSamples!.Value,
                    inspection.ValidSamples);
                Assert.Equal(
                    material.ContentSha256,
                    Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
                serials.Add(inspection.Serial);
            }

            Assert.Equal(2, serials.Distinct().Count());
            Assert.Equal(964_000, decodedChunks.Sum(chunk => chunk.Length));
            var chunk1Crossings = CountSignChanges(decodedChunks[0], 0, 960_000);
            var chunk2Crossings = CountSignChanges(decodedChunks[1], 0, 4_000);
            Assert.InRange(chunk1Crossings, 20_000, 28_000);
            Assert.InRange(chunk2Crossings, 400, 600);
            _output.WriteLine(
                $"C12-STOPFAILED-QUEUE-SIGNAL attempts={Volatile.Read(ref creationAttempts)} "
                + $"chunk1Crossings={chunk1Crossings} chunk2Crossings={chunk2Crossings} "
                + $"materials={materials.Length} dataBytes={result.Wave.DataBytes}");
            Assert.Null(await service.StopAsync());
            Assert.Equal(2, (await store.LoadAsync(note.NoteId)).Materials.Count);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusOrdinaryPageBacklogStopDrainsBeforeEosWithinSegmentLimits()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("普通页积压停止封口");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var armed = 0;
        var ordinaryFailures = 0;
        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (Volatile.Read(ref armed) == 1
                && !eos
                && stage == OpusPageWriteStage.AfterWriteBeforeFlush)
            {
                Interlocked.Increment(ref ordinaryFailures);
                throw new IOException("C12 injected sustained ordinary Ogg page failure.");
            }
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            Volatile.Write(ref armed, 1);
            for (var callback = 0; callback < 21; callback++)
            {
                captures.Last.Emit(SinePcmSamples(4_000, 200));
            }

            Assert.True(service.IsRecording);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            Assert.Equal(TimeSpan.FromSeconds(5.25), service.CurrentState.Elapsed);
            _output.WriteLine(
                $"C12-ORDINARY-BACKLOG-STOP afterCallbacks failures={Volatile.Read(ref ordinaryFailures)} "
                + $"elapsed={service.CurrentState.Elapsed}");

            Volatile.Write(ref armed, 0);
            WindowsRecordingResult? result = null;
            Exception? stopFailure = null;
            try
            {
                result = await service.StopAsync();
            }
            catch (Exception ex)
            {
                stopFailure = ex;
            }

            if (stopFailure is not null)
            {
                _output.WriteLine(
                    $"C12-ORDINARY-BACKLOG-STOP firstStopFailure={stopFailure.GetType().Name}: {stopFailure.Message}");
                try
                {
                    result = await service.StopAsync();
                }
                catch (Exception retryFailure)
                {
                    _output.WriteLine(
                        $"C12-ORDINARY-BACKLOG-STOP retryFailure={retryFailure.GetType().Name}: {retryFailure.Message}");
                    throw;
                }
            }

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(84_000L * sizeof(short), result.Wave.DataBytes);
            var material = Assert.Single(result.Note.Materials);
            Assert.Equal(recordingId, material.RecordingId);
            Assert.Equal(84_000L, material.RecordingSamples);
            Assert.Equal("audio/ogg", material.MediaType);
            var saved = await store.ResolveMaterialFileAsync(
                note.NoteId,
                material.MaterialId);
            var savedBytes = await File.ReadAllBytesAsync(saved.AbsolutePath);
            var inspection = OpusOggInspector.Inspect(savedBytes);
            var decoded = OpusRecordingProbe.Decode(savedBytes);
            Assert.Equal(
                Enumerable.Range(0, inspection.Pages.Count).ToArray(),
                inspection.Pages.Select(page => page.Sequence).ToArray());
            Assert.All(inspection.Pages, page =>
                Assert.Equal(inspection.Serial, page.Serial));
            var eosPage = Assert.Single(inspection.Pages, page => page.Eos);
            Assert.Equal(inspection.Pages[^1].Sequence, eosPage.Sequence);
            Assert.True(inspection.HasEos);
            Assert.Equal(84_000L, inspection.ValidSamples);
            Assert.Equal(84_000, decoded.Samples.Length);
            // Page-progress checks apply to the actual audio pages only:
            // the two head pages (OpusHead/OpusTags) carry no source
            // samples, so including them made the progress check vacuous.
            var audioPages = inspection.Pages
                .Where(page => page.Sequence >= 2)
                .ToArray();
            var previousEnd = 0L;
            var maxPageAdvance = 0L;
            var previousGranule = -1L;
            foreach (var page in audioPages)
            {
                Assert.Equal(previousEnd, page.SourceStartSample);
                Assert.True(
                    page.SourceEndSample > previousEnd,
                    $"audio page {page.Sequence} carried no source progress.");
                Assert.InRange(page.SourceEndSample, previousEnd, 84_000);
                Assert.True(
                    page.Granule > previousGranule,
                    $"audio page {page.Sequence} granule regressed.");
                previousGranule = page.Granule;
                maxPageAdvance = Math.Max(maxPageAdvance, page.SourceEndSample - previousEnd);
                previousEnd = page.SourceEndSample;
            }

            Assert.Equal(84_000L, previousEnd);
            Assert.Equal(252_312L, eosPage.Granule);

            // 255 segments at one 20 ms packet each cap a page at 81,600
            // source samples; the drained backlog must advance in several
            // ordinary pages instead of one over-limit EOS page.
            Assert.True(maxPageAdvance <= 81_600, $"a page advanced {maxPageAdvance} samples, above the segment limit.");
            // The measured stream is 8 pages in total: 2 head pages plus
            // 6 audio pages (5 ordinary pages of 16,000 samples and the
            // EOS page carrying the remaining 4,000).
            Assert.True(audioPages.Length >= 6, $"only {audioPages.Length} audio pages carried the backlog.");
            var crossings = CountSignChanges(decoded.Samples, 0, 84_000);
            var rms = RootMeanSquare(decoded.Samples, 0, 84_000);
            Assert.InRange(crossings, 1_500, 5_000);
            Assert.True(rms > 3_000, $"RMS was {rms:F0}; the backlogged signal was lost.");
            Assert.Equal(
                material.ContentSha256,
                Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
            _output.WriteLine(
                $"C12-ORDINARY-BACKLOG-STOP note={note.NoteId} recording={recordingId} "
                + $"material={material.MaterialId} serial={inspection.Serial} "
                + $"pages={inspection.Pages.Count} audioPages={audioPages.Length} maxPageAdvance={maxPageAdvance} "
                + $"eosSequence={eosPage.Sequence} granule={eosPage.Granule} "
                + $"samples={decoded.Samples.Length} crossings={crossings} rms={rms:F0} "
                + $"sha256={material.ContentSha256}");
            Assert.Null(await service.StopAsync());
            Assert.Single((await store.LoadAsync(note.NoteId)).Materials);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    // Review 6311389304 Important 1: a StopFailed retry (and the pause
    // continuation sharing the same helper) must give the earliest
    // retained failed writer its seal attempt before touching the queued
    // successor. Both interleavings are pinned here: chunk 1 still
    // failing while the successor is writable, and chunk 1 recovered
    // while successor creation keeps failing.
    [Fact]
    public async Task OpusStopRetrySealsEarliestFailedWriterBeforeQueuedSuccessor()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("停止重试先封失败首片");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failChunk1Eos = 1;
        var chunk1EosAttempts = 0;
        var chunk2EosAttempts = 0;
        var creationAttempts = 0;
        var failSuccessorCreation = 0;
        var events = new List<string>();
        object eventsSync = new();
        void Record(string entry)
        {
            lock (eventsSync)
            {
                events.Add(entry);
            }
        }

        string EventsJoined()
        {
            lock (eventsSync)
            {
                return string.Join(">", events);
            }
        }

        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (!eos || stage != OpusPageWriteStage.AfterWriteBeforeFlush)
            {
                return;
            }

            if (writer.ChunkIndex == 1)
            {
                Interlocked.Increment(ref chunk1EosAttempts);
                if (Volatile.Read(ref failChunk1Eos) == 1)
                {
                    Record("chunk1-eos-fail");
                    throw new IOException("C12 injected chunk1 EOS failure.");
                }

                Record("chunk1-eos-ok");
            }
            else if (writer.ChunkIndex == 2)
            {
                Interlocked.Increment(ref chunk2EosAttempts);
                Record("chunk2-eos-ok");
            }
        };
        service.RecordingWriterCreationFault = (recordingId, segment, chunk) =>
        {
            if (chunk != 2)
            {
                return null;
            }

            var attempt = Interlocked.Increment(ref creationAttempts);
            Record("create2-attempt" + attempt);
            return Volatile.Read(ref failSuccessorCreation) == 1
                ? new IOException("C12 successor creation failure (order probe).")
                : null;
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(
                SinePcmSamples(960_000, 200)
                    .Concat(SinePcmSamples(4_000, 1_000))
                    .ToArray());
            Assert.Equal(1, Volatile.Read(ref chunk1EosAttempts));
            _output.WriteLine(
                $"C12-STOPRETRY-ORDER afterCallback chunk1Eos={Volatile.Read(ref chunk1EosAttempts)} "
                + $"elapsed={service.CurrentState.Elapsed} events={EventsJoined()}");

            // First stop: make chunk 1's EOS fail again while the queued
            // successor is writable. The retained failed writer must be
            // retried before the queue is sealed. The first stop seals the
            // live writer inline; its overflow (the 4,000 queued samples)
            // is rescued into the pending queue by that same stop, so the
            // observed elapsed only reaches 60.25 s afterwards.
            await Assert.ThrowsAsync<IOException>(() => service.StopAsync());
            Assert.Equal(WindowsRecordingPhase.StopFailed, service.CurrentState.Phase);
            Assert.Equal(TimeSpan.FromSeconds(60.25), service.CurrentState.Elapsed);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            _output.WriteLine(
                $"C12-STOPRETRY-ORDER afterFirstStop phase={service.CurrentState.Phase} "
                + $"chunk1Eos={Volatile.Read(ref chunk1EosAttempts)} "
                + $"chunk2Eos={Volatile.Read(ref chunk2EosAttempts)} "
                + $"creationAttempts={Volatile.Read(ref creationAttempts)} events={EventsJoined()}");
            Assert.True(
                Volatile.Read(ref chunk1EosAttempts) >= 2,
                $"chunk 1 EOS was attempted {Volatile.Read(ref chunk1EosAttempts)} time(s) by the first stop.");

            // Retry with chunk 1 still failing: the queued successor must
            // NOT be sealed ahead of the earlier failed writer.
            await Assert.ThrowsAsync<IOException>(() => service.StopAsync());
            Assert.Equal(WindowsRecordingPhase.StopFailed, service.CurrentState.Phase);
            _output.WriteLine(
                $"C12-STOPRETRY-ORDER afterRetryChunk1Failing chunk1Eos={Volatile.Read(ref chunk1EosAttempts)} "
                + $"chunk2Eos={Volatile.Read(ref chunk2EosAttempts)} events={EventsJoined()}");
            Assert.True(
                Volatile.Read(ref chunk1EosAttempts) >= 3,
                "chunk 1 received no seal attempt on the StopFailed retry.");
            Assert.True(
                Volatile.Read(ref chunk2EosAttempts) == 0,
                $"successor chunk 2 was sealed {Volatile.Read(ref chunk2EosAttempts)} time(s) before the earlier failed chunk 1 was retried.");

            // Retry with chunk 1 recovered but successor creation failing:
            // the same round must still seal chunk 1, not abort on creation.
            Volatile.Write(ref failChunk1Eos, 0);
            Volatile.Write(ref failSuccessorCreation, 1);
            var attemptsBefore = Volatile.Read(ref creationAttempts);
            await Assert.ThrowsAsync<IOException>(() => service.StopAsync());
            Assert.Equal(WindowsRecordingPhase.StopFailed, service.CurrentState.Phase);
            _output.WriteLine(
                $"C12-STOPRETRY-ORDER afterSuccessorFailRetry chunk1Eos={Volatile.Read(ref chunk1EosAttempts)} "
                + $"creationAttempts={Volatile.Read(ref creationAttempts)} events={EventsJoined()}");
            Assert.True(
                Volatile.Read(ref chunk1EosAttempts) >= 4,
                "chunk 1 received no seal attempt while successor creation failed.");
            Assert.True(
                Volatile.Read(ref creationAttempts) > attemptsBefore,
                "successor creation must be attempted after chunk 1 seals in the same round.");

            // Full recovery: both pieces persist in receive order.
            Volatile.Write(ref failSuccessorCreation, 0);
            var result = await service.StopAsync();
            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(1_928_000L, result.Wave.DataBytes);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingSegment)
                .ThenBy(material => material.RecordingChunkIndex)
                .ToArray();
            Assert.Equal(
                [(1, 1), (1, 2)],
                materials.Select(material => (
                    material.RecordingSegment!.Value,
                    material.RecordingChunkIndex!.Value)).ToArray());
            Assert.Equal(
                [960_000L, 4_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            Assert.All(materials, material =>
                Assert.Equal(recordingId, material.RecordingId));
            var decodedChunks = new List<short[]>();
            var serials = new List<int>();
            foreach (var material in materials)
            {
                var file = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                var savedBytes = await File.ReadAllBytesAsync(file.AbsolutePath);
                var inspection = OpusOggInspector.Inspect(savedBytes);
                decodedChunks.Add(OpusRecordingProbe.Decode(savedBytes).Samples);
                serials.Add(inspection.Serial);
                var recomputedSha = Convert.ToHexString(
                    SHA256.HashData(savedBytes)).ToLowerInvariant();
                Assert.Equal(material.ContentSha256, recomputedSha);
                _output.WriteLine(
                    $"C12-STOPRETRY-PIECE segment={material.RecordingSegment} "
                    + $"chunk={material.RecordingChunkIndex} samples={material.RecordingSamples} "
                    + $"serial={inspection.Serial} sha256={recomputedSha}");
            }

            Assert.Equal(2, serials.Distinct().Count());
            var chunk1Crossings = CountSignChanges(decodedChunks[0], 0, 960_000);
            var chunk2Crossings = CountSignChanges(decodedChunks[1], 0, 4_000);
            _output.WriteLine(
                $"C12-STOPRETRY-ORDER-SIGNAL pieces=(1,1):{chunk1Crossings},(1,2):{chunk2Crossings} "
                + $"materials={materials.Length} events={EventsJoined()}");
            Assert.InRange(chunk1Crossings, 20_000, 28_000);
            Assert.InRange(chunk2Crossings, 400, 600);
            Assert.Null(await service.StopAsync());
            Assert.Equal(2, (await store.LoadAsync(note.NoteId)).Materials.Count);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    // Review 6311389304 Important 1 (pause/continue entry): the same
    // receive-order rule applies when Pause leaves a failed chunk 1 plus a
    // queued successor and TryContinue drives the shared seal helper.
    [Fact]
    public async Task OpusPauseContinueSealsEarliestFailedWriterBeforeQueuedSuccessor()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("暂停续录先封失败首片");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failChunk1Eos = 1;
        var chunk1EosAttempts = 0;
        var chunk2EosAttempts = 0;
        var failSuccessorCreation = 0;
        var events = new List<string>();
        object eventsSync = new();
        void Record(string entry)
        {
            lock (eventsSync)
            {
                events.Add(entry);
            }
        }

        string EventsJoined()
        {
            lock (eventsSync)
            {
                return string.Join(">", events);
            }
        }

        OpusOggWriter.PageWriteObserver = (writer, stage, eos) =>
        {
            if (!eos || stage != OpusPageWriteStage.AfterWriteBeforeFlush)
            {
                return;
            }

            if (writer.ChunkIndex == 1)
            {
                Interlocked.Increment(ref chunk1EosAttempts);
                if (Volatile.Read(ref failChunk1Eos) == 1)
                {
                    Record("chunk1-eos-fail");
                    throw new IOException("C12 injected chunk1 EOS failure (pause probe).");
                }

                Record("chunk1-eos-ok");
            }
            else if (writer.ChunkIndex == 2)
            {
                Interlocked.Increment(ref chunk2EosAttempts);
                Record("chunk2-eos-ok");
            }
        };
        service.RecordingWriterCreationFault = (recordingId, segment, chunk) =>
            chunk == 2 && Volatile.Read(ref failSuccessorCreation) == 1
                ? new IOException("C12 successor creation failure (pause probe).")
                : null;

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(
                SinePcmSamples(960_000, 200)
                    .Concat(SinePcmSamples(4_000, 1_000))
                    .ToArray());
            Assert.Equal(1, Volatile.Read(ref chunk1EosAttempts));

            // Pause: chunk 1 EOS fails again, successor stays queued.
            Assert.False(service.Pause());
            Assert.Equal(WindowsRecordingPhase.Interrupted, service.CurrentState.Phase);
            _output.WriteLine(
                $"C12-PAUSE-ORDER afterPause chunk1Eos={Volatile.Read(ref chunk1EosAttempts)} "
                + $"chunk2Eos={Volatile.Read(ref chunk2EosAttempts)} events={EventsJoined()}");
            Assert.True(
                Volatile.Read(ref chunk1EosAttempts) >= 2,
                "chunk 1 EOS was not retried by Pause.");

            // Continue with chunk 1 still failing: the queued successor
            // must not be sealed (or even attempted) first.
            Assert.False(service.TryContinue());
            _output.WriteLine(
                $"C12-PAUSE-ORDER afterContinueFail chunk1Eos={Volatile.Read(ref chunk1EosAttempts)} "
                + $"chunk2Eos={Volatile.Read(ref chunk2EosAttempts)} events={EventsJoined()}");
            Assert.True(
                Volatile.Read(ref chunk1EosAttempts) >= 3,
                "continuation gave chunk 1 no seal attempt.");
            Assert.True(
                Volatile.Read(ref chunk2EosAttempts) == 0,
                $"continuation sealed the queued successor {Volatile.Read(ref chunk2EosAttempts)} time(s) before the earlier failed chunk 1.");

            // Chunk 1 recovered, successor creation failing: continuation
            // must seal chunk 1 in the same round, then surface the
            // creation failure without losing the queue.
            Volatile.Write(ref failChunk1Eos, 0);
            Volatile.Write(ref failSuccessorCreation, 1);
            var attemptsBefore = Volatile.Read(ref chunk1EosAttempts);
            Assert.False(service.TryContinue());
            _output.WriteLine(
                $"C12-PAUSE-ORDER afterContinueSuccessorFail chunk1Eos={Volatile.Read(ref chunk1EosAttempts)} "
                + $"events={EventsJoined()}");
            Assert.True(
                Volatile.Read(ref chunk1EosAttempts) > attemptsBefore,
                "chunk 1 received no seal attempt while successor creation failed.");

            // Clear faults: continuation succeeds and a final distinct
            // segment lands after the queued successor samples.
            Volatile.Write(ref failSuccessorCreation, 0);
            Assert.True(service.TryContinue());
            captures.Last.Emit(SinePcmSamples(4_000, 1_400));
            var result = await service.StopAsync();
            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(968_000L * sizeof(short), result.Wave.DataBytes);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingSegment)
                .ThenBy(material => material.RecordingChunkIndex)
                .ToArray();
            // Production save order is (RecordingSegment, RecordingChunkIndex):
            // the queued 1,000 Hz backlog belongs to (1,2) and the fresh
            // continuation segment is (2,1). Any ordering by chunk alone
            // would swap the two 4,000-sample tails.
            Assert.Equal(
                [(1, 1), (1, 2), (2, 1)],
                materials.Select(material => (
                    material.RecordingSegment!.Value,
                    material.RecordingChunkIndex!.Value)).ToArray());
            Assert.Equal(
                [960_000L, 4_000L, 4_000L],
                materials.Select(material => material.RecordingSamples!.Value));
            Assert.All(materials, material =>
                Assert.Equal(recordingId, material.RecordingId));
            var decodedChunks = new List<short[]>();
            var serials = new List<int>();
            foreach (var material in materials)
            {
                var file = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                var savedBytes = await File.ReadAllBytesAsync(file.AbsolutePath);
                var inspection = OpusOggInspector.Inspect(savedBytes);
                decodedChunks.Add(OpusRecordingProbe.Decode(savedBytes).Samples);
                serials.Add(inspection.Serial);
                var recomputedSha = Convert.ToHexString(
                    SHA256.HashData(savedBytes)).ToLowerInvariant();
                Assert.Equal(material.ContentSha256, recomputedSha);
                _output.WriteLine(
                    $"C12-PAUSE-ORDER-PIECE segment={material.RecordingSegment} "
                    + $"chunk={material.RecordingChunkIndex} samples={material.RecordingSamples} "
                    + $"serial={inspection.Serial} sha256={recomputedSha}");
            }

            Assert.Equal(3, serials.Distinct().Count());
            // Strict per-piece signal identity in production order:
            // (1,1)=200 Hz, (1,2)=queued 1,000 Hz, (2,1)=fresh 1,400 Hz.
            // Swapping the tails, duplicating either one, or substituting
            // a signal in the same bands all fail here.
            var pieceCrossings = decodedChunks
                .Select(chunk => CountSignChanges(chunk, 0, chunk.Length))
                .ToArray();
            Assert.Equal(
                [960_000, 4_000, 4_000],
                decodedChunks.Select(chunk => chunk.Length).ToArray());
            Assert.InRange(pieceCrossings[0], 20_000, 28_000);
            Assert.InRange(pieceCrossings[1], 490, 510);
            Assert.InRange(pieceCrossings[2], 690, 710);
            _output.WriteLine(
                $"C12-PAUSE-ORDER-SIGNAL pieces=(1,1):{pieceCrossings[0]},"
                + $"(1,2):{pieceCrossings[1]},(2,1):{pieceCrossings[2]} "
                + $"events={EventsJoined()} "
                + $"samples={string.Join("+", decodedChunks.Select(chunk => chunk.Length))}");
            Assert.Null(await service.StopAsync());
            Assert.Equal(3, (await store.LoadAsync(note.NoteId)).Materials.Count);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            OpusOggWriter.PageWriteObserver = null;
            await service.DisposeAsync();
        }
    }

    // Review 6311389304 Important 2: exactly 60.000 s leaves a zero-length
    // pending rollover. Consuming that queue must not create a successor
    // writer; the single sealed chunk persists directly. (The non-empty
    // 4,000-sample queue retry stays covered by
    // OpusStopFailedRetrySealsPendingRolloverAfterTwoCreationFailures.)
    [Fact]
    public async Task OpusExactSixtySecondEmptyRolloverQueueDoesNotBlockSingleChunkSave()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("恰六十秒空队列");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var creationAttempts = 0;
        service.RecordingWriterCreationFault = (recordingId, segment, chunk) =>
        {
            if (chunk != 2)
            {
                return null;
            }

            Interlocked.Increment(ref creationAttempts);
            return new IOException("C12 successor creation always fails (empty-queue probe).");
        };

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(SinePcmSamples(960_000, 200));
            Assert.Equal(TimeSpan.FromSeconds(60), service.CurrentState.Elapsed);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            var attemptsAfterCallback = Volatile.Read(ref creationAttempts);
            _output.WriteLine(
                $"C12-EMPTY-QUEUE afterCallback attempts={attemptsAfterCallback} "
                + $"elapsed={service.CurrentState.Elapsed}");

            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(960_000L * sizeof(short), result.Wave.DataBytes);
            Assert.Equal(TimeSpan.FromSeconds(60), result.Wave.Duration);
            var material = Assert.Single(result.Note.Materials);
            Assert.Equal(recordingId, material.RecordingId);
            Assert.Equal(960_000L, material.RecordingSamples!.Value);
            Assert.Equal("audio/ogg", material.MediaType);
            var file = await store.ResolveMaterialFileAsync(
                note.NoteId,
                material.MaterialId);
            var savedBytes = await File.ReadAllBytesAsync(file.AbsolutePath);
            var inspection = OpusOggInspector.Inspect(savedBytes);
            var decoded = OpusRecordingProbe.Decode(savedBytes);
            Assert.True(inspection.HasEos);
            Assert.Single(inspection.Pages, page => page.Eos);
            Assert.Equal(960_000L, inspection.ValidSamples);
            Assert.Equal(960_000, decoded.Samples.Length);
            Assert.Equal(
                material.ContentSha256,
                Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant());
            _output.WriteLine(
                $"C12-EMPTY-QUEUE result attempts={Volatile.Read(ref creationAttempts)} "
                + $"attemptsAfterCallback={attemptsAfterCallback} "
                + $"materials=1 dataBytes={result.Wave.DataBytes}");
            Assert.Null(await service.StopAsync());
            Assert.Single((await store.LoadAsync(note.NoteId)).Materials);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(15_681)]
    [InlineData(15_521)]
    public async Task OpusPartialFrameBoundariesKeepMonotonicGranulesAndExactCoverage(
        int sampleCount)
    {
        var path = Path.Combine(_root, "partial-frame-" + sampleCount + ".opus");
        byte[] bytes;
        using (var writer = new OpusOggWriter(
                   path,
                   Guid.NewGuid(),
                   Guid.NewGuid(),
                   recordingNumber: 1,
                   recordingSegment: 1,
                   chunkIndex: 1,
                   startSourceSample: 0,
                   writeManifest: false))
        {
            writer.Append(PcmSamples(sampleCount));
            var result = writer.Complete();
            Assert.Equal(sampleCount * sizeof(short), result.DataBytes);
            bytes = await File.ReadAllBytesAsync(path);
        }

        var inspection = OpusOggInspector.Inspect(bytes);
        var decoded = OpusRecordingProbe.Decode(bytes);

        Assert.Equal(
            Enumerable.Range(0, inspection.Pages.Count).ToArray(),
            inspection.Pages.Select(page => page.Sequence).ToArray());
        Assert.All(inspection.Pages, page =>
            Assert.Equal(inspection.Serial, page.Serial));
        var previousEnd = 0L;
        foreach (var page in inspection.Pages)
        {
            Assert.Equal(previousEnd, page.SourceStartSample);
            Assert.True(
                page.SourceEndSample >= previousEnd,
                $"page {page.Sequence} granule regressed from {previousEnd} to {page.SourceEndSample}");
            Assert.InRange(page.SourceEndSample, previousEnd, sampleCount);
            previousEnd = page.SourceEndSample;
        }

        Assert.True(inspection.HasEos);
        Assert.True(inspection.Pages[^1].Eos);
        Assert.Equal(sampleCount, inspection.ValidSamples);
        Assert.Equal(sampleCount, decoded.Samples.Length);
        _output.WriteLine(
            $"C12-PARTIAL-FRAME samples={sampleCount} pages={inspection.Pages.Count} "
            + $"valid={inspection.ValidSamples} decoded={decoded.Samples.Length} "
            + $"sha256={Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()}");
    }

    [Fact]
    public async Task RecoveryAfterCommittedTailMaterialReusesSingleMaterialBeforeInterruptedMarker()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("恢复提交中断的幂等重入");
        var recordingsRoot = Path.Combine(_root, "recordings");
        Directory.CreateDirectory(recordingsRoot);
        var recordingId = Guid.NewGuid();
        var sourcePath = Path.Combine(recordingsRoot, "recovery-idempotency.opus");
        using (var writer = new OpusOggWriter(
                   sourcePath,
                   note.NoteId,
                   recordingId,
                   recordingNumber: 1,
                   recordingSegment: 1,
                   chunkIndex: 1,
                   startSourceSample: 0))
        {
            writer.Append(PcmSamples(8_000));
        }

        var service = new WindowsRecordingService(
            store,
            new FakeCaptureFactory(() =>
                throw new InvalidOperationException("恢复测试不应打开采集设备。")),
            recordingsRoot,
            useOpus: true);
        var failBeforeMarker = 1;
        service.RecoveryAfterMaterialsCommitted = manifest =>
        {
            if (manifest.RecordingId == recordingId
                && Interlocked.Exchange(ref failBeforeMarker, 0) == 1)
            {
                throw new IOException(
                    "C12 injected failure after material commit and before marker.");
            }
        };

        try
        {
            var first = await service.RecoverInterruptedRecordingsAsync();
            Assert.Contains(first.Items, item =>
                item.RecordingId == recordingId
                && item.Status == RecordingRecoveryItemStatus.Failed);
            var firstNote = await store.LoadAsync(note.NoteId);
            var firstMaterial = Assert.Single(firstNote.Materials);
            var firstSha = firstMaterial.ContentSha256;

            var second = await service.RecoverInterruptedRecordingsAsync();
            var recovered = Assert.Single(second.Items, item =>
                item.RecordingId == recordingId);
            Assert.Equal(RecordingRecoveryItemStatus.Recovered, recovered.Status);
            var secondNote = await store.LoadAsync(note.NoteId);
            var secondMaterial = Assert.Single(secondNote.Materials);
            Assert.Equal(firstMaterial.MaterialId, secondMaterial.MaterialId);
            Assert.Equal(firstSha, secondMaterial.ContentSha256);
            Assert.NotNull(secondNote.InterruptedRecording);
            Assert.Equal(
                secondMaterial.RecordingSegment.GetValueOrDefault() + 1,
                secondNote.InterruptedRecording!.NextRecordingSegment);

            var third = await service.RecoverInterruptedRecordingsAsync();
            Assert.Empty(third.Items);
            var thirdNote = await store.LoadAsync(note.NoteId);
            Assert.Equal(
                firstMaterial.MaterialId,
                Assert.Single(thirdNote.Materials).MaterialId);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
            _output.WriteLine(
                $"C12-RECOVERY-IDEMPOTENT note={note.NoteId} recording={recordingId} "
                + $"material={firstMaterial.MaterialId} sha256={firstSha}");
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusWriterCompleteFaultRetainsSessionAndRetrySealsInSameProcess()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("封口故障重试");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var failComplete = 1;
        service.RecordingWriterDecorator = writer => new CompleteFaultWriter(
            writer,
            () => Interlocked.Exchange(ref failComplete, 0) == 1);

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(PcmSamples(8_000));

            var firstFailure = await Assert.ThrowsAsync<IOException>(
                () => service.StopAsync());

            Assert.Contains("封口异常", firstFailure.Message);
            Assert.Equal(WindowsRecordingPhase.StopFailed, service.CurrentState.Phase);
            Assert.True(service.IsRecording);
            Assert.Equal(note.NoteId, service.CurrentNoteId);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            Assert.Equal(TimeSpan.FromMilliseconds(500), service.CurrentState.Elapsed);

            var unsealedPath = Assert.Single(
                Directory.EnumerateFiles(recordingsRoot, "*.opus"));
            var unsealed = OpusOggInspector.Inspect(
                await ReadSharedBytesAsync(unsealedPath));
            Assert.False(unsealed.HasEos);
            Assert.True(File.Exists(unsealedPath + ".pcm"));

            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(note.NoteId, result.NoteId);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(16_000L, result.Wave.DataBytes);
            var material = Assert.Single(result.Note.Materials);
            Assert.Equal(LocalNoteMaterialKind.Recording, material.Kind);
            Assert.Equal(recordingId, material.RecordingId);
            Assert.Equal(8_000L, material.RecordingSamples);
            Assert.Equal("audio/ogg", material.MediaType);

            var saved = await store.ResolveMaterialFileAsync(
                note.NoteId,
                material.MaterialId);
            var savedBytes = await File.ReadAllBytesAsync(saved.AbsolutePath);
            var sealedInspection = OpusOggInspector.Inspect(savedBytes);
            Assert.True(sealedInspection.HasEos);
            Assert.Equal(8_000L, sealedInspection.ValidSamples);
            Assert.Equal(8_000, OpusRecordingProbe.Decode(savedBytes).Samples.Length);
            var sha = Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant();
            _output.WriteLine(
                $"C12-WRITER-FAULT note={note.NoteId} recording={recordingId} "
                + $"material={material.MaterialId} samples={sealedInspection.ValidSamples} "
                + $"sha256={sha} phase={service.CurrentState.Phase}");

            Assert.Null(await service.StopAsync());
            Assert.Single((await store.LoadAsync(note.NoteId)).Materials);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
        }
        finally
        {
            await service.DisposeAsync();
        }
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
        Assert.Equal(8, result.Wave.DataBytes);
        Assert.Equal(2, result.Note.Materials.Count);
        Assert.Equal([1, 2], result.Note.Materials.Select(material => material.RecordingSegment));
        Assert.Equal(1, service.CurrentState.SegmentNumber);
    }

    [Fact]
    public async Task OpusPauseSealsCurrentOggThenContinueStartsNewSerialInSameRecording()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("暂停封口与续录");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);
            captures.Last.Emit(PcmSamples(8_000));

            Assert.True(service.Pause());
            Assert.Equal(WindowsRecordingPhase.Suspended, service.CurrentState.Phase);
            Assert.Equal(TimeSpan.FromMilliseconds(500), service.CurrentState.Elapsed);

            var pausedPath = Assert.Single(
                Directory.EnumerateFiles(recordingsRoot, "*.opus"));
            var pausedBytes = await File.ReadAllBytesAsync(pausedPath);
            var pausedInspection = OpusOggInspector.Inspect(pausedBytes);
            Assert.True(pausedInspection.HasEos);
            Assert.Equal(8_000L, pausedInspection.ValidSamples);
            Assert.True(
                RecordingRecoveryFiles.TryReadManifest(
                    pausedPath + RecordingRecoveryFiles.ManifestSuffix,
                    out var pausedManifest,
                    out var manifestError),
                manifestError);
            Assert.NotNull(pausedManifest);
            Assert.True(pausedManifest.Finalized);
            Assert.Equal(8_000L, pausedManifest.ReceivedSamples);
            Assert.Equal(8_000L, pausedManifest.SourceSamples);
            Assert.Equal(0L, pausedManifest.TailSamples);
            var pausedSerial = pausedInspection.Serial;
            var pausedSha = Convert.ToHexString(SHA256.HashData(pausedBytes)).ToLowerInvariant();

            await Task.Delay(150);
            Assert.Equal(TimeSpan.FromMilliseconds(500), service.CurrentState.Elapsed);

            Assert.True(service.TryContinue());
            Assert.Equal(WindowsRecordingPhase.Recording, service.CurrentState.Phase);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            captures.Last.Emit(PcmSamples(4_000));
            var result = await service.StopAsync();

            Assert.NotNull(result);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(24_000L, result.Wave.DataBytes);
            Assert.Equal(TimeSpan.FromMilliseconds(750), result.Wave.Duration);
            var materials = result.Note.Materials
                .OrderBy(material => material.RecordingSegment)
                .ToArray();
            Assert.Equal(2, materials.Length);
            Assert.All(materials, material =>
                Assert.Equal(recordingId, material.RecordingId));
            Assert.Equal(
                [1, 2],
                materials.Select(material => material.RecordingSegment!.Value));
            Assert.Equal(
                [1, 1],
                materials.Select(material => material.RecordingChunkIndex!.Value));
            Assert.Equal(
                [8_000L, 4_000L],
                materials.Select(material => material.RecordingSamples!.Value));

            var serials = new List<int>();
            var decodedSamples = new List<int>();
            foreach (var material in materials)
            {
                var file = await store.ResolveMaterialFileAsync(
                    note.NoteId,
                    material.MaterialId);
                var bytes = await File.ReadAllBytesAsync(file.AbsolutePath);
                var inspection = OpusOggInspector.Inspect(bytes);
                Assert.True(inspection.HasEos);
                serials.Add(inspection.Serial);
                decodedSamples.Add(OpusRecordingProbe.Decode(bytes).Samples.Length);
            }

            Assert.NotEqual(serials[0], serials[1]);
            Assert.Equal([8_000, 4_000], decodedSamples);
            _output.WriteLine(
                $"C12-PAUSE-SEAL note={note.NoteId} recording={recordingId} "
                + $"pausedSerial={pausedSerial} pausedSha256={pausedSha} "
                + $"resumedSerial={serials[1]} samples=8000+4000 total=12000");

            Assert.Empty(Directory.EnumerateFiles(recordingsRoot));
            Assert.Empty((await service.RecoverInterruptedRecordingsAsync()).Items);
            Assert.Equal(2, (await store.LoadAsync(note.NoteId)).Materials.Count);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task WaveformPeaksUseCurrentPcmAndClearAcrossPauseResumeAndStop()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("录音波形");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            Assert.NotNull(recordingId);

            captures.Last.Emit(SinePcmSamples(1_600, 440, amplitude: 12_000));
            var firstPeaks = service.CurrentState.WaveformPeaks;
            var firstPeak = Assert.Single(firstPeaks);
            Assert.InRange(firstPeak, 0.35, 0.37);

            Assert.True(service.Pause());
            Assert.Empty(service.CurrentState.WaveformPeaks);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);

            Assert.True(service.TryContinue());
            captures.Last.Emit(SinePcmSamples(1_600, 440, amplitude: 3_000));
            var resumedPeak = Assert.Single(service.CurrentState.WaveformPeaks);
            Assert.True(resumedPeak < firstPeak);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);

            await service.StopAsync();
            Assert.Empty(service.CurrentState.WaveformPeaks);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task RecordingActionsRejectAStaleSessionId()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("录音会话绑定");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        try
        {
            await service.StartAsync(note.NoteId);
            var staleRecordingId = service.CurrentState.RecordingId;
            Assert.NotNull(staleRecordingId);
            captures.Last.Emit(PcmSamples(1_600));
            Assert.NotNull(await service.StopAsync());

            await service.StartAsync(note.NoteId);
            var currentRecordingId = service.CurrentState.RecordingId;
            Assert.NotNull(currentRecordingId);
            Assert.NotEqual(staleRecordingId, currentRecordingId);

            Assert.False(service.Pause(staleRecordingId));
            Assert.Null(await service.StopSessionAsync(staleRecordingId.Value));
            Assert.Equal(currentRecordingId, service.CurrentState.RecordingId);
            Assert.True(service.IsRecording);

            Assert.True(service.Pause(currentRecordingId));
            Assert.False(service.TryContinue(staleRecordingId));
            Assert.Equal(WindowsRecordingPhase.Suspended, service.CurrentState.Phase);
            Assert.True(service.TryContinue(currentRecordingId));
            Assert.Equal(currentRecordingId, service.CurrentState.RecordingId);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task ElapsedTracksCapturedPcmSamplesAcrossPauseAndResume()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("样本时钟");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);
        var recordingId = service.CurrentState.RecordingId;
        Assert.NotNull(recordingId);

        await Task.Delay(300);

        Assert.Equal(TimeSpan.Zero, service.CurrentState.Elapsed);

        var firstCapture = captures.Last;
        firstCapture.Emit(PcmSamples(1_600));

        Assert.Equal(TimeSpan.FromMilliseconds(100), service.CurrentState.Elapsed);
        Assert.True(service.CurrentState.PeakLevel > 0);
        Assert.True(service.Pause());
        Assert.Equal(1, firstCapture.StopCount);
        var frozenElapsed = service.CurrentState.Elapsed;

        await Task.Delay(300);
        firstCapture.Emit(PcmSamples(1_600));

        Assert.Equal(frozenElapsed, service.CurrentState.Elapsed);
        Assert.Equal(recordingId, service.CurrentState.RecordingId);
        Assert.Equal(note.NoteId, service.CurrentNoteId);
        Assert.Equal(0, service.CurrentState.PeakLevel);

        Assert.True(service.TryContinue());

        await Task.Delay(300);

        Assert.Equal(frozenElapsed, service.CurrentState.Elapsed);
        Assert.Equal(recordingId, service.CurrentState.RecordingId);
        Assert.Equal(note.NoteId, service.CurrentNoteId);
        Assert.Equal(0, service.CurrentState.PeakLevel);
        Assert.Equal(0, captures.Last.StopCount);

        captures.Last.Emit(PcmSamples(3_200));

        Assert.Equal(TimeSpan.FromMilliseconds(300), service.CurrentState.Elapsed);
        Assert.True(service.CurrentState.PeakLevel > 0);

        var result = await service.StopAsync();

        Assert.NotNull(result);
        Assert.Equal(recordingId, result.RecordingId);
        Assert.Equal(note.NoteId, result.NoteId);
        Assert.Equal(9_600, result.Wave.DataBytes);
        Assert.Equal(TimeSpan.FromMilliseconds(300), result.Wave.Duration);
        Assert.Equal(TimeSpan.FromMilliseconds(300), service.CurrentState.Elapsed);
        Assert.Equal(
            [1, 2],
            result.Note.Materials.Select(material => material.RecordingSegment));

        var readBackBytes = 0L;
        var readBackDuration = TimeSpan.Zero;
        foreach (var material in result.Note.Materials)
        {
            var file = await store.ResolveMaterialFileAsync(note.NoteId, material.MaterialId);
            var bytes = await File.ReadAllBytesAsync(file.AbsolutePath);
            var dataBytes = BitConverter.ToInt32(bytes, 40);
            Assert.Equal(44 + dataBytes, bytes.Length);
            readBackBytes += dataBytes;
            readBackDuration += TimeSpan.FromTicks(
                dataBytes * TimeSpan.TicksPerSecond / (16_000 * 2));
        }

        Assert.Equal(9_600, readBackBytes);
        Assert.Equal(TimeSpan.FromMilliseconds(300), readBackDuration);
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
        Assert.Equal(1, material.RecordingSegment);
        Assert.Equal(1, service.CurrentState.SegmentNumber);
    }

    [Fact]
    public async Task WakeStartFailureWithoutPreSleepAudioUploadsContiguousSegmentOneManifest()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("首段无音频后唤醒失败并上传");
        var captures = new SyntheticCaptureFactory(failAfter: 1, failOnlyOnce: true);
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);
        var recordingId = service.CurrentState.RecordingId;
        var versionBeforeStop = note.CurrentVersionId;
        Assert.True(service.Suspend());
        service.Resume();
        Assert.Equal(WindowsRecordingPhase.Interrupted, service.CurrentState.Phase);

        Assert.True(service.TryContinue());
        captures.Last.Emit([0, 0, 0, 32]);
        var result = await service.StopAsync();

        Assert.NotNull(result);
        Assert.Equal(recordingId, result.RecordingId);
        var material = Assert.Single(result.Note.Materials);
        Assert.Equal(LocalNoteMaterialKind.Recording, material.Kind);
        Assert.Equal(1, material.RecordingSegment);
        Assert.Equal(versionBeforeStop, result.Note.CurrentVersionId);
        Assert.Single(await store.ListVersionsAsync(note.NoteId));

        var finished = await store.FinalizeAsync(
            note.NoteId,
            result.Note.Title,
            result.Note.Markdown);
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, finished.CurrentVersionId);

        AssertRecordingManifestHasOneChunkPerSegmentStartingAtOne(bundle, expectedSegments: [1]);
    }

    [Fact]
    public async Task WakeStartFailurePreservesPartiallyWrittenAudioBeforeManualContinue()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("唤醒启动失败前收到部分音频");
        var captures = new PartialStartFailureCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);
        var recordingId = service.CurrentState.RecordingId;
        Assert.True(service.Suspend());
        service.Resume();
        Assert.Equal(WindowsRecordingPhase.Interrupted, service.CurrentState.Phase);

        Assert.True(service.TryContinue());
        captures.Last.Emit([0, 0, 0, 64]);
        var result = await service.StopAsync();

        Assert.NotNull(result);
        Assert.Equal(recordingId, result.RecordingId);
        Assert.Equal(8, result.Wave.DataBytes);
        Assert.Equal(
            [LocalNoteMaterialKind.Recording, LocalNoteMaterialKind.RecordingSegment],
            result.Note.Materials.Select(material => material.Kind));
        Assert.Equal([1, 2], result.Note.Materials.Select(material => material.RecordingSegment));

        var finished = await store.FinalizeAsync(
            note.NoteId,
            result.Note.Title,
            result.Note.Markdown);
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(note.NoteId, finished.CurrentVersionId);

        AssertRecordingManifestHasOneChunkPerSegmentStartingAtOne(bundle, expectedSegments: [1, 2]);
    }

    [Fact]
    public async Task RepeatedEmptyContinuationsReuseSegmentOneWithoutNewVersion()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("重复空续录");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));

        await service.StartAsync(note.NoteId);
        var recordingId = service.CurrentState.RecordingId;
        var versionBeforeStop = note.CurrentVersionId;
        Assert.True(service.Pause());
        Assert.True(service.TryContinue());
        Assert.True(service.Pause());
        Assert.True(service.TryContinue());
        captures.Last.Emit([0, 0, 0, 32]);
        var result = await service.StopAsync();

        Assert.NotNull(result);
        Assert.Equal(recordingId, result.RecordingId);
        var material = Assert.Single(result.Note.Materials);
        Assert.Equal(1, material.RecordingSegment);
        Assert.Equal(versionBeforeStop, result.Note.CurrentVersionId);
        Assert.Single(await store.ListVersionsAsync(note.NoteId));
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

    [Fact]
    public async Task StopAndWakeConcurrencySealsOnceAndDisablesPauseAndContinue()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("并发停止");
        var recordingsRoot = Path.Combine(_root, "recordings");
        var capture = new BlockingStopCapture();
        var captures = new FakeCaptureFactory(() => capture);
        var service = new WindowsRecordingService(store, captures, recordingsRoot);

        await service.StartAsync(note.NoteId);
        var recordingId = service.CurrentState.RecordingId;
        capture.Emit([0, 0, 0, 32]);

        var firstStop = Task.Run(async () => await service.StopAsync());
        try
        {
            await capture.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(WindowsRecordingPhase.Stopping, service.CurrentState.Phase);
            Assert.True(service.CurrentState.IsRecording);
            Assert.False(service.Pause());
            Assert.False(service.TryContinue());
            service.Resume();
            Assert.Equal(WindowsRecordingPhase.Stopping, service.CurrentState.Phase);
            var blockedStart = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.StartAsync(note.NoteId));
            Assert.Contains("已有录音正在进行", blockedStart.Message, StringComparison.Ordinal);

            var joinedStop = service.StopAsync();
            capture.ReleaseStop.TrySetResult();

            var first = await firstStop;
            var joined = await joinedStop;
            Assert.NotNull(first);
            Assert.NotNull(joined);
            Assert.Same(first, joined);
            Assert.Equal(recordingId, first.RecordingId);
            Assert.Equal(4, first.Wave.DataBytes);
            Assert.Single(first.Note.Materials);
            Assert.Equal(1, first.Note.Materials[0].RecordingSegment);
            Assert.Equal(WindowsRecordingPhase.Completed, service.CurrentState.Phase);
            Assert.False(service.IsRecording);
            Assert.Single(await store.ListVersionsAsync(note.NoteId));
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot, "*.wav"));
            Assert.Equal(1, captures.CreatedCount);
        }
        finally
        {
            capture.ReleaseStop.TrySetResult();
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task StopReservedDuringWakeContinuationKeepsStoppingAndSealsPreSleepAudioOnce()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("唤醒与停止交错");
        var recordingsRoot = Path.Combine(_root, "recordings");
        var captures = new WakeRaceCaptureFactory();
        var service = new WindowsRecordingService(store, captures, recordingsRoot);

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            captures.First.Emit([0, 0, 0, 32]);
            Assert.True(service.Suspend());

            var wake = Task.Run(service.Resume);
            await captures.Second.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var stop = Task.Run(async () => await service.StopAsync());
            Assert.True(SpinWait.SpinUntil(
                () => service.CurrentState.Phase == WindowsRecordingPhase.Stopping,
                TimeSpan.FromSeconds(10)));
            Assert.False(service.Pause());
            Assert.False(service.TryContinue());
            var blockedStart = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.StartAsync(note.NoteId));
            Assert.Contains("已有录音正在进行", blockedStart.Message, StringComparison.Ordinal);

            captures.Second.ReleaseStart.TrySetResult();
            var result = await stop;
            await wake;

            Assert.NotNull(result);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(4, result.Wave.DataBytes);
            var material = Assert.Single(result.Note.Materials);
            Assert.Equal(recordingId, material.RecordingId);
            Assert.Equal(1, material.RecordingSegment);
            Assert.Equal(WindowsRecordingPhase.Completed, service.CurrentState.Phase);
            Assert.Equal(1, service.CurrentState.SegmentNumber);
            Assert.Single(await store.ListVersionsAsync(note.NoteId));
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot, "*.wav"));
        }
        finally
        {
            captures.Second.ReleaseStart.TrySetResult();
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task StopFailureRetainsPcmAndSessionThenRetrySavesOnceWithoutDuplicateNumberOrVersion()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("停止失败重试");
        var recordingsRoot = Path.Combine(_root, "recordings");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(store, captures, recordingsRoot);

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            var userRecordingNumber = service.CurrentState.SegmentNumber;
            captures.Last.Emit([0, 0, 0, 32]);

            var notePath = Path.Combine(
                store.Root,
                "notes",
                note.NoteId.ToString("N"),
                "note.json");
            var noteBackup = notePath + ".stop-failure";
            File.Move(notePath, noteBackup);
            try
            {
                var failure = await Assert.ThrowsAsync<IOException>(() => service.StopAsync());

                Assert.Contains("可重试保存", failure.Message, StringComparison.Ordinal);
                Assert.Equal(WindowsRecordingPhase.StopFailed, service.CurrentState.Phase);
                Assert.True(service.IsRecording);
                Assert.Equal(note.NoteId, service.CurrentNoteId);
                Assert.Equal(recordingId, service.CurrentState.RecordingId);
                Assert.Equal(userRecordingNumber, service.CurrentState.SegmentNumber);
                Assert.Contains("可重试保存", service.CurrentState.Error, StringComparison.Ordinal);
                Assert.False(service.Pause());
                Assert.False(service.TryContinue());
                service.Resume();
                Assert.Equal(WindowsRecordingPhase.StopFailed, service.CurrentState.Phase);
                var blockedStart = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => service.StartAsync(note.NoteId));
                Assert.Contains("重试保存", blockedStart.Message, StringComparison.Ordinal);
                Assert.Single(Directory.EnumerateFiles(recordingsRoot, "*.wav"));
                Assert.Single(await store.ListVersionsAsync(note.NoteId));
            }
            finally
            {
                if (File.Exists(noteBackup) && !File.Exists(notePath))
                {
                    File.Move(noteBackup, notePath);
                }
            }

            var retried = await service.StopAsync();

            Assert.NotNull(retried);
            Assert.Equal(recordingId, retried.RecordingId);
            Assert.Equal(userRecordingNumber, service.CurrentState.SegmentNumber);
            var material = Assert.Single(retried.Note.Materials);
            Assert.Equal(LocalNoteMaterialKind.Recording, material.Kind);
            Assert.Equal(recordingId, material.RecordingId);
            Assert.Equal(1, material.RecordingSegment);
            Assert.Equal(WindowsRecordingPhase.Completed, service.CurrentState.Phase);
            Assert.False(service.IsRecording);
            Assert.Empty(Directory.EnumerateFiles(recordingsRoot, "*.wav"));
            Assert.Single(await store.ListVersionsAsync(note.NoteId));

            await service.StartAsync(note.NoteId);
            Assert.Equal(userRecordingNumber + 1, service.CurrentState.SegmentNumber);
            captures.Last.Emit([0, 0, 0, 64]);
            var second = await service.StopAsync();

            Assert.NotNull(second);
            Assert.Equal(2, second.Note.Materials.Count);
            Assert.Equal(
                2,
                second.Note.Materials
                    .Select(material => material.RecordingId)
                    .Distinct()
                    .Count());
            Assert.Single(await store.ListVersionsAsync(note.NoteId));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task StartAsyncRefusesBelow64MiBWithoutCreatingCapture()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("空间不足开始");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        var probeCalls = 0;
        service.AvailableBytesProvider = _ =>
        {
            Interlocked.Increment(ref probeCalls);
            return (64L * 1024 * 1024) - 1;
        };
        WindowsRecordingState? published = null;
        service.StateChanged += (_, state) => published = state;

        try
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.StartAsync(note.NoteId));

            Assert.Contains("63.9 MiB", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("64.0 MiB", exception.Message, StringComparison.Ordinal);
            Assert.Contains("64 MiB", exception.Message, StringComparison.Ordinal);
            Assert.Contains("管理存储", exception.Message, StringComparison.Ordinal);
            Assert.Equal(0, captures.CreatedCount);
            Assert.False(service.CurrentState.IsRecording);
            Assert.False(service.IsRecording);
            Assert.Equal(1, Volatile.Read(ref probeCalls));
            var state = service.CurrentState;
            Assert.Contains("63.9 MiB", published?.Notice ?? "", StringComparison.Ordinal);
            Assert.Contains("63.9 MiB", published?.Error ?? "", StringComparison.Ordinal);
            Assert.Contains("管理存储", published?.Notice ?? "", StringComparison.Ordinal);
            Assert.Contains("63.9 MiB", state.Error ?? "", StringComparison.Ordinal);
            Assert.Contains("管理存储", state.Error ?? "", StringComparison.Ordinal);
            _output.WriteLine($"C19-START-REFUSED probe={Volatile.Read(ref probeCalls)} msg={exception.Message}");
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task StartAsyncAllowsExactly64MiB()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("空间刚好");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        service.AvailableBytesProvider = _ => 64L * 1024 * 1024;

        try
        {
            await service.StartAsync(note.NoteId);

            Assert.True(service.IsRecording);
            Assert.Equal(1, captures.CreatedCount);
            await service.StopAsync();
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task ContinueInterruptedRecordingRefusesBelow64MiB()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("空间不足续录");
        var recordingId = Guid.NewGuid();
        await store.UpsertInterruptedRecordingAsync(
            note.NoteId,
            new LocalNoteInterruptedRecording(
                recordingId,
                RecordingNumber: 1,
                NextRecordingSegment: 2,
                InterruptedAt: DateTimeOffset.UtcNow,
                Reason: "test interrupted"));
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        var probeCalls = 0;
        service.AvailableBytesProvider = _ =>
        {
            Interlocked.Increment(ref probeCalls);
            return 32L * 1024 * 1024;
        };

        try
        {
            Assert.False(await service.ContinueInterruptedRecordingAsync(note.NoteId));
            Assert.Equal(1, Volatile.Read(ref probeCalls));

            Assert.Equal(0, captures.CreatedCount);
            Assert.False(service.IsRecording);
            var reloaded = await store.LoadAsync(note.NoteId);
            Assert.Contains(reloaded.EffectiveInterruptedRecordings,
                item => item.RecordingId == recordingId);
            var state = service.CurrentState;
            var text = $"{state.Notice} {state.Error}";
            Assert.Contains("32.0 MiB，继续录音至少需要 64 MiB", text, StringComparison.Ordinal);
            Assert.Contains("64 MiB", text, StringComparison.Ordinal);
            Assert.Contains("管理存储", text, StringComparison.Ordinal);
            _output.WriteLine($"C19-CONTINUE-REFUSED text={text}");
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task TryContinueRefusesBelow64MiB()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("空间不足继续");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        service.AvailableBytesProvider = _ => 1024L * 1024 * 1024;

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            captures.Last.Emit([0, 0, 0, 32]);
            Assert.True(service.Pause());
            Assert.Equal(1, captures.CreatedCount);

            var refusalProbeCalls = 0;
            service.AvailableBytesProvider = _ =>
            {
                Interlocked.Increment(ref refusalProbeCalls);
                return 63L * 1024 * 1024;
            };
            Assert.False(service.TryContinue());
            Assert.Equal(1, Volatile.Read(ref refusalProbeCalls));

            Assert.Equal(1, captures.CreatedCount);
            Assert.Equal(WindowsRecordingPhase.Suspended, service.CurrentState.Phase);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            var state = service.CurrentState;
            var text = $"{state.Notice} {state.Error}";
            Assert.Contains("63.0 MiB，继续录音至少需要 64 MiB", text, StringComparison.Ordinal);
            Assert.Contains("64 MiB", text, StringComparison.Ordinal);
            Assert.Contains("管理存储", text, StringComparison.Ordinal);

            var resumeProbeCalls = 0;
            service.AvailableBytesProvider = _ =>
            {
                Interlocked.Increment(ref resumeProbeCalls);
                return 1024L * 1024 * 1024;
            };
            Assert.True(service.TryContinue());
            Assert.Equal(1, Volatile.Read(ref resumeProbeCalls));
            Assert.Equal(2, captures.CreatedCount);
            var result = await service.StopAsync();
            Assert.NotNull(result);
            _output.WriteLine($"C19-TRYCONTINUE-REFUSED text={text}");
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task ResumeRefusesBelow64MiB()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("空间不足恢复");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        service.AvailableBytesProvider = _ => 1024L * 1024 * 1024;

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            captures.Last.Emit([0, 0, 0, 32]);
            Assert.True(service.Suspend());
            Assert.Equal(1, captures.CreatedCount);

            var refusalProbeCalls = 0;
            service.AvailableBytesProvider = _ =>
            {
                Interlocked.Increment(ref refusalProbeCalls);
                return 10L * 1024 * 1024;
            };
            service.Resume();
            Assert.Equal(1, Volatile.Read(ref refusalProbeCalls));

            Assert.Equal(1, captures.CreatedCount);
            Assert.Equal(WindowsRecordingPhase.Suspended, service.CurrentState.Phase);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            var state = service.CurrentState;
            var text = $"{state.Notice} {state.Error}";
            Assert.Contains("10.0 MiB，恢复录音至少需要 64 MiB", text, StringComparison.Ordinal);
            Assert.Contains("64 MiB", text, StringComparison.Ordinal);
            Assert.Contains("管理存储", text, StringComparison.Ordinal);
            Assert.False(state.IsRecording && state.Phase == WindowsRecordingPhase.Resumed);

            var resumeProbeCalls = 0;
            service.AvailableBytesProvider = _ =>
            {
                Interlocked.Increment(ref resumeProbeCalls);
                return 1024L * 1024 * 1024;
            };
            service.Resume();
            Assert.Equal(1, Volatile.Read(ref resumeProbeCalls));
            Assert.Equal(2, captures.CreatedCount);
            Assert.Equal(WindowsRecordingPhase.Resumed, service.CurrentState.Phase);
            var result = await service.StopAsync();
            Assert.NotNull(result);
            _output.WriteLine($"C19-RESUME-REFUSED text={text}");
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task NoSpaceProbeAfterRecordingStarts()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("录音中不探空间");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        var probeCalls = 0;
        service.AvailableBytesProvider = _ =>
        {
            Interlocked.Increment(ref probeCalls);
            return 1024L * 1024 * 1024;
        };

        try
        {
            await service.StartAsync(note.NoteId);
            Assert.Equal(1, Volatile.Read(ref probeCalls));

            service.AvailableBytesProvider = _ =>
            {
                Interlocked.Increment(ref probeCalls);
                throw new InvalidOperationException("空间探针不应在录音中被调用。");
            };
            captures.Last.Emit([0, 0, 0, 32, 0, 128, 0, 0]);
            _ = service.CurrentState;
            await Task.Delay(1200);

            Assert.True(service.IsRecording);
            Assert.Equal(WindowsRecordingPhase.Recording, service.CurrentState.Phase);
            Assert.Equal(1, Volatile.Read(ref probeCalls));
            var result = await service.StopAsync();
            Assert.NotNull(result);
            Assert.Equal(1, Volatile.Read(ref probeCalls));
            _output.WriteLine($"C19-NO-POLL probe={Volatile.Read(ref probeCalls)}");
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task WriteFailureStillUsesExistingStopFailedPath()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("空间充足写盘故障");
        var captures = new SyntheticCaptureFactory();
        var recordingsRoot = Path.Combine(_root, "recordings");
        var service = new WindowsRecordingService(
            store,
            captures,
            recordingsRoot,
            useOpus: true);
        var probeCalls = 0;
        service.AvailableBytesProvider = _ =>
        {
            Interlocked.Increment(ref probeCalls);
            return 1024L * 1024 * 1024;
        };
        var failComplete = 1;
        service.RecordingWriterDecorator = writer => new CompleteFaultWriter(
            writer,
            () => Interlocked.Exchange(ref failComplete, 0) == 1);

        try
        {
            await service.StartAsync(note.NoteId);
            var recordingId = service.CurrentState.RecordingId;
            captures.Last.Emit(PcmSamples(8_000));
            Assert.Equal(1, Volatile.Read(ref probeCalls));

            var firstFailure = await Assert.ThrowsAsync<IOException>(
                () => service.StopAsync());

            Assert.Contains("封口异常", firstFailure.Message, StringComparison.Ordinal);
            Assert.Equal(WindowsRecordingPhase.StopFailed, service.CurrentState.Phase);
            Assert.True(service.IsRecording);
            Assert.Equal(recordingId, service.CurrentState.RecordingId);
            Assert.Equal(1, Volatile.Read(ref probeCalls));

            var result = await service.StopAsync();
            Assert.NotNull(result);
            Assert.Equal(recordingId, result.RecordingId);
            Assert.Equal(1, Volatile.Read(ref probeCalls));
            _output.WriteLine($"C19-WRITE-FAILURE probe={Volatile.Read(ref probeCalls)} phase=StopFailed-then-Completed");
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public void OpenStorageManagementUsesSettingsUri()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var service = new WindowsRecordingService(
            store,
            new SyntheticCaptureFactory(),
            Path.Combine(_root, "recordings"));
        System.Diagnostics.ProcessStartInfo? captured = null;
        service.StorageManagementLauncher = startInfo => captured = startInfo;

        service.OpenStorageManagement();

        Assert.NotNull(captured);
        Assert.Equal("ms-settings:storagesense", captured!.FileName);
        Assert.True(captured.UseShellExecute);
    }

    [Fact]
    public async Task NegativeAvailableBytesFailsOpen()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("负可用空间");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        service.AvailableBytesProvider = _ => -1;

        try
        {
            await service.StartAsync(note.NoteId);

            Assert.True(service.IsRecording);
            Assert.Equal(1, captures.CreatedCount);
            captures.Last.Emit([0, 0, 0, 32]);
            var result = await service.StopAsync();
            Assert.NotNull(result);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task ThrowingAvailableBytesProviderFailsOpen()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("探针异常");
        var captures = new SyntheticCaptureFactory();
        var service = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        service.AvailableBytesProvider =
            _ => throw new InvalidOperationException("探针故障注入。");

        try
        {
            await service.StartAsync(note.NoteId);

            Assert.True(service.IsRecording);
            Assert.Equal(1, captures.CreatedCount);
            captures.Last.Emit([0, 0, 0, 32]);
            var result = await service.StopAsync();
            Assert.NotNull(result);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task NonexistentRecordingsRootStartsWithDefaultProbe()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("空根目录");
        var captures = new SyntheticCaptureFactory();
        var missingRoot = Path.Combine(_root, "recordings-not-created-yet");
        var service = new WindowsRecordingService(store, captures, missingRoot);

        try
        {
            await service.StartAsync(note.NoteId);

            Assert.True(service.IsRecording);
            Assert.Equal(1, captures.CreatedCount);
            captures.Last.Emit([0, 0, 0, 32]);
            var result = await service.StopAsync();
            Assert.NotNull(result);
            Assert.True(Directory.Exists(missingRoot));
        }
        finally
        {
            await service.DisposeAsync();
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

    private sealed class FakeCaptureFactory(Func<IAudioCaptureBackend> create)
        : IAudioCaptureBackendFactory
    {
        public int CreatedCount { get; private set; }

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            CreatedCount++;
            return create();
        }
    }

    private sealed class PreflightCaptureFactory(
        WindowsMicrophonePreflightResult result) : IAudioCaptureBackendFactory, IAudioCapturePreflight
    {
        public int CreatedCount { get; private set; }

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            CreatedCount++;
            return new SyntheticCapture();
        }

        public WindowsMicrophonePreflightResult CheckMicrophoneAvailability(
            int sampleRate,
            short channels,
            short bitsPerSample)
            => result;
    }

    private sealed class CompleteFaultWriter(
        IRecordingWriter inner,
        Func<bool> failNextComplete) : IRecordingWriter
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

        public WavePcmResult Complete()
            => failNextComplete()
                ? throw new IOException("C12 injected Ogg writer Complete failure.")
                : inner.Complete();

        public ReadOnlyMemory<byte> TakeOverflow() => inner.TakeOverflow();

        public void Dispose() => inner.Dispose();
    }

    private sealed class AppendFaultWriter(IRecordingWriter inner) : IRecordingWriter
    {
        private int _failed;

        public string Path => inner.Path;

        public long DataBytes => inner.DataBytes;

        public double PeakLevel => inner.PeakLevel;

        public long SourceSamples => inner.SourceSamples;

        public int RecordingSegment => inner.RecordingSegment;

        public int ChunkIndex => inner.ChunkIndex;

        public long StartSourceSample => inner.StartSourceSample;

        public string MediaType => inner.MediaType;

        public bool NeedsRollover => inner.NeedsRollover;

        public void Append(ReadOnlySpan<byte> pcm)
        {
            if (Interlocked.Exchange(ref _failed, 1) == 0)
            {
                var acceptedBytes = pcm.Length / 2 / sizeof(short) * sizeof(short);
                inner.Append(pcm[..acceptedBytes]);
                throw new IOException("C12 injected partial successor Append failure.");
            }

            inner.Append(pcm);
        }

        public WavePcmResult Complete() => inner.Complete();

        public ReadOnlyMemory<byte> TakeOverflow() => inner.TakeOverflow();

        public void Dispose() => inner.Dispose();
    }

    private sealed class CaptureFailureSource : IAudioCaptureBackend, IAudioCaptureFailureSource
    {
        public int StartCount { get; private set; }

        public event Action<byte[]>? DataAvailable;

        public event Action<Exception, bool>? CaptureFailed;

        public void Start()
        {
            StartCount++;
        }

        public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);

        public void Fail(Exception failure, bool recoverable = false)
            => CaptureFailed?.Invoke(failure, recoverable);

        public void Stop()
        {
        }

        public void Dispose()
        {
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

    private static byte[] SinePcmSamples(
        int sampleCount,
        double frequency,
        short amplitude = 12_000)
    {
        var pcm = new byte[sampleCount * 2];
        for (var index = 0; index < sampleCount; index++)
        {
            var sample = (short)Math.Round(
                amplitude
                * Math.Sin(2 * Math.PI * frequency * index / 16_000));
            pcm[index * 2] = (byte)sample;
            pcm[index * 2 + 1] = (byte)(sample >> 8);
        }

        return pcm;
    }

    private static int CountSignChanges(
        short[] samples,
        int offset,
        int count,
        int threshold = 1_000)
    {
        var changes = 0;
        var sign = 0;
        for (var index = offset; index < offset + count; index++)
        {
            var sample = samples[index];
            if (sample > threshold)
            {
                if (sign < 0)
                {
                    changes++;
                }

                sign = 1;
            }
            else if (sample < -threshold)
            {
                if (sign > 0)
                {
                    changes++;
                }

                sign = -1;
            }
        }

        return changes;
    }

    private static double RootMeanSquare(
        short[] samples,
        int offset,
        int count)
    {
        double sum = 0;
        for (var index = offset; index < offset + count; index++)
        {
            var sample = samples[index];
            sum += (double)sample * sample;
        }

        return count == 0 ? 0 : Math.Sqrt(sum / count);
    }

    private static async Task<byte[]> ReadSharedBytesAsync(string path)
    {
        // StopFailed deliberately keeps the writer open so the same service
        // can retry Complete(); the probe must open with shared write access.
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var output = new MemoryStream();
        await stream.CopyToAsync(output);
        return output.ToArray();
    }

    private static void AssertRecordingManifestHasOneChunkPerSegmentStartingAtOne(
        ServerNoteMaterialBundle bundle,
        IReadOnlyList<int> expectedSegments)
    {
        using var input = JsonDocument.Parse(bundle.InputJson);
        var recording = Assert.Single(
            input.RootElement.GetProperty("recordings").EnumerateArray());
        var chunks = recording.GetProperty("chunks").EnumerateArray().ToArray();
        Assert.Equal(expectedSegments[^1], recording.GetProperty("currentSegment").GetInt32());
        Assert.Equal(expectedSegments.Count, chunks.Length);
        Assert.Equal(expectedSegments, chunks.Select(chunk => chunk.GetProperty("segment").GetInt32()));
        Assert.All(chunks, chunk => Assert.Equal(1, chunk.GetProperty("index").GetInt32()));
        Assert.Equal(1, chunks[0].GetProperty("segment").GetInt32());
        Assert.Equal(1, chunks[0].GetProperty("index").GetInt32());

        var audioFiles = bundle.Files
            .Where(file => file.Kind == "AudioChunk")
            .OrderBy(file => file.Segment)
            .ThenBy(file => file.ChunkIndex)
            .ToArray();
        Assert.Equal(expectedSegments.Count, audioFiles.Length);
        Assert.Equal(expectedSegments, audioFiles.Select(file => file.Segment!.Value));
        Assert.All(audioFiles, file => Assert.Equal(1, file.ChunkIndex!.Value));
        for (var index = 0; index < audioFiles.Length; index++)
        {
            Assert.EndsWith(
                $"/s{expectedSegments[index]:D4}-c000001.wav",
                audioFiles[index].Path,
                StringComparison.Ordinal);
        }

        var parsed = ServerNoteMaterialRestoreParser.Parse(bundle.InputJson, bundle.ManifestJson);
        Assert.Contains(parsed.Files, file => file.Kind == "RecordingManifest");
        Assert.Equal(
            expectedSegments.Count,
            parsed.Files.Count(file => file.Kind == "AudioChunk"));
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

    private sealed class SynchronousStartCaptureFactory : IAudioCaptureBackendFactory
    {
        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
            => new SynchronousStartCapture();
    }

    private sealed class SynchronousStartCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable;

        public void Start() => DataAvailable?.Invoke([0, 0, 0, 32]);

        public void Stop()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class PartialStartFailureCaptureFactory : IAudioCaptureBackendFactory
    {
        public SyntheticCapture Last { get; private set; } = null!;

        private int _created;

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            _created++;
            if (_created == 2)
            {
                return new PartialStartFailureCapture();
            }

            Last = new SyntheticCapture();
            return Last;
        }
    }

    private sealed class PartialStartFailureCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable;

        public void Start()
        {
            DataAvailable?.Invoke([0, 0, 0, 32]);
            throw new InvalidOperationException("唤醒后启动失败，但已收到部分音频。");
        }

        public void Stop()
        {
        }

        public void Dispose()
        {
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

    private sealed class BlockingStopCapture : IAudioCaptureBackend
    {
        public TaskCompletionSource StopEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseStop { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<byte[]>? DataAvailable;

        public void Start()
        {
        }

        public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);

        public void Stop()
        {
            StopEntered.TrySetResult();
            ReleaseStop.Task.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
        }
    }

    private sealed class WakeRaceCaptureFactory : IAudioCaptureBackendFactory
    {
        public SyntheticCapture First { get; } = new();

        public BlockingStartCapture Second { get; } = new();

        private int _created;

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            _created++;
            return _created == 1 ? First : Second;
        }
    }

    private sealed class BlockingStartCapture : IAudioCaptureBackend
    {
        public TaskCompletionSource StartEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseStart { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<byte[]>? DataAvailable;

        public void Start()
        {
            StartEntered.TrySetResult();
            ReleaseStart.Task.GetAwaiter().GetResult();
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

[Collection(WpfApplicationCollection.Name)]
public sealed class WindowsRecordingServiceStorageUiTests(WpfApplicationFixture wpf) : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-recording-storage-ui-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task WindowContinueRefusalPreservesDetailAndStorageEntryLaunchesSettings()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("窗口空间不足续录");
        var captures = new UiCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        recording.AvailableBytesProvider = _ => 1024L * 1024 * 1024;
        System.Diagnostics.ProcessStartInfo? launched = null;
        recording.StorageManagementLauncher = startInfo => launched = startInfo;
        var api = new ApiClient(() => new UiThrowingHandler());
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(new CloudNoteMaterialService(api, store, () => null))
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
                var window = new NativeNotesWindow { Width = 1280 };
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    await window.ToggleRecordingAsync();
                    captures.Last.Emit([0, 0, 0, 32]);
                    var pause = Assert.IsType<Button>(window.FindName("PauseRecordingButton"));
                    pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Phase == WindowsRecordingPhase.Suspended,
                        "暂停按钮应进入已暂停状态");

                    recording.AvailableBytesProvider = _ => (64L * 1024 * 1024) - 1;
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);
                    continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var status = Assert.IsType<TextBlock>(window.FindName("RecordingStatusText"));
                    await WaitForWindowAsync(
                        window,
                        () => status.Text.Contains("管理存储", StringComparison.Ordinal),
                        "继续被拒绝后窗口应保留详细空间文案");
                    Assert.Contains("63.9 MiB", status.Text, StringComparison.Ordinal);
                    Assert.Contains("64 MiB", status.Text, StringComparison.Ordinal);
                    Assert.Contains("管理存储", status.Text, StringComparison.Ordinal);
                    Assert.DoesNotContain("录音未能继续", status.Text, StringComparison.Ordinal);
                    Assert.Equal(1, captures.CreatedCount);

                    var panel = Assert.IsAssignableFrom<Panel>(continueButton.Parent);
                    var storageButton = panel.Children.OfType<Button>().Single(
                        button => Equals(button.Content, "管理存储"));
                    Assert.Equal(Visibility.Visible, storageButton.Visibility);
                    storageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                    Assert.NotNull(launched);
                    Assert.Equal("ms-settings:storagesense", launched!.FileName);
                    Assert.True(launched.UseShellExecute);
                }
                finally
                {
                    typeof(NativeNotesWindow).GetField(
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
            await recording.DisposeAsync();
        }
    }

    [Fact]
    public async Task TrayContinueRefusalKeepsDetailAndStorageItemLaunchesSettings()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("托盘空间不足续录");
        var captures = new UiCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        recording.AvailableBytesProvider = _ => 1024L * 1024 * 1024;
        System.Diagnostics.ProcessStartInfo? launched = null;
        recording.StorageManagementLauncher = startInfo => launched = startInfo;

        try
        {
            await recording.StartAsync(note.NoteId);
            captures.Last.Emit([0, 0, 0, 32]);
            Assert.True(recording.Pause());

            await wpf.RunAsync(() =>
            {
                using var tray = new TrayIcon();
                using var menu = new Forms.ContextMenuStrip();
                tray.BuildContextMenu(menu);
                typeof(TrayIcon).GetField(
                        "_recording",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(tray, recording);
                var storageItem = menu.Items.OfType<Forms.ToolStripMenuItem>().Single(
                    item => item.Text == "管理存储");
                Assert.False(storageItem.Enabled);

                recording.AvailableBytesProvider = _ => (64L * 1024 * 1024) - 1;
                var continueMethod = typeof(TrayIcon).GetMethod(
                    "ContinueNoteRecording",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var recordingId = Assert.IsType<Guid>(recording.CurrentState.RecordingId);
                continueMethod.Invoke(tray, new object?[] { recordingId });

                var state = recording.CurrentState;
                var text = $"{state.Notice} {state.Error}";
                Assert.Contains("63.9 MiB", text, StringComparison.Ordinal);
                Assert.Contains("64 MiB", text, StringComparison.Ordinal);
                Assert.Contains("管理存储", text, StringComparison.Ordinal);
                Assert.Equal(1, captures.CreatedCount);

                tray.ApplyRecordingState(state);
                Assert.True(storageItem.Enabled);

                storageItem.PerformClick();
                Assert.NotNull(launched);
                Assert.Equal("ms-settings:storagesense", launched!.FileName);
                Assert.True(launched.UseShellExecute);

                launched = null;
                storageItem.Enabled = false;
                continueMethod.Invoke(tray, new object?[] { Guid.NewGuid() });
                Assert.False(storageItem.Enabled);

                storageItem.PerformClick();
                Assert.Null(launched);
                return Task.CompletedTask;
            });
        }
        finally
        {
            await recording.DisposeAsync();
        }
    }

    private static async Task WaitForWindowAsync(
        Window window,
        Func<bool> condition,
        string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.Background);
            await Task.Delay(20);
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

    private sealed class UiCaptureFactory : IAudioCaptureBackendFactory
    {
        public int CreatedCount { get; private set; }

        public UiCapture Last { get; private set; } = null!;

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            CreatedCount++;
            Last = new UiCapture();
            return Last;
        }
    }

    private sealed class UiCapture : IAudioCaptureBackend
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

    private sealed class UiThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("本用例不访问网络。");
    }
}
