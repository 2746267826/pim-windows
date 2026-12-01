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
        var readyPath = Path.Combine(_root, "start.json");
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
        return new StartedRecording(recordingId, processId, unsealedBytes, declared);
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
        string ListDisplayTitle,
        bool HasInterruptedRecording,
        int MaterialCount,
        IReadOnlyList<RecoveredMaterial> Materials);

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
        long WavDataBytes);
}
