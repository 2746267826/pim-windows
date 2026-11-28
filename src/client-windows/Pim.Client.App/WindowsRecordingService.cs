using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

public enum WindowsRecordingPhase
{
    Idle,
    Recording,
    Suspended,
    Resumed,
    Interrupted,
    Completed,
}

public sealed record WindowsRecordingState(
    bool IsRecording,
    Guid? NoteId,
    Guid? RecordingId,
    int SegmentNumber,
    TimeSpan Elapsed,
    double PeakLevel,
    string? Error,
    WindowsRecordingPhase Phase = WindowsRecordingPhase.Idle,
    string? Notice = null);

public sealed record WindowsRecordingResult(
    Guid NoteId,
    string SourcePath,
    WavePcmResult Wave,
    LocalNoteDocument Note,
    Guid? RecordingId = null)
{
    public bool IsBoundToAnotherNote(Guid currentNoteId) => currentNoteId != NoteId;
}

public interface IAudioCaptureBackend : IDisposable
{
    event Action<byte[]>? DataAvailable;

    void Start();

    void Stop();
}

public interface IAudioCaptureBackendFactory
{
    IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample);
}

public sealed class WindowsRecordingService : IAsyncDisposable
{
    private const int SampleRate = 16_000;
    private const short Channels = 1;
    private const short BitsPerSample = 16;
    private readonly LocalNoteStore _store;
    private readonly IAudioCaptureBackendFactory _captureFactory;
    private readonly string _recordingsRoot;
    private readonly object _sync = new();
    private readonly Stopwatch _elapsed = new();
    private readonly Timer _statusTimer;
    private readonly List<PendingRecordingSegment> _pendingSegments = [];
    private IAudioCaptureBackend? _capture;
    private WavePcmWriter? _writer;
    private Guid? _noteId;
    private Guid? _recordingId;
    private int _segmentNumber;
    private int _recordingSegment;
    private bool _starting;
    private bool _stopping;
    private bool _disposed;
    private bool _suspendedForSleep;
    private WindowsRecordingPhase _phase = WindowsRecordingPhase.Idle;
    private string? _notice;
    private TimeSpan _completedElapsed;
    private string? _lastError;
    private WindowsRecordingState? _lastPublishedState;
    private long _captureGeneration;

