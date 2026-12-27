using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using OpusSharp.Core;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

internal enum OpusPageWriteStage
{
    AfterWriteBeforeFlush,
    AfterFlushBeforeStateCommit,
}

internal sealed class OpusPageWriteException : IOException
{
    public OpusPageWriteException(Exception innerException)
        : base("Ogg 页面写入失败，已回滚到上一个有效页面。", innerException)
    {
    }
}

/// <summary>
/// Streams 16 kHz mono PCM into one continuous Opus logical stream. Ogg pages
/// are flushed every second; the sidecar PCM file contains only input not yet
/// covered by a durable page.
/// </summary>
public sealed class OpusOggWriter : IRecordingWriter
{
    internal const int SourceRate = 16_000;
    internal const int Channels = 1;
    internal const int FrameSamples = 320;
    internal const int Bitrate = 24_000;
    internal const long ChunkLimitSamples = 60L * SourceRate;
    internal const string EncoderIdentity = "Xiph libopus v1.6.1";
    internal const int TailHeaderBytes = sizeof(long);

    internal static Action<OpusOggWriter, OpusPageWriteStage, bool>? PageWriteObserver
    {
        get;
        set;
    }

    internal static Action<OpusOggWriter>? TailCommitObserver { get; set; }

    private readonly object _sync = new();
    private readonly OpusEncoder _encoder;
    private readonly FileStream _stream;
    private readonly List<byte[]> _pagePackets = [];
    private readonly byte[] _framePcm = new byte[FrameSamples * sizeof(short)];
    private int _frameBytes;
    private int _packetsInPage;
    private int _sequence;
    private readonly int _serial;
    private readonly int _preSkip48;
    private readonly int _lookaheadSamples;
    private readonly Guid _noteId;
    private readonly Guid _recordingId;
    private readonly int _recordingNumber;
    private readonly bool _writeManifest;
    private readonly DateTimeOffset _createdAt;
    private readonly MemoryStream _pendingPcm = new();
    private long _totalSourceSamples;
    private long _encodedFrameSamples;
    private long _pendingStartSample;
    private double _peak;
    private bool _completed;
    private bool _finalized;
    private bool _needsRollover;
    private MemoryStream _overflow = new();
    private WavePcmResult? _result;

