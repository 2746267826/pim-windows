using System.IO;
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
