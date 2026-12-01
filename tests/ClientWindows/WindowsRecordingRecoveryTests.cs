using System.IO;
using Pim.Client.App;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.App.Tests;

public sealed class WindowsRecordingRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-recording-recovery-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _recordings;
    private readonly LocalNoteStore _store;

    public WindowsRecordingRecoveryTests()
    {
        _recordings = Path.Combine(_root, "recordings");
        _store = new LocalNoteStore(Path.Combine(_root, "notes"));
    }

    [Fact]
    public async Task UnsealedWaveIsRepairedAndRecoveredUnderOriginalIdentity()
    {
        var note = await _store.CreateAsync("重启恢复材料");
        var recordingId = Guid.NewGuid();
        var pcm = RecordingRecoveryTestArtifacts.PcmSamples(3_200);
        var wavPath = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "recording-one.wav",
            pcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            wavPath,
            note.NoteId,
            recordingId);
        var service = CreateService();

        var report = await service.RecoverInterruptedRecordingsAsync();

        Assert.Equal(1, report.RecoveredCount);
        var item = Assert.Single(report.Items);
        Assert.Equal(RecordingRecoveryItemStatus.Recovered, item.Status);
        Assert.Equal(recordingId, item.RecordingId);
        Assert.Equal(pcm.Length, item.DataBytes);
        var reloaded = await _store.LoadAsync(note.NoteId);
        var material = Assert.Single(reloaded.Materials);
        Assert.Equal(LocalNoteMaterialKind.Recording, material.Kind);
        Assert.Equal(recordingId, material.RecordingId);
        Assert.Equal(1, material.RecordingSegment);
        Assert.Equal(1, material.RecordingChunkIndex);
        Assert.Equal(pcm.Length / 2, material.RecordingSamples);
        Assert.Equal(pcm.Length, material.Length - 44);
        Assert.NotNull(reloaded.InterruptedRecording);
        Assert.Equal(recordingId, reloaded.InterruptedRecording!.RecordingId);
        Assert.Equal(2, reloaded.InterruptedRecording.NextRecordingSegment);
        var summary = Assert.Single(await _store.ListAsync());
        Assert.True(summary.HasInterruptedRecording);
        Assert.Contains("录音已中断", summary.ListDisplayTitle, StringComparison.Ordinal);
        var resolved = await _store.ResolveMaterialFileAsync(
            note.NoteId,
            material.MaterialId);
        Assert.Equal(
            (uint)(material.Length - 44),
            RecordingRecoveryTestArtifacts.ReadDeclaredDataBytes(resolved.AbsolutePath));
        Assert.False(File.Exists(wavPath));
        Assert.False(File.Exists(wavPath + ".manifest.json"));
    }

    [Fact]
    public async Task EmptyWaveIsRemovedWithoutMaterialOrInterruptedMarker()
    {
        var note = await _store.CreateAsync("空录音段");
        var wavPath = RecordingRecoveryTestArtifacts.WriteEmptyWave(
            _recordings,
            "empty.wav");
        RecordingRecoveryTestArtifacts.WriteManifest(
            wavPath,
            note.NoteId,
            Guid.NewGuid());
        var service = CreateService();

        var report = await service.RecoverInterruptedRecordingsAsync();

        Assert.Equal(1, report.EmptyCount);
        Assert.Equal(RecordingRecoveryItemStatus.Empty, Assert.Single(report.Items).Status);
        var reloaded = await _store.LoadAsync(note.NoteId);
        Assert.Empty(reloaded.Materials);
        Assert.Null(reloaded.InterruptedRecording);
        Assert.Equal(note.Title, Assert.Single(await _store.ListAsync()).ListDisplayTitle);
        Assert.False(File.Exists(wavPath));
        Assert.False(File.Exists(wavPath + ".manifest.json"));
    }

    [Fact]
    public async Task DamagedWaveIsPreservedAndNoteIsMarkedInterrupted()
    {
        var note = await _store.CreateAsync("损坏录音");
        var wavPath = RecordingRecoveryTestArtifacts.WriteCorruptWave(
            _recordings,
            "broken.wav");
        RecordingRecoveryTestArtifacts.WriteManifest(
            wavPath,
            note.NoteId,
            Guid.NewGuid());
        var service = CreateService();

        var report = await service.RecoverInterruptedRecordingsAsync();

        Assert.Equal(1, report.CorruptedCount);
        Assert.Equal(RecordingRecoveryItemStatus.Corrupted, Assert.Single(report.Items).Status);
        var reloaded = await _store.LoadAsync(note.NoteId);
        Assert.Empty(reloaded.Materials);
        Assert.NotNull(reloaded.InterruptedRecording);
        Assert.Contains(
            "保留原件",
            reloaded.InterruptedRecording!.Reason,
            StringComparison.Ordinal);
        Assert.True(File.Exists(wavPath));
        Assert.True(File.Exists(wavPath + ".manifest.json"));
        Assert.Contains(
            "录音已中断",
            Assert.Single(await _store.ListAsync()).ListDisplayTitle,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestPathOutsideRecordingsRootIsRejectedAndOriginalPreserved()
    {
        var note = await _store.CreateAsync("路径越界");
        Directory.CreateDirectory(_recordings);
        var outside = Path.Combine(_root, "outside.wav");
        await File.WriteAllBytesAsync(outside, RecordingRecoveryTestArtifacts.PcmSamples(10));
        var manifestPath = Path.Combine(_recordings, "escape.wav.manifest.json");
        RecordingRecoveryFiles.WriteManifest(
            Path.Combine(_recordings, "placeholder.wav"),
            new RecordingManifest
            {
                NoteId = note.NoteId,
                RecordingId = Guid.NewGuid(),
                RecordingNumber = 1,
                RecordingSegment = 1,
                FileName = "../outside.wav",
                CreatedAt = DateTimeOffset.UtcNow,
            });
        File.Move(
            Path.Combine(_recordings, "placeholder.wav.manifest.json"),
            manifestPath);
        var service = CreateService();

        var report = await service.RecoverInterruptedRecordingsAsync();

        Assert.Equal(1, report.CorruptedCount);
        Assert.Contains(
            "清单",
            Assert.Single(report.Items).Detail,
            StringComparison.Ordinal);
        Assert.Empty((await _store.LoadAsync(note.NoteId)).Materials);
        Assert.True(File.Exists(outside));
        Assert.True(File.Exists(manifestPath));
    }

    [Fact]
    public async Task RepeatedRecoveryDoesNotDuplicateMaterial()
    {
        var note = await _store.CreateAsync("重复恢复");
        var recordingId = Guid.NewGuid();
        var wavPath = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "repeat.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(1_600));
        RecordingRecoveryTestArtifacts.WriteManifest(
            wavPath,
            note.NoteId,
            recordingId);
        var wavBytes = await File.ReadAllBytesAsync(wavPath);
        var manifestBytes = await File.ReadAllBytesAsync(wavPath + ".manifest.json");
        var service = CreateService();

        var first = await service.RecoverInterruptedRecordingsAsync();
        var firstMaterial = Assert.Single((await _store.LoadAsync(note.NoteId)).Materials);
        await File.WriteAllBytesAsync(wavPath, wavBytes);
        await File.WriteAllBytesAsync(wavPath + ".manifest.json", manifestBytes);

        var second = await service.RecoverInterruptedRecordingsAsync();

        Assert.Equal(1, first.RecoveredCount);
        Assert.Equal(1, second.RecoveredCount);
        var reloaded = await _store.LoadAsync(note.NoteId);
        var material = Assert.Single(reloaded.Materials);
        Assert.Equal(firstMaterial.MaterialId, material.MaterialId);
        Assert.Equal(firstMaterial.ContentSha256, material.ContentSha256);
        Assert.False(File.Exists(wavPath));
        Assert.False(File.Exists(wavPath + ".manifest.json"));
    }

    [Fact]
    public async Task SaveFailureKeepsOriginalArtifacts()
    {
        var note = await _store.CreateAsync("恢复保存失败");
        var wavPath = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "keep.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(800));
        RecordingRecoveryTestArtifacts.WriteManifest(
            wavPath,
            note.NoteId,
            Guid.NewGuid());
        var notePath = Path.Combine(
            _store.Root,
            "notes",
            note.NoteId.ToString("N"),
            "note.json");
        File.SetAttributes(notePath, FileAttributes.ReadOnly);
        try
        {
            var service = CreateService();
            var report = await service.RecoverInterruptedRecordingsAsync();

            Assert.Equal(1, report.FailedCount);
            Assert.Equal(RecordingRecoveryItemStatus.Failed, Assert.Single(report.Items).Status);
            Assert.True(File.Exists(wavPath));
            Assert.True(File.Exists(wavPath + ".manifest.json"));
            Assert.Empty((await _store.LoadAsync(note.NoteId)).Materials);
        }
        finally
        {
            File.SetAttributes(notePath, FileAttributes.Normal);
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

    private WindowsRecordingService CreateService()
        => new(
            _store,
            new RecoveryTestCaptureFactory(),
            _recordings);
}
