using System.IO;
using System.Security.Cryptography;
using System.Text;
using Pim.Client.App;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App.Tests;

internal static class RecordingRecoveryTestArtifacts
{
    public static string WriteUnsealedWave(
        string recordingsRoot,
        string fileName,
        byte[] pcm)
    {
        Directory.CreateDirectory(recordingsRoot);
        var path = Path.Combine(recordingsRoot, fileName);
        using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.Read,
            64 * 1024,
            FileOptions.WriteThrough);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        WriteHeader(writer, dataBytes: 0);
        stream.Write(pcm);
        stream.Flush(flushToDisk: true);
        return path;
    }

    public static string WriteSealedWave(
        string recordingsRoot,
        string fileName,
        byte[] pcm)
    {
        Directory.CreateDirectory(recordingsRoot);
        var path = Path.Combine(recordingsRoot, fileName);
        using (var writer = new WavePcmWriter(path))
        {
            writer.Append(pcm);
            writer.Complete();
        }

        return path;
    }

    public static string WriteEmptyWave(string recordingsRoot, string fileName)
    {
        Directory.CreateDirectory(recordingsRoot);
        var path = Path.Combine(recordingsRoot, fileName);
        using (var writer = new WavePcmWriter(path))
        {
            writer.Complete();
        }

        return path;
    }

    public static string WriteCorruptWave(string recordingsRoot, string fileName)
    {
        Directory.CreateDirectory(recordingsRoot);
        var path = Path.Combine(recordingsRoot, fileName);
        File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
        return path;
    }

    public static void WriteManifest(
        string wavPath,
        Guid noteId,
        Guid recordingId,
        int recordingNumber = 1,
        int recordingSegment = 1)
        => RecordingRecoveryFiles.WriteManifest(
            wavPath,
            new RecordingManifest
            {
                NoteId = noteId,
                RecordingId = recordingId,
                RecordingNumber = recordingNumber,
                RecordingSegment = recordingSegment,
                FileName = Path.GetFileName(wavPath),
                CreatedAt = DateTimeOffset.UtcNow,
            });

    public static byte[] PcmSamples(int sampleCount)
    {
        var pcm = new byte[sampleCount * 2];
        for (var index = 0; index < sampleCount; index++)
        {
            var sample = (short)(index % 200 - 100);
            pcm[index * 2] = (byte)sample;
            pcm[index * 2 + 1] = (byte)(sample >> 8);
        }

        return pcm;
    }

    public static uint ReadDeclaredDataBytes(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return bytes.Length >= 44 ? BitConverter.ToUInt32(bytes, 40) : 0;
    }

    public static async Task AssertMaterialBytesAsync(
        LocalNoteStore store,
        Guid noteId,
        LocalNoteMaterial material,
        byte[] expectedPcm)
    {
        var resolved = await store.ResolveMaterialFileAsync(noteId, material.MaterialId);
        var bytes = await File.ReadAllBytesAsync(resolved.AbsolutePath);
        Xunit.Assert.Equal(44 + expectedPcm.Length, bytes.LongLength);
        Xunit.Assert.Equal((uint)expectedPcm.Length, BitConverter.ToUInt32(bytes, 40));
        Xunit.Assert.Equal(expectedPcm, bytes[44..]);
        Xunit.Assert.Equal(
            material.ContentSha256,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private static void WriteHeader(BinaryWriter writer, long dataBytes)
    {
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write((uint)(36 + dataBytes));
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16u);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(16_000);
        writer.Write(32_000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write((uint)dataBytes);
    }
}

internal sealed class RecoveryTestCaptureFactory : IAudioCaptureBackendFactory
{
    public RecoveryTestCapture? Last { get; private set; }

    public IAudioCaptureBackend Create(
        int sampleRate,
        short channels,
        short bitsPerSample)
    {
        Last = new RecoveryTestCapture();
        return Last;
    }
}

internal sealed class RecoveryTestCapture : IAudioCaptureBackend
{
    public event Action<byte[]>? DataAvailable;

    public int StopCount { get; private set; }

    public void Start()
    {
    }

    public void Stop() => StopCount++;

    public void Dispose()
    {
    }

    public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);
}

internal sealed class StartFailureRecoveryCaptureFactory : IAudioCaptureBackendFactory
{
    public StartFailureRecoveryCapture? Last { get; private set; }

    public IAudioCaptureBackend Create(
        int sampleRate,
        short channels,
        short bitsPerSample)
        => Last = new StartFailureRecoveryCapture();
}

internal sealed class StartFailureRecoveryCapture : IAudioCaptureBackend
{
    public event Action<byte[]>? DataAvailable;

    public int StartSamples { get; private set; }

    public void Start()
    {
        StartSamples = 160;
        DataAvailable?.Invoke(RecordingRecoveryTestArtifacts.PcmSamples(StartSamples));
        throw new IOException("synthetic capture startup failure");
    }

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}

internal sealed class StartFailureThenSuccessCaptureFactory : IAudioCaptureBackendFactory
{
    public StartFailureRecoveryCapture? Failed { get; private set; }

    public RecoveryTestCapture? Last { get; private set; }

    public int CreateCount { get; private set; }

    public IAudioCaptureBackend Create(
        int sampleRate,
        short channels,
        short bitsPerSample)
    {
        CreateCount++;
        if (CreateCount == 1)
        {
            return Failed = new StartFailureRecoveryCapture();
        }

        return Last = new RecoveryTestCapture();
    }
}

internal sealed class BlockingStartCaptureFactory : IAudioCaptureBackendFactory
{
    public BlockingStartCapture? Last { get; private set; }

    public IAudioCaptureBackend Create(
        int sampleRate,
        short channels,
        short bitsPerSample)
        => Last = new BlockingStartCapture();
}

internal sealed class BlockingStartCapture : IAudioCaptureBackend
{
    public event Action<byte[]>? DataAvailable;

    public ManualResetEventSlim Started { get; } = new(false);

    public ManualResetEventSlim Release { get; } = new(false);

    public void Start()
    {
        Started.Set();
        Release.Wait(TimeSpan.FromSeconds(30));
    }

    public void Stop()
    {
    }

    public void Dispose()
    {
        Release.Set();
    }

    public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);
}
