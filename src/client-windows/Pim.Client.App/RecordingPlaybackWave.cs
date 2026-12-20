using System.Buffers.Binary;
using System.IO;
using OpusSharp.Core;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

internal sealed record RecordingPlaybackWaveFile(string Path, long TotalSamples, long StartSample);

internal static class RecordingPlaybackWave
{
    internal const int SampleRate = 16_000;
    private const int HeaderLength = 44;

    public static RecordingPlaybackWaveFile Create(
        IReadOnlyList<LocalNoteMaterialFile> chunks,
        long recordingOffsetSamples)
    {
        if (chunks.Count == 0 || recordingOffsetSamples < 0)
        {
            throw new InvalidDataException("该录音没有可播放的音频分片。");
        }

        var ordered = chunks
            .OrderBy(chunk => chunk.Material.RecordingSegment ?? 1)
            .ThenBy(chunk => chunk.Material.RecordingChunkIndex ?? 1)
            .ToArray();
        var samplesByChunk = ordered
            .Select(chunk => (Chunk: chunk, Samples: ResolveSampleCount(chunk)))
            .ToArray();
        var totalSamples = samplesByChunk.Sum(item => item.Samples);
        if (totalSamples <= 0 || recordingOffsetSamples > totalSamples)
        {
            throw new InvalidDataException("转写定位样本超出录音范围。");
        }

        var byteLength = checked(totalSamples * sizeof(short));
        if (byteLength > uint.MaxValue - HeaderLength)
        {
            throw new InvalidDataException("录音超过播放器支持的长度。");
        }

        var directory = Path.Combine(Path.GetTempPath(), "pim-recording-playback");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            WriteWaveHeader(output, byteLength);
            foreach (var item in samplesByChunk)
            {
                DecodeChunk(item.Chunk, output);
            }
            if (output.Length != HeaderLength + byteLength)
            {
                throw new InvalidDataException("录音解码样本数与材料清单不一致。");
            }

            return new RecordingPlaybackWaveFile(
                path,
                totalSamples,
                Math.Min(recordingOffsetSamples, totalSamples));
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    private static void DecodeChunk(LocalNoteMaterialFile chunk, Stream output)
    {
        var bytes = File.ReadAllBytes(chunk.AbsolutePath);
        if (string.Equals(chunk.Material.MediaType, "audio/wav", StringComparison.OrdinalIgnoreCase))
        {
            CopyPcmWaveChunk(bytes, chunk.Material.RecordingSamples, output);
            return;
        }
        if (!string.Equals(chunk.Material.MediaType, "audio/ogg", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("录音格式暂不受播放器支持。");
        }

        var inspection = OpusOggInspector.Inspect(bytes);
        if (!inspection.HasEos
            || inspection.CompleteBytes != bytes.Length
            || chunk.Material.RecordingSamples is { } expectedSamples
                && inspection.ValidSamples != expectedSamples)
        {
            throw new InvalidDataException("录音分片未通过 Ogg/Opus 完整性校验。");
        }

        using var packets = new MemoryStream();
        using var decoder = new OpusDecoder(SampleRate, 1);
        var decoded = new List<short>();
        var frame = new short[5_760];
        var cursor = 0;
        var packetIndex = 0;
        while (cursor < bytes.Length)
        {
            var page = bytes.AsSpan(cursor);
            var lacingCount = page[26];
            var lacing = page.Slice(27, lacingCount);
            var payloadOffset = 27 + lacingCount;
            foreach (var size in lacing)
            {
                packets.Write(page.Slice(payloadOffset, size));
                payloadOffset += size;
                if (size == 255)
                {
                    continue;
                }

                var packet = packets.ToArray();
                packets.SetLength(0);
                if (packetIndex++ >= 2)
                {
                    var sampleCount = decoder.Decode(
                        packet,
                        packet.Length,
                        frame,
                        frame.Length,
                        false);
                    decoded.AddRange(frame.AsSpan(0, sampleCount).ToArray());
                }
            }

            cursor += 27 + lacingCount + lacing.ToArray().Sum(value => (int)value);
        }

        var playable = decoded
            .Skip(inspection.PreSkip / 3)
            .Take(checked((int)inspection.ValidSamples));
        using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        foreach (var sample in playable)
        {
            writer.Write(sample);
        }
    }

    private static void CopyPcmWaveChunk(byte[] bytes, long? expectedSamples, Stream output)
    {
        var (dataOffset, dataLength) = InspectPcmWaveChunk(bytes);
        var actualSamples = dataLength / sizeof(short);
        if (expectedSamples is { } samples && samples != actualSamples)
        {
            throw new InvalidDataException("录音 WAV 格式或样本数与固定材料信息不一致。");
        }

        output.Write(bytes, dataOffset, dataLength);
    }

    private static long ResolveSampleCount(LocalNoteMaterialFile chunk)
    {
        if (chunk.Material.RecordingSamples is { } samples)
        {
            return samples;
        }

        var bytes = File.ReadAllBytes(chunk.AbsolutePath);
        if (string.Equals(chunk.Material.MediaType, "audio/wav", StringComparison.OrdinalIgnoreCase))
        {
            var (_, dataLength) = InspectPcmWaveChunk(bytes);
            return dataLength / sizeof(short);
        }
        if (string.Equals(chunk.Material.MediaType, "audio/ogg", StringComparison.OrdinalIgnoreCase))
        {
            var inspection = OpusOggInspector.Inspect(bytes);
            if (!inspection.HasEos || inspection.CompleteBytes != bytes.Length)
            {
                throw new InvalidDataException("录音分片未通过 Ogg/Opus 完整性校验。");
            }

            return inspection.ValidSamples;
        }

        throw new InvalidDataException("录音格式暂不受播放器支持。");
    }

    private static (int DataOffset, int DataLength) InspectPcmWaveChunk(byte[] bytes)
    {
        if (bytes.Length < HeaderLength
            || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("录音 WAV 文件头无效。");
        }

        var cursor = 12;
        var isPcm16Mono16KHz = false;
        var dataOffset = -1;
        var dataLength = -1;
        while (cursor <= bytes.Length - 8)
        {
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(cursor + 4, 4));
            var chunkStart = cursor + 8;
            if (chunkSize > bytes.Length - chunkStart)
            {
                throw new InvalidDataException("录音 WAV 分块长度越界。");
            }

            if (bytes.AsSpan(cursor, 4).SequenceEqual("fmt "u8))
            {
                if (chunkSize < 16)
                {
                    throw new InvalidDataException("录音 WAV 格式块长度无效。");
                }
                var format = bytes.AsSpan(chunkStart, checked((int)chunkSize));
                isPcm16Mono16KHz = BinaryPrimitives.ReadUInt16LittleEndian(format) == 1
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[2..]) == 1
                    && BinaryPrimitives.ReadUInt32LittleEndian(format[4..]) == SampleRate
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[14..]) == 16;
            }
            else if (bytes.AsSpan(cursor, 4).SequenceEqual("data"u8))
            {
                dataOffset = chunkStart;
                dataLength = checked((int)chunkSize);
            }

            cursor = checked(chunkStart + (int)chunkSize + (int)(chunkSize & 1));
        }

        if (!isPcm16Mono16KHz || dataOffset < 0 || dataLength % sizeof(short) != 0)
        {
            throw new InvalidDataException("录音 WAV 格式无效。");
        }

        return (dataOffset, dataLength);
    }

    private static void WriteWaveHeader(Stream output, long dataLength)
    {
        Span<byte> header = stackalloc byte[HeaderLength];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], checked((uint)(dataLength + 36)));
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], SampleRate * sizeof(short));
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], sizeof(short));
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], checked((uint)dataLength));
        output.Write(header);
    }
}
