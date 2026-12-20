using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using OpusSharp.Core;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

internal sealed record RecordingPlaybackWaveFile(
    string Path,
    long TotalSamples,
    long StartSample,
    IReadOnlyList<double> WaveformPeaks);

internal static class RecordingPlaybackWave
{
    internal const int SampleRate = 16_000;
    internal const int WaveformPeakCount = 72;
    private const int HeaderLength = 44;

    internal static int FindChunkIndex(
        IReadOnlyList<(long BaseSample, long Samples)> chunks,
        long sample)
    {
        if (chunks.Count == 0 || sample < 0)
        {
            throw new InvalidDataException("录音样本定位无效。");
        }

        for (var index = 0; index < chunks.Count; index++)
        {
            var chunk = chunks[index];
            if (chunk.Samples <= 0 || chunk.BaseSample < 0)
            {
                throw new InvalidDataException("录音分片时间轴无效。");
            }

            if (sample < checked(chunk.BaseSample + chunk.Samples))
            {
                return index;
            }
        }

        if (sample == checked(chunks[^1].BaseSample + chunks[^1].Samples))
        {
            return chunks.Count - 1;
        }

        throw new InvalidDataException("录音样本定位超出连续时间轴。");
    }

    internal static string InferMediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".wav" => "audio/wav",
        ".ogg" or ".opus" => "audio/ogg",
        _ => "application/octet-stream",
    };

    internal static LocalNoteMaterialFile? FindVerifiedLocalFile(
        Guid? materialId,
        long expectedLength,
        string expectedSha256,
        IReadOnlyList<LocalNoteMaterialFile> materials)
    {
        if (materialId is not { } id || id == Guid.Empty)
        {
            return null;
        }

        return materials.FirstOrDefault(material =>
            material.Material.MaterialId == id
            && material.Material.Length == expectedLength
            && string.Equals(
                material.Material.ContentSha256,
                expectedSha256,
                StringComparison.OrdinalIgnoreCase)
            && File.Exists(material.AbsolutePath));
    }

    public static RecordingPlaybackWaveFile CreateChunk(
        LocalNoteMaterialFile chunk,
        long startSample)
    {
        if (startSample < 0)
        {
            throw new InvalidDataException("转写定位样本不能为负数。");
        }

        var bytes = File.ReadAllBytes(chunk.AbsolutePath);
        if (chunk.Material.Length != bytes.Length
            || !string.IsNullOrWhiteSpace(chunk.Material.ContentSha256)
                && !string.Equals(
                    Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                    chunk.Material.ContentSha256,
                    StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("录音分片内容与固定材料信息不一致。");
        }

        short[] samples;
        if (string.Equals(chunk.Material.MediaType, "audio/wav", StringComparison.OrdinalIgnoreCase))
        {
            samples = ReadPcmWaveChunk(bytes, chunk.Material.RecordingSamples);
        }
        else if (string.Equals(chunk.Material.MediaType, "audio/ogg", StringComparison.OrdinalIgnoreCase))
        {
            samples = DecodeOpusChunk(bytes, chunk.Material.RecordingSamples);
        }
        else
        {
            throw new InvalidDataException("录音格式暂不受播放器支持。");
        }

        if (samples.Length == 0 || startSample > samples.Length)
        {
            throw new InvalidDataException("转写定位样本超出录音分片范围。");
        }

        var dataLength = checked((long)samples.Length * sizeof(short));
        if (dataLength > uint.MaxValue - HeaderLength)
        {
            throw new InvalidDataException("录音分片超过播放器支持的长度。");
        }

        var directory = Path.Combine(Path.GetTempPath(), "pim-recording-playback");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            WriteWaveHeader(output, dataLength);
            using (var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                foreach (var sample in samples)
                {
                    writer.Write(sample);
                }
            }

            return new RecordingPlaybackWaveFile(
                path,
                samples.Length,
                startSample,
                CalculateWaveformPeaks(samples));
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    public static long GetSampleCount(LocalNoteMaterialFile chunk)
    {
        var bytes = File.ReadAllBytes(chunk.AbsolutePath);
        if (chunk.Material.Length != bytes.Length
            || !string.IsNullOrWhiteSpace(chunk.Material.ContentSha256)
                && !string.Equals(
                    Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                    chunk.Material.ContentSha256,
                    StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("录音分片长度与固定材料信息不一致。");
        }

        if (string.Equals(chunk.Material.MediaType, "audio/wav", StringComparison.OrdinalIgnoreCase))
        {
            var (_, dataLength) = InspectPcmWaveChunk(bytes);
            var samples = dataLength / sizeof(short);
            if (chunk.Material.RecordingSamples is { } expected && expected != samples)
            {
                throw new InvalidDataException("录音 WAV 样本数与固定材料信息不一致。");
            }

            return samples;
        }

        if (string.Equals(chunk.Material.MediaType, "audio/ogg", StringComparison.OrdinalIgnoreCase))
        {
            var inspection = OpusOggInspector.Inspect(bytes);
            if (!inspection.HasEos
                || inspection.CompleteBytes != bytes.Length
                || chunk.Material.RecordingSamples is { } expected
                    && inspection.ValidSamples != expected)
            {
                throw new InvalidDataException("录音分片未通过 Ogg/Opus 完整性校验。");
            }

            return inspection.ValidSamples;
        }

        throw new InvalidDataException("录音格式暂不受播放器支持。");
    }

    private static short[] DecodeOpusChunk(byte[] bytes, long? expectedSamples)
    {
        var inspection = OpusOggInspector.Inspect(bytes);
        if (!inspection.HasEos
            || inspection.CompleteBytes != bytes.Length
            || expectedSamples is { } expected && inspection.ValidSamples != expected)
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

        var preSkipSamples = inspection.PreSkip / 3;
        var validSamples = checked((int)inspection.ValidSamples);
        var playable = decoded.Skip(preSkipSamples).Take(validSamples).ToArray();
        if (playable.Length != validSamples)
        {
            throw new InvalidDataException("录音 Ogg/Opus 解码样本数与固定材料信息不一致。");
        }

        return playable;
    }

    private static short[] ReadPcmWaveChunk(byte[] bytes, long? expectedSamples)
    {
        var (dataOffset, dataLength) = InspectPcmWaveChunk(bytes);
        var actualSamples = dataLength / sizeof(short);
        if (expectedSamples is { } samples && samples != actualSamples)
        {
            throw new InvalidDataException("录音 WAV 样本数与固定材料信息不一致。");
        }

        var result = new short[actualSamples];
        for (var index = 0; index < result.Length; index++)
        {
            result[index] = BinaryPrimitives.ReadInt16LittleEndian(
                bytes.AsSpan(dataOffset + index * sizeof(short), sizeof(short)));
        }

        return result;
    }

    private static IReadOnlyList<double> CalculateWaveformPeaks(short[] samples)
    {
        var peakCount = Math.Min(WaveformPeakCount, samples.Length);
        var peaks = new double[peakCount];
        for (var peakIndex = 0; peakIndex < peakCount; peakIndex++)
        {
            var start = (int)((long)peakIndex * samples.Length / peakCount);
            var end = Math.Max(start + 1, (int)((long)(peakIndex + 1) * samples.Length / peakCount));
            var peak = 0.0;
            for (var sampleIndex = start; sampleIndex < end; sampleIndex++)
            {
                peak = Math.Max(peak, Math.Abs((int)samples[sampleIndex]) / 32768.0);
            }

            peaks[peakIndex] = peak;
        }

        return peaks;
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
