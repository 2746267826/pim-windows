using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using Pim.Client.App;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.App.Tests;

public sealed class RecordingPlaybackWaveTests
{
    [Theory]
    [InlineData("recording.opus", "audio/ogg")]
    [InlineData("recording.ogg", "audio/ogg")]
    [InlineData("recording.wav", "audio/wav")]
    public void InfersSupportedRecordingMediaTypes(string path, string expected)
    {
        Assert.Equal(expected, RecordingPlaybackWave.InferMediaType(path));
    }

    [Fact]
    public void ResolvesSamplePositionsAcrossPhysicalRecordingChunks()
    {
        var chunks = new (long BaseSample, long Samples)[]
        {
            (0, 10),
            (10, 5),
            (15, 20),
        };

        Assert.Equal(0, RecordingPlaybackWave.FindChunkIndex(chunks, 0));
        Assert.Equal(0, RecordingPlaybackWave.FindChunkIndex(chunks, 9));
        Assert.Equal(1, RecordingPlaybackWave.FindChunkIndex(chunks, 10));
        Assert.Equal(2, RecordingPlaybackWave.FindChunkIndex(chunks, 15));
        Assert.Equal(2, RecordingPlaybackWave.FindChunkIndex(chunks, 35));
        Assert.Throws<InvalidDataException>(() => RecordingPlaybackWave.FindChunkIndex(chunks, 36));
    }

    [Fact]
    public void FindsLocalMaterialByStableIdentityWhenItsPathDiffersFromServerPath()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "pim-recording-playback-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var localPath = Path.Combine(root, "content-addressed.opus");
        var bytes = new byte[] { 1, 2, 3, 4 };
        File.WriteAllBytes(localPath, bytes);
        var materialId = Guid.NewGuid();
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var localFile = new LocalNoteMaterialFile(
            new LocalNoteMaterial
            {
                MaterialId = materialId,
                Kind = LocalNoteMaterialKind.RecordingSegment,
                DisplayName = "录音.opus",
                ContentSha256 = sha256,
                RelativePath = "materials/content-addressed.opus",
                MediaType = "audio/ogg",
                Length = bytes.Length,
                AddedAt = DateTimeOffset.UnixEpoch,
            },
            localPath);

