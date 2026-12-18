using System.Diagnostics;
using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpusSharp.Core;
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
            "tail-kill" => await RunTailKillAsync(args, root),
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
        var useOpus = string.Equals(
            GetOptionalArgument(args, "--format") ?? "wav",
            "opus",
            StringComparison.OrdinalIgnoreCase);
        await using var service = new WindowsRecordingService(
            store,
            factory,
            Path.Combine(root, "recordings"),
            useOpus: useOpus);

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
                checkpoints.Add(DescribeCheckpoint(recordingRoot, delivered));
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
                ? Directory.GetFiles(recordingRoot)
                    .Where(path => path.EndsWith(".opus", StringComparison.Ordinal)
                        || path.EndsWith(".wav", StringComparison.Ordinal))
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

    private static async Task<int> RunTailKillAsync(string[] args, string root)
    {
        var noteId = Guid.Parse(GetRequiredArgument(args, "--note"));
        var readyPath = GetRequiredArgument(args, "--ready");
        var pausePath = GetRequiredArgument(args, "--pause");
        var store = new LocalNoteStore(Path.Combine(root, "notes"));
        var factory = new SyntheticCaptureFactory();
        await using var service = new WindowsRecordingService(
            store,
            factory,
            Path.Combine(root, "recordings"),
            useOpus: true);
        await service.StartAsync(noteId);
        var capture = factory.Last
            ?? throw new InvalidOperationException("尾文件原子替换测试未创建采集后端。");
        var recordingId = service.CurrentState.RecordingId
            ?? throw new InvalidOperationException("尾文件原子替换测试缺少录音身份。");

        capture.Emit(BuildPcm(sampleCount: 320));
        OpusOggWriter.TailCommitObserver = writer =>
        {
            OpusOggWriter.TailCommitObserver = null;
            TryWriteJson(pausePath, new
            {
                schemaVersion = 1,
                mode = "tail-kill-paused",
                processId = Environment.ProcessId,
                noteId,
                recordingId,
                recordingFile = Path.GetFileName(writer.Path),
                tailFile = Path.GetFileName(writer.TailPath),
            });
            Thread.Sleep(Timeout.Infinite);
        };
        TryWriteJson(readyPath, new
        {
            schemaVersion = 1,
            mode = "tail-kill",
            processId = Environment.ProcessId,
            noteId,
            recordingId,
        });

        capture.Emit(BuildPcm(sampleCount: 320));
        throw new InvalidOperationException("尾文件替换暂停点未触发。");
    }

    private static async Task<int> RunCaptureStopFaultAsync(string[] args, string root)
    {
        var noteId = Guid.Parse(GetRequiredArgument(args, "--note"));
        var store = new LocalNoteStore(Path.Combine(root, "notes"));
        var captureFactory = new SyntheticCaptureFactory();
        var recordingRoot = Path.Combine(root, "recordings");
        await using var service = new WindowsRecordingService(
            store, captureFactory, recordingRoot, useOpus: true);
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
            Path.Combine(root, "recordings"),
            useOpus: true);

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
        var useOpus = string.Equals(
            GetOptionalArgument(args, "--format") ?? "wav",
            "opus",
            StringComparison.OrdinalIgnoreCase);
        await using var service = new WindowsRecordingService(
            store,
            factory,
            Path.Combine(root, "recordings"),
            useOpus: useOpus);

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
            var isOpus = material.MediaType == "audio/ogg";
            int? decodedSamples = null;
            int? decodedRawSamples = null;
            int? pages = null;
            int? preSkip = null;
            long? granule = null;
            bool? eos = null;
            object[]? pageDetails = null;
            if (isOpus)
            {
                var inspection = OpusOggInspector.Inspect(bytes);
                pages = inspection.Pages.Count;
                preSkip = inspection.PreSkip;
                granule = inspection.Pages[^1].Granule;
                eos = inspection.HasEos;
                pageDetails = inspection.Pages.Select(page => (object)new
                {
                    page.Sequence,
                    page.Granule,
                    page.Bos,
                    page.Eos,
                    page.Bytes,
                    page.Crc,
                    page.Serial,
                    page.SourceStartSample,
                    page.SourceEndSample,
                }).ToArray();
                var decoded = DecodeOggOpus(bytes);
                decodedSamples = decoded.ValidSamples;
                decodedRawSamples = decoded.DecodedSamples;
            }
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
                isOpus,
                decodedSamples,
                decodedRawSamples,
                pages,
                preSkip,
                granule,
                eos,
                pageDetails,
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

    private static object DescribeCheckpoint(string root, int delivered)
    {
        var opusFiles = Directory.GetFiles(root, "*.opus").Select(path =>
        {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[checked((int)source.Length)];
            source.ReadExactly(bytes);
            var inspection = OpusOggInspector.Inspect(bytes);
            var tailPath = path + ".pcm";
            var tailStart = inspection.ValidSamples;
            var tailBytes = 0L;
            if (File.Exists(tailPath))
            {
                var tailLength = new FileInfo(tailPath).Length;
                if (tailLength >= OpusOggWriter.TailHeaderBytes)
                {
                    using var tail = new FileStream(
                        tailPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    Span<byte> header = stackalloc byte[OpusOggWriter.TailHeaderBytes];
                    tail.ReadExactly(header);
                    tailStart = BinaryPrimitives.ReadInt64LittleEndian(header);
                    tailBytes = tailLength - OpusOggWriter.TailHeaderBytes;
                }
            }

            var manifestPath = path + ".manifest.json";
            object? manifest = null;
            if (File.Exists(manifestPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var value = document.RootElement;
                manifest = new
                {
                    fileName = value.GetProperty("fileName").GetString(),
                    chunkIndex = value.GetProperty("chunkIndex").GetInt32(),
                    sourceStartSample = value.GetProperty("sourceStartSample").GetInt64(),
                    sourceSamples = value.GetProperty("sourceSamples").GetInt64(),
                    receivedSamples = value.TryGetProperty(
                        "receivedSamples",
                        out var received)
                        ? received.GetInt64()
                        : value.GetProperty("sourceSamples").GetInt64(),
                    finalized = value.GetProperty("finalized").GetBoolean(),
                    submissionStatus = value.GetProperty("submissionStatus").GetString(),
                    paddingSamples = value.TryGetProperty("paddingSamples", out var padding)
                        ? padding.GetInt64()
                        : 0,
                    tailSamples = value.GetProperty("tailSamples").GetInt64(),
                    sha256 = value.TryGetProperty("sha256", out var sha) ? sha.GetString() : null,
                };
            }

            return new
            {
                file = Path.GetFileName(path),
                length = bytes.LongLength,
                sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                pages = inspection.Pages.Count,
                validSamples = inspection.ValidSamples,
                preSkip = inspection.PreSkip,
                granule = inspection.Pages[^1].Granule,
                eos = inspection.HasEos,
                pageDetails = inspection.Pages.Select(page => new
                {
                    page.Sequence,
                    page.Granule,
                    page.Bos,
                    page.Eos,
                    page.Bytes,
                    page.Crc,
                    page.Serial,
                    page.SourceStartSample,
                    page.SourceEndSample,
                }).ToArray(),
                tail = new
                {
                    bytes = tailBytes,
                    samples = tailBytes / 2,
                    startSample = tailStart,
                },
                manifest,
            };
        }).ToArray();
        return new
        {
            delivered,
            opusFiles,
            pcmBytes = Directory.GetFiles(root, "*.pcm").Sum(path =>
                Math.Max(0, new FileInfo(path).Length - OpusOggWriter.TailHeaderBytes)),
            waveFiles = Directory.GetFiles(root, "*.wav").Length,
        };
    }

    private sealed record DecodedOggOpus(
        int ValidSamples,
        int DecodedSamples,
        int PreSkip,
        long Granule,
        int Pages);

    private static DecodedOggOpus DecodeOggOpus(byte[] bytes)
    {
        var inspection = OpusOggInspector.Inspect(bytes);
        using var packet = new MemoryStream();
        using var decoder = new OpusDecoder(16_000, 1);
        var cursor = 0;
        var packets = 0;
        var decoded = new List<short>();
        while (cursor < bytes.Length)
        {
            var page = bytes.AsSpan(cursor);
            if (page.Length < 27 || !page[..4].SequenceEqual("OggS"u8))
            {
                throw new InvalidDataException("Ogg 宿主解码遇到不完整页。");
            }

            var lacing = page.Slice(27, page[26]);
            var length = 27 + lacing.Length + lacing.ToArray().Sum(value => (int)value);
            var offset = 27 + lacing.Length;
            foreach (var size in lacing)
            {
                packet.Write(page.Slice(offset, size));
                offset += size;
                if (size == 255) continue;
                var data = packet.ToArray();
                packet.SetLength(0);
                if (packets == 0)
                {
                    if (!data.AsSpan(0, 8).SequenceEqual("OpusHead"u8))
                    {
                        throw new InvalidDataException("Ogg 首包不是 OpusHead。");
                    }
                }
                else if (packets >= 2)
                {
                    var decodedFrame = new short[1_920];
                    var count = decoder.Decode(data, data.Length, decodedFrame,
                        decodedFrame.Length, false);
                    if (count <= 0)
                    {
                        throw new InvalidDataException("Opus 解码没有产生样本。");
                    }

                    decoded.AddRange(decodedFrame.AsSpan(0, count).ToArray());
                }

                packets++;
            }
            cursor += length;
        }

        var preSkipSamples = inspection.PreSkip / 3;
        var valid = checked((int)inspection.ValidSamples);
        if (decoded.Count - preSkipSamples < valid)
        {
            throw new InvalidDataException(
                $"Ogg 实际解码 {decoded.Count - preSkipSamples} 个有效样本，"
                + $"少于 granule 声明的 {valid} 个。");
        }

        return new DecodedOggOpus(
            valid,
            decoded.Count,
            inspection.PreSkip,
            inspection.Pages[^1].Granule,
            inspection.Pages.Count);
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
