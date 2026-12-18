using System.IO;
using System.Text;
using System.Text.Json;

namespace Pim.Client.App;

public enum RecordingRecoveryItemStatus
{
    Recovered,
    Empty,
    Corrupted,
    MissingNote,
    Skipped,
    Failed,
}

public sealed record RecordingRecoveryItem(
    string ManifestName,
    Guid? NoteId,
    Guid? RecordingId,
    int? RecordingSegment,
    RecordingRecoveryItemStatus Status,
    string Detail,
    long DataBytes = 0,
    Guid? MaterialId = null);

public sealed record WindowsRecordingRecoveryReport(
    IReadOnlyList<RecordingRecoveryItem> Items)
{
    public int RecoveredCount => Count(RecordingRecoveryItemStatus.Recovered);
    public int EmptyCount => Count(RecordingRecoveryItemStatus.Empty);
    public int CorruptedCount => Count(RecordingRecoveryItemStatus.Corrupted);
    public int SkippedCount => Count(RecordingRecoveryItemStatus.Skipped);
    public int FailedCount => Count(RecordingRecoveryItemStatus.Failed)
        + Count(RecordingRecoveryItemStatus.MissingNote);

    private int Count(RecordingRecoveryItemStatus status)
        => Items.Count(item => item.Status == status);
}

internal sealed record RecordingManifest
{
    public int SchemaVersion { get; init; } = 1;
    public required Guid NoteId { get; init; }
    public required Guid RecordingId { get; init; }
    public required int RecordingNumber { get; init; }
    public required int RecordingSegment { get; init; }
    public required string FileName { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public string Container { get; init; } = "wav";
    public string Codec { get; init; } = "pcm_s16le";
    public int ChunkIndex { get; init; } = 1;
    public long SourceStartSample { get; init; }
    public long SourceSamples { get; init; }
    public long ReceivedSamples { get; init; }
    public int PreSkip { get; init; }
    public long PaddingSamples { get; init; }
    public string? Encoder { get; init; }
    public int SampleRate { get; init; } = 16_000;
    public int Channels { get; init; } = 1;
    public int Bitrate { get; init; } = 256_000;
    public string? TailFileName { get; init; }
    public long TailSamples { get; init; }
    public bool Finalized { get; init; }
    public string SubmissionStatus { get; init; } = "legacy";
    public string? Sha256 { get; init; }
}

internal sealed record WavePcmInspection(
    long DataOffset,
    long DataBytes,
    uint DeclaredDataBytes,
    uint DeclaredRiffBytes,
    bool NeedsRepair);

internal static class RecordingRecoveryFiles
{
    internal const string ManifestSuffix = ".manifest.json";
    private const int MaxManifestBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
        };

    public static string ManifestPath(string wavPath) => wavPath + ManifestSuffix;

    public static void WriteManifest(string wavPath, RecordingManifest manifest)
    {
        var path = ManifestPath(wavPath);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16 * 1024,
                FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, manifest, JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    public static bool TryReadManifest(
        string path,
        out RecordingManifest? manifest,
        out string error)
    {
        manifest = null;
        error = string.Empty;
        try
        {
            var length = new FileInfo(path).Length;
            if (length <= 0 || length > MaxManifestBytes)
            {
                error = $"录音恢复清单大小无效：{length} 字节。";
                return false;
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                16 * 1024,
                FileOptions.SequentialScan);
            manifest = JsonSerializer.Deserialize<RecordingManifest>(stream, JsonOptions);
            if (manifest is null
                || manifest.SchemaVersion != 1
                || manifest.NoteId == Guid.Empty
                || manifest.RecordingId == Guid.Empty
                || manifest.RecordingNumber <= 0
                || manifest.RecordingSegment <= 0
                || string.IsNullOrWhiteSpace(manifest.FileName)
                || manifest.FileName.Contains('\0')
                || manifest.FileName.IndexOfAny(['/', '\\']) >= 0
                || !string.Equals(
                    manifest.FileName,
                    Path.GetFileName(manifest.FileName),
                    StringComparison.Ordinal))
            {
                error = "录音恢复清单字段无效。";
                manifest = null;
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException
            or JsonException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            error = $"无法读取录音恢复清单：{ex.Message}";
            manifest = null;
            return false;
        }
    }

    public static bool TryResolveWaveFile(
        string recordingsRoot,
        string fileName,
        out string path,
        out string error)
    {
        path = string.Empty;
        error = string.Empty;
        try
        {
            var root = Path.GetFullPath(recordingsRoot);
            var candidate = Path.GetFullPath(Path.Combine(root, fileName));
            var rootWithSeparator = root.TrimEnd(Path.DirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                error = "录音恢复清单指向录音目录之外的路径。";
                return false;
            }

            if (!File.Exists(candidate))
            {
                error = "录音恢复清单对应的 WAV 文件不存在。";
                return false;
            }

            if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
            {
                error = "录音恢复清单对应的 WAV 文件是重解析点，已拒绝读取。";
                return false;
            }

            path = candidate;
            return true;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            error = $"无法解析录音恢复文件：{ex.Message}";
            return false;
        }
    }

    public static void TryDeleteManifest(string wavPath)
        => TryDelete(ManifestPath(wavPath));

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }
}

internal static class WavePcmRecovery
{
    private const int MaxChunks = 64;
    private const short ExpectedChannels = 1;
    private const int ExpectedSampleRate = 16_000;
    private const short ExpectedBitsPerSample = 16;
    private const short ExpectedBlockAlign = 2;
    private const int ExpectedByteRate = 32_000;

