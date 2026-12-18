using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Xunit.Abstractions;

namespace Pim.Client.App.Tests;

public sealed class WindowsRecordingRecoveryProcessTests(ITestOutputHelper output)
    : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-recording-recovery-process-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task CaptureStopFaultRetainsOriginalSessionAndAll80000SamplesAcrossRetryAndReopen()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("停止故障与原录音重试");
        var receipt = Path.Combine(_root, "stop-fault.json");
        using var recorder = StartHost("capture-stop-fault", ["--root", _root, "--note", note.NoteId.ToString(), "--result", receipt]);
        await recorder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(recorder.ExitCode == 0, recorder.StandardError.ReadToEnd());
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(receipt));
        var stop = document.RootElement;
        var recordingId = stop.GetProperty("recordingId").GetGuid();
        var reopened = await RunHostAsync("recover", ["--root", _root, "--result", Path.Combine(_root, "after-stop.json")]);
        var recoveredNote = Assert.Single(reopened.Notes);
        output.WriteLine("C12-STOP " + JsonSerializer.Serialize(stop));
        output.WriteLine("C12-REOPEN " + JsonSerializer.Serialize(recoveredNote));

        Assert.Equal(80_000L, stop.GetProperty("beforeSamples").GetInt64());
        Assert.Contains("C12 controlled capture Stop failure", stop.GetProperty("error").GetString());
        Assert.Equal("StopFailed", stop.GetProperty("failedPhase").GetString());
        Assert.True(stop.GetProperty("isRecording").GetBoolean());
        Assert.Equal(note.NoteId, stop.GetProperty("failedNoteId").GetGuid());
        Assert.Equal(recordingId, stop.GetProperty("failedRecordingId").GetGuid());
        Assert.Equal(0, stop.GetProperty("failedMaterialCount").GetInt32());
        Assert.NotEmpty(stop.GetProperty("retained").EnumerateArray());
        Assert.Equal(note.NoteId, stop.GetProperty("retryNoteId").GetGuid());
        Assert.Equal(recordingId, stop.GetProperty("retryRecordingId").GetGuid());
        Assert.Equal(80_000, stop.GetProperty("retrySamples").GetInt32());
        Assert.True(stop.GetProperty("repeatedNull").GetBoolean());
        var saved = Assert.Single(stop.GetProperty("savedMaterials").EnumerateArray());
        Assert.Equal(note.NoteId, recoveredNote.NoteId);
        var material = Assert.Single(recoveredNote.Materials);
        Assert.Equal(recordingId, material.RecordingId);
        Assert.Equal(saved.GetProperty("materialId").GetGuid(), material.MaterialId);
        Assert.Equal(material.ContentSha256, material.FileSha256);
        Assert.Equal(80_000L, material.RecordingSamples);
        Assert.False(recoveredNote.HasInterruptedRecording);
        var decoded = OpusRecordingProbe.Decode(await File.ReadAllBytesAsync(material.ResolvedPath));
        Assert.Equal(80_000, decoded.Samples.Length);
        Assert.True(decoded.Samples.Max(sample => (int)sample) > 1_000);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuousRecordingChecksPointAt15SecondsAndReopensExactOpusRange(bool terminate)
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("Ogg 检查点和尾段");
        var readyPath = Path.Combine(_root, "ready.json");
        var release = Path.Combine(_root, "finish");
        const int expectedSamples = 77 * 16_000 + 123;
        using var process = StartHost("start", ["--root", _root, "--note", note.NoteId.ToString(),
            "--ready", readyPath, "--samples", expectedSamples.ToString(),
            "--format", "opus", "--finish", release]);
        JsonElement before;
        try
        {
            before = await WaitForJsonAsync(readyPath, process, TimeSpan.FromSeconds(90));
            if (terminate) process.Kill(entireProcessTree: true);
            else await File.WriteAllTextAsync(release, "stop");
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            if (!terminate) Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        var reopened = await RunHostAsync("recover", ["--root", _root, "--result", Path.Combine(_root, "reopened.json")]);
        var saved = Assert.Single(reopened.Notes);
        output.WriteLine("C12-CHECKPOINTS " + JsonSerializer.Serialize(before));
        output.WriteLine("C12-MATERIALS " + JsonSerializer.Serialize(saved));
        Assert.Equal(note.NoteId, saved.NoteId);
        var identity = before.GetProperty("recordingId").GetGuid();
        string? firstOpusSha = null;
        foreach (var snapshot in before.GetProperty("checkpoints").EnumerateArray())
        {
            Assert.Equal(0, snapshot.GetProperty("waveFiles").GetInt32());
            Assert.InRange(snapshot.GetProperty("pcmBytes").GetInt64(), 0, 15 * 16_000 * 2);
            var opusFiles = snapshot.GetProperty("opusFiles").EnumerateArray().ToArray();
            Assert.NotEmpty(opusFiles);
            var delivered = snapshot.GetProperty("delivered").GetInt64();
            var intervals = new List<(long Start, long End)>();
            foreach (var file in opusFiles)
            {
                var manifest = file.GetProperty("manifest");
                var chunkStart = manifest.GetProperty("sourceStartSample").GetInt64();
                var details = file.GetProperty("pageDetails").EnumerateArray().ToArray();
                Assert.NotEmpty(details);
                Assert.True(details[0].GetProperty("bos").GetBoolean());
                var serial = details[0].GetProperty("serial").GetInt32();
                var previousEnd = 0L;
                for (var index = 0; index < details.Length; index++)
                {
                    var page = details[index];
                    Assert.Equal(index, page.GetProperty("sequence").GetInt32());
                    Assert.Equal(serial, page.GetProperty("serial").GetInt32());
                    Assert.Equal(previousEnd, page.GetProperty("sourceStartSample").GetInt64());
                    Assert.True(
                        page.GetProperty("sourceEndSample").GetInt64() >= previousEnd);
                    previousEnd = page.GetProperty("sourceEndSample").GetInt64();
                }

                Assert.Equal(
                    previousEnd,
                    file.GetProperty("validSamples").GetInt64());
                Assert.Equal(
                    previousEnd,
                    manifest.GetProperty("sourceSamples").GetInt64());
                Assert.InRange(
                    manifest.GetProperty("receivedSamples").GetInt64(),
                    previousEnd,
                    delivered);
                intervals.Add((chunkStart, chunkStart + previousEnd));
                var tail = file.GetProperty("tail");
                var tailSamples = tail.GetProperty("samples").GetInt64();
                intervals.Add((
                    chunkStart + tail.GetProperty("startSample").GetInt64(),
                    chunkStart + tail.GetProperty("startSample").GetInt64()
                        + tailSamples));
            }

            var ordered = intervals
                .OrderBy(interval => interval.Start)
                .ThenBy(interval => interval.End)
                .ToArray();
            var covered = 0L;
            foreach (var interval in ordered)
            {
                Assert.Equal(covered, interval.Start);
                covered = interval.End;
            }

            Assert.Equal(delivered, covered);
            if (delivered >= 60 * 16_000)
            {
                var first = opusFiles.OrderBy(file => file.GetProperty("file").GetString()).First();
                Assert.True(first.GetProperty("eos").GetBoolean());
                Assert.True(first.GetProperty("validSamples").GetInt64() >= 60 * 16_000);
                firstOpusSha ??= first.GetProperty("sha256").GetString();
                Assert.Equal(firstOpusSha, first.GetProperty("sha256").GetString());
            }
            Assert.True(opusFiles.Sum(file => file.GetProperty("length").GetInt64()) > 128);
            Assert.All(opusFiles, file =>
            {
                Assert.True(file.GetProperty("pages").GetInt32() >= 2);
            });
        }
        Assert.Equal(terminate, saved.HasInterruptedRecording);
        var pieces = saved.Materials.OrderBy(material => material.RecordingChunkIndex).ToArray();
        Assert.Equal(terminate ? 3 : 2, pieces.Length);
        long start = 0;
        var serials = new HashSet<int>();
        foreach (var piece in pieces)
        {
            Assert.Equal(identity, piece.RecordingId);
            Assert.Equal(1, piece.RecordingSegment);
            Assert.Equal(serials.Count + 1, piece.RecordingChunkIndex);
            var bytes = await File.ReadAllBytesAsync(piece.ResolvedPath);
            var decoded = OpusRecordingProbe.Decode(bytes);
            Assert.True(serials.Add(decoded.Serial));
            Assert.Equal(piece.ContentSha256, piece.FileSha256);
            Assert.True(piece.IsOpus);
            Assert.True(piece.Eos);
            Assert.NotNull(piece.DecodedSamples);
            Assert.NotNull(piece.DecodedRawSamples);
            Assert.NotNull(piece.PageDetails);
            Assert.True(piece.DecodedRawSamples!.Value >= piece.DecodedSamples!.Value);
            Assert.Equal(piece.RecordingSamples!.Value, piece.DecodedSamples.Value);
            Assert.Equal(piece.RecordingSamples.Value, piece.PageDetails!
                .Max(page => page.SourceEndSample));
            Assert.Equal(piece.RecordingSamples, decoded.Samples.LongLength);
            Assert.InRange(decoded.Samples.Length, 1, 60 * 16_000);
            if (start == 0) Assert.Equal(60 * 16_000, decoded.Samples.Length);
            Assert.True(decoded.Samples.Max(sample => (int)sample) > 1_000);
            output.WriteLine($"C12-OPUS note={note.NoteId} recording={identity} material={piece.MaterialId} bytes={bytes.Length} sha256={piece.FileSha256} start={start} samples={decoded.Samples.Length} metadataSamples={piece.RecordingSamples} decodedRaw={piece.DecodedRawSamples} serial={decoded.Serial} pages={decoded.Pages} preSkip={decoded.PreSkip} granule={decoded.Granule} eos={piece.Eos}");
            output.WriteLine($"C12-PAGES material={piece.MaterialId} pages={JsonSerializer.Serialize(piece.PageDetails)}");
            start += decoded.Samples.Length;
        }
        Assert.Equal(expectedSamples, start);
        var again = await RunHostAsync("recover", ["--root", _root, "--result", Path.Combine(_root, "again.json")]);
        Assert.Equal(pieces.Select(piece => piece.MaterialId),
            Assert.Single(again.Notes).Materials.OrderBy(material => material.RecordingChunkIndex).Select(material => material.MaterialId));
    }

    [Fact]
    public async Task KilledProcessDuringAtomicPcmTailReplacementRecoversLastCommittedSamples()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("尾文件替换中断");
        var readyPath = Path.Combine(_root, "tail-ready.json");
        var pausePath = Path.Combine(_root, "tail-paused.json");
        using var process = StartHost(
            "tail-kill",
            [
                "--root", _root,
                "--note", note.NoteId.ToString("N"),
                "--ready", readyPath,
                "--pause", pausePath,
            ]);
        var ready = await WaitForJsonAsync(readyPath, process, TimeSpan.FromSeconds(60));
        var paused = await WaitForJsonAsync(pausePath, process, TimeSpan.FromSeconds(60));
        var recordingId = ready.GetProperty("recordingId").GetGuid();
        Assert.Equal(note.NoteId, ready.GetProperty("noteId").GetGuid());
        Assert.Equal(recordingId, paused.GetProperty("recordingId").GetGuid());
        Assert.False(process.HasExited);

        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

        var recovery = await RunHostAsync(
            "recover",
            ["--root", _root, "--result", Path.Combine(_root, "tail-recovered.json")]);
        var recovered = Assert.Single(recovery.Notes);
        Assert.Equal(note.NoteId, recovered.NoteId);
        var material = Assert.Single(recovered.Materials);
        Assert.Equal(recordingId, material.RecordingId);
        Assert.Equal(1, material.RecordingSegment);
        Assert.True(material.IsOpus);
        Assert.Equal(material.ContentSha256, material.FileSha256);
        var decoded = OpusRecordingProbe.Decode(
            await File.ReadAllBytesAsync(material.ResolvedPath));
        Assert.Equal(320, decoded.Samples.Length);
        output.WriteLine(
            $"C12-TAIL-KILL note={note.NoteId} recording={recordingId} "
            + $"material={material.MaterialId} samples={decoded.Samples.Length} "
            + $"sha256={material.FileSha256}");
        Assert.Empty(Directory.EnumerateFiles(
            Path.Combine(_root, "recordings"),
            "*",
            SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task KilledProcessIsRecoveredToOriginalNoteWithInterruptedMarkerAndReadableAudio()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("进程重启恢复");
        var started = await StartRecordingAndKillAsync(note.NoteId);

        output.WriteLine(
            $"source={Environment.GetEnvironmentVariable("GITHUB_SHA")} "
            + $"run={Environment.GetEnvironmentVariable("GITHUB_RUN_ID")} "
            + $"job={Environment.GetEnvironmentVariable("GITHUB_JOB")}");
        output.WriteLine(
            $"noteId={note.NoteId:N} recordingId={started.RecordingId:N} "
            + $"pid={started.ProcessId} unsealedBytes={started.UnsealedDataBytes}");

        Assert.True(started.UnsealedDataBytes > 0);
        Assert.Equal(0u, started.DeclaredDataBytes);

        var recovery = await RunHostAsync(
            "recover",
            ["--root", _root, "--result", Path.Combine(_root, "recover-one.json")]);

        var recoveredNote = Assert.Single(recovery.Notes);
        Assert.Equal(note.NoteId, recoveredNote.NoteId);
        Assert.Contains("录音已中断", recoveredNote.ListDisplayTitle, StringComparison.Ordinal);
        Assert.True(recoveredNote.HasInterruptedRecording);
        var material = Assert.Single(recoveredNote.Materials);
        Assert.Equal(started.RecordingId, material.RecordingId);
        Assert.Equal(1, material.RecordingSegment);
        Assert.Equal(1, material.RecordingChunkIndex);
        Assert.Equal(started.UnsealedDataBytes, material.WavDataBytes);
        Assert.True(material.WavHeaderDataBytes > 0);
        Assert.Equal(44 + material.WavDataBytes, material.FileLength);
        Assert.Equal(material.ContentSha256, material.FileSha256);
        Assert.True(File.Exists(material.ResolvedPath));
        Assert.True(recovery.RecoveryMethodPresent);
        Assert.True(recovery.RecoveryReport?.RecoveredCount >= 1);

        var persisted = await store.LoadAsync(note.NoteId);
        var persistedMaterial = Assert.Single(persisted.Materials);
        Assert.Equal(material.MaterialId, persistedMaterial.MaterialId);
        Assert.Equal(started.RecordingId, persistedMaterial.RecordingId);
        Assert.Equal(1, persistedMaterial.RecordingSegment);
        Assert.Equal(1, persistedMaterial.RecordingChunkIndex);
        var persistedFile = await store.ResolveMaterialFileAsync(
            note.NoteId,
            persistedMaterial.MaterialId);
        var persistedBytes = await File.ReadAllBytesAsync(persistedFile.AbsolutePath);
        Assert.Equal(44 + started.UnsealedDataBytes, persistedBytes.LongLength);

        Assert.Empty(Directory.EnumerateFiles(
            Path.Combine(_root, "recordings"),
            "*.wav",
            SearchOption.TopDirectoryOnly));
        Assert.Empty(Directory.EnumerateFiles(
            Path.Combine(_root, "recordings"),
            "*.manifest.json",
            SearchOption.TopDirectoryOnly));

        var second = await RunHostAsync(
            "recover",
            ["--root", _root, "--result", Path.Combine(_root, "recover-two.json")]);
        var secondNote = Assert.Single(second.Notes);
        var secondMaterial = Assert.Single(secondNote.Materials);
        Assert.Equal(material.MaterialId, secondMaterial.MaterialId);
        Assert.Equal(material.ContentSha256, secondMaterial.ContentSha256);
    }

    [Fact]
    public async Task RecoveredRecordingContinuesUnderOriginalRecordingIdAndUserVisibleNumber()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("重启后手动继续");
        var started = await StartRecordingAndKillAsync(note.NoteId);
        var firstRecovery = await RunHostAsync(
            "recover",
            ["--root", _root, "--result", Path.Combine(_root, "recover-before-continue.json")]);
        var firstMaterial = Assert.Single(
            Assert.Single(firstRecovery.Notes).Materials);

        var continued = await RunHostAsync(
            "continue",
            [
                "--root", _root,
                "--note", note.NoteId.ToString("N"),
                "--result", Path.Combine(_root, "continue.json"),
            ]);

        var continuedNote = continued.Note
            ?? throw new InvalidOperationException("手动继续结果缺少笔记。");
        output.WriteLine(
            $"source={Environment.GetEnvironmentVariable("GITHUB_SHA")} "
            + $"run={Environment.GetEnvironmentVariable("GITHUB_RUN_ID")} "
            + $"recordingId={continued.RecordingId:N} "
            + $"materials={continuedNote.Materials.Count}");
        Assert.True(continued.Started);
        Assert.Equal(started.RecordingId, continued.RecordingId);
        Assert.Equal(1, continued.SegmentNumber);
        Assert.Equal(note.NoteId, continuedNote.NoteId);
        Assert.False(continuedNote.HasInterruptedRecording);
        Assert.DoesNotContain(
            "录音已中断",
            continuedNote.ListDisplayTitle,
            StringComparison.Ordinal);
        Assert.Equal(2, continuedNote.Materials.Count);
        Assert.All(
            continuedNote.Materials,
            material => Assert.Equal(started.RecordingId, material.RecordingId));
        Assert.Equal(
            [1, 2],
            continuedNote.Materials.Select(material => material.RecordingSegment));
        Assert.Equal(
            firstMaterial.MaterialId,
            continuedNote.Materials
                .Single(material => material.RecordingSegment == 1)
                .MaterialId);
        Assert.All(continuedNote.Materials, material =>
        {
            Assert.Equal(44 + material.WavDataBytes, material.FileLength);
            Assert.Equal(material.ContentSha256, material.FileSha256);
            Assert.True(File.Exists(material.ResolvedPath));
        });
        Assert.Equal(
            firstMaterial.WavDataBytes + 3_200,
            continuedNote.Materials.Sum(material => material.WavDataBytes));
        Assert.Equal(
            firstMaterial.WavDataBytes + 3_200,
            continued.ResultDataBytes);

        var persisted = await store.LoadAsync(note.NoteId);
        Assert.Null(persisted.GetType().GetProperty("InterruptedRecording")?.GetValue(persisted));
        Assert.Equal(2, persisted.Materials.Count);
        Assert.Empty(Directory.EnumerateFiles(
            Path.Combine(_root, "recordings"),
            "*",
            SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task KilledSecondRecordingRecoversBothInterruptedIdentities()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("同篇两次进程中断");
        var first = await StartRecordingAndKillAsync(note.NoteId);
        var firstRecovery = await RunHostAsync(
            "recover",
            ["--root", _root, "--result", Path.Combine(_root, "recover-first.json")]);
        var firstNote = Assert.Single(firstRecovery.Notes);
        Assert.Equal(first.RecordingId, Assert.Single(firstNote.Materials).RecordingId);
        Assert.Single(firstNote.InterruptedRecordings);

        var second = await StartRecordingAndKillAsync(note.NoteId);
        Assert.NotEqual(first.RecordingId, second.RecordingId);
        Assert.Equal(2, second.SegmentNumber);

        var recovery = await RunHostAsync(
            "recover",
            ["--root", _root, "--result", Path.Combine(_root, "recover-both.json")]);
        var recovered = Assert.Single(recovery.Notes);
        Assert.Equal(2, recovered.InterruptedRecordings.Count);
        Assert.Equal(
            [first.RecordingId, second.RecordingId],
            recovered.InterruptedRecordings
                .Select(recording => recording.RecordingId));
        Assert.Equal(
            [1, 2],
            recovered.InterruptedRecordings
                .Select(recording => recording.RecordingNumber));
        Assert.Equal(2, recovered.Materials.Count);
        var firstMaterial = Assert.Single(
            recovered.Materials,
            material => material.RecordingId == first.RecordingId);
        var secondMaterial = Assert.Single(
            recovered.Materials,
            material => material.RecordingId == second.RecordingId);
        Assert.Equal(1, firstMaterial.RecordingSegment);
        Assert.Equal(1, secondMaterial.RecordingSegment);
        Assert.True(firstMaterial.WavDataBytes > 0);
        Assert.True(secondMaterial.WavDataBytes > 0);
        Assert.Equal(
            firstMaterial.ContentSha256,
            firstMaterial.FileSha256);
        Assert.Equal(
            secondMaterial.ContentSha256,
            secondMaterial.FileSha256);

        var identities = recovered.Materials
            .Select(material => material.MaterialId)
            .OrderBy(id => id)
            .ToArray();
        var repeated = await RunHostAsync(
            "recover",
            ["--root", _root, "--result", Path.Combine(_root, "recover-both-again.json")]);
        var repeatedNote = Assert.Single(repeated.Notes);
        Assert.Equal(2, repeatedNote.InterruptedRecordings.Count);
        Assert.Equal(
            identities,
            repeatedNote.Materials
                .Select(material => material.MaterialId)
                .OrderBy(id => id));
        Assert.Equal(
            [first.RecordingId, second.RecordingId],
            repeatedNote.InterruptedRecordings
                .Select(recording => recording.RecordingId));
    }

    [Fact]
    public async Task ContinuationSaveAdvancesEditTimeWhilePreservingIdentityAndRecentOrder()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("进程续录编辑时间");
        var createdAt = note.CreatedAt;
        var versionId = note.CurrentVersionId;
        var started = await StartRecordingAndKillAsync(note.NoteId);
        output.WriteLine(
            $"source={Environment.GetEnvironmentVariable("GITHUB_SHA")} "
            + $"run={Environment.GetEnvironmentVariable("GITHUB_RUN_ID")} "
            + $"noteId={note.NoteId:N} recordingId={started.RecordingId:N} "
            + $"pid={started.ProcessId} unsealedBytes={started.UnsealedDataBytes}");

        var firstRecovery = await RunHostAsync(
            "recover",
            ["--root", _root, "--result", Path.Combine(_root, "recover-edit-time.json")]);
        var first = Assert.Single(firstRecovery.Notes);
        Assert.Equal(createdAt, first.CreatedAt);
        Assert.Equal(versionId, first.CurrentVersionId);
        var firstVersion = Assert.Single(first.Versions);
        Assert.Equal(versionId, firstVersion.VersionId);
        var firstMaterial = Assert.Single(first.Materials);
        Assert.Equal(started.RecordingId, firstMaterial.RecordingId);
        Assert.Equal(1, firstMaterial.RecordingSegment);
        Assert.Equal(firstMaterial.WavDataBytes, firstMaterial.FileLength - 44);
        Assert.Equal(firstMaterial.ContentSha256, firstMaterial.FileSha256);
        var firstBytes = await File.ReadAllBytesAsync(firstMaterial.ResolvedPath);
        var firstUpdatedAt = first.UpdatedAt;

        await Task.Delay(100);
        var other = await store.CreateAsync("另篇编辑");
        var editedOther = await store.SaveDraftAsync(
            other.NoteId,
            "另篇已编辑",
            "另篇正文在两次保存之间发生变化。");
        Assert.True(editedOther.UpdatedAt > firstUpdatedAt);
        var beforeContinue = (await store.ListAsync())
            .Select(summary => summary.NoteId)
            .ToArray();
        Assert.Equal([other.NoteId, note.NoteId], beforeContinue);

        await Task.Delay(100);
        var continued = await RunHostAsync(
            "continue",
            [
                "--root", _root,
                "--note", note.NoteId.ToString("N"),
                "--result", Path.Combine(_root, "continue-edit-time.json"),
            ]);
        var continuedNote = continued.Note
            ?? throw new InvalidOperationException("进度续录结果缺少笔记。");
        Assert.True(continued.Started);
        Assert.Equal(started.RecordingId, continued.RecordingId);
        Assert.Equal(1, continued.SegmentNumber);
        Assert.Equal(note.NoteId, continuedNote.NoteId);
        Assert.Equal(createdAt, continuedNote.CreatedAt);
        Assert.Equal(versionId, continuedNote.CurrentVersionId);
        Assert.True(continuedNote.UpdatedAt > editedOther.UpdatedAt);
        var continuedVersion = Assert.Single(continuedNote.Versions);
        Assert.Equal(versionId, continuedVersion.VersionId);
        Assert.Equal(firstVersion.MaterialIds, continuedVersion.MaterialIds);
        var orderedMaterials = continuedNote.Materials
            .OrderBy(material => material.RecordingSegment)
            .ToArray();
        Assert.Equal(
            [1, 2],
            orderedMaterials.Select(
                material => material.RecordingSegment.GetValueOrDefault()));
        Assert.Equal(firstMaterial.MaterialId, orderedMaterials[0].MaterialId);
        Assert.Equal(
            firstMaterial.ContentSha256,
            orderedMaterials[0].FileSha256);
        Assert.Equal(
            firstBytes,
            await File.ReadAllBytesAsync(orderedMaterials[0].ResolvedPath));
        Assert.Equal(1_600, orderedMaterials[1].RecordingSamples);
        Assert.Equal(3_200, orderedMaterials[1].WavDataBytes);
        Assert.Equal(44 + 3_200, orderedMaterials[1].FileLength);
        Assert.Equal(
            orderedMaterials[1].ContentSha256,
            orderedMaterials[1].FileSha256);
        var afterContinue = (await store.ListAsync())
            .Select(summary => summary.NoteId)
            .ToArray();
        Assert.Equal([note.NoteId, other.NoteId], afterContinue);

        var reopenedStore = new LocalNoteStore(store.Root);
        var reopened = await reopenedStore.LoadAsync(note.NoteId);
        Assert.Equal(createdAt, reopened.CreatedAt);
        Assert.Equal(continuedNote.UpdatedAt, reopened.UpdatedAt);
        Assert.Equal(versionId, reopened.CurrentVersionId);
        Assert.Equal(2, reopened.Materials.Count);
        Assert.Equal(
            orderedMaterials.Select(material => material.MaterialId),
            reopened.Materials
                .OrderBy(material => material.RecordingSegment)
                .Select(material => material.MaterialId));
        Assert.Single(await reopenedStore.ListVersionsAsync(note.NoteId));
        var reopenedOrder = (await reopenedStore.ListAsync())
            .Select(summary => summary.NoteId)
            .ToArray();
        Assert.Equal([note.NoteId, other.NoteId], reopenedOrder);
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

    private async Task<StartedRecording> StartRecordingAndKillAsync(Guid noteId)
    {
        var readyPath = Path.Combine(
            _root,
            "start-" + Guid.NewGuid().ToString("N") + ".json");
        using var process = StartHost(
            "start",
            [
                "--root", _root,
                "--note", noteId.ToString("N"),
                "--ready", readyPath,
            ]);
        var ready = await WaitForJsonAsync(readyPath, process, TimeSpan.FromSeconds(60));
        var recordingId = ready.GetProperty("recordingId").GetGuid();
        var processId = ready.GetProperty("processId").GetInt32();
        var segmentNumber = ready.GetProperty("segmentNumber").GetInt32();
        var wavPath = Assert.Single(
            Directory.GetFiles(Path.Combine(_root, "recordings"), "*.wav"));
        var bytes = await ReadSharedBytesAsync(wavPath);
        var declared = bytes.Length >= 44 ? BitConverter.ToUInt32(bytes, 40) : 0;
        var unsealedBytes = Math.Max(0, bytes.Length - 44);
        Assert.Equal(0u, declared);
        Assert.True(unsealedBytes > 0);
        Assert.False(process.HasExited);

        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.HasExited);
        return new StartedRecording(
            recordingId,
            processId,
            segmentNumber,
            unsealedBytes,
            declared);
    }

    private static async Task<byte[]> ReadSharedBytesAsync(string path)
    {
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

    private async Task<RecoveryResult> RunHostAsync(string mode, string[] arguments)
    {
        using var process = StartHost(mode, arguments);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
        Assert.True(
            process.ExitCode == 0,
            $"宿主退出码 {process.ExitCode}：{process.StandardError.ReadToEnd()}");
        var resultPath = arguments[Array.IndexOf(arguments, "--result") + 1];
        var json = await File.ReadAllTextAsync(resultPath);
        return JsonSerializer.Deserialize<RecoveryResult>(json, JsonOptions)
            ?? throw new InvalidOperationException("恢复结果为空。");
    }

    private static Process StartHost(string mode, string[] arguments)
    {
        var host = Path.Combine(
            AppContext.BaseDirectory,
            "recovery-host",
            "Pim.RecordingRecovery.Host.exe");
        Assert.True(File.Exists(host), $"恢复宿主不存在：{host}");
        var startInfo = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(host)!,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        startInfo.ArgumentList.Add(mode);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动恢复宿主。");
    }

    private static async Task<JsonElement> WaitForJsonAsync(
        string path,
        Process process,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                try
                {
                    using var document = JsonDocument.Parse(
                        await File.ReadAllTextAsync(path));
                    return document.RootElement.Clone();
                }
                catch (JsonException)
                {
                }
            }

            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"恢复宿主提前退出（{process.ExitCode}）："
                    + process.StandardError.ReadToEnd());
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"等待宿主结果超时：{path}");
    }

    private sealed record StartedRecording(
        Guid RecordingId,
        int ProcessId,
        int SegmentNumber,
        long UnsealedDataBytes,
        uint DeclaredDataBytes);

    private sealed record RecoveryResult(
        bool RecoveryMethodPresent,
        RecoveryReport? RecoveryReport,
        IReadOnlyList<RecoveredNote> Notes,
        bool Started = false,
        Guid? RecordingId = null,
        int SegmentNumber = 0,
        long? ResultDataBytes = null,
        RecoveredNote? Note = null);

    private sealed record RecoveryReport(
        int RecoveredCount,
        int EmptyCount,
        int CorruptedCount,
        int FailedCount);

    private sealed record RecoveredNote(
        Guid NoteId,
        string Title,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        Guid CurrentVersionId,
        string ListDisplayTitle,
        bool HasInterruptedRecording,
        int MaterialCount,
        IReadOnlyList<RecoveredMaterial> Materials,
        IReadOnlyList<RecoveredInterruptedRecording> InterruptedRecordings,
        IReadOnlyList<RecoveredVersion> Versions);

    private sealed record RecoveredVersion(
        Guid VersionId,
        Guid? ParentVersionId,
        DateTimeOffset CreatedAt,
        string Reason,
        IReadOnlyList<Guid> MaterialIds);

    private sealed record RecoveredInterruptedRecording(
        Guid RecordingId,
        int RecordingNumber,
        int NextRecordingSegment,
        int? RecoveredSegmentCount,
        int? PendingSegmentCount);

    private sealed record RecoveredMaterial(
        Guid MaterialId,
        string Kind,
        string DisplayName,
        string ContentSha256,
        long Length,
        long? DurationMilliseconds,
        long? RecordingSamples,
        Guid? RecordingId,
        int? RecordingSegment,
        int? RecordingChunkIndex,
        string ResolvedPath,
        long FileLength,
        string FileSha256,
        uint WavHeaderDataBytes,
        long WavDataBytes,
        bool IsOpus = false,
        int? DecodedSamples = null,
        int? DecodedRawSamples = null,
        int? Pages = null,
        int? PreSkip = null,
        long? Granule = null,
        bool? Eos = null,
        IReadOnlyList<RecoveredOggPage>? PageDetails = null);

    private sealed record RecoveredOggPage(
        int Sequence,
        long Granule,
        bool Bos,
        bool Eos,
        int Bytes,
        uint Crc,
        int Serial,
        long SourceStartSample,
        long SourceEndSample);
}
