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
    Stopping,
    StopFailed,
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
    private readonly object _transitionSync = new();
    private readonly SemaphoreSlim _stopGate = new(1, 1);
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
    private WindowsRecordingPhase _continuationPhase = WindowsRecordingPhase.Recording;
    private string? _continuationNotice;
    private string? _notice;
    private TimeSpan _completedElapsed;
    private string? _lastError;
    private WindowsRecordingState? _lastPublishedState;
    private Task<WindowsRecordingResult?>? _stopOperation;
    private Guid? _stopOperationRecordingId;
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
                        : _phase == WindowsRecordingPhase.StopFailed
                            ? "录音已停止但尚未保存；请先重试保存本段录音。"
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

    /// <summary>
    /// Stops and seals the current session once. Callers that arrive while a
    /// stop is already in flight join that attempt instead of sealing or
    /// persisting the same PCM a second time.
    /// </summary>
    public Task<WindowsRecordingResult?> StopAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource<WindowsRecordingResult?> completion;
        Task<WindowsRecordingResult?>? inFlight;
        bool retryStoppedSession;
        lock (_sync)
        {
            if (_recordingId is null || _noteId is null)
            {
                return Task.FromResult<WindowsRecordingResult?>(null);
            }

            inFlight = _stopOperation;
            if (inFlight is not null && _stopOperationRecordingId == _recordingId)
            {
                return AwaitStopAsync(inFlight, cancellationToken);
            }

            completion = new TaskCompletionSource<WindowsRecordingResult?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _stopOperation = completion.Task;
            _stopOperationRecordingId = _recordingId;
            retryStoppedSession = _phase == WindowsRecordingPhase.StopFailed;
            // Reserve the transition synchronously so a concurrent pause,
            // wake or continue cannot move the session out from under the stop.
            _stopping = true;
            _phase = WindowsRecordingPhase.Stopping;
            _notice = null;
            _lastError = null;
            _elapsed.Stop();
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        // Publish the reservation immediately so the UI cannot keep offering
        // pause/continue/stop while the stop is waiting for a wake transition.
        PublishState();
        return RunStopAsync(completion, retryStoppedSession, cancellationToken);
    }

    private static async Task<WindowsRecordingResult?> AwaitStopAsync(
        Task<WindowsRecordingResult?> operation,
        CancellationToken cancellationToken)
        => await operation.WaitAsync(cancellationToken).ConfigureAwait(false);

    private async Task<WindowsRecordingResult?> RunStopAsync(
        TaskCompletionSource<WindowsRecordingResult?> completion,
        bool retryStoppedSession,
        CancellationToken cancellationToken)
    {
        // The reservation above guarantees this stop owns the transition, so
        // the gate is uncontended; only persistence honors cancellation.
        await _stopGate.WaitAsync().ConfigureAwait(false);

        try
        {
            IAudioCaptureBackend? capture;
            WavePcmWriter? writer;
            Guid noteId;
            Guid recordingId;
            int segmentNumber;
            int recordingSegment;
            TimeSpan elapsed;
            List<PendingRecordingSegment> segments;
            lock (_transitionSync)
            {
                lock (_sync)
                {
                    capture = retryStoppedSession ? null : _capture;
                    writer = retryStoppedSession ? null : _writer;
                    noteId = _noteId.Value;
                    recordingId = _recordingId.Value;
                    segmentNumber = Math.Max(_segmentNumber, 1);
                    recordingSegment = Math.Max(_recordingSegment, 1);
                    elapsed = _elapsed.Elapsed;
                    segments = [.. _pendingSegments];
                    if (!retryStoppedSession)
                    {
                        // Invalidate every callback from the device before it
                        // is stopped; no late buffer may append after the seal.
                        Interlocked.Increment(ref _captureGeneration);
                    }
                }
            }

            PublishState();

            Exception? captureFailure = null;
            if (!retryStoppedSession)
            {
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

                lock (_sync)
                {
                    _capture = null;
                    _writer = null;
                }

                if (writer is not null)
                {
                    WavePcmResult wave;
                    try
                    {
                        wave = writer.Complete();
                    }
                    catch (Exception ex)
                    {
                        captureFailure ??= ex;
                        wave = BuildWaveResult(writer.DataBytes, writer.PeakLevel);
                    }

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
            }

            WindowsRecordingResult? result;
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
                    var failure = new IOException("录音采集失败，且没有收到可用音频。", captureFailure);
                    completion.TrySetException(failure);
                    throw failure;
                }

                completion.TrySetResult(null);
                return null;
            }

            try
            {
                var note = await PersistSegmentsAsync(
                    segments,
                    noteId,
                    recordingId,
                    cancellationToken).ConfigureAwait(false);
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
                result = new WindowsRecordingResult(
                    noteId,
                    sourcePath,
                    aggregate,
                    note,
                    recordingId);
            }
            catch (Exception ex)
            {
                RetainStopFailure(
                    segments,
                    segmentNumber,
                    recordingSegment,
                    captureFailure is null
                        ? "录音已停止，但未能写入本机笔记库；已保留原始 WAV，可重试保存。"
                        : "录音已停止，但保存失败；已保留原始 WAV，可重试保存。");
                if (ex is OperationCanceledException)
                {
                    completion.TrySetException(ex);
                    throw;
                }

                var failure = new IOException(
                    "录音停止后未能写入本机笔记库；原始 WAV 已保留，可重试保存。",
                    ex);
                completion.TrySetException(failure);
                throw failure;
            }

            completion.TrySetResult(result);
            return result;
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
            throw;
        }
        finally
        {
            ClearStopOperation(completion);
            _stopGate.Release();
        }
    }

    private void ClearStopOperation(TaskCompletionSource<WindowsRecordingResult?> completion)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_stopOperation, completion.Task))
            {
                _stopOperation = null;
                _stopOperationRecordingId = null;
            }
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
        lock (_sync)
        {
            if (_stopping)
            {
                return false;
            }
        }

        IAudioCaptureBackend? capture;
        lock (_transitionSync)
        {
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
            if (_stopping)
            {
                return;
            }
        }

        lock (_transitionSync)
        {
            lock (_sync)
            {
                if (!_suspendedForSleep
                    || _phase != WindowsRecordingPhase.Suspended
                    || _stopping)
                {
                    return;
                }
            }

            if (TryBeginContinuationLocked(
                    WindowsRecordingPhase.Resumed,
                    "已自动续接：睡眠期间不计时，录音已追加新的内部段。",
                    out var writer))
            {
                try
                {
                    StartContinuationCaptureLocked(writer);
                }
                catch
                {
                    AbortContinuationLocked(writer);
                }
            }
        }

        PublishState();
    }

    /// <summary>中断后由用户手动继续，仍在同一 recordingId 下追加新段。</summary>
    public bool TryContinue()
    {
        lock (_sync)
        {
            if (_stopping)
            {
                return false;
            }
        }

        var started = false;
        lock (_transitionSync)
        {
            if (TryBeginContinuationLocked(
                    WindowsRecordingPhase.Recording,
                    "已手动继续录音，新内容追加到同一录音。",
                    out var writer))
            {
                try
                {
                    StartContinuationCaptureLocked(writer);
                    started = true;
                }
                catch
                {
                    AbortContinuationLocked(writer);
                }
            }
        }

        PublishState();
        return started;
    }

    private bool TryBeginContinuationLocked(
        WindowsRecordingPhase nextPhase,
        string notice,
        out WavePcmWriter writer)
    {
        writer = null!;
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

                _writer = null;
                Directory.CreateDirectory(_recordingsRoot);
                var path = Path.Combine(
                    _recordingsRoot,
                    $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{_noteId:N}-"
                    + $"s{Math.Max(_segmentNumber, 1):D4}-r{Math.Max(_recordingSegment, 1) + 1:D2}-"
                    + $"{Guid.NewGuid():N}.wav");
                nextWriter = new WavePcmWriter(path, SampleRate, Channels, BitsPerSample);
                _writer = nextWriter;
                _continuationPhase = nextPhase;
                _continuationNotice = notice;
                _notice = null;
                _lastError = null;
                _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
                writer = nextWriter;
                return true;
            }
            catch
            {
                if (previousWriter is not null
                    && !_pendingSegments.Any(segment =>
                        string.Equals(segment.Path, previousWriter.Path, StringComparison.Ordinal)))
                {
                    var recovered = BuildWaveResult(
                        previousWriter.DataBytes,
                        previousWriter.PeakLevel);
                    if (recovered.DataBytes > 0)
                    {
                        _pendingSegments.Add(new PendingRecordingSegment(
                            Math.Max(_recordingSegment, 1),
                            previousWriter.Path,
                            recovered));
                    }
                    else
                    {
                        TryDelete(previousWriter.Path);
                    }
                }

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

    private void StartContinuationCaptureLocked(WavePcmWriter writer)
    {
        IAudioCaptureBackend? capture = null;
        try
        {
            capture = CreateCapture(writer);
            lock (_sync)
            {
                if (_recordingId is null
                    || _stopping
                    || _phase is not (WindowsRecordingPhase.Suspended or WindowsRecordingPhase.Interrupted)
                    || !ReferenceEquals(_writer, writer))
                {
                    throw new InvalidOperationException("录音会话已结束；没有启动新的采集设备。");
                }

                _capture = capture;
                _recordingSegment = Math.Max(_recordingSegment, 1) + 1;
                _phase = _continuationPhase;
                _suspendedForSleep = false;
                _notice = _continuationNotice;
                _lastError = null;
                _elapsed.Start();
                _statusTimer.Change(1_000, 1_000);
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

            throw;
        }
    }

    private void AbortContinuationLocked(WavePcmWriter writer)
    {
        if (ReferenceEquals(_writer, writer))
        {
            try
            {
                writer.Dispose();
            }
            catch
            {
            }

            TryDelete(writer.Path);
            _writer = null;
        }

        lock (_sync)
        {
            _capture = null;
            _suspendedForSleep = false;
            if (!_stopping)
            {
                _phase = WindowsRecordingPhase.Interrupted;
                _notice = "录音已中断；已采集音频已保留，可手动继续。";
                _lastError = null;
            }
            else
            {
                // A stop already reserved the transition. Do not resurrect a
                // continuation phase while the stop owns the session seal.
                _notice = null;
            }

            _elapsed.Stop();
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private async Task<LocalNoteDocument> PersistSegmentsAsync(
        IReadOnlyList<PendingRecordingSegment> segments,
        Guid noteId,
        Guid recordingId,
        CancellationToken cancellationToken)
    {
        var existing = await _store.LoadAsync(noteId, cancellationToken).ConfigureAwait(false);
        var persistedSegments = existing.Materials
            .Where(material => material.RecordingId == recordingId)
            .Select(material => material.RecordingSegment)
            .Where(segment => segment is not null)
            .Select(segment => segment!.Value)
            .ToHashSet();
        var missing = segments
            .Where(segment => !persistedSegments.Contains(segment.SegmentNumber))
            .ToArray();
        if (missing.Length == 0)
        {
            return existing;
        }

        var hasPersistedRecordingHead = existing.Materials.Any(material =>
            material.RecordingId == recordingId
            && material.Kind == LocalNoteMaterialKind.Recording);
        var streams = new List<FileStream>(missing.Length);
        var inputs = new List<LocalNoteMaterialInput>(missing.Length);
        try
        {
            for (var index = 0; index < missing.Length; index++)
            {
                var segment = missing[index];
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
                    hasPersistedRecordingHead || index > 0
                        ? LocalNoteMaterialKind.RecordingSegment
                        : LocalNoteMaterialKind.Recording,
                    "audio/wav",
                    DurationMilliseconds: (long)segment.Wave.Duration.TotalMilliseconds,
                    RecordingId: recordingId,
                    RecordingSegment: segment.SegmentNumber,
                    RecordingChunkIndex: 1));
            }

            return await _store.AddMaterialsWithoutCheckpointAsync(
                noteId,
                inputs,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var stream in streams)
            {
                try
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }

    private void RetainStopFailure(
        IReadOnlyList<PendingRecordingSegment> segments,
        int segmentNumber,
        int recordingSegment,
        string message)
    {
        lock (_sync)
        {
            if (_recordingId is null || _noteId is null)
            {
                return;
            }

            _capture = null;
            _writer = null;
            _pendingSegments.Clear();
            _pendingSegments.AddRange(segments);
            _segmentNumber = Math.Max(segmentNumber, 1);
            _recordingSegment = Math.Max(recordingSegment, 1);
            _stopping = false;
            _suspendedForSleep = false;
            _phase = WindowsRecordingPhase.StopFailed;
            _notice = message;
            _lastError = message;
            _elapsed.Stop();
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
            Interlocked.Increment(ref _captureGeneration);
        }

        PublishState();
    }

    private static WavePcmResult BuildWaveResult(long dataBytes, double peakLevel)
    {
        var blockAlign = Channels * (BitsPerSample / 8);
        var duration = dataBytes <= 0 || blockAlign <= 0
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds((double)dataBytes / blockAlign / SampleRate);
        return new WavePcmResult(dataBytes, duration, peakLevel);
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
