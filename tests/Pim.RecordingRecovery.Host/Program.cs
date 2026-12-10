using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Client.App;
using Pim.Client.Core.Services.Notes;

namespace Pim.RecordingRecovery.Host;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            return RunAsync(args).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            var resultPath = GetOptionalArgument(args, "--result")
                ?? GetOptionalArgument(args, "--ready");
            if (resultPath is not null)
            {
                TryWriteJson(resultPath, new
                {
                    schemaVersion = 1,
                    error = ex.ToString(),
                });
            }

            return 2;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        var mode = args.FirstOrDefault()
            ?? throw new ArgumentException("缺少宿主模式。");
        var root = GetRequiredArgument(args, "--root");
        return mode switch
        {
            "start" => await RunStartAsync(args, root),
            "capture-stop-fault" => await RunCaptureStopFaultAsync(args, root),
            "recover" => await RunRecoverAsync(args, root),
            "continue" => await RunContinueAsync(args, root),
            _ => throw new ArgumentException($"未知宿主模式：{mode}"),
        };
    }

    private static async Task<int> RunStartAsync(string[] args, string root)
    {
        var noteId = Guid.Parse(GetRequiredArgument(args, "--note"));
        var readyPath = GetRequiredArgument(args, "--ready");
        var store = new LocalNoteStore(Path.Combine(root, "notes"));
        var factory = new SyntheticCaptureFactory();
        await using var service = new WindowsRecordingService(
            store,
            factory,
            Path.Combine(root, "recordings"));

        await service.StartAsync(noteId);
        var capture = factory.Last
            ?? throw new InvalidOperationException("合成采集后端未创建。");
        var sampleCount = int.Parse(GetOptionalArgument(args, "--samples") ?? "80000");
        var pcm = BuildPcm(sampleCount);
        var checkpoints = new List<object>();
        var recordingRoot = Path.Combine(root, "recordings");
        for (var offset = 0; offset < pcm.Length; offset += 6_400)
        {
            var count = Math.Min(6_400, pcm.Length - offset);
            capture.Emit(pcm.AsSpan(offset, count));
            var delivered = (offset + count) / 2;
            if (delivered % (15 * 16_000) == 0 || delivered == sampleCount)
            {
                var files = new DirectoryInfo(recordingRoot);
                checkpoints.Add(new { delivered,
                    opusBytes = files.GetFiles("*.opus").Sum(file => file.Length),
                    pcmBytes = files.GetFiles("*.pcm").Sum(file => file.Length),
                    waveFiles = files.GetFiles("*.wav").Length });
            }
        }

        await Task.Delay(250);
        TryWriteJson(readyPath, new
        {
            schemaVersion = 1,
            mode = "start",
            processId = Environment.ProcessId,
            sourceSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            noteId,
            recordingId = service.CurrentState.RecordingId,
            segmentNumber = service.CurrentState.SegmentNumber,
            elapsedMilliseconds = service.CurrentState.Elapsed.TotalMilliseconds,
            emittedBytes = pcm.Length,
            checkpoints,
            recordingFiles = Directory.Exists(recordingRoot)
                ? Directory.GetFiles(recordingRoot, "*.wav")
                    .Select(Path.GetFileName)
                    .ToArray()
                : [],
        });

        if (GetOptionalArgument(args, "--finish") is { } finish)
        {
            while (!File.Exists(finish)) await Task.Delay(25);
            await service.StopAsync();
        }
        else Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    private static async Task<int> RunCaptureStopFaultAsync(string[] args, string root)
    {
        var noteId = Guid.Parse(GetRequiredArgument(args, "--note"));
        var store = new LocalNoteStore(Path.Combine(root, "notes"));
        var captureFactory = new SyntheticCaptureFactory();
        var recordingRoot = Path.Combine(root, "recordings");
        await using var service = new WindowsRecordingService(store, captureFactory, recordingRoot);
        await service.StartAsync(noteId);
        var capture = captureFactory.Last!;
        var pcm = BuildPcm(80_000);
        for (var offset = 0; offset < pcm.Length; offset += 6_400)
        {
            capture.Emit(pcm.AsSpan(offset, 6_400));
        }

        var before = service.CurrentState;
        capture.FailStop = true;
        string? error = null;
        try
        {
            await service.StopAsync();
        }
        catch (IOException failure)
        {
            error = failure.ToString();
        }

        var failed = service.CurrentState;
        var retained = Directory.GetFiles(recordingRoot).Select(path =>
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new { file = Path.GetFileName(path), bytes = file.Length, sha256 = Convert.ToHexString(SHA256.HashData(file)) };
        }).ToArray();
        var failedNote = await store.LoadAsync(noteId);
        capture.FailStop = false;
        var result = await service.StopAsync();
        var repeated = await service.StopAsync();
        var saved = await store.LoadAsync(noteId);
        TryWriteJson(GetRequiredArgument(args, "--result"), new
        {
            processId = Environment.ProcessId,
            delivered = pcm.Length / 2,
            before.NoteId,
            before.RecordingId,
            beforePhase = before.Phase.ToString(),
            beforeSamples = before.Elapsed.Ticks * 16_000 / TimeSpan.TicksPerSecond,
            error,
            failedNoteId = failed.NoteId,
            failedRecordingId = failed.RecordingId,
            failedPhase = failed.Phase.ToString(),
            failed.IsRecording,
            failedMaterialCount = failedNote.Materials.Count,
            retained,
            retryNoteId = result?.NoteId,
            retryRecordingId = result?.RecordingId,
            retrySamples = result?.Wave.DataBytes / 2,
            savedMaterials = saved.Materials.Select(material => new { material.MaterialId, material.RecordingId, material.RecordingSamples, material.ContentSha256 }),
            repeatedNull = repeated is null,
        });
        return 0;
    }

    private static async Task<int> RunRecoverAsync(string[] args, string root)
    {
        var resultPath = GetRequiredArgument(args, "--result");
        var store = new LocalNoteStore(Path.Combine(root, "notes"));
        await using var service = new WindowsRecordingService(
            store,
            new ThrowingCaptureFactory(),
            Path.Combine(root, "recordings"));

        var recoveryMethod = FindMethod(
            "RecoverInterruptedRecordingsAsync",
            typeof(CancellationToken));
        object? recoveryReport = null;
        if (recoveryMethod is not null)
        {
            var task = (Task)recoveryMethod.Invoke(service, [CancellationToken.None])!;
            await task.ConfigureAwait(false);
            recoveryReport = task.GetType().GetProperty("Result")?.GetValue(task);
        }

        var notes = new List<object>();
        foreach (var summary in await store.ListAsync())
        {
            var note = await store.LoadAsync(summary.NoteId);
            notes.Add(await DescribeNoteAsync(store, note, summary));
        }

        TryWriteJson(resultPath, new
        {
            schemaVersion = 1,
            mode = "recover",
            processId = Environment.ProcessId,
            sourceSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            recoveryMethodPresent = recoveryMethod is not null,
            recoveryReport,
            notes,
        });
        return 0;
    }

    private static async Task<int> RunContinueAsync(string[] args, string root)
    {
        var noteId = Guid.Parse(GetRequiredArgument(args, "--note"));
        var resultPath = GetRequiredArgument(args, "--result");
        var store = new LocalNoteStore(Path.Combine(root, "notes"));
        var factory = new SyntheticCaptureFactory();
        await using var service = new WindowsRecordingService(
            store,
            factory,
            Path.Combine(root, "recordings"));

        var recoverMethod = FindMethod(
            "RecoverInterruptedRecordingsAsync",
            typeof(CancellationToken));
        if (recoverMethod is not null)
        {
            var recoverTask = (Task)recoverMethod.Invoke(service, [CancellationToken.None])!;
            await recoverTask.ConfigureAwait(false);
        }

        var continueMethod = FindMethod(
            "ContinueInterruptedRecordingAsync",
            typeof(Guid),
            typeof(CancellationToken));
        var started = false;
        Guid? recordingId = null;
        if (continueMethod is not null)
        {
            var continueTask = (Task)continueMethod.Invoke(
                service,
                [noteId, CancellationToken.None])!;
            await continueTask.ConfigureAwait(false);
            started = (bool)(continueTask.GetType()
                .GetProperty("Result")?
                .GetValue(continueTask) ?? false);
        }

        long? resultDataBytes = null;
        double? resultDurationMilliseconds = null;
        if (started)
        {
            recordingId = service.CurrentState.RecordingId;
            var capture = factory.Last
                ?? throw new InvalidOperationException("手动继续没有创建采集后端。");
            capture.Emit(BuildPcm(sampleCount: 1_600));
            var result = await service.StopAsync();
            resultDataBytes = result?.Wave.DataBytes;
            resultDurationMilliseconds = result?.Wave.Duration.TotalMilliseconds;
        }

        var note = await store.LoadAsync(noteId);
        var summary = (await store.ListAsync()).Single(item => item.NoteId == noteId);
        TryWriteJson(resultPath, new
        {
            schemaVersion = 1,
            mode = "continue",
            processId = Environment.ProcessId,
            sourceSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            started,
            noteId,
            recordingId,
            segmentNumber = service.CurrentState.SegmentNumber,
            resultDataBytes,
            resultDurationMilliseconds,
            note = await DescribeNoteAsync(store, note, summary),
        });
        return 0;
    }

    private static async Task<object> DescribeNoteAsync(
        LocalNoteStore store,
        LocalNoteDocument note,
        LocalNoteSummary summary)
    {
        var materials = new List<object>();
        foreach (var material in note.Materials)
        {
            var resolved = await store.ResolveMaterialFileAsync(
                note.NoteId,
                material.MaterialId);
            var bytes = await File.ReadAllBytesAsync(resolved.AbsolutePath);
            var headerDataBytes = bytes.Length >= 44
                ? BitConverter.ToUInt32(bytes, 40)
                : 0;
            materials.Add(new
            {
                materialId = material.MaterialId,
                kind = material.Kind.ToString(),
                displayName = material.DisplayName,
                contentSha256 = material.ContentSha256,
                length = material.Length,
                durationMilliseconds = material.DurationMilliseconds,
                recordingSamples = material.RecordingSamples,
                recordingId = material.RecordingId,
                recordingSegment = material.RecordingSegment,
                recordingChunkIndex = material.RecordingChunkIndex,
                resolvedPath = resolved.AbsolutePath,
                fileLength = bytes.LongLength,
                fileSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                wavHeaderDataBytes = headerDataBytes,
                wavDataBytes = bytes.Length >= 44 ? Math.Max(0, bytes.Length - 44) : 0,
            });
        }

        var listDisplayProperty = summary.GetType().GetProperty("ListDisplayTitle");
        var interruptedRecordings = note.EffectiveInterruptedRecordings
            .Select(recording => new
            {
                recordingId = recording.RecordingId,
                recordingNumber = recording.RecordingNumber,
                nextRecordingSegment = recording.NextRecordingSegment,
                recoveredSegmentCount = recording.RecoveredSegmentCount,
                pendingSegmentCount = recording.PendingSegmentCount,
                interruptedAt = recording.InterruptedAt,
                reason = recording.Reason,
            })
            .ToArray();
        var versions = (await store.ListVersionsAsync(note.NoteId))
            .Select(version => new
            {
                versionId = version.VersionId,
                parentVersionId = version.ParentVersionId,
                createdAt = version.CreatedAt,
                reason = version.Reason.ToString(),
                materialIds = version.MaterialIds,
            })
            .ToArray();
        return new
        {
            noteId = note.NoteId,
            title = note.Title,
            createdAt = note.CreatedAt,
            updatedAt = note.UpdatedAt,
            currentVersionId = note.CurrentVersionId,
            listDisplayTitle = listDisplayProperty?.GetValue(summary) as string
                ?? summary.Title,
            hasInterruptedRecording = interruptedRecordings.Length > 0,
            interruptedRecordings,
            versions,
            materialCount = note.Materials.Count,
            materials,
        };
    }

    private static byte[] BuildPcm(int sampleCount)
    {
        var pcm = new byte[sampleCount * 2];
        for (var index = 0; index < sampleCount; index++)
        {
            var sample = (short)((index % 400 - 200) * 100);
            pcm[index * 2] = (byte)sample;
            pcm[index * 2 + 1] = (byte)(sample >> 8);
        }

        return pcm;
    }

    private static string GetRequiredArgument(string[] args, string name)
        => GetOptionalArgument(args, name)
            ?? throw new ArgumentException($"缺少参数：{name}");

    private static MethodInfo? FindMethod(string name, params Type[] parameterTypes)
        => typeof(WindowsRecordingService)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .FirstOrDefault(method =>
                string.Equals(method.Name, name, StringComparison.Ordinal)
                && method.GetParameters()
                    .Select(parameter => parameter.ParameterType)
                    .SequenceEqual(parameterTypes));

    private static string? GetOptionalArgument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length
            ? args[index + 1]
            : null;
    }

    private static void TryWriteJson(string path, object value)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(
                temporaryPath,
                JsonSerializer.Serialize(value, JsonOptions),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"写入结果失败：{ex}");
        }
    }

    private sealed class SyntheticCaptureFactory : IAudioCaptureBackendFactory
    {
        public SyntheticCapture? Last { get; private set; }

        public IAudioCaptureBackend Create(
            int sampleRate,
            short channels,
            short bitsPerSample)
        {
            Last = new SyntheticCapture();
            return Last;
        }
    }

    private sealed class SyntheticCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable;
        public bool FailStop { get; set; }

        public void Start()
        {
        }

        public void Stop()
        {
            if (FailStop)
            {
                throw new IOException("C12 controlled capture Stop failure");
            }
        }

        public void Dispose()
        {
        }

        public void Emit(ReadOnlySpan<byte> pcm)
            => DataAvailable?.Invoke(pcm.ToArray());
    }

    private sealed class ThrowingCaptureFactory : IAudioCaptureBackendFactory
    {
        public IAudioCaptureBackend Create(
            int sampleRate,
            short channels,
            short bitsPerSample)
            => throw new InvalidOperationException("恢复宿主不应打开采集设备。");
    }
}