    public OpusOggWriter(
        string path,
        Guid noteId,
        Guid recordingId,
        int recordingNumber,
        int recordingSegment,
        int chunkIndex,
        long startSourceSample,
        bool writeManifest = true,
        int? serial = null)
    {
        Path = System.IO.Path.GetFullPath(path);
        _noteId = noteId;
        _recordingId = recordingId;
        _recordingNumber = recordingNumber;
        RecordingSegment = recordingSegment;
        ChunkIndex = chunkIndex;
        StartSourceSample = startSourceSample;
        _writeManifest = writeManifest;
        _createdAt = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        _serial = serial ?? BitConverter.ToInt32(Guid.NewGuid().ToByteArray(), 0);
        _stream = new FileStream(Path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.Read, 64 * 1024, FileOptions.WriteThrough);
        try
        {
            RewriteTail();
            _encoder = new OpusEncoder(SourceRate, Channels,
                OpusPredefinedValues.OPUS_APPLICATION_VOIP);
            _encoder.Ctl(EncoderCTL.OPUS_SET_BITRATE, Bitrate);
            _encoder.Ctl(EncoderCTL.OPUS_SET_VBR, 1);
            _encoder.Ctl(EncoderCTL.OPUS_SET_COMPLEXITY, 10);
            var lookahead = 0;
            _encoder.Ctl(EncoderCTL.OPUS_GET_LOOKAHEAD, ref lookahead);
            _lookaheadSamples = lookahead;
            _preSkip48 = _lookaheadSamples * 3;
            var head = new byte[19];
            "OpusHead"u8.CopyTo(head);
            head[8] = 1;
            head[9] = Channels;
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), checked((ushort)_preSkip48));
            BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(12), SourceRate);
            WritePage([head], bos: true, eos: false, granule: 0);
            var vendor = Encoding.UTF8.GetBytes(EncoderIdentity);
            var tags = new byte[16 + vendor.Length];
            "OpusTags"u8.CopyTo(tags);
            BinaryPrimitives.WriteUInt32LittleEndian(tags.AsSpan(8), checked((uint)vendor.Length));
            vendor.CopyTo(tags.AsSpan(12));
            WritePage([tags], bos: false, eos: false, granule: 0);
            PersistManifest(finalized: false);
        }
        catch
        {
            _stream.Dispose();
            TryDelete(Path);
            TryDelete(TailPath);
            TryDelete(TailPath + ".tmp");
            throw;
        }
    }

    public string Path { get; }

    public string TailPath => Path + ".pcm";

    public long DataBytes => Interlocked.Read(ref _totalSourceSamples) * sizeof(short);

    public double PeakLevel
    {
        get
        {
            lock (_sync)
            {
                return _peak;
            }
        }
    }

    public long SourceSamples => Interlocked.Read(ref _totalSourceSamples);

    public int RecordingSegment { get; }

    public int ChunkIndex { get; }

    public long StartSourceSample { get; }

    public string MediaType => "audio/ogg";

    public bool NeedsRollover
    {
        get
        {
            lock (_sync)
            {
                return _needsRollover;
            }
        }
    }

    public int PreSkip => _preSkip48;

    public int LookaheadSamples => _lookaheadSamples;

    public void Append(ReadOnlySpan<byte> pcm)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_completed, this);
            if (_finalized)
            {
                _overflow.Write(pcm);
                return;
            }

            if (_streamHasEos)
            {
                // The EOS page is durable but the seal that followed it
                // failed, so the pending tail is already empty: the new
                // samples would outrun the tail cursor if they were moved
                // into the pending input. Keep them as overflow and finish
                // the seal state below instead.
                _overflow.Write(pcm);
                FinishChunkLocked();
                RewriteTail();
                return;
            }

            var aligned = pcm.Length - pcm.Length % sizeof(short);
            if (aligned <= 0)
            {
                return;
            }

            var remainingSamples = ChunkLimitSamples - _totalSourceSamples;
            var acceptedSamples = Math.Min(remainingSamples, aligned / sizeof(short));
            var acceptedBytes = checked((int)acceptedSamples * sizeof(short));
            var input = pcm[..acceptedBytes];
            if (acceptedBytes < aligned)
            {
                _overflow.Write(pcm[acceptedBytes..aligned]);
            }

            // Cover-case first: once the chunk limit is reached the seal must
            // run before any tail draining. A previous failed seal may have
            // encoded a padding frame past the durable tail (see the clamp in
            // FinishChunkLocked), which would drive the tail cursor past the
            // pending end. Guard the drain with the same cursor arithmetic:
            // when the cursor is still inside the pending tail, drain first
            // so ordinary pages flush every second and the EOS page never
            // has to carry a whole chunk; when a failed seal left the cursor
            // past the tail, skip the drain and let FinishChunkLocked's
            // clamp re-encode the retained tail. The new samples beyond the
            // limit are already overflow, so the seal only re-encodes the
            // retained tail.
            // Accepted PCM accumulates in the in-memory tail first; it is
            // persisted to the sidecar by RewriteTail() before a page write
            // or when this append completes, and the sidecar keeps every
            // sample not yet covered by a durable page.
            var atChunkLimit = _totalSourceSamples + aligned / sizeof(short)
                >= ChunkLimitSamples;
            _pendingPcm.Write(input);
            _totalSourceSamples += acceptedSamples;
            _peak = Math.Max(_peak, CalculatePeak(input));
            if (atChunkLimit)
            {
                var encodedPendingSamples = _encodedFrameSamples - _pendingStartSample;
                var consumedBytes = encodedPendingSamples < 0
                    ? -1
                    : checked((int)encodedPendingSamples * sizeof(short) + _frameBytes);
                if (consumedBytes >= 0 && consumedBytes <= _pendingPcm.Length)
                {
                    DrainAcceptedPcmLocked();
                }

                FinishChunkLocked();
                RewriteTail();
                return;
            }

            // Encode from the accepted-PCM tail rather than directly from this
            // callback. A failed page write can leave earlier accepted samples
            // after the retained frame; draining the tail preserves the exact
            // receive order across callbacks and retries.
            DrainAcceptedPcmLocked();

            RewriteTail();
        }
    }

    public WavePcmResult Complete()
    {
        lock (_sync)
        {
            if (_completed)
            {
                return _result ?? BuildResult();
            }

            FinishChunkLocked(drainBacklog: true);

            RewriteTail();
            _stream.Flush(flushToDisk: true);
            PersistManifest(finalized: true);
            _result = BuildResult();
            _completed = true;
            _stream.Dispose();
            return _result;
        }
    }

    // Final-seal backlog drain. A sustained ordinary-page failure can strand
    // hundreds of encoded packets and the rest of the accepted PCM in
    // memory; sealing then would put every stranded packet on the EOS page
    // and exceed the 255-segment Ogg page limit. When the projected EOS
    // page exceeds a safe packet budget, first encode the remaining tail
    // through the ordinary one-second page rule and flush any older packet
    // batches as ordinary pages, leaving only the true tail for the EOS
    // page. When the projected EOS page already fits, do nothing: the
    // original page structure is preserved exactly, including seals that
    // already encoded a padding frame past the received tail, where
    // flushing those packets as an ordinary page would declare a granule
    // past the final source sample and make the EOS granule regress. The
    // in-callback chunk-limit seal deliberately does not drain: it already
    // drained before reaching the limit, and an extra ordinary page there
    // would move the EOS boundary the existing tests pin down.
    private void DrainBacklogBeforeSealLocked()
    {
        if (_finalized || _streamHasEos || _totalSourceSamples == 0)
        {
            return;
        }

        var encodedPendingSamples = _encodedFrameSamples - _pendingStartSample;
        var pendingSamples = _pendingPcm.Length / sizeof(short);
        if (encodedPendingSamples < 0)
        {
            throw new InvalidDataException("Opus 待编码样本区间出现负值。");
        }

        // Project the EOS page that FinishChunkLocked would write without
        // draining: packets already buffered, frames the tail clamp will
        // still encode, and padding frames the final-granule loop will add.
        var unencodedSamples = pendingSamples
            - Math.Min(encodedPendingSamples, pendingSamples);
        var tailFrames = (unencodedSamples + FrameSamples - 1) / FrameSamples;
        var encodedAfterTail = _encodedFrameSamples + tailFrames * FrameSamples;
        var paddingFrames = encodedAfterTail - _lookaheadSamples < _totalSourceSamples
            ? (_totalSourceSamples - (encodedAfterTail - _lookaheadSamples)
                + FrameSamples - 1) / FrameSamples
            : 0;
        // One packet can occupy several lacing segments, so drain well
        // before the 255-segment hard limit.
        const long maxEosPackets = 200;
        if (_pagePackets.Count + tailFrames + paddingFrames <= maxEosPackets)
        {
            return;
        }

        // A previous failed seal may have encoded a padding frame past the
        // tail; encoding would run the cursor past the pending end. The
        // clamp in FinishChunkLocked re-encodes the retained tail instead.
        if (encodedPendingSamples < pendingSamples)
        {
            DrainAcceptedPcmLocked();
        }

        while (_pagePackets.Count > SourceRate / FrameSamples)
        {
            var batchCount = SourceRate / FrameSamples;
            var restCount = _pagePackets.Count - batchCount;
            var batchValidSamples = Math.Min(
                _encodedFrameSamples - (long)restCount * FrameSamples,
                _totalSourceSamples + _lookaheadSamples);
            FlushOldestPacketsLocked(batchCount, batchValidSamples);
        }
    }

    private void FlushOldestPacketsLocked(int count, long validSamples)
    {
        var batch = _pagePackets.GetRange(0, count);
        var rest = _pagePackets.GetRange(count, _pagePackets.Count - count);
        _pagePackets.Clear();
        _pagePackets.AddRange(batch);
        _packetsInPage = batch.Count;
        _pageFlushCommitted = false;
        try
        {
            FlushAudioPage(eos: false, validSamples: validSamples);
        }
        catch
        {
            if (!_pageFlushCommitted)
            {
                // The page was rolled back; put the uncommitted batch back
                // ahead of the packets that follow it, in original order.
                _pagePackets.Clear();
                _pagePackets.AddRange(batch);
                _pagePackets.AddRange(rest);
            }
            else
            {
                _pagePackets.Clear();
                _pagePackets.AddRange(rest);
            }

            _packetsInPage = _pagePackets.Count;
            throw;
        }

        _pagePackets.AddRange(rest);
        _packetsInPage = _pagePackets.Count;
    }

    public ReadOnlyMemory<byte> TakeOverflow()
    {
        lock (_sync)
        {
            var bytes = _overflow.ToArray();
            _overflow = new MemoryStream();
            return bytes;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_completed)
            {
                return;
            }

            try
            {
                _stream.Flush(flushToDisk: true);
            }
            finally
            {
                _completed = true;
                _stream.Dispose();
            }
        }
    }

    private void DrainAcceptedPcmLocked()
    {
        while (true)
        {
            var encodedPendingSamples = _encodedFrameSamples - _pendingStartSample;
            if (encodedPendingSamples < 0)
            {
                throw new InvalidDataException("Opus 待编码样本区间出现负值。");
            }

            var consumedBytes = checked(
                (int)encodedPendingSamples * sizeof(short)
                + _frameBytes);
            if (consumedBytes < 0 || consumedBytes > _pendingPcm.Length)
            {
                throw new InvalidDataException("Opus 待编码 PCM 尾部游标越界。");
            }

            var remaining = checked((int)_pendingPcm.Length - consumedBytes);
            if (remaining <= 0)
            {
                return;
            }

            var frameCapacity = _framePcm.Length - _frameBytes;
            if (frameCapacity == 0)
            {
                EncodeFrame(_framePcm);
                _frameBytes = 0;
                continue;
            }

            var take = Math.Min(frameCapacity, remaining);
            Buffer.BlockCopy(
                _pendingPcm.GetBuffer(),
                consumedBytes,
                _framePcm,
                _frameBytes,
                take);
            _frameBytes += take;
            if (_frameBytes == _framePcm.Length)
            {
                EncodeFrame(_framePcm);
                _frameBytes = 0;
            }
        }
    }

    private void EncodeFrame(byte[] pcm, bool allowPageFlush = true)
    {
        var packet = new byte[1_275];
        var size = _encoder.Encode(pcm, FrameSamples, packet, packet.Length);
        if (size <= 0)
        {
            throw new IOException("Opus 编码没有产生音频帧。");
        }

        var packetsBefore = _pagePackets.Count;
        var packetsInPageBefore = _packetsInPage;
        var encodedSamplesBefore = _encodedFrameSamples;
        _pagePackets.Add(packet[..size]);
        _packetsInPage++;
        _encodedFrameSamples += FrameSamples;
        if (allowPageFlush && _packetsInPage >= SourceRate / FrameSamples)
        {
            _pageFlushCommitted = false;
            try
            {
                FlushAudioPage(eos: false, validSamples: _encodedFrameSamples);
            }
            catch
            {
                if (_pageFlushCommitted)
                {
                    // The page is durable; do not encode this frame again if
                    // only the manifest write after the commit failed.
                    _frameBytes = 0;
                }
                else
                {
                    // WritePage rolled the file back to the previous durable
                    // page. Restore the frame/page bookkeeping so the still
                    // buffered frame is encoded exactly once on retry.
                    while (_pagePackets.Count > packetsBefore)
                    {
                        _pagePackets.RemoveAt(_pagePackets.Count - 1);
                    }

                    _packetsInPage = packetsInPageBefore;
                    _encodedFrameSamples = encodedSamplesBefore;
                }

                throw;
            }
        }
    }

    private void FinishChunkLocked(bool drainBacklog = false)
    {
        if (_finalized)
        {
            return;
        }

        if (drainBacklog)
        {
            DrainBacklogBeforeSealLocked();
        }

        // Samples already encoded since the last durable page include the
        // encoder lookahead carried by that page's final frame. Anything the
        // previous attempt encoded into a page that was rolled back must be
        // encoded again; padding frames from an earlier failed seal are
        // clamped away so a retry never re-encodes past the received input.
        var encodedPendingSamples = _encodedFrameSamples - _pendingStartSample;
        var pendingSamples = _pendingPcm.Length / sizeof(short);
        if (encodedPendingSamples < 0)
        {
            throw new InvalidDataException("Opus 待编码样本区间出现负值。");
        }

        var pendingOffset = checked(
            (int)Math.Min(encodedPendingSamples, pendingSamples) * sizeof(short));
        var pendingRemaining = checked((int)_pendingPcm.Length - pendingOffset);
        while (pendingRemaining > 0)
        {
            var take = Math.Min(_framePcm.Length, pendingRemaining);
            Array.Clear(_framePcm);
            Buffer.BlockCopy(
                _pendingPcm.GetBuffer(),
                pendingOffset,
                _framePcm,
                0,
                take);
            EncodeFrame(_framePcm, allowPageFlush: false);
            pendingOffset += take;
            pendingRemaining -= take;
        }

        _frameBytes = 0;

        // Opus decoders emit the encoder lookahead before source sample zero.
        // Add a flush frame when the final full frame would otherwise decode
        // to fewer source samples than the granule position declares. Padding
        // frames must stay on the EOS page; flushing a regular page from this
        // loop could declare a granule past the final source sample and make
        // the following EOS granule regress.
        if (_totalSourceSamples > 0)
        {
            while (_encodedFrameSamples - _lookaheadSamples < _totalSourceSamples)
            {
                Array.Clear(_framePcm, 0, _framePcm.Length);
                EncodeFrame(_framePcm, allowPageFlush: false);
            }
        }

        FlushAudioPage(eos: true, validSamples: _totalSourceSamples);
        _pendingPcm.SetLength(0);
        _finalized = true;
        _needsRollover = true;
    }

    private void FlushAudioPage(bool eos, long validSamples)
    {
        if (_pagePackets.Count == 0)
        {
            if (eos && !_streamHasEos)
            {
                WritePage([], bos: false, eos: true,
                    granule: checked(_preSkip48 + validSamples * 3));
                _streamHasEos = true;
                _pendingPcm.SetLength(0);
                _pendingStartSample = validSamples;
                PersistManifest(finalized: false);
            }

            return;
        }

        var granuleSamples = eos
            ? validSamples
            : Math.Max(0, validSamples - _lookaheadSamples);
        var granule = checked(_preSkip48 + granuleSamples * 3);
        // Persist the sidecar before the page: a crash immediately after the
        // page write must leave a tail at least as long as the durable page,
        // otherwise recovery would see a page reaching past the saved tail.
        RewriteTail();
        WritePage(_pagePackets, bos: false, eos, granule);
        _pageFlushCommitted = true;
        _pagePackets.Clear();
        _packetsInPage = 0;
        if (eos)
        {
            _streamHasEos = true;
        }

        if (eos)
        {
            _pendingPcm.SetLength(0);
            _pendingStartSample = validSamples;
        }
        else
        {
            var durableEnd = Math.Max(granuleSamples, _pendingStartSample);
            DropPendingSamples(checked((int)(durableEnd - _pendingStartSample)));
            _pendingStartSample = durableEnd;
        }

        PersistManifest(finalized: false);
    }

    private bool _streamHasEos;
    private bool _pageFlushCommitted;

    private void WritePage(
        IReadOnlyList<byte[]> packets,
        bool bos,
        bool eos,
        long granule)
    {
        var lacing = new List<byte>();
        var payload = new MemoryStream();
        foreach (var packet in packets)
        {
            var remaining = packet.Length;
            while (remaining >= 255)
            {
                lacing.Add(255);
                remaining -= 255;
            }

            lacing.Add((byte)remaining);
            payload.Write(packet);
        }

        if (lacing.Count > 255)
        {
            throw new InvalidDataException("Ogg 页包含过多分段。");
        }

        var header = new byte[27 + lacing.Count];
        "OggS"u8.CopyTo(header);
        header[4] = 0;
        header[5] = (byte)((bos ? 2 : 0) | (eos ? 4 : 0));
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(6), granule);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(14), _serial);
        var sequence = _sequence;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(18), checked((uint)sequence));
        header[26] = (byte)lacing.Count;
        lacing.CopyTo(header.AsSpan(27));
        var page = new byte[header.Length + payload.Length];
        header.CopyTo(page, 0);
        payload.ToArray().CopyTo(page, header.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), Crc(page));
        var durableLength = _stream.Seek(0, SeekOrigin.End);
        try
        {
            _stream.Write(page);
            PageWriteObserver?.Invoke(this, OpusPageWriteStage.AfterWriteBeforeFlush, eos);
            _stream.Flush(flushToDisk: true);
            PageWriteObserver?.Invoke(
                this,
                OpusPageWriteStage.AfterFlushBeforeStateCommit,
                eos);
            _sequence = checked(sequence + 1);
        }
        catch (Exception failure)
        {
            try
            {
                _stream.SetLength(durableLength);
                _stream.Seek(0, SeekOrigin.End);
                _stream.Flush(flushToDisk: true);
            }
            catch (Exception rollbackFailure)
            {
                throw new IOException(
                    "Ogg 页写入失败且无法回滚到上一个持久页。",
                    new AggregateException(failure, rollbackFailure));
            }

            throw new OpusPageWriteException(failure);
        }
    }

    private void RewriteTail()
    {
        var temporaryPath = TailPath + ".tmp";
        using (var temporary = new FileStream(
                   temporaryPath,
                   FileMode.Create,
                   FileAccess.Write,
                   FileShare.None,
                   16 * 1024,
                   FileOptions.WriteThrough))
        {
            Span<byte> header = stackalloc byte[TailHeaderBytes];
            BinaryPrimitives.WriteInt64LittleEndian(header, _pendingStartSample);
            temporary.Write(header);
            if (_pendingPcm.Length > 0)
            {
                temporary.Write(
                    _pendingPcm.GetBuffer(),
                    0,
                    checked((int)_pendingPcm.Length));
            }

            temporary.Flush(flushToDisk: true);
        }

        TailCommitObserver?.Invoke(this);
        if (File.Exists(TailPath))
        {
            File.Replace(temporaryPath, TailPath, null);
        }
        else
        {
            File.Move(temporaryPath, TailPath);
        }
    }

    private void DropPendingSamples(int samples)
    {
        var bytes = checked(samples * sizeof(short));
        var remaining = checked((int)_pendingPcm.Length - bytes);
        if (remaining <= 0)
        {
            _pendingPcm.SetLength(0);
            return;
        }

        var buffer = _pendingPcm.GetBuffer();
        Buffer.BlockCopy(buffer, bytes, buffer, 0, remaining);
        _pendingPcm.SetLength(remaining);
    }

    private void PersistManifest(bool finalized)
    {
        if (!_writeManifest)
        {
            return;
        }

        var sha = finalized ? ComputeSha(Path) : null;
        RecordingRecoveryFiles.WriteManifest(
            Path,
            new RecordingManifest
            {
                NoteId = _noteId,
                RecordingId = _recordingId,
                RecordingNumber = _recordingNumber,
                RecordingSegment = RecordingSegment,
                FileName = System.IO.Path.GetFileName(Path),
                CreatedAt = _createdAt,
                Container = "ogg",
                Codec = "opus",
                ChunkIndex = ChunkIndex,
                SourceStartSample = StartSourceSample,
                SourceSamples = _pendingStartSample,
                ReceivedSamples = _totalSourceSamples,
                PreSkip = _preSkip48,
                PaddingSamples = finalized
                    ? Math.Max(0,
                        _encodedFrameSamples - _lookaheadSamples - _totalSourceSamples)
                    : 0,
                Encoder = EncoderIdentity,
                SampleRate = SourceRate,
                Channels = Channels,
                Bitrate = Bitrate,
                TailFileName = System.IO.Path.GetFileName(TailPath),
                TailSamples = _pendingPcm.Length / sizeof(short),
                Finalized = finalized,
                SubmissionStatus = finalized ? "sealed" : "recording",
                Sha256 = sha,
            });
    }

    private WavePcmResult BuildResult()
        => new(DataBytes,
            TimeSpan.FromTicks(checked(_totalSourceSamples * TimeSpan.TicksPerSecond / SourceRate)),
            _peak);

    private static double CalculatePeak(ReadOnlySpan<byte> pcm)
    {
        var peak = 0;
        for (var offset = 0; offset + 1 < pcm.Length; offset += 2)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm[offset..]);
            var absolute = sample == short.MinValue ? short.MaxValue : Math.Abs((int)sample);
            peak = Math.Max(peak, absolute);
        }

        return Math.Clamp(peak / (double)short.MaxValue, 0, 1);
    }

    private static string ComputeSha(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    internal static uint Crc(ReadOnlySpan<byte> page)
    {
        uint crc = 0;
        for (var index = 0; index < page.Length; index++)
        {
            crc ^= (uint)(index is >= 22 and < 26 ? 0 : page[index]) << 24;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc << 1) ^ ((crc & 0x80000000) == 0 ? 0U : 0x04C11DB7U);
            }
        }

        return crc;
    }

    private static void TryDelete(string path)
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