    public WindowsRecordingService(LocalNoteStore store)
        : this(
            store,
            new WinMmAudioCaptureFactory(),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PIM",
                "Recordings"))
    {
    }

    internal WindowsRecordingService(
        LocalNoteStore store,
        IAudioCaptureBackendFactory captureFactory,
        string recordingsRoot)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _captureFactory = captureFactory ?? throw new ArgumentNullException(nameof(captureFactory));
        _recordingsRoot = Path.GetFullPath(recordingsRoot);
        _statusTimer = new Timer(_ => PublishState(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public event EventHandler<WindowsRecordingState>? StateChanged;

    public bool IsRecording
    {
        get
        {
            lock (_sync)
            {
                return _recordingId is not null;
            }
        }
    }

    public Guid? CurrentNoteId
    {
        get
        {
            lock (_sync)
            {
                return _noteId;
            }
        }
    }

    public WindowsRecordingState CurrentState
    {
        get
        {
            lock (_sync)
            {
                return BuildStateLocked();
            }
        }
    }

    public async Task StartAsync(Guid noteId, CancellationToken cancellationToken = default)
    {
        if (noteId == Guid.Empty)
        {
            throw new ArgumentException("录音必须绑定到一篇本机笔记。", nameof(noteId));
        }

        lock (_sync)
        {
            if (_disposed || _recordingId is not null || _starting)
            {
                throw new InvalidOperationException(
                    _disposed
                        ? "录音服务已关闭。"
                        : "已有录音正在进行；没有启动第二个采集设备。");
            }

            _starting = true;
        }

        try
        {
            var note = await _store.LoadAsync(noteId, cancellationToken);
            var segmentNumber = CountExistingRecordingSessions(note) + 1;
            Directory.CreateDirectory(_recordingsRoot);
            var path = Path.Combine(
                _recordingsRoot,
                $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{noteId:N}-s{segmentNumber:D4}-{Guid.NewGuid():N}.wav");
            var writer = new WavePcmWriter(path, SampleRate, Channels, BitsPerSample);
            var recordingId = Guid.NewGuid();
            IAudioCaptureBackend? capture = null;
            try
            {
                capture = CreateCapture(writer);
                lock (_sync)
                {
                    _writer = writer;
                    _capture = capture;
                    _noteId = noteId;
                    _recordingId = recordingId;
                    _segmentNumber = segmentNumber;
                    _recordingSegment = 1;
                    _stopping = false;
                    _suspendedForSleep = false;
                    _phase = WindowsRecordingPhase.Recording;
                    _notice = null;
                    _lastError = null;
                    _completedElapsed = TimeSpan.Zero;
                    _pendingSegments.Clear();
                    _elapsed.Restart();
                    _statusTimer.Change(1_000, 1_000);
                }

                PublishState();
            }
            catch
            {
                capture?.Dispose();
                writer.Dispose();
                try
                {
                    File.Delete(path);
                }
                catch
                {
                }

                throw;
            }
        }
        finally
        {
            lock (_sync)
            {
                _starting = false;
            }
        }
    }

    public async Task<WindowsRecordingResult?> StopAsync(CancellationToken cancellationToken = default)
    {
        IAudioCaptureBackend? capture;
        WavePcmWriter? writer;
        Guid noteId;
        Guid recordingId;
        int segmentNumber;
        int recordingSegment;
        TimeSpan elapsed;
        List<PendingRecordingSegment> pendingSegments;
        lock (_sync)
        {
            if (_recordingId is null || _noteId is null)
            {
                return null;
            }

            if (_stopping)
            {
                throw new InvalidOperationException("录音正在停止。");
            }

            _stopping = true;
            capture = _capture;
            writer = _writer;
            noteId = _noteId.Value;
            recordingId = _recordingId ?? Guid.NewGuid();
            segmentNumber = Math.Max(_segmentNumber, 1);
            recordingSegment = Math.Max(_recordingSegment, 1);
            elapsed = _elapsed.Elapsed;
            pendingSegments = [.. _pendingSegments];
            _elapsed.Stop();
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _notice = null;
        }

        try
        {
            Exception? captureFailure = null;
            if (capture is not null)
            {
                try
                {
                    capture.Stop();
                }
                catch (Exception ex)
                {
                    captureFailure = ex;
                }
                finally
                {
                    try
                    {
                        capture.Dispose();
                    }
                    catch
                    {
                    }
                }
            }

            var segments = new List<PendingRecordingSegment>(pendingSegments);
            if (writer is not null)
            {
                var wave = writer.Complete();
                try
                {
                    writer.Dispose();
                }
                catch
                {
                }

                if (wave.DataBytes > 0)
                {
                    segments.Add(new PendingRecordingSegment(
                        recordingSegment,
                        writer.Path,
                        wave));
                }
                else
                {
                    TryDelete(writer.Path);
                }
            }

            segments = segments
                .OrderBy(segment => segment.SegmentNumber)
                .ThenBy(segment => segment.Path, StringComparer.Ordinal)
                .ToList();
            if (segments.Count == 0)
            {
                ResetSession(
                    WindowsRecordingPhase.Completed,
                    segmentNumber,
                    elapsed,
                    captureFailure is null
                        ? "本段录音没有产生可用音频。"
                        : "录音采集失败，且没有收到可用音频。");
                PublishState();
                if (captureFailure is not null)
                {
                    throw new IOException("录音采集失败，且没有收到可用音频。", captureFailure);
                }

                return null;
            }

            var streams = new List<FileStream>(segments.Count);
            var inputs = new List<LocalNoteMaterialInput>(segments.Count);
            LocalNoteDocument note;
            try
            {
                for (var index = 0; index < segments.Count; index++)
                {
                    var segment = segments[index];
                    var source = new FileStream(
                        segment.Path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        64 * 1024,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    streams.Add(source);
                    inputs.Add(new LocalNoteMaterialInput(
                        source,
                        Path.GetFileName(segment.Path),
                        index == 0
                            ? LocalNoteMaterialKind.Recording
                            : LocalNoteMaterialKind.RecordingSegment,
                        "audio/wav",
                        DurationMilliseconds: (long)segment.Wave.Duration.TotalMilliseconds,
                        RecordingId: recordingId,
                        RecordingSegment: segment.SegmentNumber,
                        RecordingChunkIndex: 1));
                }

                note = await _store.AddMaterialsWithoutCheckpointAsync(
                    noteId,
                    inputs,
                    cancellationToken);
            }
            finally
            {
                foreach (var stream in streams)
                {
                    await stream.DisposeAsync();
                }
            }

            var aggregate = new WavePcmResult(
                segments.Sum(segment => segment.Wave.DataBytes),
                TimeSpan.FromTicks(segments.Sum(segment => segment.Wave.Duration.Ticks)),
                segments.Max(segment => segment.Wave.PeakLevel));
            var sourcePath = segments[^1].Path;
            foreach (var segment in segments)
            {
                TryDelete(segment.Path);
            }

            ResetSession(
                WindowsRecordingPhase.Completed,
                segmentNumber,
                elapsed,
                captureFailure is null
                    ? null
                    : "录音文件已保存，但采集设备在停止时报告异常。");
            PublishState();
            return new WindowsRecordingResult(
                noteId,
                sourcePath,
                aggregate,
                note,
                recordingId);
        }
        catch (Exception ex)
        {
            try
            {
                writer?.Dispose();
            }
            catch
            {
            }

            ResetSession(
                WindowsRecordingPhase.Interrupted,
                segmentNumber,
                elapsed,
                "录音停止后未能写入本机笔记库；原始 WAV 已保留。");
            PublishState();
            throw new IOException("录音停止后未能写入本机笔记库；原始 WAV 已保留。", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (IsRecording)
        {
            try
            {
                await StopAsync();
            }
            catch
            {
            }
        }

        lock (_sync)
        {
            _disposed = true;
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        _statusTimer.Dispose();
    }

    /// <summary>
    /// 系统进入睡眠前调用：停止 WinMM 采集，冻结时长并保留已完成音频与笔记绑定。
    /// 返回 true 表示当时确实有录音被挂起；唤醒后自动封口旧段并追加新段。
    /// </summary>
    public bool Suspend() => SuspendCore(systemSleep: true);

    /// <summary>用户在录音中途暂停；时长冻结，继续后仍属于同一条录音。</summary>
    public bool Pause() => SuspendCore(systemSleep: false);

    private bool SuspendCore(bool systemSleep)
    {
        IAudioCaptureBackend? capture;
        lock (_sync)
        {
            if (_recordingId is null
                || _capture is null
                || _writer is null
                || _stopping
                || _phase is not (WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed))
            {
                return false;
            }

            capture = _capture;
            _capture = null;
            _suspendedForSleep = systemSleep;
            _phase = WindowsRecordingPhase.Suspended;
            _notice = systemSleep
                ? "系统睡眠，录音已暂停；唤醒后自动续接。"
                : "录音已暂停；继续后仍属于同一条录音。";
            _lastError = null;
            Interlocked.Increment(ref _captureGeneration);
            _elapsed.Stop();
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        try
        {
            capture.Stop();
        }
        catch
        {
        }
        finally
        {
            try
            {
                capture.Dispose();
            }
            catch
            {
            }
        }

        PublishState();
        return true;
    }

    /// <summary>
    /// 系统唤醒后调用：封口睡眠前的内部段，在同一 recordingId 下追加新段并重建设备。
    /// 设备/隐私不可用时进入中断状态，保留已采集音频并允许手动继续。
    /// </summary>
    public void Resume()
    {
        lock (_sync)
        {
            if (!_suspendedForSleep)
            {
                return;
            }
        }

        if (!TryBeginContinuation(out var rollover))
        {
            PublishState();
            return;
        }

        IAudioCaptureBackend? capture = null;
        try
        {
            capture = CreateCapture(rollover.Writer);
            lock (_sync)
            {
                if (_phase != WindowsRecordingPhase.Suspended
                    || !ReferenceEquals(_writer, rollover.Writer)
                    || _stopping)
                {
                    try
                    {
                        capture.Dispose();
                    }
                    catch
                    {
                    }

                    AbortContinuationLocked(rollover.Writer);
                }
                else
                {
                    _capture = capture;
                    _phase = WindowsRecordingPhase.Resumed;
                    _suspendedForSleep = false;
                    _notice = "已自动续接：睡眠期间不计时，录音已追加新的内部段。";
                    _lastError = null;
                    _elapsed.Start();
                    _statusTimer.Change(1_000, 1_000);
                }
            }
        }
        catch
        {
            try
            {
                capture?.Dispose();
            }
            catch
            {
            }

            lock (_sync)
            {
                AbortContinuationLocked(rollover.Writer);
            }
        }

        PublishState();
    }

    /// <summary>中断后由用户手动继续，仍在同一 recordingId 下追加新段。</summary>
    public bool TryContinue()
    {
        if (!TryBeginContinuation(out var rollover))
        {
            PublishState();
            return false;
        }

        IAudioCaptureBackend? capture = null;
        var started = false;
        try
        {
            capture = CreateCapture(rollover.Writer);
            lock (_sync)
            {
                if (_phase is not (WindowsRecordingPhase.Suspended or WindowsRecordingPhase.Interrupted)
                    || !ReferenceEquals(_writer, rollover.Writer)
                    || _stopping)
                {
                    try
                    {
                        capture.Dispose();
                    }
                    catch
                    {
                    }

                    AbortContinuationLocked(rollover.Writer);
                }
                else
                {
                    _capture = capture;
                    _phase = WindowsRecordingPhase.Recording;
                    _suspendedForSleep = false;
                    _notice = "已手动继续录音，新内容追加到同一录音。";
                    _lastError = null;
                    _elapsed.Start();
                    _statusTimer.Change(1_000, 1_000);
                    started = true;
                }
            }

            PublishState();
            return started;
        }
        catch
        {
            try
            {
                capture?.Dispose();
            }
            catch
            {
            }

            lock (_sync)
            {
                AbortContinuationLocked(rollover.Writer);
            }

            PublishState();
            return false;
        }
    }

    private bool TryBeginContinuation(out ContinuationRollover rollover)
    {
        rollover = null!;
        lock (_sync)
        {
            if (_recordingId is null
                || _noteId is null
                || _capture is not null
                || _stopping
                || _phase is not (WindowsRecordingPhase.Suspended or WindowsRecordingPhase.Interrupted))
            {
                return false;
            }

            var previousWriter = _writer;
            WavePcmWriter? nextWriter = null;
            try
            {
                if (previousWriter is not null)
                {
                    var previousWave = previousWriter.Complete();
                    if (previousWave.DataBytes > 0)
                    {
                        _pendingSegments.Add(new PendingRecordingSegment(
                            Math.Max(_recordingSegment, 1),
                            previousWriter.Path,
                            previousWave));
                    }
                    else
                    {
                        TryDelete(previousWriter.Path);
                    }

                    try
                    {
                        previousWriter.Dispose();
                    }
                    catch
                    {
                    }
                }

                Directory.CreateDirectory(_recordingsRoot);
                var path = Path.Combine(
                    _recordingsRoot,
                    $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{_noteId:N}-"
                    + $"s{Math.Max(_segmentNumber, 1):D4}-r{Math.Max(_recordingSegment, 1) + 1:D2}-"
                    + $"{Guid.NewGuid():N}.wav");
                nextWriter = new WavePcmWriter(path, SampleRate, Channels, BitsPerSample);
                _recordingSegment = Math.Max(_recordingSegment, 1) + 1;
                _writer = nextWriter;
                _notice = null;
                _lastError = null;
                _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
                rollover = new ContinuationRollover(nextWriter);
                return true;
            }
            catch
            {
                if (previousWriter is not null)
                {
                    try
                    {
                        previousWriter.Dispose();
                    }
                    catch
                    {
                    }
                }

                if (nextWriter is not null)
                {
                    try
                    {
                        nextWriter.Dispose();
                    }
                    catch
                    {
                    }

                    TryDelete(nextWriter.Path);
                }

                _writer = null;
                _capture = null;
                _suspendedForSleep = false;
                _phase = WindowsRecordingPhase.Interrupted;
                _notice = "录音已中断；已采集音频已保留，可手动继续。";
                _lastError = null;
                _elapsed.Stop();
                _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
                return false;
            }
        }
    }

    private void AbortContinuationLocked(WavePcmWriter writer)
    {
        try
        {
            writer.Dispose();
        }
        catch
        {
        }

        TryDelete(writer.Path);
        if (ReferenceEquals(_writer, writer))
        {
            _writer = null;
            _recordingSegment = Math.Max(_recordingSegment - 1, 1);
        }

        _capture = null;
        _suspendedForSleep = false;
        _phase = WindowsRecordingPhase.Interrupted;
        _notice = "录音已中断；已采集音频已保留，可手动继续。";
        _lastError = null;
        _elapsed.Stop();
        _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void ResetSession(
        WindowsRecordingPhase phase,
        int segmentNumber,
        TimeSpan elapsed,
        string? message)
    {
        lock (_sync)
        {
            _capture = null;
            _writer = null;
            _noteId = null;
            _recordingId = null;
            _segmentNumber = segmentNumber;
            _recordingSegment = 0;
            _pendingSegments.Clear();
            _stopping = false;
            _suspendedForSleep = false;
            _phase = phase;
            _notice = null;
            _completedElapsed = elapsed;
            Interlocked.Increment(ref _captureGeneration);
            _elapsed.Reset();
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _lastError = message;
        }
    }

    private void PublishState()
    {
        WindowsRecordingState state;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            state = BuildStateLocked();
            _notice = null;
        }

        if (Equals(_lastPublishedState, state))
        {
            return;
        }

        _lastPublishedState = state;
        var handlers = StateChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler<WindowsRecordingState> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, state);
            }
            catch
            {
            }
        }
    }

    private WindowsRecordingState BuildStateLocked()
        => new(
            _recordingId is not null,
            _noteId,
            _recordingId,
            _segmentNumber,
            _recordingId is null ? _completedElapsed : _elapsed.Elapsed,
            Math.Max(_writer?.PeakLevel ?? 0, _pendingSegments.Count == 0
                ? 0
                : _pendingSegments.Max(segment => segment.Wave.PeakLevel)),
            _lastError,
            _phase,
            _notice);

    private static int CountExistingRecordingSessions(LocalNoteDocument note)
        => note.Materials
            .Where(material => material.Kind is LocalNoteMaterialKind.Recording
                or LocalNoteMaterialKind.RecordingSegment)
            .Select(material => material.RecordingId ?? material.MaterialId)
            .Distinct()
            .Count();

    private IAudioCaptureBackend CreateCapture(WavePcmWriter writer)
    {
        var capture = _captureFactory.Create(SampleRate, Channels, BitsPerSample);
        var generation = Interlocked.Increment(ref _captureGeneration);
        try
        {
            capture.DataAvailable += data =>
            {
                lock (_sync)
                {
                    if (_disposed
                        || _stopping
                        || generation != Interlocked.Read(ref _captureGeneration)
                        || !ReferenceEquals(_writer, writer))
                    {
                        return;
                    }

                    try
                    {
                        writer.Append(data);
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                }

                PublishState();
            };
            capture.Start();
            return capture;
        }
        catch
        {
            capture.Dispose();
            throw;
        }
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

    private readonly record struct PendingRecordingSegment(
        int SegmentNumber,
        string Path,
        WavePcmResult Wave);

    private sealed class ContinuationRollover
    {
        public ContinuationRollover(WavePcmWriter writer)
        {
            Writer = writer;
        }

        public WavePcmWriter Writer { get; }
    }
}

internal sealed class WinMmAudioCaptureFactory : IAudioCaptureBackendFactory
{
    public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample) =>
        new WaveInAudioCapture(sampleRate, channels, bitsPerSample);
}

internal sealed class WaveInAudioCapture : IAudioCaptureBackend
{
    private const int WaveMapper = -1;
    private const int WaveFormatPcm = 1;
    private const int CallbackFunction = 0x00030000;
    private const int MmSysErrNoError = 0;
    private const int WhdrDone = 0x00000001;
    private const int BufferCount = 4;

    private readonly object _sync = new();
    private readonly int _sampleRate;
    private readonly short _channels;
    private readonly short _bitsPerSample;
    private readonly List<BufferState> _buffers = [];
    private readonly WaveInCallback _callback;
    private IntPtr _handle;
    private bool _started;
    private bool _stopping;
    private Exception? _callbackError;

    public WaveInAudioCapture(int sampleRate, short channels, short bitsPerSample)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _bitsPerSample = bitsPerSample;
        _callback = OnWaveIn;
    }

    public event Action<byte[]>? DataAvailable;

    public void Start()
    {
        if (waveInGetNumDevs() == 0)
        {
            throw new InvalidOperationException("未检测到录音输入设备。请连接麦克风并检查 Windows 隐私权限。");
        }

        var format = new WaveFormatEx
        {
            wFormatTag = WaveFormatPcm,
            nChannels = _channels,
            nSamplesPerSec = _sampleRate,
            nAvgBytesPerSec = _sampleRate * _channels * _bitsPerSample / 8,
            nBlockAlign = (short)(_channels * _bitsPerSample / 8),
            wBitsPerSample = _bitsPerSample,
            cbSize = 0,
        };
        var callbackPointer = Marshal.GetFunctionPointerForDelegate(_callback);
        var openResult = waveInOpen(
            out _handle,
            WaveMapper,
            ref format,
            callbackPointer,
            IntPtr.Zero,
            CallbackFunction);
        if (openResult != MmSysErrNoError)
        {
            throw new InvalidOperationException($"无法打开录音输入设备（WinMM {openResult}）。");
        }

        try
        {
            var bytesPerBuffer = _sampleRate * _channels * _bitsPerSample / 8 / 4;
            for (var index = 0; index < BufferCount; index++)
            {
                var data = Marshal.AllocHGlobal(bytesPerBuffer);
                var header = new WaveHeader
                {
                    lpData = data,
                    dwBufferLength = (uint)bytesPerBuffer,
                };
                var headerPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHeader>());
                Marshal.StructureToPtr(header, headerPointer, fDeleteOld: false);
                var buffer = new BufferState(data, headerPointer, bytesPerBuffer);
                _buffers.Add(buffer);
                var prepareResult = waveInPrepareHeader(_handle, headerPointer, (uint)Marshal.SizeOf<WaveHeader>());
                if (prepareResult != MmSysErrNoError)
                {
                    throw new InvalidOperationException($"无法准备录音缓冲区（WinMM {prepareResult}）。");
                }

                var addResult = waveInAddBuffer(_handle, headerPointer, (uint)Marshal.SizeOf<WaveHeader>());
                if (addResult != MmSysErrNoError)
                {
                    throw new InvalidOperationException($"无法投递录音缓冲区（WinMM {addResult}）。");
                }
            }

            var startResult = waveInStart(_handle);
            if (startResult != MmSysErrNoError)
            {
                throw new InvalidOperationException($"无法启动录音输入（WinMM {startResult}）。");
            }

            _started = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Stop()
    {
        IntPtr handle;
        lock (_sync)
        {
            if (!_started)
            {
                return;
            }

            _stopping = true;
            handle = _handle;
        }

        if (handle != IntPtr.Zero)
        {
            waveInStop(handle);
            waveInReset(handle);
        }

        if (_callbackError is not null)
        {
            throw new InvalidOperationException("录音采集线程失败。", _callbackError);
        }
    }

    public void Dispose()
    {
        IntPtr handle;
        bool started;
        lock (_sync)
        {
            _stopping = true;
            handle = _handle;
            started = _started;
        }

        if (handle != IntPtr.Zero && started)
        {
            waveInStop(handle);
            waveInReset(handle);
        }

        lock (_sync)
        {
            if (handle != IntPtr.Zero)
            {
                foreach (var buffer in _buffers)
                {
                    waveInUnprepareHeader(handle, buffer.HeaderPointer, (uint)Marshal.SizeOf<WaveHeader>());
                    Marshal.FreeHGlobal(buffer.HeaderPointer);
                    Marshal.FreeHGlobal(buffer.DataPointer);
                }

                waveInClose(handle);
                _handle = IntPtr.Zero;
            }

            _buffers.Clear();
            _started = false;
        }
    }

    private void OnWaveIn(IntPtr handle, uint message, IntPtr instance, IntPtr parameter1, IntPtr parameter2)
    {
        if (message != 0x03C8)
        {
            return;
        }

        lock (_sync)
        {
            try
            {
                var header = Marshal.PtrToStructure<WaveHeader>(parameter1);
                if (header.dwBytesRecorded > 0 && header.lpData != IntPtr.Zero)
                {
                    var bytes = new byte[header.dwBytesRecorded];
                    Marshal.Copy(header.lpData, bytes, 0, bytes.Length);
                    DataAvailable?.Invoke(bytes);
                }

                if (!_stopping && _handle != IntPtr.Zero)
                {
                    header.dwBytesRecorded = 0;
                    header.dwFlags &= ~(uint)WhdrDone;
                    Marshal.StructureToPtr(header, parameter1, fDeleteOld: false);
                    var addResult = waveInAddBuffer(_handle, parameter1, (uint)Marshal.SizeOf<WaveHeader>());
                    if (addResult != MmSysErrNoError)
                    {
                        _callbackError = new InvalidOperationException($"重新投递录音缓冲区失败（WinMM {addResult}）。");
                    }
                }
            }
            catch (Exception ex)
            {
                _callbackError = ex;
            }
        }
    }

    private sealed record BufferState(IntPtr DataPointer, IntPtr HeaderPointer, int Length);

    private delegate void WaveInCallback(
        IntPtr handle,
        uint message,
        IntPtr instance,
        IntPtr parameter1,
        IntPtr parameter2);

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public short wFormatTag;
        public short nChannels;
        public int nSamplesPerSec;
        public int nAvgBytesPerSec;
        public short nBlockAlign;
        public short wBitsPerSample;
        public short cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveInGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern int waveInOpen(
        out IntPtr handle,
        int deviceId,
        ref WaveFormatEx format,
        IntPtr callback,
        IntPtr instance,
        int flags);

    [DllImport("winmm.dll")]
    private static extern int waveInPrepareHeader(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern int waveInUnprepareHeader(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern int waveInAddBuffer(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern int waveInStart(IntPtr handle);

    [DllImport("winmm.dll")]
    private static extern int waveInStop(IntPtr handle);

    [DllImport("winmm.dll")]
    private static extern int waveInReset(IntPtr handle);

    [DllImport("winmm.dll")]
    private static extern int waveInClose(IntPtr handle);
}