        try
        {
            Assert.Same(
                localFile,
                RecordingPlaybackWave.FindVerifiedLocalFile(
                    materialId,
                    bytes.Length,
                    sha256,
                    [localFile]));
            Assert.Null(RecordingPlaybackWave.FindVerifiedLocalFile(
                materialId,
                bytes.Length + 1,
                sha256,
                [localFile]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Failed", 0, true)]
    [InlineData("Unknown", 9, true)]
    [InlineData("Queued", 0, false)]
    [InlineData("Running", 0, false)]
    [InlineData("Succeeded", 0, false)]
    [InlineData("Failed", 10, false)]
    public void AllowsOnlyFreshlyRecoverableFailedSegmentsUnderAttemptLimit(
        string status,
        int attempts,
        bool expected)
    {
        Assert.Equal(expected, NativeNotesWindow.CanRetryTranscriptSegment(status, attempts));
    }

    [Fact]
    public void DerivesSampleCountForLegacyWaveMaterialWithoutRecordingSamples()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "pim-recording-playback-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var wavePath = Path.Combine(root, "legacy.wav");
        var waveBytes = new byte[44 + 3 * sizeof(short)];
        "RIFF"u8.CopyTo(waveBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(waveBytes.AsSpan(4), (uint)(waveBytes.Length - 8));
        "WAVEfmt "u8.CopyTo(waveBytes.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(waveBytes.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(waveBytes.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(waveBytes.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(waveBytes.AsSpan(24), RecordingPlaybackWave.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(waveBytes.AsSpan(28), RecordingPlaybackWave.SampleRate * sizeof(short));
        BinaryPrimitives.WriteUInt16LittleEndian(waveBytes.AsSpan(32), sizeof(short));
        BinaryPrimitives.WriteUInt16LittleEndian(waveBytes.AsSpan(34), 16);
        "data"u8.CopyTo(waveBytes.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(waveBytes.AsSpan(40), 3 * sizeof(short));
        BinaryPrimitives.WriteInt16LittleEndian(waveBytes.AsSpan(44), 12);
        BinaryPrimitives.WriteInt16LittleEndian(waveBytes.AsSpan(46), -34);
        BinaryPrimitives.WriteInt16LittleEndian(waveBytes.AsSpan(48), 56);
        File.WriteAllBytes(wavePath, waveBytes);

        RecordingPlaybackWaveFile? playback = null;
        try
        {
            var material = new LocalNoteMaterial
            {
                MaterialId = Guid.NewGuid(),
                Kind = LocalNoteMaterialKind.RecordingSegment,
                DisplayName = "legacy.wav",
                ContentSha256 = string.Empty,
                RelativePath = "legacy.wav",
                MediaType = "audio/wav",
                Length = waveBytes.Length,
                AddedAt = DateTimeOffset.UtcNow,
                RecordingId = Guid.NewGuid(),
                RecordingSegment = 1,
                RecordingChunkIndex = 1,
            };
            playback = RecordingPlaybackWave.CreateChunk(
                new LocalNoteMaterialFile(material, wavePath),
                startSample: 1);

            Assert.Equal(3, playback.TotalSamples);
            Assert.Equal(1, playback.StartSample);
            Assert.Equal(3, playback.WaveformPeaks.Count);
            Assert.All(playback.WaveformPeaks, peak => Assert.True(peak > 0));
            Assert.Equal(waveBytes.AsSpan(44).ToArray(), File.ReadAllBytes(playback.Path).AsSpan(44).ToArray());
        }
        finally
        {
            if (playback is not null)
            {
                File.Delete(playback.Path);
            }
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BuildsOneSampleAddressableWaveFromAnOpusRecordingChunk()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "pim-recording-playback-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var recordingId = Guid.NewGuid();
        var oggPath = Path.Combine(root, "chunk.opus");
        var pcm = new byte[RecordingPlaybackWave.SampleRate * sizeof(short)];
        for (var index = 0; index < pcm.Length / sizeof(short); index++)
        {
            var value = (short)(index % 200 - 100);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(index * sizeof(short)), value);
        }

        RecordingPlaybackWaveFile? wave = null;
        try
        {
            using (var writer = new OpusOggWriter(
                oggPath,
                Guid.NewGuid(),
                recordingId,
                1,
                1,
                1,
                0,
                writeManifest: false))
            {
                writer.Append(pcm);
                writer.Complete();
            }

            var material = new LocalNoteMaterial
            {
                MaterialId = Guid.NewGuid(),
                Kind = LocalNoteMaterialKind.RecordingSegment,
                DisplayName = "录音-001.opus",
                ContentSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(oggPath))),
                RelativePath = "chunk.opus",
                MediaType = "audio/ogg",
                Length = new FileInfo(oggPath).Length,
                AddedAt = DateTimeOffset.UtcNow,
                RecordingId = recordingId,
                RecordingSegment = 1,
                RecordingChunkIndex = 1,
                RecordingSamples = RecordingPlaybackWave.SampleRate,
            };
            wave = RecordingPlaybackWave.CreateChunk(
                new LocalNoteMaterialFile(material, oggPath),
                RecordingPlaybackWave.SampleRate / 2);

            var header = File.ReadAllBytes(wave.Path).AsSpan(0, 44);
            Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(header[..4]));
            Assert.Equal(RecordingPlaybackWave.SampleRate, BinaryPrimitives.ReadInt32LittleEndian(header[24..]));
            Assert.Equal(RecordingPlaybackWave.SampleRate, wave.TotalSamples);
            Assert.Equal(RecordingPlaybackWave.SampleRate / 2, wave.StartSample);
            Assert.Equal(RecordingPlaybackWave.WaveformPeakCount, wave.WaveformPeaks.Count);
            Assert.Contains(wave.WaveformPeaks, peak => peak > 0);
            Assert.Equal(44 + RecordingPlaybackWave.SampleRate * sizeof(short), new FileInfo(wave.Path).Length);
        }
        finally
        {
            if (wave is not null)
            {
                File.Delete(wave.Path);
            }
            Directory.Delete(root, recursive: true);
        }
    }
}