public sealed record OpusOggPageInfo(
    int Sequence,
    long Granule,
    bool Bos,
    bool Eos,
    int Bytes,
    int EndOffset,
    int Serial,
    uint Crc,
    long SourceStartSample,
    long SourceEndSample);

public sealed record OpusOggInspection(
    IReadOnlyList<OpusOggPageInfo> Pages,
    long ValidSamples,
    int PreSkip,
    int CompleteBytes,
    bool HasEos,
    int Serial);

public static class OpusOggInspector
{
    /// <summary>Copies the complete-page prefix and gives an open stream an EOS page.</summary>
    public static void SealIncomplete(string source, string destination)
    {
        var bytes = File.ReadAllBytes(source);
        var inspection = Inspect(bytes);
        var complete = bytes.AsSpan(0, inspection.CompleteBytes).ToArray();
        if (!inspection.HasEos)
        {
            var last = inspection.Pages[^1];
            var header = new byte[27];
            "OggS"u8.CopyTo(header);
            header[4] = 0;
            header[5] = 4;
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(6), last.Granule);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(14), last.Serial);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(18), checked((uint)(last.Sequence + 1)));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(22), OpusOggWriter.Crc(header));
            complete = [.. complete, .. header];
        }

        File.WriteAllBytes(destination, complete);
    }

    public static OpusOggInspection Inspect(byte[] bytes)
    {
        var pages = new List<OpusOggPageInfo>();
        var cursor = 0;
        var preSkip = -1;
        var packet = new MemoryStream();
        var packetIndex = 0;
        var serial = 0;
        var granule = 0L;
        var hasEos = false;
        var expectedSequence = 0;
        var previousSourceEnd = 0L;
        while (cursor < bytes.Length)
        {
            if (bytes.Length - cursor < 27)
            {
                break;
            }

            var page = bytes.AsSpan(cursor);
            if (!page[..4].SequenceEqual("OggS"u8) || page[4] != 0)
            {
                break;
            }

            var lacingCount = page[26];
            if (page.Length < 27 + lacingCount)
            {
                break;
            }

            var lacing = page.Slice(27, lacingCount);
            var length = 27 + lacingCount + lacing.ToArray().Sum(value => (int)value);
            if (page.Length < length)
            {
                break;
            }

            if (BinaryPrimitives.ReadUInt32LittleEndian(page[22..]) != OpusOggWriter.Crc(page[..length]))
            {
                break;
            }

            var pageSerial = BinaryPrimitives.ReadInt32LittleEndian(page[14..]);
            if (packetIndex == 0)
            {
                serial = pageSerial;
            }
            else if (serial != pageSerial)
            {
                break;
            }

            var sequence = BinaryPrimitives.ReadInt32LittleEndian(page[18..]);
            if (sequence != expectedSequence)
            {
                break;
            }

            expectedSequence++;
            var flags = page[5];
            var pageGranule = BinaryPrimitives.ReadInt64LittleEndian(page[6..]);
            var pageCrc = BinaryPrimitives.ReadUInt32LittleEndian(page[22..]);
            if ((flags & 4) != 0)
            {
                hasEos = true;
                granule = pageGranule;
            }
            else if (pageGranule > 0)
            {
                granule = pageGranule;
            }

            var payloadOffset = 27 + lacingCount;
            foreach (var size in lacing)
            {
                packet.Write(page.Slice(payloadOffset, size));
                payloadOffset += size;
                if (size == 255)
                {
                    continue;
                }

                var data = packet.ToArray();
                packet.SetLength(0);
                if (packetIndex == 0)
                {
                    if (data.Length < 19 || !data.AsSpan(0, 8).SequenceEqual("OpusHead"u8))
                    {
                        throw new InvalidDataException("Ogg 首包不是 OpusHead。");
                    }

                    preSkip = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10));
                }

                packetIndex++;
            }

            var sourceEnd = preSkip >= 0 && pageGranule > preSkip
                ? (pageGranule - preSkip) / 3
                : previousSourceEnd;
            cursor += length;
            pages.Add(new OpusOggPageInfo(sequence, pageGranule,
                (flags & 2) != 0, (flags & 4) != 0, length, cursor, pageSerial,
                pageCrc, previousSourceEnd, sourceEnd));
            previousSourceEnd = sourceEnd;
        }

        if (pages.Count == 0 || preSkip < 0)
        {
            throw new InvalidDataException("Ogg/Opus 文件没有完整页或 OpusHead。");
        }

        return new OpusOggInspection(pages, Math.Max(0, (granule - preSkip) / 3),
            preSkip, cursor, hasEos, serial);
    }

    public static uint Crc(ReadOnlySpan<byte> page) => OpusOggWriter.Crc(page);
}
