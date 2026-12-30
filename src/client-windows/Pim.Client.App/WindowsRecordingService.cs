using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
    string? Notice = null)
{
    public bool NeedsMicrophonePrivacySettings { get; init; }

    public long RecordedSamples { get; init; }

    public IReadOnlyList<double> WaveformPeaks { get; init; } = Array.Empty<double>();
}

public sealed record WindowsMicrophonePreflightResult(
    bool IsReady,
    string? FailureMessage = null)
{
    public const string DefaultFailureMessage =
        "无法访问麦克风或未检测到录音输入设备。请在 Windows 麦克风隐私设置中允许此应用访问麦克风，\n"
        + "并检查输入设备后返回笔记，再次点击“开始录音”。当前笔记和编辑内容仍保留。";

    public static WindowsMicrophonePreflightResult Ready { get; } = new(true);

    public static WindowsMicrophonePreflightResult Failure(string? message = null)
        => new(false, string.IsNullOrWhiteSpace(message) ? DefaultFailureMessage : message);
}

public sealed record WindowsRecordingResult(
    Guid NoteId,
    string SourcePath,
    WavePcmResult Wave,
    LocalNoteDocument Note,
    Guid? RecordingId = null)
{
    public bool IsBoundToAnotherNote(Guid currentNoteId) => currentNoteId != NoteId;

    public Guid? VersionId { get; init; }

    public bool AutomaticUploadQueued { get; init; }

    public string? AutomaticUploadError { get; init; }

    public bool AutomaticUploadNotAuthorized { get; init; }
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

internal interface IAudioCapturePreflight
{
    WindowsMicrophonePreflightResult CheckMicrophoneAvailability(
        int sampleRate,
        short channels,
        short bitsPerSample);
}

internal interface IAudioCaptureFailureSource
{
    event Action<Exception, bool>? CaptureFailed;
}

public sealed class WindowsRecordingService : IAsyncDisposable
{
    private const int SampleRate = 16_000;
    private const short Channels = 1;
    private const short BitsPerSample = 16;
    private const int WaveformPeakCount = 12;
    private const long ThreeHourSegmentSampleLimit = 3L * 60 * 60 * SampleRate;
    private const int MaxRecoveryManifests = 64;
    private const long MaxRecoveryAudioBytes = 1L * 1024 * 1024 * 1024;
    private readonly LocalNoteStore _store;
    private readonly CloudNoteMaterialService? _cloud;
    private readonly IAudioCaptureBackendFactory _captureFactory;
    private readonly string _recordingsRoot;
    private readonly object _sync = new();
    private readonly object _transitionSync = new();
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private readonly SemaphoreSlim _recoveryGate = new(1, 1);
    private readonly Timer _statusTimer;
    private readonly List<PendingRecordingSegment> _pendingSegments = [];
    private readonly Queue<double> _waveformPeaks = new();
    private readonly Dictionary<string, long> _recoveryFailures =
        new(StringComparer.Ordinal);
    private long _recoveryFailureSequence;
    private IAudioCaptureBackend? _capture;
    private IRecordingWriter? _writer;
    private Guid? _noteId;
    private Guid? _recordingId;
    private int _segmentNumber;
    private int _recordingSegment;
    private Exception? _writerFailure;
    private readonly List<IRecordingWriter> _sealFailedWriters = [];
    private PendingRollover? _pendingRollover;
    private readonly bool _useOpus;

    private void RetainSealFailedWriterLocked(IRecordingWriter writer)
    {
        if (!_sealFailedWriters.Any(existing => ReferenceEquals(existing, writer)))
        {
            _sealFailedWriters.Add(writer);
        }
    }

    private bool RemoveSealFailedWriterLocked(IRecordingWriter writer)
    {
        var removed = false;
        for (var index = _sealFailedWriters.Count - 1; index >= 0; index--)
        {
            if (ReferenceEquals(_sealFailedWriters[index], writer))
            {
                _sealFailedWriters.RemoveAt(index);
                removed = true;
            }
        }

        return removed;
    }

    private IRecordingWriter[] SnapshotSealFailedWritersLocked()
        => [.. _sealFailedWriters];

    private void QueueWriterOverflowLocked(
        IRecordingWriter writer,
        int recordingSegment)
    {
        var overflow = writer.TakeOverflow();
        if (overflow.Length == 0)
        {
            return;
        }

        var successor = new PendingRollover(
            Math.Max(recordingSegment, 1),
            writer.ChunkIndex + 1,
            writer.StartSourceSample + writer.SourceSamples,
            overflow.ToArray());
        _pendingRollover = _pendingRollover is null
            ? successor
            : _pendingRollover with
            {
                Pcm = [.. _pendingRollover.Pcm, .. successor.Pcm],
            };
    }

    // A queued rollover can outlive every retained writer: successor
    // creation may fail before any writer object exists to retain, so the
    // pending queue alone is a retryable seal obligation. Returns true only
    // when the queue is empty AND no retained writer remains, i.e. every
    // accepted sample is inside a sealed segment. A zero-length queue
    // (exactly 60 s of audio) carries no samples and is consumed by the
    // seal paths without creating a successor writer.
    private bool HasUnsealedAcceptedPcmLocked()
        => (_pendingRollover is not null && _pendingRollover.Pcm.Length > 0)
            || _sealFailedWriters.Count > 0;

    // Seals every retained writer in receive order, rescuing any overflow
    // into the pending queue before its writer is completed. Returns the
    // first failure; writers that fail again stay in the retry set and the
    // caller stops, so no accepted sample is ever sealed out of order.
    // Selection is by receive order: an earlier retained failed writer is
    // always retried before a queued successor, so a successor creation
    // failure cannot starve chunk 1 of its seal attempt and a writable
    // successor can never be sealed ahead of a still-failing earlier
    // writer. A zero-length queue is consumed without creating a writer.
    private Exception? SealRetainedWritersLocked(int recordingSegment)
    {
        while (_sealFailedWriters.Count > 0)
        {
            var failedWriter = _sealFailedWriters[0];
            var overflow = failedWriter.TakeOverflow();
            if (overflow.Length > 0)
            {
                var successor = new PendingRollover(
                    Math.Max(recordingSegment, 1),
                    failedWriter.ChunkIndex + 1,
                    failedWriter.StartSourceSample + failedWriter.SourceSamples,
                    overflow.ToArray());
                _pendingRollover = _pendingRollover is null
                    ? successor
                    : _pendingRollover with
                    {
                        Pcm = [.. _pendingRollover.Pcm, .. successor.Pcm],
                    };
            }

            var failure = SealWriter(failedWriter, recordingSegment);
            if (failure is not null)
            {
                return failure;
            }

            RemoveSealFailedWriterLocked(failedWriter);
            if (_pendingRollover is not null)
            {
                var pendingFailure = SealPendingRolloverForStop();
                if (pendingFailure is not null)
                {
                    return pendingFailure;
                }
            }
        }

        // The queue may be the only place holding accepted PCM (successor
        // creation failed before a writer existed), or sealing a retained
        // writer may have left a successor queue behind. Drain it before
        // reporting success so no accepted sample is stranded in the queue
        // when the set empties; a zero-length queue is consumed inside.
        return _pendingRollover is null
            ? null
            : SealPendingRolloverForStop();
    }
    private bool _starting;
    private bool _stopping;
    private bool _disposed;
    private bool _suspendedForSleep;
    private bool _preserveInterruptedStateOnEmptyStop;
    private WindowsRecordingPhase _phase = WindowsRecordingPhase.Idle;
    private WindowsRecordingPhase _continuationPhase = WindowsRecordingPhase.Recording;
    private string? _continuationNotice;
    private string? _notice;
    private TimeSpan _completedElapsed;
    private long _restoredDataBytes;
    private int _restoredNextSegment;
    private string? _lastError;
    private bool _needsMicrophonePrivacySettings;
    private long _recordingSegmentStartSample;
    private bool _automaticContinuationAttempted;
    private bool _interruptionNoticePublished;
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
                "Recordings"),
            useOpus: true)
    {
    }

    public WindowsRecordingService(LocalNoteStore store, CloudNoteMaterialService cloud)
        : this(
            store,
            new WinMmAudioCaptureFactory(),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PIM",
                "Recordings"),
            useOpus: true,
            cloud: cloud)
    {
    }

    internal WindowsRecordingService(
        LocalNoteStore store,
        IAudioCaptureBackendFactory captureFactory,
        string recordingsRoot,
        bool useOpus = false)
        : this(store, captureFactory, recordingsRoot, useOpus, null)
    {
    }

    private WindowsRecordingService(
        LocalNoteStore store,
        IAudioCaptureBackendFactory captureFactory,
        string recordingsRoot,
        bool useOpus,
        CloudNoteMaterialService? cloud)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _cloud = cloud;
        _captureFactory = captureFactory ?? throw new ArgumentNullException(nameof(captureFactory));
        _recordingsRoot = Path.GetFullPath(recordingsRoot);
        _useOpus = useOpus;
        _statusTimer = new Timer(_ => PublishState(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public event EventHandler<WindowsRecordingState>? StateChanged;

    /// <summary>
    /// Test seam that lets a Windows test wrap the real production writer so
    /// a single Complete()/encode call can fail without a second code path.
    /// </summary>
    internal Func<IRecordingWriter, IRecordingWriter>? RecordingWriterDecorator { get; set; }

    internal Func<Guid, int, int, Exception?>? RecordingWriterCreationFault { get; set; }

    internal Action<RecordingManifest>? RecoveryAfterMaterialsCommitted { get; set; }

    internal const long MinimumRecordingFreeBytes = 64L * 1024 * 1024;

    internal Func<string, long>? AvailableBytesProvider { get; set; }

    internal Action<System.Diagnostics.ProcessStartInfo>? StorageManagementLauncher { get; set; }

    internal Action<System.Diagnostics.ProcessStartInfo>? MicrophonePrivacyLauncher { get; set; }

    internal Func<WindowsMicrophonePreflightResult>? MicrophonePreflight { get; set; }

    // The tray owns the actual notification surface. Standalone callers keep
    // the historical assumption that the surface is available until the app
    // explicitly reports otherwise.
    internal Func<bool>? RecordingNotificationAvailability { get; set; }

    internal long RecordingSegmentSampleLimit { get; set; } = ThreeHourSegmentSampleLimit;

    public void OpenStorageManagement()
    {
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(
                "ms-settings:storagesense") { UseShellExecute = true };
            if (StorageManagementLauncher is { } launcher)
            {
                launcher(startInfo);
            }
            else
            {
                using var process = System.Diagnostics.Process.Start(startInfo);
            }
        }
        catch (Exception ex)
        {
            Services.Logger.Warn($"打开存储管理失败：{ex.Message}");
        }
    }

    public void OpenMicrophonePrivacySettings()
    {
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(
                "ms-settings:privacy-microphone") { UseShellExecute = true };
            if (MicrophonePrivacyLauncher is { } launcher)
            {
                launcher(startInfo);
            }
            else
            {
                using var process = System.Diagnostics.Process.Start(startInfo);
            }
        }
        catch (Exception ex)
        {
            Services.Logger.Warn($"打开麦克风隐私设置失败：{ex.Message}");
        }
    }

    private WindowsMicrophonePreflightResult CheckMicrophoneAvailability()
    {
        try
        {
            var result = MicrophonePreflight is { } probe
                ? probe()
                : _captureFactory is IAudioCapturePreflight preflight
                    ? preflight.CheckMicrophoneAvailability(SampleRate, Channels, BitsPerSample)
                    : WindowsMicrophonePreflightResult.Ready;
            if (result.IsReady)
            {
                return WindowsMicrophonePreflightResult.Ready;
            }

            return WindowsMicrophonePreflightResult.Failure(
                string.IsNullOrWhiteSpace(result.FailureMessage)
                    ? WindowsMicrophonePreflightResult.DefaultFailureMessage
                    : result.FailureMessage);
        }
        catch (Exception ex)
        {
            Services.Logger.Warn($"C18 microphone preflight failed: {ex.Message}");
            return WindowsMicrophonePreflightResult.Failure();
        }
    }

    private bool CanShowRecordingNotification()
    {
        var availability = RecordingNotificationAvailability;
        if (availability is null)
        {
            return true;
        }

        try
        {
            return availability();
        }
        catch
        {
            return false;
        }
    }

    private void RefuseMicrophoneStart(string message)
    {
        lock (_sync)
        {
            _needsMicrophonePrivacySettings = true;
            _notice = message;
            _lastError = message;
            _phase = WindowsRecordingPhase.Idle;
        }

        Services.Logger.Warn("C18 microphone preflight refused recording start.");
    }

    private void RefuseMicrophoneContinuation(string message)
    {
        lock (_sync)
        {
            if (_recordingId is null
                || _stopping
                || _phase is not (WindowsRecordingPhase.Suspended or WindowsRecordingPhase.Interrupted))
            {
                return;
            }

            _needsMicrophonePrivacySettings = true;
            _suspendedForSleep = false;
            _phase = WindowsRecordingPhase.Interrupted;
            _notice = message;
            _lastError = message;
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        Services.Logger.Warn("C18 microphone preflight refused recording continuation.");
    }

    private long? ProbeAvailableBytes()
    {
        var provider = AvailableBytesProvider;
        if (provider is not null)
        {
            try
            {
                var available = provider(_recordingsRoot);
                if (available < 0)
                {
                    Services.Logger.Warn(
                        $"C19 storage probe skipped: negative availableBytes={available} availableBytes=unknown");
                    return null;
                }

                return available;
            }
            catch (Exception ex)
            {
                Services.Logger.Warn(
                    $"C19 storage probe skipped: {ex.Message} availableBytes=unknown");
                return null;
            }
        }

        try
        {
            var root = Path.GetPathRoot(_recordingsRoot);
            if (string.IsNullOrWhiteSpace(root))
            {
                Services.Logger.Warn(
                    $"C19 storage probe skipped: no path root for recordingsRoot availableBytes=unknown action=start");
                return null;
            }

            var available = new DriveInfo(root).AvailableFreeSpace;
            if (available < 0)
            {
                Services.Logger.Warn(
                    $"C19 storage probe skipped: negative availableBytes={available} root={root} action=start");
                return null;
            }

            return available;
        }
        catch (Exception ex)
        {
            Services.Logger.Warn(
                $"C19 storage probe skipped: {ex.Message} availableBytes=unknown action=start");
            return null;
        }
    }

    private static string FormatMiB(long bytes)
    {
        var tenths = bytes * 10 / (1024L * 1024L);
        return $"{tenths / 10}.{tenths % 10} MiB";
    }

    private bool EnsureSpaceForCapture(string action, out string refusalMessage)
    {
        refusalMessage = string.Empty;
        long? available;
        try
        {
            available = ProbeAvailableBytes();
        }
        catch (Exception ex)
        {
            Services.Logger.Warn(
                $"C19 storage probe skipped: {ex.Message} availableBytes=unknown action={action}");
            return true;
        }

        if (available is null)
        {
            return true;
        }

        if (available.Value >= MinimumRecordingFreeBytes)
        {
            return true;
        }

        refusalMessage =
            $"存储空间不足：录音卷当前可用 {FormatMiB(available.Value)}，{action}至少需要 64 MiB。"
            + "请打开 Windows 设置 > 系统 > 存储 释放空间后重试（管理存储）。";
        Guid? noteId;
        Guid? recordingId;
        lock (_sync)
        {
            _notice = refusalMessage;
            _lastError = refusalMessage;
            noteId = _noteId;
            recordingId = _recordingId;
        }

        Services.Logger.Warn(
            $"C19 storage refused action={action} availableBytes={available.Value} "
            + $"minimumBytes={MinimumRecordingFreeBytes} noteId={noteId} recordingId={recordingId}");
        return false;
    }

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
            var microphone = CheckMicrophoneAvailability();
            if (!microphone.IsReady)
            {
                var message = microphone.FailureMessage
                    ?? WindowsMicrophonePreflightResult.DefaultFailureMessage;
                RefuseMicrophoneStart(message);
                PublishState();
                throw new InvalidOperationException(message);
            }

            lock (_sync)
            {
                _needsMicrophonePrivacySettings = false;
            }

            if (!EnsureSpaceForCapture("开始录音", out var refusalMessage))
            {
                PublishState();
                throw new InvalidOperationException(refusalMessage);
            }

            var segmentNumber = ResolveNextRecordingNumber(note);
            Directory.CreateDirectory(_recordingsRoot);
            var recordingId = Guid.NewGuid();
            var writer = CreateRecordingWriter(
                noteId,
                recordingId,
                segmentNumber,
                recordingSegment: 1,
                chunkIndex: 1,
                startSourceSample: 0);
            IAudioCaptureBackend? capture = null;
            try
            {
                lock (_transitionSync)
                {
                    lock (_sync)
                    {
                        _writer = writer;
                        _capture = null;
                        _noteId = noteId;
                        _recordingId = recordingId;
                        _segmentNumber = segmentNumber;
                        _recordingSegment = 1;
                        _writerFailure = null;
                        _stopping = false;
                        _suspendedForSleep = false;
                        _preserveInterruptedStateOnEmptyStop = false;
                        _phase = WindowsRecordingPhase.Recording;
                        _notice = null;
                        _lastError = null;
                        _completedElapsed = TimeSpan.Zero;
                        _restoredDataBytes = 0;
                        _restoredNextSegment = 0;
                        _recordingSegmentStartSample = 0;
                        _automaticContinuationAttempted = false;
                        _interruptionNoticePublished = false;
                        _pendingSegments.Clear();
                        _pendingRollover = null;
                        _waveformPeaks.Clear();
                    }

                    capture = CreateCapture(writer);
                    lock (_sync)
                    {
                        _capture = capture;
                    }

                    try
                    {
                        capture.Start();
                    }
                    catch
                    {
                        lock (_sync)
                        {
                            if (ReferenceEquals(_capture, capture))
                            {
                                _capture = null;
                            }

                            Interlocked.Increment(ref _captureGeneration);
                        }

                        throw;
                    }

                    lock (_sync)
                    {
                        _statusTimer.Change(1_000, 1_000);
                    }
                }

                PublishState();
            }
            catch
            {
                if (capture is not null)
                {
                    StopAndDisposeCapture(capture);
                }

                ResetSession(
                    WindowsRecordingPhase.Idle,
                    segmentNumber,
                    TimeSpan.Zero,
                    null);
                writer.Dispose();
                DeleteWriterArtifacts(writer);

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
        => StopSessionAsyncCore(expectedRecordingId: null, cancellationToken);

    public Task<WindowsRecordingResult?> StopSessionAsync(
        Guid expectedRecordingId,
        CancellationToken cancellationToken = default)
        => StopSessionAsyncCore(expectedRecordingId, cancellationToken);

    private Task<WindowsRecordingResult?> StopSessionAsyncCore(
        Guid? expectedRecordingId,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<WindowsRecordingResult?> completion;
        Task<WindowsRecordingResult?>? inFlight;
        bool retryStoppedSession;
        lock (_sync)
        {
            if (_recordingId is null
                || _noteId is null
                || expectedRecordingId is { } expected && _recordingId != expected)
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
            _waveformPeaks.Clear();
            _notice = null;
            _lastError = null;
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
            IRecordingWriter? writer;
            Guid noteId;
            Guid recordingId;
            int segmentNumber;
            int recordingSegment;
            TimeSpan elapsed;
            long restoredDataBytes;
            bool preserveInterruptedStateOnEmptyStop;
            List<PendingRecordingSegment> segments;
            lock (_transitionSync)
            {
                lock (_sync)
                {
                    capture = retryStoppedSession ? null : _capture;
                    writer = retryStoppedSession ? null : _writer;
                    noteId = _noteId
                        ?? throw new InvalidOperationException("录音笔记身份已丢失。");
                    recordingId = _recordingId
                        ?? throw new InvalidOperationException("录音会话身份已丢失。");
                    segmentNumber = Math.Max(_segmentNumber, 1);
                    recordingSegment = Math.Max(_recordingSegment, 1);
                    elapsed = BuildCapturedElapsedLocked();
                    restoredDataBytes = _restoredDataBytes;
                    preserveInterruptedStateOnEmptyStop =
                        _preserveInterruptedStateOnEmptyStop;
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
            Exception? writerFailure;
            IRecordingWriter[] sealFailedWriters;
            lock (_sync)
            {
                writerFailure = _writerFailure;
                sealFailedWriters = SnapshotSealFailedWritersLocked();
            }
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

                // Capture and sealing are independent. A device Stop()
                // failure must never skip sealing the PCM already received.
                // A writer retained by an earlier seal failure (pause or
                // rollover) is retried here too, so its samples are not
                // dropped by a plain stop.
                var pendingSeal = writer ?? sealFailedWriters.FirstOrDefault();
                if (pendingSeal is not null)
                {
                    var sealFailure = SealWriter(pendingSeal, recordingSegment);
                    writerFailure = sealFailure;
                    lock (_sync)
                    {
                        _writerFailure = sealFailure;
                    }
                }

                bool hasPendingRollover;
                lock (_sync)
                {
                    hasPendingRollover = _pendingRollover is not null;
                }

                if (hasPendingRollover
                    && (writerFailure is null || pendingSeal is null))
                {
                    writerFailure = SealPendingRolloverForStop();
                }

                // A pause or continuation can leave more than one retained
                // writer behind. The first stop must seal every retained
                // writer that still holds received samples, not only the
                // writer sealed above, or the later pieces would be dropped
                // while the first piece persists as if the stop succeeded.
                bool hasRetainedWriters;
                lock (_sync)
                {
                    hasRetainedWriters = _sealFailedWriters.Count > 0;
                }

                if (writerFailure is null && hasRetainedWriters)
                {
                    lock (_sync)
                    {
                        writerFailure = SealRetainedWritersLocked(recordingSegment);
                    }
                }

                lock (_sync)
                {
                    segments = [.. _pendingSegments];
                }

                segments = segments
                    .OrderBy(segment => segment.SegmentNumber)
                    .ThenBy(segment => segment.ChunkIndex)
                    .ThenBy(segment => segment.Path, StringComparer.Ordinal)
                    .ToList();

                bool hasRetainedWriter;
                lock (_sync)
                {
                    hasRetainedWriter = HasUnsealedAcceptedPcmLocked();
                }

                if ((captureFailure is not null || writerFailure is not null)
                    && (segments.Count > 0 || hasRetainedWriter))
                {
                    lock (_sync)
                    {
                        _writerFailure = writerFailure;
                    }

                    RetainStopFailure(
                        segments,
                        segmentNumber,
                        recordingSegment,
                        captureFailure is not null
                            ? "录音采集停止异常，但已收到的音频已保留；请重试保存。"
                            : "录音封口异常，但已收到的音频已保留；请重试保存。");
                    var failure = new IOException(
                        captureFailure is not null
                            ? "录音采集停止异常；已保留已收到的音频，可重试保存。"
                            : "录音封口异常；已保留已收到的音频，可重试保存。",
                        captureFailure ?? writerFailure);
                    completion.TrySetException(failure);
                    throw failure;
                }
            }
            else
            {
                // The first stop already sealed everything it could; the
                // writer itself failed to complete. Retrying the same stop
                // must re-run that seal in this process, not skip straight to
                // persistence of an Ogg that still lacks EOS.
                writerFailure = null;
                lock (_sync)
                {
                    // The same-process retry must rescue the backlog held by
                    // every retained writer before sealing it, mirroring the
                    // first stop path. A writer that fails again stays in the
                    // retry set, so a later retry can seal it in place.
                    writerFailure = SealRetainedWritersLocked(recordingSegment);
                    _writerFailure = writerFailure;
                }
                _ = sealFailedWriters;

                lock (_sync)
                {
                    segments = [.. _pendingSegments];
                }

                segments = segments
                    .OrderBy(segment => segment.SegmentNumber)
                    .ThenBy(segment => segment.ChunkIndex)
                    .ThenBy(segment => segment.Path, StringComparer.Ordinal)
                    .ToList();

                bool hasUnsealedAcceptedPcm;
                lock (_sync)
                {
                    hasUnsealedAcceptedPcm = HasUnsealedAcceptedPcmLocked();
                }

                if (writerFailure is not null || hasUnsealedAcceptedPcm)
                {
                    RetainStopFailure(
                        segments,
                        segmentNumber,
                        recordingSegment,
                        "录音封口异常，但已收到的音频已保留；请重试保存。");
                    var failure = new IOException(
                        "录音封口异常；已保留已收到的音频，可重试保存。",
                        writerFailure
                        ?? new IOException("queued rollover PCM is still unsealed."));
                    completion.TrySetException(failure);
                    throw failure;
                }
            }

            WindowsRecordingResult? result;
            if (segments.Count == 0 && restoredDataBytes == 0)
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

            if (segments.Count == 0
                && restoredDataBytes > 0
                && preserveInterruptedStateOnEmptyStop)
            {
                // A restart continuation can be stopped while the capture
                // device is still blocked inside Start(), before the first
                // sample arrives. SealWriter has already removed the empty
                // recording artifact and manifest; keep the durable interrupted marker and
                // the previously imported segments exactly as they were.
                ResetSession(
                    WindowsRecordingPhase.Interrupted,
                    segmentNumber,
                    PcmBytesToDuration(restoredDataBytes),
                    null);
                PublishState();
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
                Guid? uploadVersionId = null;
                var automaticUploadQueued = false;
                string? automaticUploadError = null;
                var shouldQueueAutomaticUpload = false;
                var hasSealedOgg = segments.Any(segment => string.Equals(
                        segment.MediaType,
                        "audio/ogg",
                        StringComparison.OrdinalIgnoreCase));
                if (_cloud is not null && _useOpus && hasSealedOgg)
                {
                    try
                    {
                        shouldQueueAutomaticUpload = await _cloud.IsAutomaticRecordingUploadAuthorizedAsync(
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        automaticUploadError =
                            $"无法读取自动上传授权，录音固定版本已保留在本机：{CloudNoteErrorMessage.Describe(ex)}";
                    }
                    if (shouldQueueAutomaticUpload)
                    {
                        note = await CreateSealedRecordingVersionAsync(
                            note,
                            recordingId,
                            cancellationToken).ConfigureAwait(false);
                        uploadVersionId = note.CurrentVersionId;
                    }
                }
                var aggregate = new WavePcmResult(
                    restoredDataBytes + segments.Sum(segment => segment.Wave.DataBytes),
                    PcmBytesToDuration(
                        restoredDataBytes
                        + segments.Sum(segment => segment.Wave.DataBytes)),
                    segments.Count > 0
                        ? segments.Max(segment => segment.Wave.PeakLevel)
                        : 0);
                var sourcePath = segments.Count > 0 ? segments[^1].Path : string.Empty;
                foreach (var segment in segments)
                {
                    DeleteRecordingArtifacts(segment.Path);
                }

                ResetSession(
                    WindowsRecordingPhase.Completed,
                    segmentNumber,
                    elapsed,
                    captureFailure is null
                        ? null
                        : "录音文件已保存，但采集设备在停止时报告异常。");
                if (shouldQueueAutomaticUpload && _cloud is not null && uploadVersionId is { } sealedVersionId)
                {
                    try
                    {
                        await _cloud.QueueAutomaticRecordingUploadAsync(
                            noteId,
                            sealedVersionId,
                            cancellationToken).ConfigureAwait(false);
                        automaticUploadQueued = true;
                    }
                    catch (Exception ex)
                    {
                        automaticUploadError = _cloud.CurrentAccountScope is null
                            ? "请先登录云端账号；录音固定版本已保留在本机。"
                            : CloudNoteErrorMessage.Describe(ex);
                    }
                }
                PublishState();
                result = new WindowsRecordingResult(
                    noteId,
                    sourcePath,
                    aggregate,
                    note,
                    recordingId)
                {
                    VersionId = uploadVersionId,
                    AutomaticUploadQueued = automaticUploadQueued,
                    AutomaticUploadError = automaticUploadError,
                    AutomaticUploadNotAuthorized = _cloud is not null
                        && _useOpus
                        && hasSealedOgg
                        && !shouldQueueAutomaticUpload,
                };
            }
            catch (Exception ex)
            {
                RetainStopFailure(
                    segments,
                    segmentNumber,
                    recordingSegment,
                    captureFailure is null
                        ? "录音已停止，但未能写入本机笔记库；已保留原始录音文件，可重试保存。"
                        : "录音已停止，但保存失败；已保留原始录音文件，可重试保存。");
                if (ex is OperationCanceledException)
                {
                    completion.TrySetException(ex);
                    throw;
                }

                var failure = new IOException(
                    "录音停止后未能写入本机笔记库；原始录音文件已保留，可重试保存。",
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

        IRecordingWriter[] retainedWriters;
        lock (_sync)
        {
            retainedWriters = SnapshotSealFailedWritersLocked();
            _sealFailedWriters.Clear();
        }

        foreach (var retainedWriter in retainedWriters)
        {
            try
            {
                retainedWriter.Dispose();
            }
            catch
            {
            }
        }

        _statusTimer.Dispose();
    }

    /// <summary>
    /// 系统进入睡眠前调用：停止 WinMM 采集，冻结时长并保留已完成音频与笔记绑定。
    /// 返回 true 表示当时确实有录音被挂起；唤醒后自动封口旧段并追加新段。
    /// </summary>
    public bool Suspend() => SuspendCore(systemSleep: true);

    /// <summary>用户在录音中途暂停；时长冻结，继续后仍属于同一条录音。</summary>
    public bool Pause(Guid? expectedRecordingId = null)
        => SuspendCore(systemSleep: false, expectedRecordingId);

    private bool SuspendCore(bool systemSleep, Guid? expectedRecordingId = null)
    {
        // A stop or wake continuation may already own the transition. Report
        // "cannot pause" without waiting for that owner; the UI calls Pause()
        // synchronously and must never block behind a device Start().
        lock (_sync)
        {
            if (_stopping
                || expectedRecordingId is { } expected && _recordingId != expected)
            {
                return false;
            }
        }

        Exception? sealFailure = null;
        lock (_transitionSync)
        {
            IAudioCaptureBackend? capture;
            IRecordingWriter? writer;
            int segmentNumber;
            lock (_sync)
            {
                if (_recordingId is null
                    || _capture is null
                    || _writer is null
                    || _stopping
                    || expectedRecordingId is { } expected && _recordingId != expected
                    || _phase is not (WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed))
                {
                    return false;
                }

                capture = _capture;
                writer = _writer;
                segmentNumber = Math.Max(_recordingSegment, 1);
                _capture = null;
                _writer = null;
                _suspendedForSleep = systemSleep;
                _phase = WindowsRecordingPhase.Suspended;
                _waveformPeaks.Clear();
                _notice = systemSleep
                    ? "系统睡眠，录音已暂停；唤醒后自动续接。"
                    : "录音已暂停；继续后仍属于同一条录音。";
                _lastError = null;
                Interlocked.Increment(ref _captureGeneration);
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

            // Pausing is a product-visible seal: the current Ogg must reach
            // EOS before the UI reports success, and the frozen duration is
            // the already durable sample range. Capture and sealing are
            // separate, so a device Stop() failure never skips the seal.
            if (writer is not null)
            {
                sealFailure = SealWriter(writer, segmentNumber);
            }

            var hasPendingRollover = false;
            lock (_sync)
            {
                hasPendingRollover = _pendingRollover is not null;
            }

            if (sealFailure is null && hasPendingRollover)
            {
                sealFailure = SealPendingRolloverForStop();
            }

            lock (_sync)
            {
                if (sealFailure is not null)
                {
                    _writerFailure = sealFailure;
                    _suspendedForSleep = false;
                    _phase = WindowsRecordingPhase.Interrupted;
                    _notice = "录音已暂停，但封口失败；已保留已收到的音频，可重试保存或继续。";
                    _lastError = sealFailure.Message;
                }
                else
                {
                    _writerFailure = null;
                }
            }
        }

        PublishState();
        return sealFailure is null;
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

            if (!CanShowRecordingNotification())
            {
                lock (_sync)
                {
                    if (_suspendedForSleep
                        && _phase == WindowsRecordingPhase.Suspended
                        && !_stopping)
                    {
                        _suspendedForSleep = false;
                        _phase = WindowsRecordingPhase.Interrupted;
                        _notice = "录音通知不可用；已保留已采集音频，请在应用内手动继续。";
                        _lastError = _notice;
                        _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    }
                }

                PublishState();
                return;
            }

            var microphone = CheckMicrophoneAvailability();
            if (!microphone.IsReady)
            {
                RefuseMicrophoneContinuation(
                    microphone.FailureMessage
                    ?? WindowsMicrophonePreflightResult.DefaultFailureMessage);
                PublishState();
                return;
            }

            lock (_sync)
            {
                _needsMicrophonePrivacySettings = false;
            }

            if (!EnsureSpaceForCapture("恢复录音", out _))
            {
                PublishState();
                return;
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
                catch (Exception ex)
                {
                    AbortContinuationLocked(writer, ex);
                }
            }
        }

        PublishState();
    }

    /// <summary>中断后由用户手动继续，仍在同一 recordingId 下追加新段。</summary>
    public bool TryContinue(Guid? expectedRecordingId = null)
        => TryContinueCore(
            expectedRecordingId,
            "已手动继续录音，新内容追加到同一录音。");

    private bool TryContinueCore(
        Guid? expectedRecordingId,
        string continuationNotice)
    {
        lock (_sync)
        {
            if (_stopping
                || expectedRecordingId is { } expected && _recordingId != expected)
            {
                return false;
            }
        }

        // Only probe once the session is actually in a continuable phase;
        // a bare TryContinue with no interrupted/suspended session is a
        // no-op and must not consume the single pre-check.
        bool continuable;
        lock (_sync)
        {
            continuable = _recordingId is not null
                && _noteId is not null
                && (expectedRecordingId is null || _recordingId == expectedRecordingId)
                && _capture is null
                && !_stopping
                && _phase is WindowsRecordingPhase.Suspended or WindowsRecordingPhase.Interrupted;
        }

        if (continuable)
        {
            var microphone = CheckMicrophoneAvailability();
            if (!microphone.IsReady)
            {
                RefuseMicrophoneContinuation(
                    microphone.FailureMessage
                    ?? WindowsMicrophonePreflightResult.DefaultFailureMessage);
                PublishState();
                return false;
            }

            lock (_sync)
            {
                _needsMicrophonePrivacySettings = false;
            }

            if (!EnsureSpaceForCapture("继续录音", out _))
            {
                PublishState();
                return false;
            }
        }

        var started = false;
        lock (_transitionSync)
        {
            if (TryBeginContinuationLocked(
                    WindowsRecordingPhase.Recording,
                    continuationNotice,
                    out var writer,
                    expectedRecordingId))
            {
                try
                {
                    StartContinuationCaptureLocked(writer);
                    started = true;
                }
                catch (Exception ex)
                {
                    AbortContinuationLocked(writer, ex);
                }
            }
        }

        PublishState();
        return started;
    }

    /// <summary>
    /// 应用启动时扫描本机录音目录，校验未封口 WAV，把可读音频按原 noteId /
    /// recordingId 挂回原笔记，并在笔记上留下可见的中断标记。
    /// </summary>
    public async Task<WindowsRecordingRecoveryReport> RecoverInterruptedRecordingsAsync(
        CancellationToken cancellationToken = default)
    {
        await _recoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var items = new List<RecordingRecoveryItem>();
            lock (_sync)
            {
                if (_disposed || _recordingId is not null || _starting)
                {
                    return new WindowsRecordingRecoveryReport(items);
                }
            }

            Directory.CreateDirectory(_recordingsRoot);
            var manifestPaths = Directory.EnumerateFiles(
                    _recordingsRoot,
                    "*" + RecordingRecoveryFiles.ManifestSuffix,
                    SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            var manifests = new List<RecoveryManifestEntry>(manifestPaths.Length);
            foreach (var manifestPath in manifestPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!RecordingRecoveryFiles.TryReadManifest(
                        manifestPath,
                        out var manifest,
                        out var manifestError))
                {
                    manifests.Add(new RecoveryManifestEntry(manifestPath, null));
                    items.Add(new RecordingRecoveryItem(
                        Path.GetFileName(manifestPath),
                        null,
                        null,
                        null,
                        RecordingRecoveryItemStatus.Corrupted,
                        manifestError));
                    continue;
                }

                manifests.Add(new RecoveryManifestEntry(manifestPath, manifest));
            }

            var currentPaths = manifests
                .Select(entry => entry.Path)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var stalePath in _recoveryFailures.Keys
                .Where(path => !currentPaths.Contains(path))
                .ToArray())
            {
                _recoveryFailures.Remove(stalePath);
            }

            var ordered = manifests
                .Where(entry => entry.Manifest is not null)
                .OrderBy(entry => _recoveryFailures.ContainsKey(entry.Path) ? 1 : 0)
                .ThenBy(entry => _recoveryFailures.TryGetValue(
                    entry.Path,
                    out var failureOrder)
                    ? failureOrder
                    : 0)
                .ThenBy(entry => entry.Path, StringComparer.Ordinal)
                .ToArray();
            var attempts = 0;
            foreach (var entry in ordered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (attempts >= MaxRecoveryManifests)
                {
                    items.Add(new RecordingRecoveryItem(
                        Path.GetFileName(entry.Path),
                        entry.Manifest!.NoteId,
                        entry.Manifest.RecordingId,
                        entry.Manifest.RecordingSegment,
                        RecordingRecoveryItemStatus.Skipped,
                        $"超过单次恢复上限 {MaxRecoveryManifests} 个清单。"));
                    continue;
                }

                attempts++;
                var item = await RecoverOneAsync(
                    entry.Path,
                    cancellationToken).ConfigureAwait(false);
                items.Add(item);
                if (item.Status is RecordingRecoveryItemStatus.Corrupted
                    or RecordingRecoveryItemStatus.MissingNote
                    or RecordingRecoveryItemStatus.Failed)
                {
                    _recoveryFailures[entry.Path] = ++_recoveryFailureSequence;
                }
                else
                {
                    _recoveryFailures.Remove(entry.Path);
                }
            }

            await UpdateInterruptedRecordingPresentationAsync(
                items,
                manifests,
                cancellationToken).ConfigureAwait(false);
            return new WindowsRecordingRecoveryReport(items);
        }
        finally
        {
            _recoveryGate.Release();
        }
    }

    private async Task UpdateInterruptedRecordingPresentationAsync(
        IReadOnlyList<RecordingRecoveryItem> items,
        IReadOnlyList<RecoveryManifestEntry> manifests,
        CancellationToken cancellationToken)
    {
        var manifestGroups = manifests
            .Where(entry => entry.Manifest is not null
                && File.Exists(entry.Path))
            .GroupBy(entry => (
                NoteId: entry.Manifest!.NoteId,
                RecordingId: entry.Manifest.RecordingId))
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(entry => entry.Manifest!.RecordingSegment)
                    .Distinct()
                    .OrderBy(segment => segment)
                    .ToArray());
        var groups = items
            .Where(item => item.NoteId is not null && item.RecordingId is not null)
            .GroupBy(item => (
                NoteId: item.NoteId!.Value,
                RecordingId: item.RecordingId!.Value))
            .Select(group => group.Key)
            .Concat(manifestGroups.Keys)
            .Distinct();
        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var note = await _store.LoadAsync(
                    group.NoteId,
                    cancellationToken).ConfigureAwait(false);
                var marker = note.EffectiveInterruptedRecordings
                    .FirstOrDefault(recording =>
                        recording.RecordingId == group.RecordingId);
                if (marker is null)
                {
                    continue;
                }

                var recordingMaterials = note.Materials
                    .Where(material =>
                        material.RecordingId == group.RecordingId
                        && material.Kind is LocalNoteMaterialKind.Recording
                            or LocalNoteMaterialKind.RecordingSegment)
                    .ToArray();
                var recoveredSegments = recordingMaterials
                    .Select(material => material.RecordingSegment ?? 1)
                    .Distinct()
                    .ToArray();
                var pendingSegments = manifestGroups.TryGetValue(
                    group,
                    out var manifestSegments)
                    ? manifestSegments
                    : [];
                var highestPendingSegment = FindHighestPendingRecordingSegment(
                    group.NoteId,
                    group.RecordingId);
                var nextSegment = Math.Max(
                    marker.NextRecordingSegment,
                    Math.Max(
                        highestPendingSegment + 1,
                        Math.Max(
                            recoveredSegments.DefaultIfEmpty(0).Max() + 1,
                            2)));
                await _store.UpsertInterruptedRecordingAsync(
                    note.NoteId,
                    marker with
                    {
                        NextRecordingSegment = nextSegment,
                        RecoveredSegmentCount = recoveredSegments.Length,
                        PendingSegmentCount = pendingSegments.Length,
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Counts are presentation detail; the durable markers and
                // originals were already handled per item.
            }
        }
    }

    private async Task<RecordingRecoveryItem> RecoverOneAsync(
        string manifestPath,
        CancellationToken cancellationToken)
    {
        var manifestName = Path.GetFileName(manifestPath);
        if (!RecordingRecoveryFiles.TryReadManifest(
                manifestPath,
                out var manifest,
                out var manifestError)
            || manifest is null)
        {
            return new RecordingRecoveryItem(
                manifestName,
                null,
                null,
                null,
                RecordingRecoveryItemStatus.Corrupted,
                manifestError);
        }

        LocalNoteDocument note;
        try
        {
            note = await _store.LoadAsync(
                manifest.NoteId,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RecordingRecoveryItem(
                manifestName,
                manifest.NoteId,
                manifest.RecordingId,
                manifest.RecordingSegment,
                RecordingRecoveryItemStatus.MissingNote,
                $"原笔记无法读取，已保留录音原件：{ex.Message}");
        }

        if (note.IsServerSourceReadOnly)
        {
            return new RecordingRecoveryItem(
                manifestName,
                manifest.NoteId,
                manifest.RecordingId,
                manifest.RecordingSegment,
                RecordingRecoveryItemStatus.Failed,
                "原笔记是只读服务器混排版本，已保留录音原件。");
        }

        if (!RecordingRecoveryFiles.TryResolveWaveFile(
                _recordingsRoot,
                manifest.FileName,
                out var wavPath,
                out var pathError))
        {
            await TryMarkInterruptedAsync(
                note,
                manifest,
                "录音文件缺失或路径无效，已保留恢复清单。",
                cancellationToken).ConfigureAwait(false);
            return new RecordingRecoveryItem(
                manifestName,
                manifest.NoteId,
                manifest.RecordingId,
                manifest.RecordingSegment,
                RecordingRecoveryItemStatus.Corrupted,
                pathError);
        }

        if (string.Equals(manifest.Container, "ogg", StringComparison.OrdinalIgnoreCase)
            || wavPath.EndsWith(".opus", StringComparison.OrdinalIgnoreCase))
        {
            return await RecoverOpusAsync(
                manifestName,
                manifestPath,
                manifest,
                note,
                wavPath,
                cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var fileLength = new FileInfo(wavPath).Length;
            if (fileLength > MaxRecoveryAudioBytes)
            {
                await TryMarkInterruptedAsync(
                    note,
                    manifest,
                    "录音文件超过本机恢复上限，已保留原件。",
                    cancellationToken).ConfigureAwait(false);
                return new RecordingRecoveryItem(
                    manifestName,
                    manifest.NoteId,
                    manifest.RecordingId,
                    manifest.RecordingSegment,
                    RecordingRecoveryItemStatus.Corrupted,
                    $"录音文件超过恢复上限：{fileLength} 字节。");
            }

            if (!WavePcmRecovery.TryInspect(
                    wavPath,
                    out var inspection,
                    out var waveError))
            {
                await TryMarkInterruptedAsync(
                    note,
                    manifest,
                    $"录音文件损坏，已保留原件：{waveError}",
                    cancellationToken).ConfigureAwait(false);
                return new RecordingRecoveryItem(
                    manifestName,
                    manifest.NoteId,
                    manifest.RecordingId,
                    manifest.RecordingSegment,
                    RecordingRecoveryItemStatus.Corrupted,
                    waveError);
            }

            if (inspection.DataBytes <= 0)
            {
                TryDelete(wavPath);
                RecordingRecoveryFiles.TryDeleteManifest(wavPath);
                return new RecordingRecoveryItem(
                    manifestName,
                    manifest.NoteId,
                    manifest.RecordingId,
                    manifest.RecordingSegment,
                    RecordingRecoveryItemStatus.Empty,
                    "空录音段没有可恢复的 PCM，未生成材料。");
            }

            string importPath = wavPath;
            string? repairedPath = null;
            try
            {
                if (inspection.NeedsRepair)
                {
                    repairedPath = Path.Combine(
                        _recordingsRoot,
                        "recovery-" + Guid.NewGuid().ToString("N") + ".wav");
                    WavePcmRecovery.WriteRepairedCopy(
                        wavPath,
                        inspection,
                        repairedPath);
                    importPath = repairedPath;
                }

                var contentSha256 = await ComputeFileSha256Async(
                    importPath,
                    cancellationToken).ConfigureAwait(false);
                var existing = note.Materials.FirstOrDefault(material =>
                    material.RecordingId == manifest.RecordingId
                    && (material.RecordingSegment ?? 1) == manifest.RecordingSegment
                    && (material.RecordingChunkIndex ?? 1) == 1);
                if (existing is not null)
                {
                    if (!string.Equals(
                            existing.ContentSha256,
                            contentSha256,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return new RecordingRecoveryItem(
                            manifestName,
                            manifest.NoteId,
                            manifest.RecordingId,
                            manifest.RecordingSegment,
                            RecordingRecoveryItemStatus.Corrupted,
                            "同一录音段已存在不同内容，已保留恢复原件。");
                    }
                }
                else
                {
                    await using var stream = new FileStream(
                        importPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        64 * 1024,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var kind = note.Materials.Any(material =>
                        material.RecordingId == manifest.RecordingId
                        && (material.Kind is LocalNoteMaterialKind.Recording
                            or LocalNoteMaterialKind.RecordingSegment))
                        ? LocalNoteMaterialKind.RecordingSegment
                        : LocalNoteMaterialKind.Recording;
                    note = await _store.AddMaterialsWithoutCheckpointAsync(
                        note.NoteId,
                        [
                            new LocalNoteMaterialInput(
                                stream,
                                $"录音 {manifest.RecordingNumber}-{manifest.RecordingSegment}.wav",
                                kind,
                                "audio/wav",
                                DurationMilliseconds: (long)PcmBytesToDuration(
                                    inspection.DataBytes).TotalMilliseconds,
                                RecordingId: manifest.RecordingId,
                                RecordingSegment: manifest.RecordingSegment,
                                RecordingChunkIndex: 1,
                                RecordingSamples: inspection.DataBytes / 2),
                        ],
                        cancellationToken).ConfigureAwait(false);
                }

                var materialId = note.Materials
                    .First(material =>
                        material.RecordingId == manifest.RecordingId
                        && (material.RecordingSegment ?? 1) == manifest.RecordingSegment
                        && (material.RecordingChunkIndex ?? 1) == 1)
                    .MaterialId;
                await _store.UpsertInterruptedRecordingAsync(
                    note.NoteId,
                    new LocalNoteInterruptedRecording(
                        manifest.RecordingId,
                        manifest.RecordingNumber,
                        ComputeNextRecordingSegment(
                            note,
                            manifest.RecordingId,
                            manifest.RecordingSegment),
                        DateTimeOffset.UtcNow,
                        "应用上次未正常结束；已恢复本机录音材料，可回放或手动继续。"),
                    cancellationToken).ConfigureAwait(false);

                TryDelete(wavPath);
                RecordingRecoveryFiles.TryDeleteManifest(wavPath);
                return new RecordingRecoveryItem(
                    manifestName,
                    manifest.NoteId,
                    manifest.RecordingId,
                    manifest.RecordingSegment,
                    RecordingRecoveryItemStatus.Recovered,
                    inspection.NeedsRepair
                        ? "已按实际文件长度修复 WAV 头并恢复。"
                        : "已恢复到原笔记。",
                    inspection.DataBytes,
                    materialId);
            }
            finally
            {
                if (repairedPath is not null)
                {
                    TryDelete(repairedPath);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await TryMarkInterruptedAsync(
                note,
                manifest,
                $"录音材料恢复失败，已保留原件：{ex.Message}",
                cancellationToken).ConfigureAwait(false);
            return new RecordingRecoveryItem(
                manifestName,
                manifest.NoteId,
                manifest.RecordingId,
                manifest.RecordingSegment,
                RecordingRecoveryItemStatus.Failed,
                ex.Message);
        }
    }

    private async Task TryMarkInterruptedAsync(
        LocalNoteDocument note,
        RecordingManifest manifest,
        string reason,
        CancellationToken cancellationToken)
    {
        try
        {
            await _store.UpsertInterruptedRecordingAsync(
                note.NoteId,
                new LocalNoteInterruptedRecording(
                    manifest.RecordingId,
                    manifest.RecordingNumber,
                    ComputeNextRecordingSegment(
                        note,
                        manifest.RecordingId,
                        manifest.RecordingSegment),
                    DateTimeOffset.UtcNow,
                    reason),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task<RecordingRecoveryItem> RecoverOpusAsync(
        string manifestName,
        string manifestPath,
        RecordingManifest manifest,
        LocalNoteDocument note,
        string opusPath,
        CancellationToken cancellationToken)
    {
        string? repairedPath = null;
        string? encodedTailPath = null;
        var succeeded = false;
        try
        {
            var originalBytes = await File.ReadAllBytesAsync(opusPath, cancellationToken)
                .ConfigureAwait(false);
            var inspection = OpusOggInspector.Inspect(originalBytes);
            var primaryPath = opusPath;
            if (!inspection.HasEos)
            {
                repairedPath = opusPath + ".recovered-" + Guid.NewGuid().ToString("N") + ".opus";
                OpusOggInspector.SealIncomplete(opusPath, repairedPath);
                primaryPath = repairedPath;
                inspection = OpusOggInspector.Inspect(
                    await File.ReadAllBytesAsync(repairedPath, cancellationToken).ConfigureAwait(false));
            }

            var tailPath = opusPath + ".pcm";
            if (!string.IsNullOrWhiteSpace(manifest.TailFileName)
                && RecordingRecoveryFiles.TryResolveWaveFile(
                    _recordingsRoot,
                    manifest.TailFileName,
                    out var resolvedTail,
                    out _))
            {
                tailPath = resolvedTail;
            }

            var tailRaw = File.Exists(tailPath)
                ? await File.ReadAllBytesAsync(tailPath, cancellationToken).ConfigureAwait(false)
                : [];
            var tailStartSample = 0L;
            var hasTailHeader = tailRaw.Length >= OpusOggWriter.TailHeaderBytes;
            byte[] tailBytes;
            if (hasTailHeader)
            {
                tailStartSample = BinaryPrimitives.ReadInt64LittleEndian(tailRaw);
                tailBytes = tailRaw[OpusOggWriter.TailHeaderBytes..];
            }
            else if (tailRaw.Length > 0)
            {
                return new RecordingRecoveryItem(
                    manifestName,
                    manifest.NoteId,
                    manifest.RecordingId,
                    manifest.RecordingSegment,
                    RecordingRecoveryItemStatus.Corrupted,
                    "PCM 尾缺少起始样本头，已保留原件。");
            }
            else
            {
                tailBytes = [];
            }

            if (hasTailHeader && tailStartSample > inspection.ValidSamples)
            {
                return new RecordingRecoveryItem(
                    manifestName,
                    manifest.NoteId,
                    manifest.RecordingId,
                    manifest.RecordingSegment,
                    RecordingRecoveryItemStatus.Corrupted,
                    "PCM 尾起点晚于已落盘页终点，存在样本缺口，已保留原件。");
            }

            if (hasTailHeader)
            {
                var duplicateBytes = checked(
                    (int)(inspection.ValidSamples - tailStartSample) * sizeof(short));
                if (duplicateBytes > tailBytes.Length)
                {
                    return new RecordingRecoveryItem(
                        manifestName,
                        manifest.NoteId,
                        manifest.RecordingId,
                        manifest.RecordingSegment,
                        RecordingRecoveryItemStatus.Corrupted,
                        "PCM 尾短于已落盘页覆盖范围，已保留原件。");
                }

                tailBytes = tailBytes[duplicateBytes..];
            }

            var recoverableSamples = inspection.ValidSamples + tailBytes.LongLength / sizeof(short);
            var expectedReceivedSamples = manifest.ReceivedSamples > 0
                ? manifest.ReceivedSamples
                : manifest.SourceSamples;
            if (expectedReceivedSamples > recoverableSamples)
            {
                return new RecordingRecoveryItem(
                    manifestName,
                    manifest.NoteId,
                    manifest.RecordingId,
                    manifest.RecordingSegment,
                    RecordingRecoveryItemStatus.Corrupted,
                    "清单已收到的样本多于可恢复页和 PCM 尾，已保留原件。");
            }

            if (inspection.ValidSamples <= 0 && tailBytes.Length < sizeof(short))
            {
                TryDelete(opusPath);
                TryDelete(tailPath);
                TryDelete(tailPath + ".tmp");
                TryDelete(opusPath + ".pcm.tmp");
                TryDelete(manifestPath);
                return new RecordingRecoveryItem(
                    manifestName,
                    manifest.NoteId,
                    manifest.RecordingId,
                    manifest.RecordingSegment,
                    RecordingRecoveryItemStatus.Empty,
                    "空 Ogg 录音段没有可恢复样本，未生成材料。");
            }

            var chunk = manifest.ChunkIndex > 0 ? manifest.ChunkIndex : 1;
            var imported = new List<(string Path, int Chunk, long Samples)>();
            if (inspection.ValidSamples > 0)
            {
                imported.Add((primaryPath, chunk, inspection.ValidSamples));
            }

            var tailChunk = chunk;
            if (tailBytes.Length >= sizeof(short))
            {
                // A crash before the first durable page leaves no primary
                // chunk; the tail itself is the first material for this
                // chunk index. Otherwise it is the next chunk.
                tailChunk = inspection.ValidSamples > 0 ? chunk + 1 : chunk;
                encodedTailPath = Path.Combine(
                    _recordingsRoot,
                    "recovered-" + Guid.NewGuid().ToString("N") + ".opus");
                // Replaying the same pending tail after an interrupted
                // commit must reproduce the exact same Ogg bytes, otherwise
                // the already imported material's SHA-256 comparison fails
                // and the segment is reported as corrupted.
                var tailSerial = ComputeStableOggSerial(
                    manifest.RecordingId,
                    manifest.RecordingSegment,
                    tailChunk,
                    manifest.SourceStartSample + inspection.ValidSamples,
                    tailBytes);
                using var tailWriter = new OpusOggWriter(
                    encodedTailPath,
                    manifest.NoteId,
                    manifest.RecordingId,
                    manifest.RecordingNumber,
                    manifest.RecordingSegment,
                    tailChunk,
                    manifest.SourceStartSample + inspection.ValidSamples,
                    writeManifest: false,
                    serial: tailSerial);
                tailWriter.Append(tailBytes);
                var tailWave = tailWriter.Complete();
                if (tailWave.DataBytes > 0)
                {
                    imported.Add((encodedTailPath, tailChunk,
                        tailWave.DataBytes / sizeof(short)));
                }
            }

            var totalSamples = imported.Sum(item => item.Samples);
            var totalSourceSamples = inspection.ValidSamples
                + (tailBytes.Length / sizeof(short));
            if (totalSamples != totalSourceSamples)
            {
                return new RecordingRecoveryItem(
                    manifestName,
                    manifest.NoteId,
                    manifest.RecordingId,
                    manifest.RecordingSegment,
                    RecordingRecoveryItemStatus.Corrupted,
                    "Ogg 页、PCM 尾和清单样本范围不一致，已保留原件。");
            }

            var hasHead = note.Materials.Any(material =>
                material.RecordingId == manifest.RecordingId
                && material.Kind == LocalNoteMaterialKind.Recording);
            Guid? lastMaterialId = null;
            foreach (var item in imported.OrderBy(item => item.Chunk))
            {
                var bytes = await File.ReadAllBytesAsync(item.Path, cancellationToken)
                    .ConfigureAwait(false);
                var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                var existing = note.Materials.FirstOrDefault(material =>
                    material.RecordingId == manifest.RecordingId
                    && (material.RecordingSegment ?? 1) == manifest.RecordingSegment
                    && (material.RecordingChunkIndex ?? 1) == item.Chunk);
                if (existing is not null)
                {
                    if (!string.Equals(existing.ContentSha256, sha, StringComparison.OrdinalIgnoreCase))
                    {
                        return new RecordingRecoveryItem(
                            manifestName,
                            manifest.NoteId,
                            manifest.RecordingId,
                            manifest.RecordingSegment,
                            RecordingRecoveryItemStatus.Corrupted,
                            "同一 Ogg 分片已存在不同内容，已保留恢复原件。");
                    }

                    lastMaterialId = existing.MaterialId;
                    continue;
                }

                await using var stream = new FileStream(
                    item.Path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var kind = hasHead
                    ? LocalNoteMaterialKind.RecordingSegment
                    : LocalNoteMaterialKind.Recording;
                note = await _store.AddMaterialsWithoutCheckpointAsync(
                    note.NoteId,
                    [
                        new LocalNoteMaterialInput(
                            stream,
                            $"录音 {manifest.RecordingNumber}-{manifest.RecordingSegment}-{item.Chunk}.opus",
                            kind,
                            "audio/ogg",
                            DurationMilliseconds: (long)PcmBytesToDuration(
                                item.Samples * sizeof(short)).TotalMilliseconds,
                            RecordingId: manifest.RecordingId,
                            RecordingSegment: manifest.RecordingSegment,
                            RecordingChunkIndex: item.Chunk,
                            RecordingSamples: item.Samples),
                    ],
                    cancellationToken).ConfigureAwait(false);
                hasHead = true;
                lastMaterialId = note.Materials.First(material =>
                    material.RecordingId == manifest.RecordingId
                    && (material.RecordingSegment ?? 1) == manifest.RecordingSegment
                    && (material.RecordingChunkIndex ?? 1) == item.Chunk).MaterialId;
            }

            RecoveryAfterMaterialsCommitted?.Invoke(manifest);
            await _store.UpsertInterruptedRecordingAsync(
                note.NoteId,
                new LocalNoteInterruptedRecording(
                    manifest.RecordingId,
                    manifest.RecordingNumber,
                    ComputeNextRecordingSegment(
                        note,
                        manifest.RecordingId,
                        manifest.RecordingSegment),
                    DateTimeOffset.UtcNow,
                    "应用上次未正常结束；已恢复本机录音材料，可回放或手动继续。"),
                cancellationToken).ConfigureAwait(false);
            TryDelete(opusPath);
            TryDelete(tailPath);
            TryDelete(tailPath + ".tmp");
            TryDelete(opusPath + ".pcm.tmp");
            TryDelete(manifestPath);
            if (repairedPath is not null)
            {
                TryDelete(repairedPath);
            }

            if (encodedTailPath is not null)
            {
                TryDelete(encodedTailPath);
                TryDelete(encodedTailPath + ".pcm");
                TryDelete(encodedTailPath + ".pcm.tmp");
            }

            succeeded = true;
            return new RecordingRecoveryItem(
                manifestName,
                manifest.NoteId,
                manifest.RecordingId,
                manifest.RecordingSegment,
                RecordingRecoveryItemStatus.Recovered,
                "已恢复 Ogg/Opus 分片及可恢复 PCM 尾。",
                totalSourceSamples * sizeof(short),
                lastMaterialId);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await TryMarkInterruptedAsync(
                note,
                manifest,
                $"Ogg 录音恢复失败，已保留原件：{ex.Message}",
                cancellationToken).ConfigureAwait(false);
            return new RecordingRecoveryItem(
                manifestName,
                manifest.NoteId,
                manifest.RecordingId,
                manifest.RecordingSegment,
                RecordingRecoveryItemStatus.Failed,
                ex.Message);
        }
        finally
        {
            if (!succeeded)
            {
                if (repairedPath is not null)
                {
                    TryDelete(repairedPath);
                }

                if (encodedTailPath is not null)
                {
                    TryDelete(encodedTailPath);
                    TryDelete(encodedTailPath + ".pcm");
                    TryDelete(encodedTailPath + ".pcm.tmp");
                }
            }
        }
    }

    private static int ComputeNextRecordingSegment(
        LocalNoteDocument note,
        Guid recordingId,
        int currentSegment)
    {
        var afterMaterials = note.Materials
            .Where(material => material.RecordingId == recordingId)
            .Select(material => material.RecordingSegment ?? 1)
            .DefaultIfEmpty(0)
            .Max()
            + 1;
        var reserved = note.EffectiveInterruptedRecordings
            .FirstOrDefault(recording => recording.RecordingId == recordingId)
            ?.NextRecordingSegment ?? 0;
        return Math.Max(
            Math.Max(afterMaterials, currentSegment + 1),
            Math.Max(reserved, 2));
    }

    /// <summary>
    /// 重启恢复后由用户手动继续：沿用原 recordingId 与用户可见录音号，
    /// 只追加下一内部段；中断期间不累计时长。
    /// </summary>
    public Task<bool> ContinueInterruptedRecordingAsync(
        Guid noteId,
        CancellationToken cancellationToken = default)
        => ContinueInterruptedRecordingCoreAsync(
            noteId,
            recordingId: null,
            cancellationToken);

    /// <summary>
    /// 同一篇笔记可能有多条中断录音；按 recordingId 精确选择要续录的一条。
    /// </summary>
    public Task<bool> ContinueInterruptedRecordingAsync(
        Guid noteId,
        Guid recordingId,
        CancellationToken cancellationToken = default)
    {
        if (recordingId == Guid.Empty)
        {
            throw new ArgumentException("录音身份不能为空。", nameof(recordingId));
        }

        return ContinueInterruptedRecordingCoreAsync(
            noteId,
            recordingId,
            cancellationToken);
    }

    private async Task<bool> ContinueInterruptedRecordingCoreAsync(
        Guid noteId,
        Guid? recordingId,
        CancellationToken cancellationToken)
    {
        if (noteId == Guid.Empty)
        {
            throw new ArgumentException("录音必须绑定到一篇本机笔记。", nameof(noteId));
        }

        lock (_sync)
        {
            var microphoneBlockedContinuation = _needsMicrophonePrivacySettings
                && _phase == WindowsRecordingPhase.Interrupted
                && _capture is null
                && _writer is null;
            if (_disposed
                || _starting
                || (_recordingId is not null && !microphoneBlockedContinuation))
            {
                return false;
            }

            _starting = true;
        }

        LocalNoteInterruptedRecording? interrupted = null;
        IRecordingWriter? writer = null;
        IAudioCaptureBackend? capture = null;
        string? path = null;
        var recordingNumber = 1;
        var nextSegment = 1;
        long restoredDataBytes = 0;
        var sessionRegistered = false;
        try
        {
            var note = await _store.LoadAsync(noteId, cancellationToken).ConfigureAwait(false);
            if (note.IsServerSourceReadOnly)
            {
                return false;
            }

            interrupted = recordingId is { } requestedRecordingId
                ? note.EffectiveInterruptedRecordings.FirstOrDefault(recording =>
                    recording.RecordingId == requestedRecordingId)
                : note.EffectiveInterruptedRecordings.FirstOrDefault();
            if (interrupted is null || interrupted.RecordingId == Guid.Empty)
            {
                return false;
            }

            var materials = note.Materials
                .Where(material => material.RecordingId == interrupted.RecordingId
                    && (material.Kind is LocalNoteMaterialKind.Recording
                        or LocalNoteMaterialKind.RecordingSegment))
                .ToArray();
            var afterMaterials = materials.Length == 0
                ? 0
                : materials
                    .Select(material => material.RecordingSegment ?? 1)
                    .Max();
            var pendingManifestSegment = FindHighestPendingRecordingSegment(
                noteId,
                interrupted.RecordingId);
            nextSegment = Math.Max(
                Math.Max(interrupted.NextRecordingSegment, afterMaterials + 1),
                Math.Max(pendingManifestSegment + 1, 2));
            recordingNumber = interrupted.RecordingNumber > 0
                ? interrupted.RecordingNumber
                : 1;
            var restoredSamples = materials.Sum(material =>
                material.RecordingSamples is > 0
                    ? material.RecordingSamples.Value
                    : (long)Math.Round(
                        (material.DurationMilliseconds ?? 0)
                        * (double)SampleRate
                        / 1000.0));
            restoredDataBytes = checked(
                restoredSamples * (Channels * (BitsPerSample / 8)));

            var microphone = CheckMicrophoneAvailability();
            if (!microphone.IsReady)
            {
                RefuseRestoredMicrophoneContinuation(
                    noteId,
                    interrupted,
                    recordingNumber,
                    nextSegment,
                    restoredDataBytes,
                    microphone.FailureMessage
                    ?? WindowsMicrophonePreflightResult.DefaultFailureMessage);
                PublishState();
                return false;
            }

            lock (_sync)
            {
                _needsMicrophonePrivacySettings = false;
            }

            if (!EnsureSpaceForCapture("继续录音", out _))
            {
                PublishState();
                return false;
            }

            Directory.CreateDirectory(_recordingsRoot);
            writer = CreateRecordingWriter(
                noteId,
                interrupted.RecordingId,
                recordingNumber,
                nextSegment,
                chunkIndex: 1,
                startSourceSample: restoredSamples);
            path = writer.Path;
            lock (_sync)
            {
                _writer = writer;
                _capture = null;
                _noteId = noteId;
                _recordingId = interrupted.RecordingId;
                _segmentNumber = recordingNumber;
                _recordingSegment = nextSegment;
                _writerFailure = null;
                _stopping = false;
                _suspendedForSleep = false;
                _preserveInterruptedStateOnEmptyStop = true;
                _phase = WindowsRecordingPhase.Interrupted;
                _notice = "正在从重启恢复继续录音…";
                _lastError = null;
                _completedElapsed = TimeSpan.Zero;
                _restoredDataBytes = restoredDataBytes;
                _restoredNextSegment = nextSegment;
                _recordingSegmentStartSample = restoredSamples;
                _automaticContinuationAttempted = false;
                _pendingSegments.Clear();
                _pendingRollover = null;
                _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }

            sessionRegistered = true;
            lock (_transitionSync)
            {
                capture = CreateCapture(writer);
                lock (_sync)
                {
                    if (_disposed
                        || _stopping
                        || !ReferenceEquals(_writer, writer))
                    {
                        throw new InvalidOperationException(
                            "录音会话在启动采集时已结束；已保留本次有效音频。");
                    }

                    _capture = capture;
                }

                try
                {
                    capture.Start();
                }
                catch
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(_capture, capture))
                        {
                            _capture = null;
                        }

                        Interlocked.Increment(ref _captureGeneration);
                    }

                    throw;
                }

                lock (_sync)
                {
                    if (_disposed
                        || _stopping
                        || _recordingId != interrupted.RecordingId
                        || !ReferenceEquals(_capture, capture)
                        || !ReferenceEquals(_writer, writer))
                    {
                        throw new InvalidOperationException(
                            "重启续录已被停止或退出取消；原录音保持中断状态。");
                    }

                    _phase = WindowsRecordingPhase.Recording;
                    _notice = "已从重启恢复继续录音，新内容追加到同一条录音。";
                    _lastError = null;
                    _statusTimer.Change(1_000, 1_000);
                }
            }

            PublishState();
            return true;
        }
        catch (Exception ex)
        {
            var canceled = ex is OperationCanceledException;
            if (sessionRegistered)
            {
                bool stopOwnsSession;
                lock (_sync)
                {
                    stopOwnsSession = _stopping
                        || _disposed
                        || _recordingId != interrupted.RecordingId;
                }

                if (!stopOwnsSession)
                {
                    await PreserveFailedContinuationAsync(
                        noteId,
                        interrupted,
                        writer,
                        capture,
                        path,
                        recordingNumber,
                        nextSegment,
                        restoredDataBytes,
                        canceled
                            ? "重启续录被取消；已保留本次有效音频。"
                            : $"重启续录启动失败；已保留本次有效音频：{ex.Message}",
                        canceled
                            ? CancellationToken.None
                            : cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                CleanupFailedContinuation(writer, capture, path);
            }

            if (canceled)
            {
                throw;
            }

            return false;
        }
        finally
        {
            lock (_sync)
            {
                _starting = false;
            }
        }
    }

    private void RefuseRestoredMicrophoneContinuation(
        Guid noteId,
        LocalNoteInterruptedRecording interrupted,
        int recordingNumber,
        int nextSegment,
        long restoredDataBytes,
        string message)
    {
        lock (_sync)
        {
            _capture = null;
            _writer = null;
            _noteId = noteId;
            _recordingId = interrupted.RecordingId;
            _segmentNumber = Math.Max(recordingNumber, 1);
            _recordingSegment = Math.Max(nextSegment, 2);
            _stopping = false;
            _suspendedForSleep = false;
            _preserveInterruptedStateOnEmptyStop = true;
            _phase = WindowsRecordingPhase.Interrupted;
            _notice = message;
            _lastError = message;
            _restoredDataBytes = restoredDataBytes;
            _restoredNextSegment = Math.Max(nextSegment, 2);
            _recordingSegmentStartSample = restoredDataBytes / (Channels * (BitsPerSample / 8));
            _automaticContinuationAttempted = false;
            _pendingSegments.Clear();
            _pendingRollover = null;
            _writerFailure = null;
            _needsMicrophonePrivacySettings = true;
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        Services.Logger.Warn(
            $"C18 microphone preflight refused restored recording continuation noteId={noteId} "
            + $"recordingId={interrupted.RecordingId}");
    }

    private int FindHighestPendingRecordingSegment(Guid noteId, Guid recordingId)
    {
        try
        {
            if (!Directory.Exists(_recordingsRoot))
            {
                return 0;
            }

            var highest = 0;
            var manifests = Directory.EnumerateFiles(
                    _recordingsRoot,
                    "*" + RecordingRecoveryFiles.ManifestSuffix,
                    SearchOption.TopDirectoryOnly);
            foreach (var manifestPath in manifests)
            {
                if (!RecordingRecoveryFiles.TryReadManifest(
                        manifestPath,
                        out var manifest,
                        out _)
                    || manifest is null
                    || manifest.NoteId != noteId
                    || manifest.RecordingId != recordingId)
                {
                    continue;
                }

                highest = Math.Max(highest, manifest.RecordingSegment);
            }

            return highest;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            // A pending manifest is a reservation, not the only durable
            // signal. If the directory cannot be scanned, the marker and
            // persisted materials still provide a safe lower bound.
            return 0;
        }
    }

    private async Task PreserveFailedContinuationAsync(
        Guid noteId,
        LocalNoteInterruptedRecording? interrupted,
        IRecordingWriter? writer,
        IAudioCaptureBackend? capture,
        string? path,
        int recordingNumber,
        int failedSegment,
        long restoredDataBytes,
        string reason,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _captureGeneration);
        try
        {
            capture?.Dispose();
        }
        catch
        {
        }

        if (writer is not null)
        {
            try
            {
                writer.Complete();
            }
            catch
            {
                try
                {
                    writer.Dispose();
                }
                catch
                {
                }
            }
        }

        var capturedBytes = writer?.DataBytes ?? 0;
        if (capturedBytes <= 0)
        {
            if (path is not null)
            {
                TryDelete(path);
                RecordingRecoveryFiles.TryDeleteManifest(path);
            }
        }

        lock (_sync)
        {
            _capture = null;
            _writer = null;
            _noteId = null;
            _recordingId = null;
            _segmentNumber = Math.Max(recordingNumber, 1);
            _recordingSegment = 0;
            _stopping = false;
            _suspendedForSleep = false;
            _preserveInterruptedStateOnEmptyStop = false;
            _phase = WindowsRecordingPhase.Interrupted;
            _notice = null;
            _lastError = reason;
            _completedElapsed = PcmBytesToDuration(
                checked(restoredDataBytes + capturedBytes));
            _restoredDataBytes = 0;
            _restoredNextSegment = 0;
            _pendingSegments.Clear();
            _pendingRollover = null;
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        if (interrupted is not null && capturedBytes > 0)
        {
            try
            {
                await _store.UpsertInterruptedRecordingAsync(
                    noteId,
                    interrupted with
                    {
                        NextRecordingSegment = Math.Max(
                            interrupted.NextRecordingSegment,
                            failedSegment + 1),
                        InterruptedAt = DateTimeOffset.UtcNow,
                        Reason = reason,
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        PublishState();
    }

    private static void CleanupFailedContinuation(
        IRecordingWriter? writer,
        IAudioCaptureBackend? capture,
        string? path)
    {
        try
        {
            capture?.Dispose();
        }
        catch
        {
        }

        if (writer is not null)
        {
            try
            {
                writer.Dispose();
            }
            catch
            {
            }
        }

        if (path is not null)
        {
            TryDelete(path);
            RecordingRecoveryFiles.TryDeleteManifest(path);
        }
    }

    private static async Task<string> ComputeFileSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(
            await SHA256.HashDataAsync(stream, cancellationToken)
                .ConfigureAwait(false))
            .ToLowerInvariant();
    }

    private bool TryBeginContinuationLocked(
        WindowsRecordingPhase nextPhase,
        string notice,
        out IRecordingWriter writer,
        Guid? expectedRecordingId = null)
    {
        writer = null!;
        lock (_sync)
        {
            if (_recordingId is null
                || _noteId is null
                || _capture is not null
                || _stopping
                || expectedRecordingId is { } expected && _recordingId != expected
                || _phase is not (WindowsRecordingPhase.Suspended or WindowsRecordingPhase.Interrupted))
            {
                return false;
            }

            var previousWriter = _writer;
            IRecordingWriter? nextWriter = null;
            try
            {
                // A backlog queued by a failed seal must be sealed into
                // _pendingSegments before the continuation writer is
                // created, otherwise its samples are skipped when the new
                // segment's start offset is computed below. The unified
                // helper covers both shapes of backlog: PCM still queued
                // with no writer created yet, and writers retained after a
                // failed seal. Each retained writer's overflow is rescued
                // into the queue before sealing, and any writer that fails
                // again stays retryable, so a successor failure can never
                // evict an older retained writer (or the reverse) from
                // service ownership.
                var retainedFailure = SealRetainedWritersLocked(
                    Math.Max(_recordingSegment, 1));
                if (retainedFailure is not null)
                {
                    throw retainedFailure;
                }

                _writerFailure = null;

                if (previousWriter is not null)
                {
                    var previousOverflow = previousWriter.TakeOverflow();
                    if (previousOverflow.Length > 0)
                    {
                        var successor = new PendingRollover(
                            Math.Max(_recordingSegment, 1),
                            previousWriter.ChunkIndex + 1,
                            previousWriter.StartSourceSample
                                + previousWriter.SourceSamples,
                            previousOverflow.ToArray());
                        if (_pendingRollover is null)
                        {
                            _pendingRollover = successor;
                        }
                        else
                        {
                            _pendingRollover = _pendingRollover with
                            {
                                Pcm = [.. _pendingRollover.Pcm, .. successor.Pcm],
                            };
                        }
                    }

                    var previousSeal = SealWriter(
                        previousWriter,
                        Math.Max(_recordingSegment, 1));
                    if (previousSeal is not null)
                    {
                        throw previousSeal;
                    }

                    var previousPendingFailure = SealRetainedWritersLocked(
                        Math.Max(_recordingSegment, 1));
                    if (previousPendingFailure is not null)
                    {
                        throw previousPendingFailure;
                    }
                }

                _writer = null;
                var nextSegment = NextRecordingSegmentLocked();
                var startSourceSample = GetAcceptedSourceSamplesLocked();
                nextWriter = CreateRecordingWriter(
                    _noteId.Value,
                    _recordingId.Value,
                    Math.Max(_segmentNumber, 1),
                    nextSegment,
                    chunkIndex: 1,
                    startSourceSample: startSourceSample);
                _writer = nextWriter;
                _recordingSegment = nextSegment;
                _recordingSegmentStartSample = startSourceSample;
                _waveformPeaks.Clear();
                _writerFailure = null;
                _continuationPhase = nextPhase;
                _continuationNotice = notice;
                _notice = null;
                _lastError = null;
                _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
                writer = nextWriter;
                return true;
            }
            catch (Exception ex)
            {
                if (nextWriter is not null)
                {
                    try
                    {
                        nextWriter.Dispose();
                    }
                    catch
                    {
                    }

                    DeleteWriterArtifacts(nextWriter);
                }

                _writer = null;
                _capture = null;
                _suspendedForSleep = false;
                _phase = WindowsRecordingPhase.Interrupted;
                _notice = "录音已中断，续接失败；已采集音频已保留，可手动继续或重试。";
                _lastError = ex.Message;
                _writerFailure = ex;
                _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
                return false;
            }
        }
    }

    private void StartContinuationCaptureLocked(IRecordingWriter writer)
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
            }

            try
            {
                capture.Start();
            }
            catch
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_capture, capture))
                    {
                        _capture = null;
                    }

                    Interlocked.Increment(ref _captureGeneration);
                }

                throw;
            }

            lock (_sync)
            {
                if (_disposed
                    || _stopping
                    || _recordingId is null
                    || !ReferenceEquals(_capture, capture)
                    || !ReferenceEquals(_writer, writer))
                {
                    throw new InvalidOperationException("录音续接已被停止或退出取消。");
                }

                _phase = _continuationPhase;
                _suspendedForSleep = false;
                _notice = _continuationNotice;
                _interruptionNoticePublished = false;
                _lastError = null;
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

    private void AbortContinuationLocked(
        IRecordingWriter writer,
        Exception? continuationFailure = null)
    {
        var segmentNumber = 0;
        lock (_sync)
        {
            if (_stopping || _disposed)
            {
                return;
            }

            if (ReferenceEquals(_writer, writer))
            {
                segmentNumber = Math.Max(_recordingSegment, 1);
                _writer = null;
                Interlocked.Increment(ref _captureGeneration);
            }
        }

        Exception? sealFailure = null;
        if (segmentNumber > 0)
        {
            sealFailure = SealWriter(writer, segmentNumber);
        }

        lock (_sync)
        {
            _capture = null;
            _suspendedForSleep = false;
            var continuationError = sealFailure ?? continuationFailure;
            _writerFailure = continuationError;
            if (!_stopping)
            {
                _phase = WindowsRecordingPhase.Interrupted;
                if (_interruptionNoticePublished)
                {
                    _notice = null;
                }
                else if (continuationError is null)
                {
                    _notice = "录音已中断；已采集音频已保留，可手动继续。";
                }
                else
                {
                    _notice = "录音已中断，续接失败；已采集音频已保留，可手动继续或重试。";
                }

                _lastError = continuationError?.Message;
            }
            else
            {
                // A stop already reserved the transition. Do not resurrect a
                // continuation phase while the stop owns the session seal.
                _notice = null;
            }

            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private int NextRecordingSegmentLocked()
        => Math.Max(
            (_pendingSegments.Count == 0
                ? 0
                : _pendingSegments.Max(segment => segment.SegmentNumber))
            + 1,
            _restoredNextSegment);

    private IRecordingWriter CreateRecordingWriter(
        Guid noteId,
        Guid recordingId,
        int recordingNumber,
        int recordingSegment,
        int chunkIndex,
        long startSourceSample)
    {
        Directory.CreateDirectory(_recordingsRoot);
        if (RecordingWriterCreationFault?.Invoke(
                recordingId,
                recordingSegment,
                chunkIndex) is { } creationFailure)
        {
            throw creationFailure;
        }

        var prefix = $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{noteId:N}-"
            + $"s{recordingNumber:D4}-c{chunkIndex:D6}-{Guid.NewGuid():N}";
        IRecordingWriter writer;
        if (_useOpus)
        {
            writer = new OpusOggWriter(
                Path.Combine(_recordingsRoot, prefix + ".opus"),
                noteId,
                recordingId,
                recordingNumber,
                recordingSegment,
                chunkIndex,
                startSourceSample);
        }
        else
        {
            var path = Path.Combine(_recordingsRoot, prefix + ".wav");
            writer = new WavePcmWriter(path, SampleRate, Channels, BitsPerSample)
            {
                RecordingSegment = recordingSegment,
                ChunkIndex = chunkIndex,
                StartSourceSample = startSourceSample,
            };
            RecordingRecoveryFiles.WriteManifest(
                path,
                new RecordingManifest
                {
                    NoteId = noteId,
                    RecordingId = recordingId,
                    RecordingNumber = recordingNumber,
                    RecordingSegment = recordingSegment,
                    FileName = Path.GetFileName(path),
                    CreatedAt = DateTimeOffset.UtcNow,
                    ChunkIndex = chunkIndex,
                    SourceStartSample = startSourceSample,
                });
        }

        return RecordingWriterDecorator?.Invoke(writer) ?? writer;
    }

    private static void DeleteRecordingArtifacts(string path)
    {
        TryDelete(path);
        TryDelete(path + ".pcm");
        TryDelete(path + ".pcm.tmp");
        RecordingRecoveryFiles.TryDeleteManifest(path);
    }

    private static void DeleteWriterArtifacts(IRecordingWriter writer)
        => DeleteRecordingArtifacts(writer.Path);

    private static int ComputeStableOggSerial(
        Guid recordingId,
        int recordingSegment,
        int chunkIndex,
        long startSourceSample,
        ReadOnlySpan<byte> tailBytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> identity = stackalloc byte[32];
        recordingId.TryWriteBytes(identity[..16]);
        BinaryPrimitives.WriteInt32LittleEndian(identity[16..20], recordingSegment);
        BinaryPrimitives.WriteInt32LittleEndian(identity[20..24], chunkIndex);
        BinaryPrimitives.WriteInt64LittleEndian(identity[24..32], startSourceSample);
        hash.AppendData(identity);
        hash.AppendData(tailBytes);
        Span<byte> digest = stackalloc byte[32];
        hash.GetHashAndReset(digest);
        return BinaryPrimitives.ReadInt32LittleEndian(digest);
    }

    private Exception? SealWriter(IRecordingWriter writer, int segmentNumber)
    {
        lock (_sync)
        {
            // Complete() may fail after accepting a chunk boundary. Move that
            // successor PCM into service ownership before the writer is
            // retried, disposed, or retained for a later continuation.
            QueueWriterOverflowLocked(writer, segmentNumber);
        }

        WavePcmResult wave;
        try
        {
            wave = writer.Complete();
        }
        catch (Exception ex)
        {
            // The writer is deliberately not disposed: its tail file and
            // manifest are durable, and the same service must be able to
            // retry Complete() for the product's "重试保存录音" action.
            lock (_sync)
            {
                RetainSealFailedWriterLocked(writer);
            }

            return ex;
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
            lock (_sync)
            {
                if (!_pendingSegments.Any(segment =>
                        string.Equals(segment.Path, writer.Path, StringComparison.Ordinal)))
                {
                    _pendingSegments.Add(new PendingRecordingSegment(
                        Math.Max(segmentNumber, 1),
                        writer.ChunkIndex,
                        writer.Path,
                        wave,
                        writer.MediaType));
                }
            }
        }
        else
        {
            DeleteRecordingArtifacts(writer.Path);
        }

        lock (_sync)
        {
            RemoveSealFailedWriterLocked(writer);
        }

        return null;
    }

    private Exception? SealPendingRolloverForStop()
    {
        // A failed in-callback EOS can leave more than one chunk queued:
        // every later callback appends to the same overflow while the
        // rollover is pending. Sealing must loop until the last received
        // sample is inside a sealed chunk, otherwise the final piece stays
        // in a successor writer's overflow and is lost.
        while (true)
        {
            PendingRollover? pending;
            Guid noteId;
            Guid recordingId;
            int recordingNumber;
            lock (_sync)
            {
                pending = _pendingRollover;
                noteId = _noteId ?? Guid.Empty;
                recordingId = _recordingId ?? Guid.Empty;
                recordingNumber = Math.Max(_segmentNumber, 1);
            }

            if (pending is null)
            {
                return null;
            }

            // Exactly 60 s of audio leaves a zero-length queue: no samples
            // are waiting, so consume it without creating a successor
            // writer. A non-empty queue keeps the real creation retry
            // below; this shortcut never applies to it.
            if (pending.Pcm.Length == 0)
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_pendingRollover, pending))
                    {
                        _pendingRollover = null;
                    }
                }

                continue;
            }

            IRecordingWriter writer;
            try
            {
                writer = CreateRecordingWriter(
                    noteId,
                    recordingId,
                    recordingNumber,
                    pending.RecordingSegment,
                    pending.ChunkIndex,
                    pending.StartSourceSample);
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    _writerFailure = ex;
                }

                return ex;
            }

            try
            {
                if (pending.Pcm.Length > 0)
                {
                    writer.Append(pending.Pcm);
                }
            }
            catch (Exception ex)
            {
                // Keep the prefix accepted by this writer with the retained
                // writer and move its overflow plus the unaccepted suffix to
                // the next chunk. The retained writer must not offer the same
                // overflow a second time when Complete() is retried.
                writer.TakeOverflow();
                var acceptedSourceSamples = writer.SourceSamples;
                var acceptedBytes = checked(
                    (int)Math.Min(
                        acceptedSourceSamples * (Channels * (BitsPerSample / 8)),
                        (long)pending.Pcm.Length));
                var remaining = pending.Pcm[acceptedBytes..].ToArray();
                var nextChunkIndex = acceptedSourceSamples > 0
                    ? writer.ChunkIndex + 1
                    : writer.ChunkIndex;
                var nextStartSourceSample =
                    writer.StartSourceSample + acceptedSourceSamples;

                lock (_sync)
                {
                    _pendingRollover = remaining.Length == 0
                        ? null
                        : new PendingRollover(
                            pending.RecordingSegment,
                            nextChunkIndex,
                            nextStartSourceSample,
                            remaining);
                    RetainSealFailedWriterLocked(writer);
                    _writerFailure = ex;
                }

                return ex;
            }

            // A multi-chunk backlog stays inside this writer's overflow. Move
            // it into the next pending rollover before sealing, so sealing
            // the writer can never strand the samples it already accepted.
            var overflow = writer.TakeOverflow();
            PendingRollover? nextPending = null;
            if (overflow.Length > 0)
            {
                nextPending = new PendingRollover(
                    pending.RecordingSegment,
                    pending.ChunkIndex + 1,
                    pending.StartSourceSample + writer.SourceSamples,
                    overflow.ToArray());
            }

            lock (_sync)
            {
                if (ReferenceEquals(_pendingRollover, pending))
                {
                    _pendingRollover = nextPending;
                }
            }

            var failure = SealWriter(writer, pending.RecordingSegment);
            lock (_sync)
            {
                _writerFailure = failure;
            }

            if (failure is not null)
            {
                return failure;
            }

            if (nextPending is null)
            {
                lock (_sync)
                {
                    // A later callback or stop may have appended a successor
                    // backlog behind this piece while it was sealing. Keep
                    // looping until the queue is actually empty instead of
                    // reporting success with accepted samples still queued.
                    if (_pendingRollover is null)
                    {
                        return null;
                    }
                }

                continue;
            }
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
            .Where(material => material.RecordingSegment is not null)
            .Select(material => (
                Segment: material.RecordingSegment!.Value,
                Chunk: material.RecordingChunkIndex ?? 1))
            .ToHashSet();
        var missing = segments
            .Where(segment => !persistedSegments.Contains((
                segment.SegmentNumber,
                segment.ChunkIndex)))
            .ToArray();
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
                if (string.Equals(
                        segment.MediaType,
                        "audio/ogg",
                        StringComparison.OrdinalIgnoreCase))
                {
                    var ogg = await File.ReadAllBytesAsync(
                        segment.Path,
                        cancellationToken).ConfigureAwait(false);
                    OpusOggInspection inspection;
                    try
                    {
                        inspection = OpusOggInspector.Inspect(ogg);
                    }
                    catch (InvalidDataException ex)
                    {
                        throw new IOException(
                            "Ogg 封口未完成；已保留原件，重启后按原身份恢复。",
                            ex);
                    }

                    if (!inspection.HasEos
                        || inspection.ValidSamples != segment.Wave.DataBytes / sizeof(short))
                    {
                        throw new IOException(
                            "Ogg 封口未完成；已保留原件，重启后按原身份恢复。");
                    }
                }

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
                    segment.MediaType,
                    DurationMilliseconds: (long)segment.Wave.Duration.TotalMilliseconds,
                    RecordingId: recordingId,
                    RecordingSegment: segment.SegmentNumber,
                    RecordingChunkIndex: segment.ChunkIndex,
                    RecordingSamples: segment.Wave.DataBytes / 2));
            }

            if (missing.Length > 0)
            {
                await _store.AddMaterialsWithoutCheckpointAsync(
                    noteId,
                    inputs,
                    cancellationToken).ConfigureAwait(false);
            }

            return await _store.ClearInterruptedRecordingIfMatchesAsync(
                noteId,
                recordingId,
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

    private async Task<LocalNoteDocument> CreateSealedRecordingVersionAsync(
        LocalNoteDocument note,
        Guid recordingId,
        CancellationToken cancellationToken)
    {
        var recordingMaterials = note.Materials
            .Where(material => material.RecordingId == recordingId
                && material.Kind is LocalNoteMaterialKind.Recording
                    or LocalNoteMaterialKind.RecordingSegment)
            .GroupBy(material => material.RecordingId ?? material.MaterialId)
            .Select(group => group
                .OrderBy(material => material.RecordingSegment ?? 1)
                .ThenBy(material => material.RecordingChunkIndex ?? 1)
                .First())
            .Select(material => material.MaterialId)
            .ToArray();
        var insertion = NativeNoteDocumentLayout.InsertMarkers(
            note.Markdown,
            note.Markdown.Length,
            note.Materials,
            recordingMaterials);
        if (!string.Equals(insertion.Markdown, note.Markdown, StringComparison.Ordinal))
        {
            note = await _store.SaveDraftAsync(
                    note.NoteId,
                    note.Title,
                    insertion.Markdown,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return await _store.FinalizeAsync(
                note.NoteId,
                note.Title,
                note.Markdown,
                cancellationToken)
            .ConfigureAwait(false);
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
            _preserveInterruptedStateOnEmptyStop = false;
            _phase = WindowsRecordingPhase.StopFailed;
            _notice = message;
            _lastError = message;
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
            Interlocked.Increment(ref _captureGeneration);
        }

        PublishState();
    }

    private static TimeSpan PcmBytesToDuration(long dataBytes)
    {
        var bytesPerSecond = SampleRate * Channels * (BitsPerSample / 8);
        return dataBytes <= 0 || bytesPerSecond <= 0
            ? TimeSpan.Zero
            : TimeSpan.FromTicks(dataBytes * TimeSpan.TicksPerSecond / bytesPerSecond);
    }

    private TimeSpan BuildCapturedElapsedLocked()
    {
        var dataBytes = _restoredDataBytes
            + _pendingSegments.Sum(segment => segment.Wave.DataBytes);
        if (_writer is not null)
        {
            dataBytes += _writer.DataBytes;
        }

        // Every retained failed writer is still an authoritative sample
        // range; its tail file must not disappear from the frozen
        // duration just because Complete() has to be retried.
        dataBytes += _sealFailedWriters.Sum(failedWriter => failedWriter.DataBytes);

        if (_pendingRollover is { } pendingRollover)
        {
            dataBytes += pendingRollover.Pcm.Length;
        }

        return PcmBytesToDuration(dataBytes);
    }

    private double BuildPeakLevelLocked()
        => _phase is WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed
            ? _writer?.PeakLevel ?? 0
            : 0;

    private void AppendWaveformPeakLocked(ReadOnlySpan<byte> pcm)
    {
        var sampleCount = pcm.Length / sizeof(short);
        if (sampleCount == 0)
        {
            return;
        }

        var peak = 0;
        for (var index = 0; index < sampleCount; index++)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(
                pcm.Slice(index * sizeof(short), sizeof(short)));
            peak = Math.Max(peak, Math.Abs((int)sample));
        }

        _waveformPeaks.Enqueue(peak / 32768d);
        while (_waveformPeaks.Count > WaveformPeakCount)
        {
            _waveformPeaks.Dequeue();
        }
    }

    private void ResetSession(
        WindowsRecordingPhase phase,
        int segmentNumber,
        TimeSpan elapsed,
        string? message)
    {
        IRecordingWriter[] retainedWriters;
        lock (_sync)
        {
            retainedWriters = SnapshotSealFailedWritersLocked();
            _sealFailedWriters.Clear();
            _capture = null;
            _writer = null;
            _noteId = null;
            _recordingId = null;
            _segmentNumber = segmentNumber;
            _recordingSegment = 0;
            _pendingSegments.Clear();
            _waveformPeaks.Clear();
            _stopping = false;
            _suspendedForSleep = false;
            _preserveInterruptedStateOnEmptyStop = false;
            _phase = phase;
            _notice = null;
            _completedElapsed = elapsed;
            _restoredDataBytes = 0;
            _restoredNextSegment = 0;
            _recordingSegmentStartSample = 0;
            _automaticContinuationAttempted = false;
            _interruptionNoticePublished = false;
            _writerFailure = null;
            _pendingRollover = null;
            Interlocked.Increment(ref _captureGeneration);
            _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _lastError = message;
            _needsMicrophonePrivacySettings = false;
        }

        foreach (var retainedWriter in retainedWriters)
        {
            try
            {
                retainedWriter.Dispose();
            }
            catch
            {
            }
        }
    }

    private void PublishState()
    {
        WindowsRecordingState state;
        EventHandler<WindowsRecordingState>? handlers;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            state = BuildStateLocked();
            handlers = StateChanged;
            _notice = null;
        }

        if (Equals(_lastPublishedState, state))
        {
            return;
        }

        _lastPublishedState = state;
        if (handlers is null)
        {
            return;
        }

        if (state.Phase == WindowsRecordingPhase.Interrupted
            && state.Notice is not null
            && state.RecordingId is { } recordingId)
        {
            lock (_sync)
            {
                if (_recordingId == recordingId)
                {
                    _interruptionNoticePublished = true;
                }
            }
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
            _recordingId is null ? _completedElapsed : BuildCapturedElapsedLocked(),
            BuildPeakLevelLocked(),
            _lastError,
            _phase,
            _notice)
        {
            NeedsMicrophonePrivacySettings = _needsMicrophonePrivacySettings,
            RecordedSamples = _recordingId is null ? 0 : GetAcceptedSourceSamplesLocked(),
            WaveformPeaks = _phase is WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed
                ? _waveformPeaks.ToArray()
                : Array.Empty<double>(),
        };

    private static int CountExistingRecordingSessions(LocalNoteDocument note)
        => note.Materials
            .Where(material => material.Kind is LocalNoteMaterialKind.Recording
                or LocalNoteMaterialKind.RecordingSegment)
            .Select(material => material.RecordingId ?? material.MaterialId)
            .Distinct()
            .Count();

    private static int ResolvePersistedRecordingNumber(LocalNoteMaterial material)
    {
        if (material.Kind is not (
                LocalNoteMaterialKind.Recording
                or LocalNoteMaterialKind.RecordingSegment))
        {
            return 0;
        }

        var name = Path.GetFileNameWithoutExtension(material.DisplayName);
        var markerIndex = name.IndexOf("-s", StringComparison.OrdinalIgnoreCase);
        while (markerIndex >= 0)
        {
            var digitStart = markerIndex + 2;
            var digitEnd = digitStart;
            while (digitEnd < name.Length && char.IsAsciiDigit(name[digitEnd]))
            {
                digitEnd++;
            }

            if (digitEnd > digitStart
                && digitEnd < name.Length
                && name[digitEnd] == '-'
                && int.TryParse(
                    name.AsSpan(digitStart, digitEnd - digitStart),
                    out var segmentNumber)
                && segmentNumber > 0)
            {
                return segmentNumber;
            }

            markerIndex = name.IndexOf(
                "-s",
                markerIndex + 2,
                StringComparison.OrdinalIgnoreCase);
        }

        var recoveredName = name.TrimStart();
        if (recoveredName.StartsWith("录音", StringComparison.Ordinal))
        {
            var index = 2;
            while (index < recoveredName.Length
                && (char.IsWhiteSpace(recoveredName[index])
                    || recoveredName[index] is '-' or '－'))
            {
                index++;
            }

            var digitStart = index;
            while (index < recoveredName.Length && char.IsAsciiDigit(recoveredName[index]))
            {
                index++;
            }

            if (index > digitStart
                && index < recoveredName.Length
                && recoveredName[index] is '-' or '－'
                && int.TryParse(
                    recoveredName.AsSpan(digitStart, index - digitStart),
                    out var recordingNumber)
                && recordingNumber > 0)
            {
                return recordingNumber;
            }
        }

        return 0;
    }

    private int ResolveNextRecordingNumber(LocalNoteDocument note)
    {
        var highestPersistedNumber = note.Materials
            .Select(ResolvePersistedRecordingNumber)
            .DefaultIfEmpty(0)
            .Max();
        var highest = Math.Max(
            Math.Max(
                CountExistingRecordingSessions(note),
                highestPersistedNumber),
            note.EffectiveInterruptedRecordings
                .Select(recording => recording.RecordingNumber)
                .DefaultIfEmpty(0)
                .Max());
        highest = Math.Max(highest, FindHighestRecordingNumber(note.NoteId));
        return Math.Max(highest, 0) + 1;
    }

    private int FindHighestRecordingNumber(Guid noteId)
    {
        try
        {
            if (!Directory.Exists(_recordingsRoot))
            {
                return 0;
            }

            var highest = 0;
            foreach (var manifestPath in Directory.EnumerateFiles(
                _recordingsRoot,
                "*" + RecordingRecoveryFiles.ManifestSuffix,
                SearchOption.TopDirectoryOnly))
            {
                if (!RecordingRecoveryFiles.TryReadManifest(
                        manifestPath,
                        out var manifest,
                        out _)
                    || manifest is null
                    || manifest.NoteId != noteId)
                {
                    continue;
                }

                highest = Math.Max(highest, manifest.RecordingNumber);
            }

            return highest;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            // Existing materials and durable markers still keep new
            // recording numbers from colliding if a stale manifest cannot be
            // read here.
            return 0;
        }
    }

    private long GetAcceptedSourceSamplesLocked()
    {
        var dataBytes = _restoredDataBytes
            + _pendingSegments.Sum(segment => segment.Wave.DataBytes)
            + _sealFailedWriters.Sum(writer => writer.DataBytes);
        if (_writer is not null)
        {
            dataBytes += _writer.DataBytes;
        }

        if (_pendingRollover is { } pending)
        {
            dataBytes += pending.Pcm.Length;
        }

        return dataBytes / (Channels * (BitsPerSample / 8));
    }

    private long GetCurrentRecordingSegmentSamplesLocked()
        => Math.Max(0, GetAcceptedSourceSamplesLocked() - _recordingSegmentStartSample);

    private long GetRecordingSegmentSampleLimit()
        => RecordingSegmentSampleLimit > 0
            ? RecordingSegmentSampleLimit
            : ThreeHourSegmentSampleLimit;

    private void AppendCaptureDataLocked(
        ref IRecordingWriter? writer,
        byte[] data)
    {
        var blockAlign = Channels * (BitsPerSample / 8);
        var alignedLength = data.Length - data.Length % blockAlign;
        if (alignedLength <= 0)
        {
            return;
        }

        var offset = 0;
        while (offset < alignedLength)
        {
            if (writer is null)
            {
                var startSourceSample = GetAcceptedSourceSamplesLocked();
                writer = CreateRecordingWriter(
                    _noteId!.Value,
                    _recordingId!.Value,
                    Math.Max(_segmentNumber, 1),
                    Math.Max(_recordingSegment, 1),
                    chunkIndex: 1,
                    startSourceSample);
                _writer = writer;
                _recordingSegmentStartSample = startSourceSample;
            }

            var segmentRemaining = GetRecordingSegmentSampleLimit()
                - GetCurrentRecordingSegmentSamplesLocked();
            if (segmentRemaining <= 0)
            {
                CompleteInternalSegmentLocked(ref writer);
                continue;
            }

            var remainingSamples = (alignedLength - offset) / blockAlign;
            var appendSamples = Math.Min(segmentRemaining, remainingSamples);
            var appendBytes = checked((int)(appendSamples * blockAlign));
            writer.Append(data.AsSpan(offset, appendBytes));
            AppendWaveformPeakLocked(data.AsSpan(offset, appendBytes));
            offset += appendBytes;

            if (writer.NeedsRollover)
            {
                AppendPhysicalRolloverLocked(ref writer);
            }

            if (GetCurrentRecordingSegmentSamplesLocked()
                >= GetRecordingSegmentSampleLimit())
            {
                CompleteInternalSegmentLocked(ref writer);
            }
        }
    }

    private void AppendPhysicalRolloverLocked(ref IRecordingWriter writer)
    {
        while (writer.NeedsRollover)
        {
            var overflow = writer.TakeOverflow().ToArray();
            var completedSegment = Math.Max(_recordingSegment, 1);
            var nextChunk = writer.ChunkIndex + 1;
            var nextStart = writer.StartSourceSample + writer.SourceSamples;
            var rollover = new PendingRollover(
                completedSegment,
                nextChunk,
                nextStart,
                overflow);
            _pendingRollover = rollover;
            var sealFailure = SealWriter(writer, completedSegment);
            _writerFailure = sealFailure;
            _writer = null;
            if (sealFailure is not null)
            {
                _waveformPeaks.Clear();
                throw sealFailure;
            }

            IRecordingWriter nextWriter;
            try
            {
                nextWriter = CreateRecordingWriter(
                    _noteId!.Value,
                    _recordingId!.Value,
                    Math.Max(_segmentNumber, 1),
                    completedSegment,
                    nextChunk,
                    nextStart);
            }
            catch (Exception ex)
            {
                _writerFailure = ex;
                _waveformPeaks.Clear();
                throw;
            }

            writer = nextWriter;
            _writer = writer;
            if (!ReferenceEquals(_pendingRollover, rollover))
            {
                continue;
            }

            if (overflow.Length > 0)
            {
                try
                {
                    writer.Append(overflow);
                }
                catch (Exception ex)
                {
                    // Preserve only the part that the successor has not
                    // accepted. The writer retains the accepted prefix and
                    // can be retried, while the pending queue retains the
                    // unconsumed suffix in its original source order.
                    writer.TakeOverflow();
                    var acceptedSourceSamples = writer.SourceSamples;
                    var acceptedBytes = checked(
                        (int)Math.Min(
                            acceptedSourceSamples
                                * (Channels * (BitsPerSample / 8)),
                            (long)overflow.Length));
                    var remaining = overflow[acceptedBytes..].ToArray();
                    var nextChunkIndex = acceptedSourceSamples > 0
                        ? writer.ChunkIndex + 1
                        : writer.ChunkIndex;
                    var nextStartSourceSample =
                        writer.StartSourceSample + acceptedSourceSamples;
                    RetainSealFailedWriterLocked(writer);
                    _writer = null;
                    _writerFailure = ex;
                    _pendingRollover = remaining.Length == 0
                        ? null
                        : new PendingRollover(
                            rollover.RecordingSegment,
                            nextChunkIndex,
                            nextStartSourceSample,
                            remaining);
                    _waveformPeaks.Clear();
                    throw;
                }
            }

            _pendingRollover = null;
        }
    }

    private void CompleteInternalSegmentLocked(ref IRecordingWriter? writer)
    {
        if (writer is null)
        {
            return;
        }

        var completedSegment = Math.Max(_recordingSegment, 1);
        var sealFailure = SealWriter(writer, completedSegment);
        _writerFailure = sealFailure;
        _writer = null;
        writer = null;
        if (sealFailure is not null)
        {
            _waveformPeaks.Clear();
            throw sealFailure;
        }

        _recordingSegment = checked(completedSegment + 1);
        _recordingSegmentStartSample = GetAcceptedSourceSamplesLocked();
        _waveformPeaks.Clear();
    }

    private IAudioCaptureBackend? DetachCaptureForFailureLocked(
        Exception failure,
        string notice,
        out IRecordingWriter? writer)
    {
        writer = _writer;
        if (writer is not null)
        {
            RetainSealFailedWriterLocked(writer);
        }

        var capture = _capture;
        _capture = null;
        _writer = null;
        _suspendedForSleep = false;
        _phase = WindowsRecordingPhase.Interrupted;
        _notice = notice;
        _lastError = failure.Message;
        _writerFailure = failure;
        _statusTimer.Change(Timeout.Infinite, Timeout.Infinite);
        Interlocked.Increment(ref _captureGeneration);
        return capture;
    }

    private void QueueCaptureFailure(
        IAudioCaptureBackend capture,
        long generation,
        Exception failure,
        bool recoverable,
        bool retryPendingRollover = true)
    {
        _ = Task.Run(() => HandleCaptureFailure(
            capture,
            generation,
            failure,
            recoverable,
            retryPendingRollover));
    }

    private void HandleCaptureFailure(
        IAudioCaptureBackend capture,
        long generation,
        Exception failure,
        bool recoverable,
        bool retryPendingRollover)
    {
        IRecordingWriter? writer;
        IAudioCaptureBackend? detachedCapture;
        Guid? recordingId;
        bool tryAutomaticContinuation;
        var notificationAvailable = recoverable && CanShowRecordingNotification();
        lock (_transitionSync)
        {
            lock (_sync)
            {
                if (_disposed
                    || _stopping
                    || generation != Interlocked.Read(ref _captureGeneration)
                    || !ReferenceEquals(_capture, capture))
                {
                    return;
                }

                recordingId = _recordingId;
                tryAutomaticContinuation = notificationAvailable
                    && !_automaticContinuationAttempted;
                if (tryAutomaticContinuation)
                {
                    _automaticContinuationAttempted = true;
                }

                detachedCapture = DetachCaptureForFailureLocked(
                    failure,
                    tryAutomaticContinuation
                        ? "录音输入已中断；正在保留已采集音频。"
                        : "录音输入已中断；已保留已采集音频，可手动继续。",
                    out writer);
            }

            StopAndDisposeCapture(detachedCapture ?? capture);
            var sealFailure = writer is null
                ? null
                : SealWriter(writer, Math.Max(_recordingSegment, 1));
            bool hasRetainedWriter;
            bool hasPendingRollover;
            lock (_sync)
            {
                hasRetainedWriter = _sealFailedWriters.Count > 0;
                hasPendingRollover = _pendingRollover is not null;
            }

            if (retryPendingRollover
                && sealFailure is null
                && !hasRetainedWriter
                && hasPendingRollover)
            {
                sealFailure = SealPendingRolloverForStop();
            }

            lock (_sync)
            {
                // The capture exception remains visible through _lastError,
                // while _writerFailure only represents data that still needs
                // sealing. A successful seal must clear the stale writer
                // failure before a direct Stop() retries the interrupted
                // session.
                _writerFailure = sealFailure;
                if (sealFailure is not null)
                {
                    _lastError = sealFailure.Message;
                }
            }
        }

        PublishState();
        if (tryAutomaticContinuation && recordingId is { } expectedRecordingId)
        {
            TryContinueCore(
                expectedRecordingId,
                "已自动续接：录音输入短暂中断，新内容追加到同一录音。");
        }
    }

    private static void StopAndDisposeCapture(IAudioCaptureBackend capture)
    {
        try
        {
            capture.Stop();
        }
        catch
        {
        }

        try
        {
            capture.Dispose();
        }
        catch
        {
        }
    }

    private IAudioCaptureBackend CreateCapture(IRecordingWriter? initialWriter)
    {
        var capture = _captureFactory.Create(SampleRate, Channels, BitsPerSample);
        var generation = Interlocked.Increment(ref _captureGeneration);
        IRecordingWriter? writer = initialWriter;
        try
        {
            capture.DataAvailable += data =>
            {
                Exception? writerFailure = null;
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
                        AppendCaptureDataLocked(ref writer, data);
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    catch (OpusPageWriteException)
                    {
                        // OpusOggWriter has retained this callback in its
                        // durable tail and rolled the failed page back. Keep
                        // capture active so a later callback, pause, or stop
                        // can retry without dropping subsequently received PCM.
                    }
                    catch (Exception ex)
                    {
                        writerFailure = ex;
                    }
                }

                if (writerFailure is not null)
                {
                    QueueCaptureFailure(
                        capture,
                        generation,
                        writerFailure,
                        recoverable: false,
                        retryPendingRollover: false);
                    return;
                }

                PublishState();
            };
            if (capture is IAudioCaptureFailureSource failureSource)
            {
                failureSource.CaptureFailed += (failure, recoverable) =>
                    QueueCaptureFailure(capture, generation, failure, recoverable);
            }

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

    private sealed record RecoveryManifestEntry(
        string Path,
        RecordingManifest? Manifest);

    private readonly record struct PendingRecordingSegment(
        int SegmentNumber,
        int ChunkIndex,
        string Path,
        WavePcmResult Wave,
        string MediaType);

    private sealed record PendingRollover(
        int RecordingSegment,
        int ChunkIndex,
        long StartSourceSample,
        byte[] Pcm);

}

internal sealed class WinMmAudioCaptureFactory : IAudioCaptureBackendFactory, IAudioCapturePreflight
{
    public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample) =>
        new WaveInAudioCapture(sampleRate, channels, bitsPerSample);

    public WindowsMicrophonePreflightResult CheckMicrophoneAvailability(
        int sampleRate,
        short channels,
        short bitsPerSample)
        => WaveInAudioCapture.CheckMicrophoneAvailability(sampleRate, channels, bitsPerSample);
}

internal sealed class WaveInAudioCapture : IAudioCaptureBackend, IAudioCaptureFailureSource
{
    private const int WaveMapper = -1;
    private const int WaveFormatPcm = 1;
    private const int CallbackFunction = 0x00030000;
    private const int MmSysErrNoError = 0;
    private const int WhdrDone = 0x00000001;
    private const int BufferCount = 4;
    private const int BufferDurationMilliseconds = 100;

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
    private bool _failureReported;

    public WaveInAudioCapture(int sampleRate, short channels, short bitsPerSample)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _bitsPerSample = bitsPerSample;
        _callback = OnWaveIn;
    }

    public event Action<byte[]>? DataAvailable;

    public event Action<Exception, bool>? CaptureFailed;

    internal static WindowsMicrophonePreflightResult CheckMicrophoneAvailability(
        int sampleRate,
        short channels,
        short bitsPerSample)
    {
        if (waveInGetNumDevs() == 0)
        {
            return WindowsMicrophonePreflightResult.Failure(
                WindowsMicrophonePreflightResult.DefaultFailureMessage);
        }

        var format = CreateFormat(sampleRate, channels, bitsPerSample);
        var handle = IntPtr.Zero;
        try
        {
            var openResult = waveInOpen(
                out handle,
                WaveMapper,
                ref format,
                IntPtr.Zero,
                IntPtr.Zero,
                0);
            if (openResult != MmSysErrNoError || handle == IntPtr.Zero)
            {
                return WindowsMicrophonePreflightResult.Failure(
                    WindowsMicrophonePreflightResult.DefaultFailureMessage);
            }

            return WindowsMicrophonePreflightResult.Ready;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                waveInClose(handle);
            }
        }
    }

    public void Start()
    {
        if (waveInGetNumDevs() == 0)
        {
            throw new InvalidOperationException("未检测到录音输入设备。请连接麦克风并检查 Windows 隐私权限。");
        }

        var format = CreateFormat(_sampleRate, _channels, _bitsPerSample);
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
            var bytesPerBuffer = _sampleRate
                * _channels
                * _bitsPerSample
                / 8
                * BufferDurationMilliseconds
                / 1_000;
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
                        ReportFailureLocked(
                            new InvalidOperationException(
                                $"重新投递录音缓冲区失败（WinMM {addResult}）。"),
                            recoverable: true);
                    }
                }
            }
            catch (Exception ex)
            {
                ReportFailureLocked(ex, recoverable: false);
            }
        }
    }

    private void ReportFailureLocked(Exception failure, bool recoverable)
    {
        _callbackError ??= failure;
        if (_failureReported)
        {
            return;
        }

        _failureReported = true;
        CaptureFailed?.Invoke(failure, recoverable);
    }

    private sealed record BufferState(IntPtr DataPointer, IntPtr HeaderPointer, int Length);

    private static WaveFormatEx CreateFormat(
        int sampleRate,
        short channels,
        short bitsPerSample)
        => new()
        {
            wFormatTag = WaveFormatPcm,
            nChannels = channels,
            nSamplesPerSec = sampleRate,
            nAvgBytesPerSec = sampleRate * channels * bitsPerSample / 8,
            nBlockAlign = (short)(channels * bitsPerSample / 8),
            wBitsPerSample = bitsPerSample,
            cbSize = 0,
        };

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
