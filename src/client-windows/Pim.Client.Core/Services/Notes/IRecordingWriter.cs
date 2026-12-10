namespace Pim.Client.Core.Services.Notes;

public interface IRecordingWriter : IDisposable
{
    string Path { get; }

    long DataBytes { get; }

    double PeakLevel { get; }

    long SourceSamples { get; }

    int RecordingSegment { get; }

    int ChunkIndex { get; }

    long StartSourceSample { get; }

    string MediaType { get; }

    bool NeedsRollover { get; }

    void Append(ReadOnlySpan<byte> pcm);

    WavePcmResult Complete();

    void Checkpoint();

    ReadOnlyMemory<byte> TakeOverflow();
}