    public static bool TryInspect(
        string path,
        out WavePcmInspection inspection,
        out string error)
    {
        inspection = null!;
        error = string.Empty;
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.SequentialScan);
            if (stream.Length < 12)
            {
                error = "WAV 文件不足 12 字节。";
                return false;
            }

            var header = new byte[12];
            stream.ReadExactly(header);
            if (!HasAscii(header, 0, "RIFF") || !HasAscii(header, 8, "WAVE"))
            {
                error = "WAV 文件缺少 RIFF/WAVE 头。";
                return false;
            }

            var declaredRiffBytes = BitConverter.ToUInt32(header, 4);
            var chunkHeader = new byte[8];
            var formatHeader = new byte[16];
            var offset = 12L;
            var formatFound = false;
            var dataOffset = -1L;
            var declaredDataBytes = 0u;
            for (var chunkIndex = 0; chunkIndex < MaxChunks; chunkIndex++)
            {
                if (offset + chunkHeader.Length > stream.Length)
                {
                    break;
                }

                stream.Seek(offset, SeekOrigin.Begin);
                stream.ReadExactly(chunkHeader);
                var chunkId = Encoding.ASCII.GetString(chunkHeader, 0, 4);
                var chunkSize = BitConverter.ToUInt32(chunkHeader, 4);
                var payloadOffset = offset + chunkHeader.Length;
                if (chunkId == "fmt ")
                {
                    if (chunkSize < formatHeader.Length
                        || payloadOffset + formatHeader.Length > stream.Length)
                    {
                        error = "WAV 的 fmt 块无效。";
                        return false;
                    }

                    stream.Seek(payloadOffset, SeekOrigin.Begin);
                    stream.ReadExactly(formatHeader);
                    var format = BitConverter.ToInt16(formatHeader, 0);
                    var channels = BitConverter.ToInt16(formatHeader, 2);
                    var sampleRate = BitConverter.ToInt32(formatHeader, 4);
                    var byteRate = BitConverter.ToInt32(formatHeader, 8);
                    var blockAlign = BitConverter.ToInt16(formatHeader, 12);
                    var bitsPerSample = BitConverter.ToInt16(formatHeader, 14);
                    if (format != 1
                        || channels != ExpectedChannels
                        || sampleRate != ExpectedSampleRate
                        || byteRate != ExpectedByteRate
                        || blockAlign != ExpectedBlockAlign
                        || bitsPerSample != ExpectedBitsPerSample)
                    {
                        error = "WAV 不是 16 kHz / 单声道 / 16 位 PCM。";
                        return false;
                    }

                    formatFound = true;
                }
                else if (chunkId == "data")
                {
                    if (!formatFound)
                    {
                        error = "WAV 的 data 块出现在 fmt 块之前。";
                        return false;
                    }

                    dataOffset = payloadOffset;
                    declaredDataBytes = chunkSize;
                    break;
                }

                var nextOffset = payloadOffset + chunkSize + (chunkSize % 2);
                if (nextOffset <= offset)
                {
                    error = "WAV 块长度无效。";
                    return false;
                }

                offset = nextOffset;
            }

            if (!formatFound || dataOffset < 0)
            {
                error = "WAV 缺少 fmt 或 data 块。";
                return false;
            }

            var actualBytes = Math.Max(0, stream.Length - dataOffset);
            var alignedBytes = actualBytes - actualBytes % ExpectedBlockAlign;
            var expectedRiffBytes = 36u + (uint)alignedBytes;
            inspection = new WavePcmInspection(
                dataOffset,
                alignedBytes,
                declaredDataBytes,
                declaredRiffBytes,
                declaredDataBytes != alignedBytes
                    || declaredRiffBytes != expectedRiffBytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            error = $"无法读取 WAV 文件：{ex.Message}";
            return false;
        }
    }

    public static void WriteRepairedCopy(
        string sourcePath,
        WavePcmInspection inspection,
        string destinationPath)
    {
        using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.SequentialScan);
        source.Seek(inspection.DataOffset, SeekOrigin.Begin);
        using var target = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.WriteThrough);
        using var writer = new BinaryWriter(target, Encoding.ASCII, leaveOpen: true);
        WriteHeader(writer, inspection.DataBytes);
        var buffer = new byte[64 * 1024];
        var remaining = inspection.DataBytes;
        while (remaining > 0)
        {
            var read = source.Read(
                buffer,
                0,
                (int)Math.Min(buffer.Length, remaining));
            if (read == 0)
            {
                throw new EndOfStreamException("WAV 数据在修复时提前结束。");
            }

            target.Write(buffer, 0, read);
            remaining -= read;
        }

        target.Flush(flushToDisk: true);
    }

    private static void WriteHeader(BinaryWriter writer, long dataBytes)
    {
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write((uint)(36 + dataBytes));
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16u);
        writer.Write((short)1);
        writer.Write(ExpectedChannels);
        writer.Write(ExpectedSampleRate);
        writer.Write(ExpectedByteRate);
        writer.Write(ExpectedBlockAlign);
        writer.Write(ExpectedBitsPerSample);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write((uint)dataBytes);
    }

    private static bool HasAscii(byte[] bytes, int offset, string value)
    {
        if (offset < 0 || offset + value.Length > bytes.Length)
        {
            return false;
        }

        for (var index = 0; index < value.Length; index++)
        {
            if (bytes[offset + index] != value[index])
            {
                return false;
            }
        }

        return true;
    }
}
