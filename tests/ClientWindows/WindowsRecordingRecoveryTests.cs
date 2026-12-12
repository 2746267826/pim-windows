using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    public async Task FrozenLegacySealedWaveKeepsIdentitySamplesAndOriginalSha256()
    {
        const string frozenHex =
            "524946463c00000057415645666d74201000000001000100803e0000007d0000020010"
            + "006461746118000000640038ff2c0170fef401a8fdbc02e0fc840318fc4c0450fb";
        const string frozenSha256 =
            "b125de07d480e412689d2b6a662ba31afe5e6bcdd6dd62ce87b77470ffaf4907";
        var note = await _store.CreateAsync("冻结旧 WAV");
        var recordingId = Guid.NewGuid();
        Directory.CreateDirectory(_recordings);
        var wavPath = Path.Combine(_recordings, "legacy-sealed-01.wav");
        var frozen = Convert.FromHexString(frozenHex);
        await File.WriteAllBytesAsync(wavPath, frozen);
        await File.WriteAllTextAsync(
            wavPath + ".manifest.json",
            $$"""
              {
                "schemaVersion": 1,
                "noteId": "{{note.NoteId}}",
                "recordingId": "{{recordingId}}",
                "recordingNumber": 1,
                "recordingSegment": 1,
                "fileName": "legacy-sealed-01.wav",
                "createdAt": "2026-11-22T00:00:00+00:00"
              }
              """);
        Assert.Equal(
            frozenSha256,
            Convert.ToHexString(SHA256.HashData(frozen)).ToLowerInvariant());

        var service = CreateService();
        var report = await service.RecoverInterruptedRecordingsAsync();

        Assert.Equal(1, report.RecoveredCount);
        var reloaded = await _store.LoadAsync(note.NoteId);
        var material = Assert.Single(reloaded.Materials);
        Assert.Equal(LocalNoteMaterialKind.Recording, material.Kind);
        Assert.Equal(recordingId, material.RecordingId);
        Assert.Equal(1, material.RecordingSegment);
        Assert.Equal(1, material.RecordingChunkIndex);
        Assert.Equal(12L, material.RecordingSamples);
        Assert.Equal("audio/wav", material.MediaType);
        Assert.Equal(frozenSha256, material.ContentSha256);
        var resolved = await _store.ResolveMaterialFileAsync(
            note.NoteId,
            material.MaterialId);
        var imported = await File.ReadAllBytesAsync(resolved.AbsolutePath);
        Assert.Equal(frozen, imported);
        Assert.Equal(frozenSha256, Convert.ToHexString(SHA256.HashData(imported))
            .ToLowerInvariant());
        Assert.Equal(frozenSha256, material.ContentSha256);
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

    [Fact]
    public async Task PartialRecoveryReservesDelayedSegmentBeforeManualContinuation()
    {
        var note = await _store.CreateAsync("部分恢复后的段号预留");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var delayedPcm = RecordingRecoveryTestArtifacts.PcmSamples(300);
        var continuedPcm = RecordingRecoveryTestArtifacts.PcmSamples(400);
        var firstWav = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "reserved-01.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            firstWav,
            note.NoteId,
            recordingId,
            recordingSegment: 1);
        var delayedWav = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "reserved-02.wav",
            delayedPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            delayedWav,
            note.NoteId,
            recordingId,
            recordingSegment: 2);
        var heldPath = delayedWav + ".held";
        File.Move(delayedWav, heldPath);

        var captures = new RecoveryTestCaptureFactory();
        await using var service = CreateService(captures);
        var partial = await service.RecoverInterruptedRecordingsAsync();

        Assert.Equal(1, partial.RecoveredCount);
        Assert.Equal(1, partial.CorruptedCount);
        var interrupted = Assert.IsType<LocalNoteInterruptedRecording>(
            (await _store.LoadAsync(note.NoteId)).InterruptedRecording);
        Assert.Equal(3, interrupted.NextRecordingSegment);

        Assert.True(await service.ContinueInterruptedRecordingAsync(note.NoteId));
        Assert.Equal(recordingId, service.CurrentState.RecordingId);
        Assert.Equal(1, service.CurrentState.SegmentNumber);
        captures.Last!.Emit(continuedPcm);
        var stopped = await service.StopAsync();

        Assert.NotNull(stopped);
        var appended = Assert.Single(stopped.Note.Materials, material =>
            material.RecordingId == recordingId
            && material.RecordingSegment == 3);
        Assert.Equal(continuedPcm.Length / 2, appended.RecordingSamples);

        File.Move(heldPath, delayedWav);
        var retry = await service.RecoverInterruptedRecordingsAsync();
        Assert.Equal(1, retry.RecoveredCount);

        var readStore = new LocalNoteStore(_store.Root);
        var reloaded = await readStore.LoadAsync(note.NoteId);
        var materials = RecordingMaterials(reloaded, recordingId);
        Assert.Equal(
            [1, 2, 3],
            materials.Select(material => material.RecordingSegment.GetValueOrDefault()));
        Assert.Equal(
            [200L, 300L, 400L],
            materials.Select(material => material.RecordingSamples.GetValueOrDefault()));
        Assert.All(
            materials,
            material => Assert.Equal(recordingId, material.RecordingId));
        var expectedPcm = new[]
        {
            firstPcm,
            delayedPcm,
            continuedPcm,
        };
        for (var index = 0; index < materials.Length; index++)
        {
            await AssertMaterialBytesAsync(
                readStore,
                note.NoteId,
                materials[index],
                expectedPcm[index]);
        }

        var identities = materials.Select(material => material.MaterialId).ToArray();
        var repeated = await service.RecoverInterruptedRecordingsAsync();
        Assert.Equal(0, repeated.RecoveredCount);
        var repeatedMaterials = RecordingMaterials(
            await readStore.LoadAsync(note.NoteId),
            recordingId);
        Assert.Equal(identities, repeatedMaterials.Select(material => material.MaterialId));
        Assert.Equal([1, 2, 3], repeatedMaterials.Select(
            material => material.RecordingSegment.GetValueOrDefault()));
    }

    [Fact]
    public async Task FailedRestartContinuationPreservesDeliveredPcmForReopen()
    {
        var note = await _store.CreateAsync("重启续录启动失败");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var failedPcm = RecordingRecoveryTestArtifacts.PcmSamples(160);
        var savedPcm = RecordingRecoveryTestArtifacts.PcmSamples(240);
        var wavPath = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "restart-failure-01.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            wavPath,
            note.NoteId,
            recordingId);

        var failedCaptures = new StartFailureRecoveryCaptureFactory();
        var service = CreateService(failedCaptures);
        Assert.Equal(
            1,
            (await service.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        Assert.False(await service.ContinueInterruptedRecordingAsync(note.NoteId));
        Assert.Equal(160, failedCaptures.Last!.StartSamples);
        await service.DisposeAsync();

        var reopenedStore = new LocalNoteStore(_store.Root);
        var reopenedCaptures = new RecoveryTestCaptureFactory();
        await using var reopened = new WindowsRecordingService(
            reopenedStore,
            reopenedCaptures,
            _recordings);
        await reopened.RecoverInterruptedRecordingsAsync();

        var beforeContinue = await reopenedStore.LoadAsync(note.NoteId);
        var recovered = RecordingMaterials(beforeContinue, recordingId);
        Assert.Equal(
            [1, 2],
            recovered.Select(material => material.RecordingSegment.GetValueOrDefault()));
        Assert.Equal(
            [200L, 160L],
            recovered.Select(material => material.RecordingSamples.GetValueOrDefault()));
        await AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            recovered[1],
            failedPcm);
        Assert.Equal(
            recordingId,
            Assert.IsType<LocalNoteInterruptedRecording>(
                beforeContinue.InterruptedRecording).RecordingId);

        Assert.True(await reopened.ContinueInterruptedRecordingAsync(note.NoteId));
        Assert.Equal(recordingId, reopened.CurrentState.RecordingId);
        Assert.Equal(1, reopened.CurrentState.SegmentNumber);
        reopenedCaptures.Last!.Emit(savedPcm);
        var stopped = await reopened.StopAsync();
        Assert.NotNull(stopped);

        var finalNote = await new LocalNoteStore(_store.Root).LoadAsync(note.NoteId);
        var finalMaterials = RecordingMaterials(finalNote, recordingId);
        Assert.Equal(
            [1, 2, 3],
            finalMaterials.Select(material => material.RecordingSegment.GetValueOrDefault()));
        Assert.Equal(
            [200L, 160L, 240L],
            finalMaterials.Select(material => material.RecordingSamples.GetValueOrDefault()));
        await AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            finalMaterials[2],
            savedPcm);
        Assert.Null(finalNote.InterruptedRecording);
    }

    [Fact]
    public async Task MetadataBlockedFailedContinuationThenImmediateRetryUsesPendingSegment()
    {
        var note = await _store.CreateAsync("元数据阻断后的立即续录");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var failedPcm = RecordingRecoveryTestArtifacts.PcmSamples(160);
        var savedPcm = RecordingRecoveryTestArtifacts.PcmSamples(400);
        var firstWav = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "metadata-blocked-01.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            firstWav,
            note.NoteId,
            recordingId,
            recordingSegment: 1);

        var captures = new StartFailureThenSuccessCaptureFactory();
        await using var service = CreateService(captures);
        Assert.Equal(
            1,
            (await service.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var recovered = await _store.LoadAsync(note.NoteId);
        Assert.Equal(
            2,
            Assert.IsType<LocalNoteInterruptedRecording>(
                recovered.InterruptedRecording).NextRecordingSegment);

        var notePath = Path.Combine(
            _store.Root,
            "notes",
            note.NoteId.ToString("N"),
            "note.json");
        File.SetAttributes(notePath, FileAttributes.ReadOnly);
        try
        {
            Assert.False(await service.ContinueInterruptedRecordingAsync(note.NoteId));
        }
        finally
        {
            File.SetAttributes(notePath, FileAttributes.Normal);
        }

        Assert.Equal(160, captures.Failed!.StartSamples);
        var afterFailure = await _store.LoadAsync(note.NoteId);
        Assert.Equal(
            2,
            Assert.IsType<LocalNoteInterruptedRecording>(
                afterFailure.InterruptedRecording).NextRecordingSegment);
        var pendingWav = Assert.Single(
            Directory.GetFiles(_recordings, "*.wav", SearchOption.TopDirectoryOnly));
        Assert.True(File.Exists(RecordingRecoveryFiles.ManifestPath(pendingWav)));
        var pendingBytes = await File.ReadAllBytesAsync(pendingWav);
        Assert.Equal(44 + failedPcm.Length, pendingBytes.LongLength);
        Assert.Equal(failedPcm, pendingBytes[44..]);

        Assert.True(await service.ContinueInterruptedRecordingAsync(note.NoteId));
        Assert.NotNull(captures.Last);
        captures.Last!.Emit(savedPcm);
        var stopped = await service.StopAsync();
        Assert.NotNull(stopped);
        var appended = Assert.Single(stopped.Note.Materials, material =>
            material.RecordingId == recordingId
            && material.RecordingSegment == 3);
        Assert.Equal(savedPcm.Length / 2, appended.RecordingSamples);

        var reopenedStore = new LocalNoteStore(_store.Root);
        await using var reopened = new WindowsRecordingService(
            reopenedStore,
            new RecoveryTestCaptureFactory(),
            _recordings);
        Assert.Equal(
            1,
            (await reopened.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var allMaterials = RecordingMaterials(
            await reopenedStore.LoadAsync(note.NoteId),
            recordingId);
        Assert.Equal(
            [1, 2, 3],
            allMaterials.Select(
                material => material.RecordingSegment.GetValueOrDefault()));
        Assert.Equal(
            [200L, 160L, 400L],
            allMaterials.Select(
                material => material.RecordingSamples.GetValueOrDefault()));
        Assert.All(
            allMaterials,
            material => Assert.Equal(recordingId, material.RecordingId));
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            allMaterials[0],
            firstPcm);
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            allMaterials[1],
            failedPcm);
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            allMaterials[2],
            savedPcm);

        var identities = allMaterials
            .Select(material => material.MaterialId)
            .ToArray();
        var secondStore = new LocalNoteStore(_store.Root);
        await using var second = new WindowsRecordingService(
            secondStore,
            new RecoveryTestCaptureFactory(),
            _recordings);
        Assert.Equal(
            0,
            (await second.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var afterSecondOpen = RecordingMaterials(
            await secondStore.LoadAsync(note.NoteId),
            recordingId);
        Assert.Equal(
            identities,
            afterSecondOpen.Select(material => material.MaterialId));
        Assert.Equal(
            [1, 2, 3],
            afterSecondOpen.Select(
                material => material.RecordingSegment.GetValueOrDefault()));
    }

    [Fact]
    public async Task PendingManifestBeyondRecoveryScanWindowStillReservesNextSegment()
    {
        var note = await _store.CreateAsync("扫描上限外的待恢复段号");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var failedPcm = RecordingRecoveryTestArtifacts.PcmSamples(160);
        var savedPcm = RecordingRecoveryTestArtifacts.PcmSamples(400);
        var firstWav = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "scan-window-01.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            firstWav,
            note.NoteId,
            recordingId,
            recordingSegment: 1);

        var captures = new StartFailureThenSuccessCaptureFactory();
        await using var service = CreateService(captures);
        Assert.Equal(
            1,
            (await service.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var notePath = Path.Combine(
            _store.Root,
            "notes",
            note.NoteId.ToString("N"),
            "note.json");
        File.SetAttributes(notePath, FileAttributes.ReadOnly);
        try
        {
            Assert.False(await service.ContinueInterruptedRecordingAsync(note.NoteId));
        }
        finally
        {
            File.SetAttributes(notePath, FileAttributes.Normal);
        }

        // The failed continuation left the delivered PCM as pending segment 2.
        var pendingWav = Assert.Single(
            Directory.GetFiles(_recordings, "*.wav", SearchOption.TopDirectoryOnly));
        Assert.True(File.Exists(RecordingRecoveryFiles.ManifestPath(pendingWav)));
        var pendingBytes = await File.ReadAllBytesAsync(pendingWav);
        Assert.Equal(44 + failedPcm.Length, pendingBytes.LongLength);
        Assert.Equal(failedPcm, pendingBytes[44..]);

        // Move the target manifest behind the 65-entry recovery scan window so
        // only a whole-directory scan can see its segment reservation.
        var targetWav = Path.Combine(_recordings, "zzzz-target-r02.wav");
        File.Move(pendingWav, targetWav);
        File.Delete(RecordingRecoveryFiles.ManifestPath(pendingWav));
        RecordingRecoveryTestArtifacts.WriteManifest(
            targetWav,
            note.NoteId,
            recordingId,
            recordingNumber: 1,
            recordingSegment: 2);
        for (var index = 0; index < 65; index++)
        {
            var fillerWav = RecordingRecoveryTestArtifacts.WriteSealedWave(
                _recordings,
                $"000-filler-{index:D2}.wav",
                RecordingRecoveryTestArtifacts.PcmSamples(2));
            RecordingRecoveryTestArtifacts.WriteManifest(
                fillerWav,
                Guid.NewGuid(),
                Guid.NewGuid());
        }

        Assert.True(await service.ContinueInterruptedRecordingAsync(note.NoteId));
        Assert.NotNull(captures.Last);
        captures.Last!.Emit(savedPcm);
        var stopped = await service.StopAsync();
        Assert.NotNull(stopped);
        Assert.Equal(
            [1, 3],
            RecordingMaterials(stopped.Note, recordingId)
                .Select(material => material.RecordingSegment.GetValueOrDefault()));

        foreach (var filler in Directory.GetFiles(
            _recordings,
            "000-filler-*",
            SearchOption.TopDirectoryOnly))
        {
            File.Delete(filler);
        }

        var reopenedStore = new LocalNoteStore(_store.Root);
        await using var reopened = new WindowsRecordingService(
            reopenedStore,
            new RecoveryTestCaptureFactory(),
            _recordings);
        Assert.Equal(
            1,
            (await reopened.RecoverInterruptedRecordingsAsync()).RecoveredCount);

        var finalNote = await new LocalNoteStore(_store.Root).LoadAsync(note.NoteId);
        var materials = RecordingMaterials(finalNote, recordingId);
        Assert.Equal(
            [1, 2, 3],
            materials.Select(material => material.RecordingSegment.GetValueOrDefault()));
        Assert.Equal(
            [200L, 160L, 400L],
            materials.Select(material => material.RecordingSamples.GetValueOrDefault()));
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            materials[0],
            firstPcm);
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            materials[1],
            failedPcm);
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            materials[2],
            savedPcm);

        var identities = materials.Select(material => material.MaterialId).ToArray();
        Assert.Equal(
            0,
            (await reopened.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var rescanned = RecordingMaterials(
            await new LocalNoteStore(_store.Root).LoadAsync(note.NoteId),
            recordingId);
        Assert.Equal(identities, rescanned.Select(material => material.MaterialId));
        Assert.Equal(
            [1, 2, 3],
            rescanned.Select(material => material.RecordingSegment.GetValueOrDefault()));
    }

    [Fact]
    public async Task PendingMarkerWithoutMaterialAdvancesRecordingNumber()
    {
        var note = await _store.CreateAsync("待恢复编号不重复");
        var pendingRecordingId = Guid.NewGuid();
        var pendingPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var savedPcm = RecordingRecoveryTestArtifacts.PcmSamples(120);
        var pendingWav = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "numbering-a-01.wav",
            pendingPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            pendingWav,
            note.NoteId,
            pendingRecordingId,
            recordingNumber: 1);
        var heldPath = pendingWav + ".held";
        File.Move(pendingWav, heldPath);

        var captures = new RecoveryTestCaptureFactory();
        await using var service = CreateService(captures);
        Assert.Equal(
            1,
            (await service.RecoverInterruptedRecordingsAsync()).CorruptedCount);
        var interrupted = Assert.Single(
            (await _store.LoadAsync(note.NoteId)).EffectiveInterruptedRecordings);
        Assert.Equal(pendingRecordingId, interrupted.RecordingId);
        Assert.Equal(1, interrupted.RecordingNumber);
        Assert.Empty((await _store.LoadAsync(note.NoteId)).Materials);

        await service.StartAsync(note.NoteId);
        Assert.Equal(2, service.CurrentState.SegmentNumber);
        var secondRecordingId = Assert.IsType<Guid>(
            service.CurrentState.RecordingId);
        Assert.NotEqual(pendingRecordingId, secondRecordingId);
        captures.Last!.Emit(savedPcm);
        Assert.NotNull(await service.StopAsync());

        var saved = await _store.LoadAsync(note.NoteId);
        var material = Assert.Single(saved.Materials);
        Assert.Equal(secondRecordingId, material.RecordingId);
        var remaining = Assert.Single(saved.EffectiveInterruptedRecordings);
        Assert.Equal(pendingRecordingId, remaining.RecordingId);
        Assert.Equal(1, remaining.RecordingNumber);

        File.Move(heldPath, pendingWav);
        Assert.Equal(
            1,
            (await service.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var recovered = await _store.LoadAsync(note.NoteId);
        Assert.Equal(2, recovered.Materials.Count);
        Assert.Equal(
            new[] { pendingRecordingId, secondRecordingId }.Order().ToArray(),
            recovered.Materials
                .Select(material => material.RecordingId!.Value)
                .Order()
                .ToArray());
    }

    [Fact]
    public async Task RepeatedRecoveryScansKeepPartialRecoveryCountsStable()
    {
        var note = await _store.CreateAsync("重复扫描保持计数");
        var recordingId = Guid.NewGuid();
        var firstWav = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "stable-counts-01.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(200));
        RecordingRecoveryTestArtifacts.WriteManifest(
            firstWav,
            note.NoteId,
            recordingId,
            recordingSegment: 1);
        var delayedWav = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "stable-counts-02.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(300));
        RecordingRecoveryTestArtifacts.WriteManifest(
            delayedWav,
            note.NoteId,
            recordingId,
            recordingSegment: 2);
        var heldPath = delayedWav + ".held";
        File.Move(delayedWav, heldPath);

        await using var service = CreateService();
        var first = await service.RecoverInterruptedRecordingsAsync();
        Assert.Equal(1, first.RecoveredCount);
        Assert.Equal(1, first.CorruptedCount);
        var firstMarker = Assert.Single(
            (await _store.LoadAsync(note.NoteId)).EffectiveInterruptedRecordings);
        Assert.Equal(1, firstMarker.RecoveredSegmentCount);
        Assert.Equal(1, firstMarker.PendingSegmentCount);

        var repeated = await service.RecoverInterruptedRecordingsAsync();
        Assert.Equal(0, repeated.RecoveredCount);
        Assert.Equal(1, repeated.CorruptedCount);
        var repeatedMarker = Assert.Single(
            (await _store.LoadAsync(note.NoteId)).EffectiveInterruptedRecordings);
        Assert.Equal(1, repeatedMarker.RecoveredSegmentCount);
        Assert.Equal(1, repeatedMarker.PendingSegmentCount);
    }

    [Fact]
    public async Task RecoveryScanOverflowCountsPendingSegmentAndAdvancesOnNextScan()
    {
        var note = await _store.CreateAsync("扫描上限外可读段推进");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var secondPcm = RecordingRecoveryTestArtifacts.PcmSamples(300);
        var firstWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "000-overflow-first.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            firstWave,
            note.NoteId,
            recordingId,
            recordingNumber: 1,
            recordingSegment: 1);
        var fillerWaves = new List<string>();
        for (var index = 0; index < 65; index++)
        {
            var filler = RecordingRecoveryTestArtifacts.WriteSealedWave(
                _recordings,
                $"100-unreadable-{index:D2}.wav",
                RecordingRecoveryTestArtifacts.PcmSamples(2));
            RecordingRecoveryTestArtifacts.WriteManifest(
                filler,
                Guid.NewGuid(),
                Guid.NewGuid());
            fillerWaves.Add(filler);
        }

        var secondWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "zzz-overflow-second.wav",
            secondPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            secondWave,
            note.NoteId,
            recordingId,
            recordingNumber: 1,
            recordingSegment: 2);

        await using var service = CreateService();
        var firstScan = await service.RecoverInterruptedRecordingsAsync();
        Assert.Equal(1, firstScan.RecoveredCount);
        Assert.Equal(
            63,
            firstScan.Items.Count(item =>
                item.Status == RecordingRecoveryItemStatus.MissingNote));
        Assert.True(firstScan.SkippedCount >= 1);
        var firstMarker = Assert.Single(
            (await _store.LoadAsync(note.NoteId)).EffectiveInterruptedRecordings);
        Assert.Equal(1, firstMarker.RecoveredSegmentCount);
        Assert.Equal(1, firstMarker.PendingSegmentCount);
        Assert.Equal(3, firstMarker.NextRecordingSegment);
        Assert.True(File.Exists(secondWave));
        Assert.All(fillerWaves, filler => Assert.True(File.Exists(filler)));
        Assert.All(
            fillerWaves,
            filler => Assert.True(
                File.Exists(RecordingRecoveryFiles.ManifestPath(filler))));

        var secondScan = await service.RecoverInterruptedRecordingsAsync();
        Assert.Equal(1, secondScan.RecoveredCount);
        var afterSecondScan = await _store.LoadAsync(note.NoteId);
        var advancedMarker = Assert.Single(
            afterSecondScan.EffectiveInterruptedRecordings);
        Assert.Equal(2, advancedMarker.RecoveredSegmentCount);
        Assert.Equal(0, advancedMarker.PendingSegmentCount);
        var materials = RecordingMaterials(afterSecondScan, recordingId);
        Assert.Equal(
            [1, 2],
            materials.Select(
                material => material.RecordingSegment.GetValueOrDefault()));
        Assert.Equal(
            [200L, 300L],
            materials.Select(
                material => material.RecordingSamples.GetValueOrDefault()));
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            _store,
            note.NoteId,
            materials[0],
            firstPcm);
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            _store,
            note.NoteId,
            materials[1],
            secondPcm);
        Assert.False(File.Exists(secondWave));
        Assert.All(fillerWaves, filler => Assert.True(File.Exists(filler)));
        Assert.All(
            fillerWaves,
            filler => Assert.True(
                File.Exists(RecordingRecoveryFiles.ManifestPath(filler))));

        var reopenedStore = new LocalNoteStore(_store.Root);
        await using var reopened = new WindowsRecordingService(
            reopenedStore,
            new RecoveryTestCaptureFactory(),
            _recordings);
        Assert.Equal(
            0,
            (await reopened.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var reopenedNote = await reopenedStore.LoadAsync(note.NoteId);
        var reopenedMaterials = RecordingMaterials(reopenedNote, recordingId);
        Assert.Equal(
            materials.Select(material => material.MaterialId),
            reopenedMaterials.Select(material => material.MaterialId));
        Assert.Equal(
            [1, 2],
            reopenedMaterials.Select(
                material => material.RecordingSegment.GetValueOrDefault()));
    }

    [Fact]
    public async Task RecoveryScanRotatesFailedManifestsUntilRestoredTargetIsRetried()
    {
        var note = await _store.CreateAsync("恢复失败清单轮转");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var targetPcm = RecordingRecoveryTestArtifacts.PcmSamples(300);
        var firstWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "000-rotate-first.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            firstWave,
            note.NoteId,
            recordingId,
            recordingNumber: 1,
            recordingSegment: 1);
        for (var index = 0; index < 65; index++)
        {
            var filler = RecordingRecoveryTestArtifacts.WriteSealedWave(
                _recordings,
                $"100-rotate-{index:D2}.wav",
                RecordingRecoveryTestArtifacts.PcmSamples(2));
            RecordingRecoveryTestArtifacts.WriteManifest(
                filler,
                Guid.NewGuid(),
                Guid.NewGuid());
        }

        var targetWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "zzz-rotate-target.wav",
            targetPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            targetWave,
            note.NoteId,
            recordingId,
            recordingNumber: 1,
            recordingSegment: 2);
        var heldTarget = targetWave + ".held";
        File.Move(targetWave, heldTarget);

        await using var service = CreateService();
        Assert.Equal(
            1,
            (await service.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var afterTargetFailure = await service.RecoverInterruptedRecordingsAsync();
        Assert.True(afterTargetFailure.CorruptedCount >= 1);
        Assert.True(File.Exists(heldTarget));
        Assert.True(File.Exists(
            RecordingRecoveryFiles.ManifestPath(targetWave)));
        var failedMarker = Assert.Single(
            (await _store.LoadAsync(note.NoteId)).EffectiveInterruptedRecordings);
        Assert.Equal(1, failedMarker.RecoveredSegmentCount);
        Assert.Equal(1, failedMarker.PendingSegmentCount);

        File.Move(heldTarget, targetWave);
        Assert.Equal(
            1,
            (await service.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var recovered = await _store.LoadAsync(note.NoteId);
        var marker = Assert.Single(recovered.EffectiveInterruptedRecordings);
        Assert.Equal(2, marker.RecoveredSegmentCount);
        Assert.Equal(0, marker.PendingSegmentCount);
        var materials = RecordingMaterials(recovered, recordingId);
        Assert.Equal(
            [1, 2],
            materials.Select(
                material => material.RecordingSegment.GetValueOrDefault()));
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            _store,
            note.NoteId,
            materials[0],
            firstPcm);
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            _store,
            note.NoteId,
            materials[1],
            targetPcm);
    }

    [Fact]
    public async Task SavedRecordingNumberReservesNextNumberWhileAnotherRecordingIsPending()
    {
        var note = await _store.CreateAsync("已保存录音编号占用");
        var pendingRecordingId = Guid.NewGuid();
        var pendingPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var pendingWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "numbering-pending-01.wav",
            pendingPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            pendingWave,
            note.NoteId,
            pendingRecordingId,
            recordingNumber: 1,
            recordingSegment: 1);
        var heldPath = pendingWave + ".held";
        File.Move(pendingWave, heldPath);

        var captures = new RecoveryTestCaptureFactory();
        await using var service = CreateService(captures);
        Assert.Equal(
            1,
            (await service.RecoverInterruptedRecordingsAsync()).CorruptedCount);
        var pendingMarker = Assert.Single(
            (await _store.LoadAsync(note.NoteId)).EffectiveInterruptedRecordings);
        Assert.Equal(pendingRecordingId, pendingMarker.RecordingId);
        Assert.Equal(1, pendingMarker.RecordingNumber);

        await service.StartAsync(note.NoteId);
        Assert.Equal(2, service.CurrentState.SegmentNumber);
        var secondRecordingId = Assert.IsType<Guid>(
            service.CurrentState.RecordingId);
        Assert.NotEqual(pendingRecordingId, secondRecordingId);
        var secondPcm = RecordingRecoveryTestArtifacts.PcmSamples(120);
        captures.Last!.Emit(secondPcm);
        var second = await service.StopAsync();
        Assert.NotNull(second);
        var secondMaterial = Assert.Single(
            RecordingMaterials(second.Note, secondRecordingId));
        Assert.Contains("-s0002-", secondMaterial.DisplayName, StringComparison.Ordinal);

        var reopenedStore = new LocalNoteStore(_store.Root);
        var reopenedCaptures = new RecoveryTestCaptureFactory();
        await using var reopened = new WindowsRecordingService(
            reopenedStore,
            reopenedCaptures,
            _recordings);
        await reopened.StartAsync(note.NoteId);
        Assert.Equal(3, reopened.CurrentState.SegmentNumber);
        var thirdRecordingId = Assert.IsType<Guid>(
            reopened.CurrentState.RecordingId);
        Assert.NotEqual(pendingRecordingId, thirdRecordingId);
        Assert.NotEqual(secondRecordingId, thirdRecordingId);
        var thirdPcm = RecordingRecoveryTestArtifacts.PcmSamples(80);
        reopenedCaptures.Last!.Emit(thirdPcm);
        var third = await reopened.StopAsync();
        Assert.NotNull(third);
        var thirdMaterial = Assert.Single(
            RecordingMaterials(third.Note, thirdRecordingId));
        Assert.Contains("-s0003-", thirdMaterial.DisplayName, StringComparison.Ordinal);

        var saved = await reopenedStore.LoadAsync(note.NoteId);
        var remainingMarker = Assert.Single(saved.EffectiveInterruptedRecordings);
        Assert.Equal(pendingRecordingId, remainingMarker.RecordingId);
        Assert.Equal(1, remainingMarker.RecordingNumber);
        Assert.Equal(2, saved.Materials.Count);
        var savedSecond = Assert.Single(
            RecordingMaterials(saved, secondRecordingId));
        var savedThird = Assert.Single(
            RecordingMaterials(saved, thirdRecordingId));
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            savedSecond,
            secondPcm);
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            savedThird,
            thirdPcm);

        File.Move(heldPath, pendingWave);
        Assert.Equal(
            1,
            (await reopened.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        Assert.True(
            await reopened.ContinueInterruptedRecordingAsync(
                note.NoteId,
                pendingRecordingId));
        Assert.Equal(pendingRecordingId, reopened.CurrentState.RecordingId);
        Assert.Equal(1, reopened.CurrentState.SegmentNumber);
        var continuedPcm = RecordingRecoveryTestArtifacts.PcmSamples(60);
        reopenedCaptures.Last!.Emit(continuedPcm);
        var continued = await reopened.StopAsync();
        Assert.NotNull(continued);
        var pendingMaterials = RecordingMaterials(continued.Note, pendingRecordingId);
        Assert.Equal(
            [1, 2],
            pendingMaterials.Select(
                material => material.RecordingSegment.GetValueOrDefault()));
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            pendingMaterials[0],
            pendingPcm);
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            pendingMaterials[1],
            continuedPcm);
        var final = await new LocalNoteStore(_store.Root).LoadAsync(note.NoteId);
        Assert.Equal(4, final.Materials.Count);
        Assert.Empty(final.EffectiveInterruptedRecordings);
    }

    [Fact]
    public async Task ContinuationSaveUsesThisSaveTimeAndFailedRetryOnlyAppendsDeliveredSamples()
    {
        var note = await _store.CreateAsync("续录保存时间与失败重试");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var firstWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "edit-time-01.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            firstWave,
            note.NoteId,
            recordingId,
            recordingNumber: 1,
            recordingSegment: 1);

        var captures = new RecoveryTestCaptureFactory();
        await using var service = CreateService(captures);
        Assert.Equal(
            1,
            (await service.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var afterFirstSave = await _store.LoadAsync(note.NoteId);
        var createdAt = afterFirstSave.CreatedAt;
        var versionId = afterFirstSave.CurrentVersionId;
        var firstUpdatedAt = afterFirstSave.UpdatedAt;
        var firstMaterial = Assert.Single(
            RecordingMaterials(afterFirstSave, recordingId));
        var firstResolved = await _store.ResolveMaterialFileAsync(
            note.NoteId,
            firstMaterial.MaterialId);
        var firstBytes = await File.ReadAllBytesAsync(firstResolved.AbsolutePath);
        var interrupted = Assert.Single(
            afterFirstSave.EffectiveInterruptedRecordings);
        Assert.Equal(recordingId, interrupted.RecordingId);
        Assert.Equal(1, interrupted.RecordingNumber);
        Assert.Equal(2, interrupted.NextRecordingSegment);

        await Task.Delay(100);
        Assert.True(
            await service.ContinueInterruptedRecordingAsync(
                note.NoteId,
                recordingId));
        var continuedPcm = RecordingRecoveryTestArtifacts.PcmSamples(240);
        captures.Last!.Emit(continuedPcm);
        var capturedAt = DateTimeOffset.UtcNow;
        var notePath = Path.Combine(
            _store.Root,
            "notes",
            note.NoteId.ToString("N"),
            "note.json");
        File.SetAttributes(notePath, FileAttributes.ReadOnly);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => service.StopAsync());
        }
        finally
        {
            File.SetAttributes(notePath, FileAttributes.Normal);
        }

        var afterFailure = await _store.LoadAsync(note.NoteId);
        Assert.Equal(firstUpdatedAt, afterFailure.UpdatedAt);
        Assert.Equal(createdAt, afterFailure.CreatedAt);
        Assert.Equal(versionId, afterFailure.CurrentVersionId);
        var failedMaterials = RecordingMaterials(afterFailure, recordingId);
        Assert.Single(failedMaterials);
        Assert.Equal(firstMaterial.MaterialId, failedMaterials[0].MaterialId);
        Assert.Equal(
            firstMaterial.ContentSha256,
            failedMaterials[0].ContentSha256);
        Assert.Equal(
            firstBytes,
            await File.ReadAllBytesAsync(
                (await _store.ResolveMaterialFileAsync(
                    note.NoteId,
                    failedMaterials[0].MaterialId)).AbsolutePath));
        Assert.Equal(
            recordingId,
            Assert.Single(afterFailure.EffectiveInterruptedRecordings)
                .RecordingId);
        Assert.Single(Directory.GetFiles(_recordings, "*.wav"));
        Assert.Single(Directory.GetFiles(_recordings, "*.manifest.json"));

        await Task.Delay(100);
        var retried = await service.StopAsync();
        Assert.NotNull(retried);
        var retriedNote = retried.Note;
        Assert.True(retriedNote.UpdatedAt > firstUpdatedAt);
        Assert.True(retriedNote.UpdatedAt >= capturedAt);
        Assert.Equal(createdAt, retriedNote.CreatedAt);
        Assert.Equal(versionId, retriedNote.CurrentVersionId);
        var retriedMaterials = RecordingMaterials(retriedNote, recordingId);
        Assert.Equal(
            [1, 2],
            retriedMaterials.Select(
                material => material.RecordingSegment.GetValueOrDefault()));
        Assert.Equal(
            [200L, 240L],
            retriedMaterials.Select(
                material => material.RecordingSamples.GetValueOrDefault()));
        Assert.Equal(firstMaterial.MaterialId, retriedMaterials[0].MaterialId);
        Assert.Equal(
            firstBytes,
            await File.ReadAllBytesAsync(
                (await _store.ResolveMaterialFileAsync(
                    note.NoteId,
                    retriedMaterials[0].MaterialId)).AbsolutePath));
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            _store,
            note.NoteId,
            retriedMaterials[1],
            continuedPcm);
        Assert.Empty(retriedNote.EffectiveInterruptedRecordings);
        Assert.Single(await _store.ListVersionsAsync(note.NoteId));
    }

    [Fact]
    public async Task ZeroSampleContinuationKeepsEditTimeAndInterruptedMaterial()
    {
        var note = await _store.CreateAsync("零样本续录时间");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var firstWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "zero-sample-01.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            firstWave,
            note.NoteId,
            recordingId,
            recordingNumber: 1,
            recordingSegment: 1);

        var captures = new RecoveryTestCaptureFactory();
        await using var service = CreateService(captures);
        Assert.Equal(
            1,
            (await service.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var before = await _store.LoadAsync(note.NoteId);
        var updatedAt = before.UpdatedAt;
        var versionId = before.CurrentVersionId;
        var material = Assert.Single(RecordingMaterials(before, recordingId));

        await Task.Delay(100);
        Assert.True(
            await service.ContinueInterruptedRecordingAsync(
                note.NoteId,
                recordingId));
        Assert.Null(await service.StopAsync());

        var after = await _store.LoadAsync(note.NoteId);
        Assert.Equal(updatedAt, after.UpdatedAt);
        Assert.Equal(before.CreatedAt, after.CreatedAt);
        Assert.Equal(versionId, after.CurrentVersionId);
        var afterMaterial = Assert.Single(RecordingMaterials(after, recordingId));
        Assert.Equal(material.MaterialId, afterMaterial.MaterialId);
        Assert.Equal(material.ContentSha256, afterMaterial.ContentSha256);
        var marker = Assert.Single(after.EffectiveInterruptedRecordings);
        Assert.Equal(recordingId, marker.RecordingId);
        Assert.Equal(1, marker.RecoveredSegmentCount);
        Assert.Equal(0, marker.PendingSegmentCount);
        Assert.Equal(
            TimeSpan.FromMilliseconds(12.5),
            service.CurrentState.Elapsed);
        Assert.Equal(WindowsRecordingPhase.Interrupted, service.CurrentState.Phase);
        Assert.Empty(Directory.GetFiles(_recordings, "*.wav"));
        Assert.Empty(Directory.GetFiles(_recordings, "*.manifest.json"));
        Assert.Single(await _store.ListVersionsAsync(note.NoteId));
    }

    [Fact]
    public async Task BlockedContinuationStartExitBeforeFirstSampleKeepsInterruptedState()
    {
        var note = await _store.CreateAsync("首帧前退出的续录");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var savedPcm = RecordingRecoveryTestArtifacts.PcmSamples(240);
        var firstWav = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "blocked-start-01.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            firstWav,
            note.NoteId,
            recordingId);

        var captures = new BlockingStartCaptureFactory();
        var service = CreateService(captures);
        Assert.Equal(
            1,
            (await service.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var continueTask = Task.Run(
            () => service.ContinueInterruptedRecordingAsync(note.NoteId));
        Assert.True(
            SpinWait.SpinUntil(() => captures.Last is not null, TimeSpan.FromSeconds(10)));
        Assert.True(
            captures.Last!.Started.Wait(TimeSpan.FromSeconds(10)),
            "续录没有进入阻塞的 Start。");

        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        captures.Last.Release.Set();
        Assert.False(await continueTask.WaitAsync(TimeSpan.FromSeconds(10)));

        var afterExit = await new LocalNoteStore(_store.Root).LoadAsync(note.NoteId);
        var interrupted = Assert.IsType<LocalNoteInterruptedRecording>(
            afterExit.InterruptedRecording);
        Assert.Equal(recordingId, interrupted.RecordingId);
        Assert.Equal(2, interrupted.NextRecordingSegment);
        var retained = RecordingMaterials(afterExit, recordingId);
        var retainedMaterial = Assert.Single(retained);
        Assert.Equal(200, retainedMaterial.RecordingSamples);
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            new LocalNoteStore(_store.Root),
            note.NoteId,
            retainedMaterial,
            firstPcm);
        Assert.Empty(Directory.GetFiles(
            _recordings,
            "*",
            SearchOption.TopDirectoryOnly));

        var reopenedStore = new LocalNoteStore(_store.Root);
        var reopenedCaptures = new RecoveryTestCaptureFactory();
        await using var reopened = new WindowsRecordingService(
            reopenedStore,
            reopenedCaptures,
            _recordings);
        Assert.Equal(
            0,
            (await reopened.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        Assert.True(await reopened.ContinueInterruptedRecordingAsync(note.NoteId));
        Assert.Equal(recordingId, reopened.CurrentState.RecordingId);
        Assert.Equal(1, reopened.CurrentState.SegmentNumber);
        reopenedCaptures.Last!.Emit(savedPcm);
        Assert.NotNull(await reopened.StopAsync());

        var finalNote = await new LocalNoteStore(_store.Root).LoadAsync(note.NoteId);
        var finalMaterials = RecordingMaterials(finalNote, recordingId);
        Assert.Equal(
            [1, 2],
            finalMaterials.Select(
                material => material.RecordingSegment.GetValueOrDefault()));
        Assert.Equal(
            [200L, 240L],
            finalMaterials.Select(
                material => material.RecordingSamples.GetValueOrDefault()));
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            finalMaterials[0],
            firstPcm);
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            reopenedStore,
            note.NoteId,
            finalMaterials[1],
            savedPcm);
        Assert.Null(finalNote.InterruptedRecording);
    }

    [Fact]
    public async Task LegacySingleInterruptedMarkerStillLoadsAndContinues()
    {
        var note = await _store.CreateAsync("旧版单中断标记");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var continuedPcm = RecordingRecoveryTestArtifacts.PcmSamples(120);
        var wavPath = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            _recordings,
            "legacy-marker-01.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            wavPath,
            note.NoteId,
            recordingId);
        var firstService = CreateService();
        Assert.Equal(
            1,
            (await firstService.RecoverInterruptedRecordingsAsync()).RecoveredCount);

        var notePath = Path.Combine(
            _store.Root,
            "notes",
            note.NoteId.ToString("N"),
            "note.json");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
        };
        var root = JsonNode.Parse(await File.ReadAllTextAsync(notePath))!.AsObject();
        root.Remove("interruptedRecordings");
        await File.WriteAllTextAsync(
            notePath,
            root.ToJsonString(options));

        var legacyStore = new LocalNoteStore(_store.Root);
        var legacy = await legacyStore.LoadAsync(note.NoteId);
        Assert.Empty(legacy.InterruptedRecordings);
        Assert.Equal(
            recordingId,
            Assert.IsType<LocalNoteInterruptedRecording>(
                legacy.InterruptedRecording).RecordingId);
        var summary = Assert.Single(await legacyStore.ListAsync());
        Assert.True(summary.HasInterruptedRecording);
        Assert.Contains("录音已中断", summary.ListDisplayTitle, StringComparison.Ordinal);

        var captures = new RecoveryTestCaptureFactory();
        await using var service = new WindowsRecordingService(
            legacyStore,
            captures,
            _recordings);
        Assert.True(await service.ContinueInterruptedRecordingAsync(note.NoteId));
        Assert.Equal(recordingId, service.CurrentState.RecordingId);
        Assert.Equal(1, service.CurrentState.SegmentNumber);
        captures.Last!.Emit(continuedPcm);
        Assert.NotNull(await service.StopAsync());

        var reloaded = await new LocalNoteStore(_store.Root).LoadAsync(note.NoteId);
        Assert.Null(reloaded.InterruptedRecording);
        var materials = RecordingMaterials(reloaded, recordingId);
        Assert.Equal(
            [1, 2],
            materials.Select(
                material => material.RecordingSegment.GetValueOrDefault()));
        await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
            legacyStore,
            note.NoteId,
            materials[1],
            continuedPcm);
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

    private WindowsRecordingService CreateService(
        IAudioCaptureBackendFactory? captureFactory = null)
        => new(
            _store,
            captureFactory ?? new RecoveryTestCaptureFactory(),
            _recordings);

    private static LocalNoteMaterial[] RecordingMaterials(
        LocalNoteDocument note,
        Guid recordingId)
        => note.Materials
            .Where(material => material.RecordingId == recordingId
                && material.Kind is LocalNoteMaterialKind.Recording
                    or LocalNoteMaterialKind.RecordingSegment)
            .OrderBy(material => material.RecordingSegment ?? 1)
            .ThenBy(material => material.RecordingChunkIndex ?? 1)
            .ToArray();

    private static async Task AssertMaterialBytesAsync(
        LocalNoteStore store,
        Guid noteId,
        LocalNoteMaterial material,
        byte[] expectedPcm)
    {
        var resolved = await store.ResolveMaterialFileAsync(
            noteId,
            material.MaterialId);
        var bytes = await File.ReadAllBytesAsync(resolved.AbsolutePath);
        Assert.Equal(44 + expectedPcm.Length, bytes.LongLength);
        Assert.Equal((uint)expectedPcm.Length, BitConverter.ToUInt32(bytes, 40));
        Assert.Equal(expectedPcm, bytes[44..]);
        Assert.Equal(
            material.ContentSha256,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }
}
