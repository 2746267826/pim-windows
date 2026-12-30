using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Pim.Client.App.Services;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Windows.UI.ViewManagement;
using WpfBrush = System.Windows.Media.Brush;
using Point = System.Windows.Point;

namespace Pim.Client.App;

public partial class NativeNotesWindow : Window
{
    private const double RecordingControlWideEditorWidth = 760;
    private const string DefaultServerSearchScopeText =
        "检索服务器上的六类内容：标题、正文（Markdown 文本、图片识别文字与手写识别文字）、转写、总结、概览、标签。"
        + "默认全选。";

    private static readonly ConditionalWeakTable<LocalNoteStore, PendingNoteCreation> NoteCreations = new();

    private readonly LocalNoteStore _store;
    private readonly PendingNoteCreation _noteCreation;
    private readonly WindowsRecordingService _recording;
    private readonly CloudNoteMaterialService _cloud;
    private readonly ApiClient _api;
    private readonly AuthService? _auth;
    private Button? _storageManagementButton;
    private readonly ObservableCollection<NativeNoteListRow> _notes = [];
    private readonly ObservableCollection<ServerSearchResultRow> _serverSearchRows = [];
    private InputPane? _touchKeyboardInputPane;
    private readonly TouchKeyboardOcclusionState _touchKeyboardOcclusion = new();
    private bool _focusedEditorRevealQueued;
    private readonly Dictionary<string, Guid> _localSearchNoteIds = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, SearchMaterialSnapshot> _searchMaterialSnapshots = [];
    private readonly Dictionary<Guid, Guid> _searchMaterialAnchors = [];
    private readonly NoteSearchState _noteSearch = new();
    private readonly NoteSearchFailureLog _searchFailures;
    private MediaPlayer _transcriptPlayer = new();
    private readonly DispatcherTimer _transcriptPlaybackTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(200),
    };
    private readonly DispatcherTimer _recordingControlCollapseTimer = new()
    {
        Interval = TimeSpan.FromSeconds(5),
    };
    private readonly Dictionary<NativeNoteStatusCacheKey, NoteProcessingStatusDto> _noteStatusCache = [];
    private readonly Dictionary<Guid, UploadOperation> _uploadOperations = [];
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly HandwritingMaterialSelectionState _materialSelection = new();
    private readonly MaterialSelectionBinding _materialBinding;
    private readonly NativeNoteOperationCoordinator _operations = new();
    private readonly NativeNoteLibraryLoadState _library = new();
    private readonly NativeNoteLibraryViewState _libraryView = new();
    private readonly NativeNoteWindowState _windowState = new();
    private readonly NativeNoteLayoutState _layout = new(1444);
    private readonly CloudNotesUiState _cloudUi = new();
    private readonly Dictionary<string, string> _flowTexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> _flowEditors = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, InlineHandwritingInkSession>
        _inlineHandwritingSessions = [];
    private readonly Dictionary<(Guid NoteId, Guid MaterialId), int>
        _pendingMarkerRetryOffsets = [];
    private InsertedMarkerBlock? _trackedMarkerInsertion;
    private readonly Func<string, string, MessageBoxImage, bool> _confirm;
    private LocalNoteDocument? _current;
    private NativeNoteFlowDocument? _flow;
    private Guid? _inlineHandwritingSessionNoteId;
    private Guid? _selectedInlineHandwritingMaterialId;
    private bool _loading;
    private bool _renderingFlow;
    private bool _closing;
    private bool _allowClose;
    private bool _closed;
    private bool _finishing;
    private bool _recoveryAttempted;
    private Task? _initialLibraryLoad;
    private bool _creatingNote;
    private long _noteChoiceGeneration;
    private CancellationTokenSource? _notesRefreshCancellation;
    private bool _savingEditorContents;
    private bool _recordingControlCollapsed;
    private Guid? _recordingControlNoteId;
    private string? _recordingControlNoteTitle;
    private HashSet<Guid> _recordingBaselineMaterialIds = [];
    private PendingRecordingCommit? _pendingRecordingCommit;
    private Func<Task>? _noticeRetry;
    private Func<Task>? _editorStateRetry;
    private CancellationTokenSource? _noteStatusCts;
    private long _notesLoadGeneration;
    private bool _notesBusy;
    private bool _hasLoadedNotes;
    private string? _notesReadError;
    private string? _notesErrorDetails;
    private readonly List<NotesReadFailureRecord> _notesReadFailureHistory = [];
    private int _notesReadFailureAttempt;
    private IReadOnlyList<LocalNoteReadFailure> _notesReadFailures = [];
    private string _lastNotesQuery = string.Empty;
    private int _notesStatusFailureCount;
    private Guid? _activeRecordingNoteId;
    private TimeSpan _activeRecordingElapsed;
    private bool _activeRecordingPaused;
    private Guid? _expandedNoteStatusId;
    private SearchOpenTarget? _pendingSearchTarget;
    private SearchOpenTarget? _appliedSearchTarget;
    private string? _appliedSearchBlockId;
    private int _appliedSearchLineCount;
    private bool _appliedSearchTargetStale;
    private string? _appliedSearchLocatedNotice;
    private int _settledSearchRequests;
    private int _discardedSearchResponses;
    private long _transcriptLoadGeneration;
    private string? _transcriptLoadedFor;
    private string? _transcriptLoadError;
    private SearchOpenTarget? _transcriptTargetForLoad;
    private string? _contentPageKey;
    private string? _localRecordingPlaybackLoadedFor;
    private IReadOnlyList<(int Index, string Text)> _transcriptSegments = [];
    private string? _transcriptPlaybackPath;
    private Guid? _transcriptPlaybackRecordingId;
    private TranscriptPlaybackSource? _transcriptPlaybackSource;
    private long _transcriptPlaybackTotalSamples;
    private long _pendingTranscriptPlaybackSample;
    private long _pendingTranscriptPlaybackGlobalSample;
    private long _transcriptPlaybackPositionSamples;
    private long _transcriptPlaybackGeneration;
    private long _transcriptPlaybackOperationGeneration;
    private long _transcriptPlaybackPlayerSession;
    private int _transcriptPlaybackChunkIndex;
    private CancellationTokenSource? _transcriptPlaybackCancellation;
    private readonly HashSet<CancellationTokenSource> _transcriptRetryCancellations = [];
    private readonly SemaphoreSlim _transcriptRetryGate = new(1, 1);
    private bool _transcriptPlaybackOpening;
    private bool _transcriptPlaybackSeeking;
    private bool _transcriptPlaybackResumeAfterOpen;
    private readonly Dictionary<(long Generation, int ChunkIndex), RecordingPlaybackWaveFile> _transcriptPlaybackPrepared = [];
    private readonly Dictionary<(long Generation, int ChunkIndex), Task<RecordingPlaybackWaveFile>> _transcriptPlaybackPreparing = [];
    private readonly Dictionary<(long Generation, int ChunkIndex), CancellationTokenSource> _transcriptPlaybackChunkCancellations = [];
    private readonly HashSet<string> _transcriptPlaybackWavePaths = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _transcriptPlaybackMaterialLeases = [];
    private readonly Dictionary<string, IDisposable> _transcriptPlaybackCacheLeases =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Border> _transcriptPlaybackWaveformBars = [];
    private readonly Dictionary<int, IReadOnlyList<double>> _transcriptPlaybackWaveformPeaks = [];
    private EventHandler? _transcriptPlayerMediaOpenedHandler;
    private EventHandler? _transcriptPlayerMediaEndedHandler;
    private EventHandler<ExceptionEventArgs>? _transcriptPlayerMediaFailedHandler;
    private readonly Dictionary<(Guid TaskId, int SegmentIndex), RetryNoteAsrRequest> _pendingTranscriptRetries = [];
    private readonly HashSet<(Guid TaskId, int SegmentIndex)> _transcriptRetryInFlight = [];
    private bool _transcriptLinksDisabledForRecording;
    private Guid? _materialSearchSnippetMaterialId;
    private string? _materialSearchSnippetText;
    private TextBlock? _materialSearchSnippetElement;
    private bool _searchReturnPending;
    private SearchReturnView? _searchReturnView;
    private bool _loadingCloudResult;
    private Task _conflictChoiceTask = Task.CompletedTask;
    private int _payloadReceiptFreezeDepth;
    private bool _materialImportInFlight;
    private int _inlineHandwritingOpenInFlight;
    private NoteDerivedArtifactDto? _selectedArtifact;
    private NoteDerivedVersionDto? _selectedDerivedVersion;
    private NoteDerivedVersionSummaryDto? _selectedDerivedVersionSummary;
    private IReadOnlyList<NoteMaterialUploadDto> _cloudVersions = [];
    private LoadedCloudArtifactFence? _loadedTaskSourceFence;
    private long _taskSourceSelectionGeneration;
    private long _processingStatusGeneration;
    private NoteProcessingStatusTarget? _processingStatusTarget;
    private string? _activeFlowBlockId;
    private int _activeFlowCaret;

    private sealed class PendingNoteCreation
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Guid? NoteId { get; set; }
    }

    private sealed record PendingRecordingCommit(
        Guid NoteId,
        Guid RecordingId,
        int RecordingNumber,
        TimeSpan Duration,
        Guid[] NewMaterialIds,
        bool BoundToAnotherNote,
        bool AutomaticUploadQueued,
        string? AutomaticUploadError);

    private sealed record TranscriptPlaybackTarget(
        Guid TaskId,
        Guid SourceNoteId,
        Guid SourceVersionId,
        Guid RecordingId,
        int SourceFileIndex,
        string SourcePath,
        string SourceSha256,
        long SourceOffsetSamples,
        long RecordingOffsetSamples,
        IReadOnlyList<NoteAsrSegmentDto> Segments,
        IReadOnlyList<LocalNoteMaterialFile> Materials,
        LocalNoteServerSource ServerSource);

    private sealed record TranscriptPlaybackChunk(
        int SourceFileIndex,
        string Path,
        string Sha256,
        long LengthBytes,
        long Samples,
        string MediaType,
        LocalNoteMaterialFile? LocalFile,
        int RecordingSegment,
        int RecordingChunkIndex,
        long BaseSample);

    private sealed record TranscriptPlaybackSource(
        Guid SourceNoteId,
        Guid SourceVersionId,
        Guid RecordingId,
        IReadOnlyList<TranscriptPlaybackChunk> Chunks,
        long TotalSamples);

    private sealed record NotesReadFailureRecord(int Attempt, string Details);

    private sealed record InlineHandwritingInkSession(
        Guid NoteId,
        LocalInkEditor Editor,
        List<InlineHandwritingGeometry> Resizes);

    private sealed record InlineHandwritingGeometry(
        NativeNoteBlockSize Canvas,
        NativeNoteBlockSize Marker);

    private sealed record InlineHandwritingDraftPlacement(
        string? InsertBeforeBlockId,
        string? InsertAfterBlockId,
        string? SuffixBlockId);

    private sealed record InsertedMarkerBlock(
        IReadOnlyList<InsertedMarkerAnchor> Anchors,
        IReadOnlyList<TrackedInsertionText> TrackedTexts,
        IReadOnlyList<Guid> MaterialIds);

    private sealed record InsertedMarkerAnchor(string BlockId, string Marker);

    private sealed class TrackedInsertionText
    {
        private readonly List<int> _offsets;
        private readonly List<char> _characters;
        private readonly List<DetachedCharacter> _detached = [];
        private readonly List<long> _changeGenerations = [];
        private long _nextGeneration;

        public TrackedInsertionText(string blockId, int start, string text)
        {
            BlockId = blockId;
            _offsets = Enumerable.Range(start, text.Length).ToList();
            _characters = text.ToList();
        }

        public string BlockId { get; }
        public IReadOnlyList<int> Offsets => _offsets;
        public IReadOnlyList<char> Characters => _characters;

        public void ApplyChanges(
            IReadOnlyList<TextChange> changes,
            string currentText,
            UndoAction undoAction)
        {
            if (changes.Count == 0)
            {
                return;
            }

            var restoreDetached = undoAction == UndoAction.Undo;
            long generation;
            if (restoreDetached)
            {
                generation = _changeGenerations.Count > 0 ? _changeGenerations[^1] : -1;
                if (_changeGenerations.Count > 0)
                {
                    _changeGenerations.RemoveAt(_changeGenerations.Count - 1);
                }
            }
            else if (undoAction == UndoAction.Merge && _changeGenerations.Count > 0)
            {
                generation = _changeGenerations[^1];
            }
            else
            {
                generation = ++_nextGeneration;
                _changeGenerations.Add(generation);
            }

            foreach (var change in changes.OrderByDescending(change => change.Offset))
            {
                var changeStart = change.Offset;
                var removedEnd = changeStart + change.RemovedLength;
                var delta = change.AddedLength - change.RemovedLength;

                for (var index = _offsets.Count - 1; index >= 0; index--)
                {
                    var offset = _offsets[index];
                    if (offset < changeStart)
                    {
                        continue;
                    }

                    if (offset >= removedEnd)
                    {
                        _offsets[index] = offset + delta;
                        continue;
                    }

                    _detached.Add(new DetachedCharacter(
                        changeStart,
                        offset - changeStart,
                        _characters[index],
                        generation));
                    _offsets.RemoveAt(index);
                    _characters.RemoveAt(index);
                }

                // An undo restores previously deleted text verbatim. Re-attach
                // tracked characters only when the undo is reversing the same
                // change that detached them. Detached offsets stay at the
                // change that removed them: undo is LIFO, so by the time that
                // change is reversed, later edits are already undone and the
                // restored text lands at the recorded offset. Migrating them
                // on an intermediate undo insertion would push an older
                // pending suffix past text restored by a later undo unit and
                // make the actual suffix undo miss its anchor.
                if (restoreDetached && change.AddedLength > 0)
                {
                    var insertedEnd = changeStart + change.AddedLength;
                    for (var position = changeStart; position < insertedEnd; position++)
                    {
                        if (position >= currentText.Length)
                        {
                            break;
                        }

                        var sequence = position - changeStart;
                        var detachedIndex = _detached.FindIndex(item =>
                            item.Generation == generation
                            && item.Offset == changeStart
                            && item.Sequence == sequence
                            && item.Character == currentText[position]);
                        if (detachedIndex < 0)
                        {
                            continue;
                        }

                        _detached.RemoveAt(detachedIndex);
                        _offsets.Add(position);
                        _characters.Add(currentText[position]);
                    }
                }
            }
        }

        private sealed record DetachedCharacter(
            int Offset,
            int Sequence,
            char Character,
            long Generation);
    }

    private sealed record NativeNoteStatusJob(
        NativeNoteListRow Row,
        NativeNoteListStatusRequest? Request);

    private readonly record struct NativeNoteStatusCacheKey(
        Guid LocalNoteId,
        Guid LocalVersionId,
        NoteProcessingStatusTarget Target,
        CloudNoteAccountScope Account,
        long AccountGeneration);

    private sealed record NativeNoteStatusResult(
        NativeNoteListStatusRequest Request,
        NoteProcessingStatusDto? Status,
        Exception? Exception);

    private sealed class UploadOperation : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsFinalizing { get; set; }

        public CancellationToken Token => _cts.Token;

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            _cts.Dispose();
        }
    }

    internal sealed record InterruptedRecordingOption(
        LocalNoteInterruptedRecording Marker,
        string DisplayLabel)
    {
        public Guid RecordingId => Marker.RecordingId;
        public int RecordingNumber => Marker.RecordingNumber;
    }

    public NativeNotesWindow() : this(null)
    {
    }

    internal NativeNotesWindow(Func<string, string, MessageBoxImage, bool>? confirm)
        : this(
            App.Services.GetRequiredService<LocalNoteStore>(),
            App.Services.GetRequiredService<WindowsRecordingService>(),
            App.Services.GetRequiredService<CloudNoteMaterialService>(),
            confirm)
    {
    }

    internal NativeNotesWindow(
        LocalNoteStore store,
        WindowsRecordingService recording,
        CloudNoteMaterialService cloud)
        : this(store, recording, cloud, null, new ApiClient())
    {
    }

    private NativeNotesWindow(
        LocalNoteStore store,
        WindowsRecordingService recording,
        CloudNoteMaterialService cloud,
        Func<string, string, MessageBoxImage, bool>? confirm,
        ApiClient? api = null)
    {
        _auth = App.Services?.GetService<AuthService>();
        InitializeComponent();
        _confirm = confirm ?? ((text, title, image) =>
            MessageBox.Show(this, text, title, MessageBoxButton.YesNo, image) == MessageBoxResult.Yes);
        DataContext = _windowState;
        _materialBinding = new MaterialSelectionBinding(MaterialsList, _materialSelection);
        _materialBinding.SelectionChanged += (_, _) => UpdateDeleteHandwritingButtonState();
        _store = store;
        _noteCreation = NoteCreations.GetValue(_store, static _ => new PendingNoteCreation());
        _recording = recording;
        _cloud = cloud;
        _api = api ?? App.Services.GetRequiredService<ApiClient>();
        _searchFailures = new NoteSearchFailureLog(
            Path.Combine(_store.Root, "search-failures.jsonl"));
        _transcriptPlaybackTimer.Tick += OnTranscriptPlaybackTimerTick;
        AddRecordingWaveformBars(RecordingControlWaveformBars, width: 4);
        AddRecordingWaveformBars(RecordingControlCompactWaveformBars, width: 2);
        _recordingControlCollapseTimer.Tick += OnRecordingControlCollapseTimerTick;
        NotesList.ItemsSource = _notes;
        ServerSearchResultsList.ItemsSource = _serverSearchRows;
        InitializeOrganizationControls();
        _saveTimer.Tick += OnSaveTimer;
        _recording.StateChanged += OnRecordingStateChanged;
        _api.ExternalScopeChanged += OnExternalScopeChanged;
        _cloud.UploadStateChanged += OnCloudUploadStateChanged;
        if (_auth is not null)
        {
            _auth.SessionChanged += OnAuthSessionChanged;
        }
        Keyboard.AddGotKeyboardFocusHandler(this, OnKeyboardFocusChanged);
        DocumentFlowPanel.SizeChanged += (_, _) => ApplyInlineHandwritingPreviewSizes();
        DocumentFlowPanel.AddHandler(
            Mouse.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnDocumentFlowPreviewMouseLeftButtonDown),
            handledEventsToo: true);
        UpdateRoleRestrictedVisibility();
        ApplyResponsiveLayout();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachTouchKeyboardEvents();
        ApplyResponsiveLayout();
        await EnsureInitialLibraryLoadAsync();
        await InitializeOrganizationAsync();
        try { await _cloud.ResumePausedUploadsAsync(); }
        catch (Exception error)
        {
            if (!_closed) CloudStatusText.Text = $"原上传任务尚未恢复：{CloudNoteErrorMessage.Describe(error.GetBaseException())}";
        }
        await RefreshAutomaticUploadAuthorizationUiAsync();
    }

    private Task EnsureInitialLibraryLoadAsync()
        => _initialLibraryLoad ??= InitializeLibraryAsync();

    private async Task InitializeLibraryAsync()
    {
        var initialRequest = _library.BeginRefresh(SearchBox.Text);
        ApplyNotesPresentation();
        if (_current is null)
        {
            ShowEditorLoading("正在准备笔记库…", string.Empty);
        }

        try
        {
            if (!await RefreshNotesAsync(
                    SearchBox.Text,
                    requestGeneration: initialRequest))
            {
                if (!_library.IsCurrent(initialRequest))
                {
                    return;
                }

                ShowEmptyEditor();
                ShowEditorError(
                    "本机笔记库暂时打不开",
                    "原有笔记没有被改动。检查磁盘权限后可以重试。",
                    InitializeLibraryAsync,
                    _library.Error);
                return;
            }

            await RefreshCloudVersionsAsync(showErrors: false);
            if (_closed || _closing)
            {
                return;
            }

            if (_noteChoiceGeneration == 0)
            {
                if (_notes.Count > 0)
                {
                    NotesList.SelectedIndex = 0;
                }
                else
                {
                    ShowEmptyEditor();
                }
            }

            if (_recording.IsRecording)
            {
                RecordButton.Content = "■ 停止本次录音";
                OnRecordingStateChanged(null, _recording.CurrentState);
                if (_recording.CurrentState is
                    { NoteId: { } noteId, RecordingId: { } recordingId })
                {
                    await EnsureRecordingLeaseAsync(noteId, recordingId, showFailure: false);
                }
            }
        }
        catch (Exception ex)
        {
            if (!_library.IsCurrent(initialRequest))
            {
                return;
            }

            if (RecordNotesReadFailure(initialRequest, ex))
            {
                ApplyNotesPresentation();
            }

            ShowEmptyEditor();
            ShowEditorError(
                "本机笔记库暂时打不开",
                "原有笔记没有被改动。检查磁盘权限后可以重试。",
                InitializeLibraryAsync,
                NativeNoteFailure.Describe("读取本机笔记库", ex));
        }
    }

    private async void OnNewNote(object sender, RoutedEventArgs e)
        => await CreateNewNoteAsync();

    internal async Task CreateNewNoteAsync()
    {
        if (_closed || _closing || _creatingNote)
        {
            return;
        }

        if (_finishing)
        {
            ShowNotice("正在结束并保存当前笔记，新建未开始。");
            return;
        }

        if (HasOpenInlineHandwritingEditor())
        {
            ShowNotice("正文内还有未保存的手写；请先保存或取消，再新建笔记。");
            return;
        }

        _creatingNote = true;
        var choice = ++_noteChoiceGeneration;
        try
        {
            await EnsureInitialLibraryLoadAsync();
            await _noteCreation.Gate.WaitAsync();
            try
            {
                await TryRunNoteOperationAsync(
                    async () =>
                    {
                        if (_closed || _closing
                            || (_cloudUi.IsDraftDirty && !ConfirmDiscardCloudDraft("新建笔记"))
                            || !await SavePendingCoreAsync(CreateNewNoteAsync)
                            || _closed || _closing)
                        {
                            return;
                        }

                        var noteId = _noteCreation.NoteId ?? (await _store.CreateAsync()).NoteId;
                        _noteCreation.NoteId = noteId;
                        if (!await OpenNoteFromEntryCoreAsync(noteId, choice, CreateNewNoteAsync)
                            && !_closed && !_closing && choice != _noteChoiceGeneration)
                        {
                            _noteCreation.NoteId = null;
                            await RefreshNotesAsync(SearchBox.Text);
                        }
                    },
                    "正在结束并保存当前笔记，新建未开始。");
            }
            finally
            {
                _noteCreation.Gate.Release();
            }
        }
        catch (Exception ex)
        {
            if (IsCurrentNoteChoice(choice))
            {
                ShowFailure("新建笔记失败", ex, CreateNewNoteAsync);
            }
        }
        finally
        {
            _creatingNote = false;
        }
    }

    private async void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _loading)
        {
            return;
        }

        await RefreshNotesAsync(SearchBox.Text);
    }

    private async void OnNotesSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || NotesSortBox.SelectedIndex < 0)
        {
            return;
        }

        await RefreshNotesAsync(SearchBox.Text);
    }

    private void OnToggleNoteStatusDetails(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: NativeNoteListRow row })
        {
            return;
        }

        e.Handled = true;
        var expand = !row.IsStatusExpanded;
        foreach (var item in _notes)
        {
            item.SetStatusExpanded(false);
        }

        row.SetStatusExpanded(expand);
        _expandedNoteStatusId = expand ? row.Note.NoteId : null;
    }

    private async void OnRetryNoteRead(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NativeNoteListRow row }
            && row.Note.NoteId != Guid.Empty)
        {
            await RetryNoteReadAsync(row.Note.NoteId);
            return;
        }

        await RefreshNotesAsync(SearchBox.Text);
    }

    internal async Task RetryNoteReadAsync(Guid noteId)
    {
        _noteStatusCache.Clear();
        // The refresh keeps the current note selected and restores the viewport,
        // so retrying an unreadable row must not switch the open note or scroll
        // the list to the retried row.
        await RefreshNotesAsync(SearchBox.Text);
    }

    private async void OnRetryNoteUpload(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: NativeNoteListRow row })
        {
            return;
        }

        var versionId = row.RetryUploadVersionId ?? row.Note.CurrentVersionId;
        await UploadNoteAsync(row.Note.NoteId, versionId);
    }

    private void OnCancelNoteUpload(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NativeNoteListRow row }
            && _uploadOperations.TryGetValue(row.Note.NoteId, out var operation))
        {
            operation.Cancel();
            CloudStatusText.Text = "正在取消上传；已上传分片仍保留，可在本篇重试。";
        }
    }

    private async Task UploadNoteAsync(Guid noteId, Guid versionId)
    {
        if (versionId == Guid.Empty)
        {
            return;
        }

        if (_uploadOperations.ContainsKey(noteId))
        {
            var active = FindNoteRow(noteId);
            if (active is not null)
            {
                NotesList.SelectedItem = active;
            }

            CloudStatusText.Text = "这篇笔记已有上传任务；可先取消当前任务再重试。";
            return;
        }

        if (_cloud.CurrentAccountScope is null)
        {
            CloudStatusText.Text = "登录状态已失效，请重新登录后重试。";
            return;
        }

        var operation = new UploadOperation();
        _uploadOperations[noteId] = operation;
        FindNoteRow(noteId)?.SetUploadActive(true);
        CloudStatusText.Text = "已记录本地上传状态；正在校验并上传当前内容…";
        try
        {
            var result = await _cloud.UploadVersionAsync(
                noteId,
                versionId,
                userConfirmedStorage: true,
                operation.Token);
            CloudStatusText.Text = result.Upload.HasConflict
                ? $"已上传，但服务器内容已被另一端更新。双方内容均保留，请选择要采用的一侧。"
                : $"内容已上传并同步。";
            if (_current?.NoteId == noteId)
            {
                await RefreshCloudVersionsAsync(showErrors: false);
                await RefreshProcessingStatusAsync(showErrors: false);
                await RefreshCloudResultsAsync(showErrors: false);
            }
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
            CloudStatusText.Text = "上传已取消；已上传分片仍保留，可以稍后重试。";
        }
        catch (Exception ex)
        {
            var message = CloudNoteErrorMessage.Describe(ex);
            CloudDiagnosticsText.Text = string.Empty;
            if (ex is NoteApiResponseException response)
            {
                Services.Logger.Warn($"Native note upload failed: note={noteId:D} version={versionId:D} "
                    + $"http={(int)response.StatusCode!.Value} code={response.Code} correlationId={response.CorrelationId}");
                if (response.CorrelationId is { Length: > 0 } id)
                {
                    CloudDiagnosticsText.Text = $"上传关联编号：{id}";
                }
            }

            UpdateRoleRestrictedVisibility();
            CloudStatusText.Text = $"云端上传未完成；本机内容未修改。{message}";
        }
        finally
        {
            try
            {
                operation.IsFinalizing = true;
                FindNoteRow(noteId)?.SetUploadActive(false);
                if (!_closed)
                {
                    _noteStatusCache.Clear();
                    await RefreshNotesAsync(SearchBox.Text);
                }
            }
            finally
            {
                _uploadOperations.Remove(noteId);
                operation.Settled.TrySetResult();
                operation.Dispose();
            }
        }
    }

    private void CancelAllUploads()
    {
        foreach (var operation in _uploadOperations.Values)
        {
            operation.Cancel();
        }
    }

    private void OnCloudUploadStateChanged(LocalNoteCloudBinding binding)
    {
        if (_closed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnCloudUploadStateChanged(binding)));
            return;
        }

        var account = _cloud.CurrentAccountScope;
        if (account is null
            || !string.Equals(binding.ServerUrl, account.ServerUrl, StringComparison.Ordinal)
            || !string.Equals(binding.AccountId, account.AccountId, StringComparison.Ordinal))
        {
            return;
        }

        RefreshOpenUploadHistory();
        var row = FindNoteRow(binding.NoteId);
        if (row is null)
        {
            return;
        }

        row.SetCloudBinding(binding);
        row.SetUploadActive(string.Equals(binding.Phase, "Uploading", StringComparison.OrdinalIgnoreCase)
            && _uploadOperations.ContainsKey(binding.NoteId));
        if (_current?.NoteId != binding.NoteId)
        {
            return;
        }

        if (string.Equals(binding.Phase, "Failed", StringComparison.OrdinalIgnoreCase))
        {
            CloudStatusText.Text = "上次上传失败；可在列表中的本篇重试。";
        }
        else if (string.Equals(binding.Phase, "Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            CloudStatusText.Text = "上次上传已取消；已上传分片仍保留，可在本篇重试。";
        }
        else if (string.Equals(binding.Phase, "PausedForExit", StringComparison.OrdinalIgnoreCase))
        {
            CloudStatusText.Text = "退出时已暂停；重开会核对服务端已确认分片，也可在原篇重试续传。";
        }
        else if (binding.Phase == "Queued" || binding.Phase == "RetryScheduled")
        {
            CloudStatusText.Text = "封口录音已加入后台自动上传队列。";
        }
        else if (binding.Phase == "WaitingForNetwork")
        {
            CloudStatusText.Text = "等待网络恢复，封口录音会自动继续上传。";
        }
        else if (binding.Phase == "RateLimited")
        {
            CloudStatusText.Text = "服务器要求稍后重试，封口录音已保留并会自动继续。";
        }
        else if (binding.Phase == "AuthenticationRequired")
        {
            CloudStatusText.Text = "登录状态已失效；重新登录后自动上传任务会继续。";
        }
        else if (binding.Phase is "PermissionRequired" or "QuotaExceeded"
                 or "ChecksumFailed" or "ValidationFailed")
        {
            CloudStatusText.Text = binding.Phase switch
            {
                "PermissionRequired" => "当前账号没有上传权限；本机原件已保留。",
                "QuotaExceeded" => "服务器容量或账号限额不足；本机原件已保留。",
                "ChecksumFailed" => "材料摘要校验失败；本机原件已保留。",
                _ => "材料未通过校验；本机原件已保留。",
            };
        }
    }

    private void OnExternalScopeChanged()
    {
        if (_closed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OnExternalScopeChanged));
            return;
        }

        CloseUploadHistory();
        CancelAllUploads();
        StopTranscriptPlayback(deleteWave: true);
        CancelTranscriptRetries();
        _pendingTranscriptRetries.Clear();
        _noteStatusCache.Clear();
        _expandedNoteStatusId = null;
        ResetOrganizationStateForScopeChange();
        if (_noteSearch.Invalidate())
        {
            ClearSearchView("账号、服务器或登录凭据已切换；旧搜索结果已清空，请重新搜索。");
        }
        _ = RefreshNotesAfterScopeChangeAsync();
    }

    private async void OnServerSearchClick(object sender, RoutedEventArgs e)
        => await StartServerSearchAsync();

    private async void OnServerSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await StartServerSearchAsync();
    }

    private async void OnServerSearchMoreClick(object sender, RoutedEventArgs e)
        => await LoadMoreServerSearchAsync();

    private async Task LoadMoreServerSearchAsync()
    {
        if (_noteSearch.Criteria is not { } criteria
            || _noteSearch.IsLoading
            || _noteSearch.RequiresRefresh
            || !_noteSearch.HasMore)
        {
            return;
        }
        if (!TryGetSearchScope(out _, out var scopeMessage))
        {
            InvalidateSearchForFieldScopeChange(scopeMessage);
            return;
        }

        if (_noteSearch.IsLocalCache)
        {
            var cacheRequest = _noteSearch.BeginLocalCacheLoadMore();
            await ExecuteLocalCacheSearchAsync(
                cacheRequest,
                criteria,
                _noteSearch.LocalCachePage + 1,
                stage: "cache-more");
            return;
        }

        var request = _noteSearch.BeginLoadMore();
        await ExecuteServerSearchAsync(
            request,
            criteria,
            _noteSearch.LastLoadedPage + 1,
            stage: "load-more");
    }

    private async void OnServerSearchRetryClick(object sender, RoutedEventArgs e)
        => await RetryServerSearchAsync();

    private async Task RetryServerSearchAsync()
    {
        if (_noteSearch.Criteria is not { } criteria || _noteSearch.IsLoading)
        {
            return;
        }
        if (!TryGetSearchScope(out _, out var scopeMessage))
        {
            InvalidateSearchForFieldScopeChange(scopeMessage);
            return;
        }

        var request = _noteSearch.Retry();
        await ExecuteServerSearchAsync(
            request,
            criteria,
            _noteSearch.RequiresRefresh || _noteSearch.IsLocalCache ? 1 : _noteSearch.LastLoadedPage + 1,
            stage: _noteSearch.RequiresRefresh ? "return-retry" : "retry");
    }

    private void OnServerSearchResultSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSearchSourceChoices();
        UpdateServerSearchActions();
    }

    private async void OnOpenServerSearchResultClick(object sender, RoutedEventArgs e)
        => await OpenSelectedServerSearchResultAsync();

    private async void OnServerSearchResultDoubleClick(object sender, MouseButtonEventArgs e)
        => await OpenSelectedServerSearchResultAsync();

    private async void OnReturnToSearch(object sender, RoutedEventArgs e)
        => await ReturnToSearchAsync();

    private IReadOnlyList<string> SelectedSearchNoteFields()
    {
        var fields = new List<string>(6);
        AddIfChecked(ServerSearchFieldTitle, NoteSearchFields.Title);
        AddIfChecked(ServerSearchFieldBody, NoteSearchFields.Body);
        AddIfChecked(ServerSearchFieldTranscript, NoteSearchFields.Transcript);
        AddIfChecked(ServerSearchFieldSummary, NoteSearchFields.Summary);
        AddIfChecked(ServerSearchFieldOverview, NoteSearchFields.Overview);
        AddIfChecked(ServerSearchFieldTags, NoteSearchFields.Tags);
        return fields;

        void AddIfChecked(CheckBox? control, string field)
        {
            if (control?.IsChecked == true)
            {
                fields.Add(field);
            }
        }
    }

    private bool TryGetSearchScope(
        out IReadOnlyList<string> noteFields,
        out string message)
    {
        noteFields = SelectedSearchNoteFields();
        if (noteFields.Count == 0)
        {
            message = "至少选择一类内容范围；当前空范围未发出请求，"
                + "也不会按未传参数回退为全部六类。";
            return false;
        }
        message = string.Empty;
        return true;
    }

    /// <summary>
    /// A field-scope change is an execution-condition change, not just a hint.
    /// It must invalidate the criteria and request generation so a later
    /// load-more, retry or in-flight response cannot use the previous scope.
    /// </summary>
    private void InvalidateSearchForFieldScopeChange(string message)
    {
        _noteSearch.Invalidate();
        ClearSearchView(message);
    }

    private void OnServerSearchFieldScopeChanged(object sender, RoutedEventArgs e)
    {
        if (ServerSearchStatusText is null)
        {
            return;
        }

        if (!TryGetSearchScope(out var noteFields, out var message))
        {
            InvalidateSearchForFieldScopeChange(message);
            return;
        }

        if (_noteSearch.Criteria is not { } criteria)
        {
            ServerSearchStatusText.Text = DefaultServerSearchScopeText;
        }
        else if (!criteria.NoteFields.SequenceEqual(noteFields, StringComparer.Ordinal))
        {
            InvalidateSearchForFieldScopeChange("内容范围已变化；重新搜索后按当前条件重判。");
        }
    }

    private async Task StartServerSearchAsync()
    {
        var query = ServerSearchBox.Text.Trim();
        if (query.Length == 0)
        {
            ServerSearchStatusText.Text = "请输入搜索关键词。";
            return;
        }
        if (query.Length > 200)
        {
            ServerSearchStatusText.Text = "搜索关键词最多 200 个字符。";
            return;
        }
        if (_cloud.CurrentAccountScope is not { } account || !_cloud.IsAvailable)
        {
            _noteSearch.Invalidate();
            ClearSearchView("全文搜索需要先登录服务器；本机笔记仍可离线使用。");
            return;
        }
        if (!TryGetSearchScope(out var noteFields, out var scopeMessage))
        {
            InvalidateSearchForFieldScopeChange(scopeMessage);
            return;
        }

        _searchReturnPending = false;
        _searchReturnView = null;
        _pendingSearchTarget = null;
        SearchReturnButton.Visibility = Visibility.Collapsed;
        var criteria = new NoteSearchCriteria(
            query,
            SelectedComboTag(ServerSearchMatchBox, "all"),
            SelectedComboTag(ServerSearchSortBox, "relevance"))
        {
            NoteFields = noteFields,
        };
        _localSearchNoteIds.Clear();
        var request = _noteSearch.Begin(criteria, account, _cloud.AccountGeneration);
        await CaptureSearchMaterialAnchorsAsync(request);
        if (!CanApplySearchRequest(request))
        {
            return;
        }
        await ExecuteServerSearchAsync(request, criteria, page: 1, stage: "search");
    }

    private async Task ExecuteServerSearchAsync(
        long request,
        NoteSearchCriteria criteria,
        int page,
        string stage)
    {
        var refreshing = _noteSearch.RequiresRefresh;
        var lastPage = refreshing ? Math.Max(1, _noteSearch.LoadedPageCount) : page;
        var results = refreshing ? new NoteSearchState() : _noteSearch;
        var cacheNoteIds = refreshing
            ? new Dictionary<string, Guid>(StringComparer.Ordinal)
            : _localSearchNoteIds;
        var resultsRequest = refreshing
            ? results.Begin(criteria, _noteSearch.Account, _noteSearch.AccountGeneration)
            : request;
        var returnView = refreshing ? _searchReturnView : null;
        RenderServerSearch();
        try
        {
            if (!CanApplySearchRequest(request))
            {
                return;
            }
            if (refreshing && !await SavePendingAsync())
            {
                throw new InvalidOperationException("本机笔记更改尚未保存，搜索结果仍保留。");
            }

            while (CanApplySearchRequest(request))
            {
                var result = await _cloud.SearchNotesAsync(
                    criteria.Query,
                    criteria.Match,
                    criteria.Sort,
                    page,
                    pageSize: 20,
                    noteFields: criteria.NoteFields);
                if (!CanApplySearchRequest(request))
                {
                    return;
                }

                results.Apply(resultsRequest, result);
                if (result.Failure is { } domainFailure)
                {
                    await RecordSearchFailureAsync(
                        stage,
                        "domain",
                        domainFailure.Message,
                        domainFailure.Code,
                        httpStatus: null,
                        domainFailure.CorrelationId,
                        domainFailure.Retryable,
                        criteria.Query,
                        _noteSearch.Items.Count);
                    break;
                }

                if (page == 1)
                {
                    cacheNoteIds.Clear();
                    await ApplyPendingSearchOverlayAsync(request, criteria, results, resultsRequest);
                    if (!CanApplySearchRequest(request))
                    {
                        return;
                    }
                }
                await CaptureSearchMaterialSnapshotsAsync(request, results.Items);
                if (!CanApplySearchRequest(request))
                {
                    return;
                }
                if (page >= lastPage || !results.HasMore)
                {
                    break;
                }

                page++;
                resultsRequest = results.BeginLoadMore();
            }

            if (refreshing && CanApplySearchRequest(request))
            {
                ApplySearchRefresh(request, results, cacheNoteIds);
            }
        }
        catch (Exception ex)
        {
            if (!CanApplySearchRequest(request))
            {
                return;
            }

            var error = DescribeSearchFailure(ex);
            await RecordSearchFailureAsync(
                stage,
                error.Kind,
                error.Message,
                error.Code,
                error.HttpStatus,
                error.CorrelationId,
                error.Retryable,
                criteria.Query,
                _noteSearch.Items.Count,
                ex);

            if (CanApplySearchRequest(request)
                && page == 1
                && IsOfflineSearchFailure(ex)
                && await TryApplyLocalCacheFallbackAsync(
                    request, criteria, error.Message, results, resultsRequest, cacheNoteIds, lastPage))
            {
                if (refreshing && CanApplySearchRequest(request))
                {
                    ApplySearchRefresh(request, results, cacheNoteIds);
                }
                return;
            }
            if (CanApplySearchRequest(request))
            {
                _noteSearch.Fail(request, error.Message, error.Code, error.CorrelationId, error.HttpStatus);
            }
        }
        finally
        {
            if (CanApplySearchRequest(request))
            {
                var refreshed = refreshing && !_noteSearch.RequiresRefresh;
                RenderServerSearch(refreshed ? returnView : null);
                if (returnView is not null)
                {
                    await RestoreSearchReturnViewAsync(request, returnView, refreshed);
                }
            }
            else
            {
                Interlocked.Increment(ref _discardedSearchResponses);
            }
            Interlocked.Increment(ref _settledSearchRequests);
        }
    }

    private void ApplySearchRefresh(
        long request,
        NoteSearchState results,
        Dictionary<string, Guid> cacheNoteIds)
    {
        if (_noteSearch.ApplyRefresh(request, results) && results.Failure is null)
        {
            _localSearchNoteIds.Clear();
            foreach (var hit in cacheNoteIds)
            {
                _localSearchNoteIds.Add(hit.Key, hit.Value);
            }
        }
    }

    private async Task ApplyPendingSearchOverlayAsync(
        long request,
        NoteSearchCriteria criteria,
        NoteSearchState results,
        long resultsRequest)
    {
        try
        {
            var overlay = await _cloud.GetPendingSearchOverlayAsync(
                criteria.Query,
                criteria.Match,
                criteria.Sort,
                noteFields: criteria.NoteFields);
            if (!CanApplySearchRequest(request))
            {
                return;
            }

            results.ApplyPendingOverlay(
                resultsRequest,
                overlay.MatchingPendingHits.Select(hit => hit.Item).ToArray(),
                overlay.PendingServerNoteIds);
        }
        catch (Exception ex) when (ReferenceEquals(results, _noteSearch))
        {
            if (!CanApplySearchRequest(request))
            {
                return;
            }

            var error = DescribeSearchFailure(ex);
            await RecordSearchFailureAsync(
                "pending-overlay",
                error.Kind,
                error.Message,
                error.Code,
                error.HttpStatus,
                error.CorrelationId,
                error.Retryable,
                criteria.Query,
                _noteSearch.Items.Count,
                ex);
        }
    }

    /// <summary>
    /// Captures the local fixed version that was current when the search was
    /// issued. Material ordinals may only be resolved later when the note still
    /// has exactly this version; otherwise the server hit cannot prove which
    /// local card it described and opening must fail closed.
    /// </summary>
    private async Task CaptureSearchMaterialAnchorsAsync(long request)
    {
        _searchMaterialSnapshots.Clear();
        _searchMaterialAnchors.Clear();
        try
        {
            var summaries = await _store.ListAsync();
            if (!CanApplySearchRequest(request))
            {
                return;
            }
            foreach (var summary in summaries)
            {
                if (summary.NoteId == Guid.Empty
                    || summary.CurrentVersionId == Guid.Empty)
                {
                    continue;
                }
                _searchMaterialAnchors[summary.NoteId] = summary.CurrentVersionId;
                if (summary.ServerSourceNoteId is { } serverNoteId
                    && serverNoteId != Guid.Empty)
                {
                    _searchMaterialAnchors[serverNoteId] = summary.CurrentVersionId;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Services.Logger.Error(
                "读取本机笔记材料身份锚点失败，图片/手写命中将按未确认处理。",
                ex);
        }
    }

    private async Task CaptureSearchMaterialSnapshotsAsync(
        long request,
        IReadOnlyList<SearchResult> items)
    {
        foreach (var item in items)
        {
            if (!item.FieldLocations?.Any(location =>
                    IsMaterialSearchField(location.Field)) == true
                || !Guid.TryParse(item.Id, out var serverNoteId)
                || serverNoteId == Guid.Empty
                || _searchMaterialSnapshots.ContainsKey(serverNoteId))
            {
                continue;
            }

            var localNoteId = _localSearchNoteIds.TryGetValue(item.Id, out var cachedId)
                ? cachedId
                : serverNoteId;
            if (!_searchMaterialAnchors.TryGetValue(serverNoteId, out var anchoredVersion)
                && !_searchMaterialAnchors.TryGetValue(localNoteId, out anchoredVersion))
            {
                continue;
            }
            try
            {
                var note = await _store.LoadAsync(localNoteId);
                if (note.CurrentVersionId != anchoredVersion)
                {
                    continue;
                }
                if (!CanApplySearchRequest(request))
                {
                    return;
                }
                var snapshot = SearchMaterialSnapshot.Create(note);
                _searchMaterialSnapshots[serverNoteId] = snapshot;
                if (localNoteId != serverNoteId)
                {
                    _searchMaterialSnapshots[localNoteId] = snapshot;
                }
            }
            catch (Exception ex) when (ex is LocalNoteStoreException
                or IOException
                or UnauthorizedAccessException
                or InvalidDataException)
            {
                // A cloud-only result has no local material identity to prove.
                // Material ordinals therefore stay fail-closed at open time.
            }
        }
    }

    private static bool IsMaterialSearchField(string field)
        => field is "image" or "photo" or "handwriting";

    private SearchMaterialSnapshot? LookupSearchMaterialSnapshot(Guid noteId)
        => _searchMaterialSnapshots.GetValueOrDefault(noteId);

    private static bool IsOfflineSearchFailure(Exception exception)
        => exception is System.Net.Http.HttpRequestException { StatusCode: null }
            || exception is TaskCanceledException;

    private async Task<bool> TryApplyLocalCacheFallbackAsync(
        long request,
        NoteSearchCriteria criteria,
        string networkFailureMessage,
        NoteSearchState results,
        long resultsRequest,
        Dictionary<string, Guid> cacheNoteIds,
        int lastPage)
    {
        try
        {
            for (var page = 1; page <= lastPage; page++)
            {
                if (!CanApplySearchRequest(request))
                {
                    return false;
                }
                var cachePage = await _cloud.SearchLocalCacheAsync(
                    criteria.Query,
                    criteria.Match,
                    criteria.Sort,
                    page,
                    pageSize: 20,
                    noteFields: criteria.NoteFields);
                if (!CanApplySearchRequest(request))
                {
                    return false;
                }

                ApplyLocalCachePage(results, resultsRequest, cacheNoteIds, cachePage, networkFailureMessage);
                await CaptureSearchMaterialSnapshotsAsync(request, results.Items);
                if (!results.HasMore || page == lastPage)
                {
                    return true;
                }
                resultsRequest = results.BeginLocalCacheLoadMore();
            }

            return false;
        }
        catch (Exception cacheException)
        {
            if (!CanApplySearchRequest(request))
            {
                return false;
            }

            var cacheError = DescribeSearchFailure(cacheException);
            await RecordSearchFailureAsync(
                "cache",
                cacheError.Kind,
                cacheError.Message,
                cacheError.Code,
                cacheError.HttpStatus,
                cacheError.CorrelationId,
                cacheError.Retryable,
                criteria.Query,
                _noteSearch.Items.Count,
                cacheException);
            return false;
        }
    }

    private async Task ExecuteLocalCacheSearchAsync(
        long request,
        NoteSearchCriteria criteria,
        int page,
        string stage)
    {
        RenderServerSearch();
        try
        {
            var cachePage = await _cloud.SearchLocalCacheAsync(
                criteria.Query,
                criteria.Match,
                criteria.Sort,
                page,
                pageSize: 20,
                noteFields: criteria.NoteFields);
            if (!CanApplySearchRequest(request))
            {
                return;
            }

            ApplyLocalCachePage(
                _noteSearch,
                request,
                _localSearchNoteIds,
                cachePage,
                _noteSearch.LocalCacheFallbackMessage
                    ?? "未收到服务器响应，当前仅显示本机缓存。");
            await CaptureSearchMaterialSnapshotsAsync(request, _noteSearch.Items);
        }
        catch (Exception ex)
        {
            if (!CanApplySearchRequest(request))
            {
                return;
            }

            var error = DescribeSearchFailure(ex);
            await RecordSearchFailureAsync(
                stage,
                error.Kind,
                error.Message,
                error.Code,
                error.HttpStatus,
                error.CorrelationId,
                error.Retryable,
                criteria.Query,
                _noteSearch.Items.Count,
                ex);
            if (CanApplySearchRequest(request))
            {
                _noteSearch.Fail(request, error.Message, error.Code, error.CorrelationId, error.HttpStatus);
            }
        }
        finally
        {
            if (CanApplySearchRequest(request))
            {
                RenderServerSearch();
            }
        }
    }

    private static void ApplyLocalCachePage(
        NoteSearchState results,
        long request,
        Dictionary<string, Guid> cacheNoteIds,
        CloudNoteCacheSearchPage cachePage,
        string fallbackMessage)
    {
        if (!results.ApplyLocalCache(
                request,
                cachePage.Account,
                cachePage.AccountGeneration,
                cachePage.Page,
                cachePage.PageSize,
                cachePage.TotalCount,
                cachePage.TotalPages,
                cachePage.Items,
                fallbackMessage))
        {
            return;
        }
        if (cachePage.Page == 1)
        {
            cacheNoteIds.Clear();
        }
        foreach (var hit in cachePage.Hits)
        {
            cacheNoteIds[hit.Item.Id] = hit.LocalNoteId;
        }
    }

    /// <summary>
    /// A04-11: every actually observed search failure leaves a durable record,
    /// including client-side failures that never received a server response.
    /// Records are append-only, so a successful retry keeps the original entry.
    /// </summary>
    private async Task RecordSearchFailureAsync(
        string stage,
        string kind,
        string message,
        string? code,
        string? httpStatus,
        string? correlationId,
        bool retryable,
        string query,
        int loadedItems,
        Exception? exception = null)
    {
        Services.Logger.Error(
            $"Native note search failure: surface=windows stage={stage} kind={kind}"
                + $" code={code ?? "-"} http={httpStatus ?? "-"}"
                + $" correlationId={correlationId ?? "-"} retryable={retryable.ToString().ToLowerInvariant()}"
                + $" loadedItems={loadedItems}",
            exception);

        await _searchFailures.AppendAsync(new NoteSearchFailureRecord
        {
            OccurredAt = DateTimeOffset.UtcNow,
            Surface = "windows",
            Stage = stage,
            Kind = kind,
            Message = message,
            Code = code,
            HttpStatus = httpStatus,
            CorrelationId = correlationId,
            Retryable = retryable,
            QueryLength = query.Length,
            QueryHash = NoteSearchFailureLog.HashQuery(query),
        });
    }

    private bool IsSearchScopeCurrent()
        => _noteSearch.IsAccountCurrent(_cloud.CurrentAccountScope, _cloud.AccountGeneration);

    private bool CanApplySearchRequest(long request)
    {
        if (_closed || !_noteSearch.IsCurrent(request))
        {
            return false;
        }
        if (IsSearchScopeCurrent())
        {
            return true;
        }

        _noteSearch.Invalidate();
        ClearSearchView("账号、服务器或登录凭据已切换；旧搜索结果已丢弃。");
        return false;
    }

    private void ClearSearchView(string message)
    {
        _searchReturnPending = false;
        _searchReturnView = null;
        _pendingSearchTarget = null;
        ClearAppliedSearchTarget();
        SearchReturnButton.Visibility = Visibility.Collapsed;
        SearchTargetNotice.Visibility = Visibility.Collapsed;
        _serverSearchRows.Clear();
        _localSearchNoteIds.Clear();
        _searchMaterialSnapshots.Clear();
        _searchMaterialAnchors.Clear();
        ServerSearchStatusText.Text = message;
        ServerSearchResultsList.SelectedItem = null;
        UpdateSearchSourceChoices();
        RenderSearchErrorDetails();
        UpdateServerSearchActions();
    }

    private void UpdateSearchResultRows(SearchReturnView? returnView)
    {
        var rows = _noteSearch.Items
            .Select(item => new ServerSearchResultRow(item, ServerSearchResultLabel(item)))
            .ToArray();
        if (_serverSearchRows.SequenceEqual(rows))
        {
            UpdateSearchSourceChoices();
            return;
        }

        var list = ServerSearchResultsList;
        var selectedRow = list.SelectedItem as ServerSearchResultRow;
        var selectedSource = returnView?.Target.Source
            ?? (ServerSearchSourceBox.SelectedItem as ComboBoxItem)?.Tag as SearchFieldLocation;
        var selectedId = returnView?.Target.ServerNoteId.ToString("D") ?? selectedRow?.Item.Id;
        var scroll = FindVisualChild<ScrollViewer>(list);
        var offset = returnView?.ResultsOffset ?? scroll?.VerticalOffset ?? 0;

        var replacement = rows.FirstOrDefault(row =>
            string.Equals(row.Item.Id, selectedId, StringComparison.OrdinalIgnoreCase));
        if (replacement is null && returnView is { } view)
        {
            // Follow the nearest surviving row in the order the user was browsing.
            var previousIndex = Array.FindIndex(view.ResultIds, id =>
                string.Equals(id, selectedId, StringComparison.OrdinalIgnoreCase));
            var byId = rows.ToDictionary(row => row.Item.Id, StringComparer.OrdinalIgnoreCase);
            replacement = view.ResultIds
                .Select((id, index) => (Id: id, Distance: Math.Abs(index - previousIndex)))
                .OrderBy(row => row.Distance)
                .Select(row => byId.GetValueOrDefault(row.Id))
                .FirstOrDefault(row => row is not null);
            selectedSource = null;
        }
        _serverSearchRows.Clear();
        foreach (var row in rows)
        {
            _serverSearchRows.Add(row);
        }
        list.SelectedItem = replacement;
        UpdateSearchSourceChoices(selectedSource);
        scroll?.ScrollToVerticalOffset(offset);
    }

    private bool SearchFailed => _noteSearch.Failure is not null || _noteSearch.ErrorMessage is not null;

    private bool HasLoadedSearchResults => _noteSearch.LastLoadedPage > 0
        || (_noteSearch.RequiresRefresh && _noteSearch.LoadedPageCount > 0);

    private void RenderServerSearch(SearchReturnView? returnView = null)
    {
        UpdateSearchResultRows(returnView);
        RenderSearchErrorDetails();

        if ((_noteSearch.Failure?.Message ?? _noteSearch.ErrorMessage) is { } errorMessage)
        {
            RenderServerSearchFailure(errorMessage);
        }
        else if (_noteSearch.IsLoading && _noteSearch.RequiresRefresh)
        {
            ServerSearchStatusText.Text = "正在重新读取搜索结果，已加载结果仍保留…";
        }
        else if (_noteSearch.IsLocalCache)
        {
            var countText = _noteSearch.Items.Count == 0
                ? "没有找到匹配的本机缓存内容"
                : $"已加载 {_noteSearch.Items.Count} / {_noteSearch.TotalCount} 条";
            ServerSearchStatusText.Text = JoinStatus(
                "已断网 · 仅搜索本机缓存",
                _noteSearch.LocalCacheFallbackMessage,
                countText,
                _noteSearch.HasMore
                    ? $"第 {_noteSearch.LocalCachePage} 页"
                    : "已加载全部本机缓存命中",
                "当前缓存检索标题与正文");
        }
        else if (_noteSearch.Criteria is null)
        {
            ServerSearchStatusText.Text = DefaultServerSearchScopeText;
        }
        else if (_noteSearch.IsLoading)
        {
            ServerSearchStatusText.Text = _noteSearch.LastLoadedPage == 0
                ? "正在搜索服务器…"
                : $"正在加载第 {_noteSearch.LastLoadedPage + 1} 页，已加载结果仍可用…";
        }
        else if (_noteSearch.Items.Count == 0)
        {
            ServerSearchStatusText.Text = "没有找到匹配内容；可尝试“任一包含”或调整关键词。";
        }
        else
        {
            ServerSearchStatusText.Text = JoinStatus(
                $"已加载 {_noteSearch.Items.Count} / {_noteSearch.TotalCount} 条",
                _noteSearch.HasMore ? $"第 {_noteSearch.LastLoadedPage} 页" : "已全部加载",
                "命中字段与摘录均由服务器返回");
        }

        UpdateServerSearchActions();
    }

    private void RenderServerSearchFailure(string message)
    {
        var shortReason = ShortenForNotice(NoteProcessingStatusView.SanitizeUserVisibleText(message));
        if (!HasLoadedSearchResults)
        {
            ServerSearchStatusText.Text = shortReason;
            return;
        }

        ServerSearchStatusText.Text = $"已加载 {_noteSearch.Items.Count} / {_noteSearch.TotalCount} 条";
        ServerSearchMoreFailureText.Text = JoinStatus("加载失败", shortReason, "已加载结果仍保留");
    }

    private void RenderSearchErrorDetails()
    {
        var code = _noteSearch.Failure?.Code ?? _noteSearch.ErrorCode;
        var httpStatus = _noteSearch.ErrorHttpStatus;
        var correlationId = _noteSearch.Failure?.CorrelationId ?? _noteSearch.CorrelationId;
        var text = SearchFailed
            ? JoinStatus(
                httpStatus,
                string.IsNullOrWhiteSpace(code) || code == httpStatus ? null : $"错误码 {code}",
                string.IsNullOrWhiteSpace(correlationId)
                    ? "未收到可解析关联编号"
                    : $"关联编号 {correlationId}",
                _noteSearch.Failure?.Retryable == false ? "当前错误不可直接重试" : null)
            : string.Empty;
        var continued = HasLoadedSearchResults;
        SetSearchErrorDetails(
            ServerSearchErrorDetails,
            ServerSearchErrorDetailsText,
            text,
            IsAdministrator && SearchFailed && !continued);
        SetSearchErrorDetails(
            ServerSearchMoreErrorDetails,
            ServerSearchMoreErrorDetailsText,
            text,
            IsAdministrator && SearchFailed && continued);
    }

    private static void SetSearchErrorDetails(Expander details, TextBox body, string text, bool visible)
    {
        details.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        body.Text = visible ? text : string.Empty;
        if (!visible)
        {
            details.IsExpanded = false;
        }
    }

    private static string JoinStatus(params string?[] parts)
        => string.Join(
            " · ",
            parts.Where(value => !string.IsNullOrWhiteSpace(value)));

    private void UpdateServerSearchActions()
    {
        var continued = HasLoadedSearchResults;
        var canRetry = !_noteSearch.IsLoading
            && (_noteSearch.ErrorMessage is not null || _noteSearch.Failure?.Retryable == true);
        var canRetryConnection = !_noteSearch.IsLoading && _noteSearch.IsLocalCache && !SearchFailed;
        ServerSearchButton.IsEnabled = !_noteSearch.IsLoading;
        ServerSearchMoreButton.IsEnabled = !_noteSearch.IsLoading;
        ServerSearchMoreButton.Visibility =
            !_noteSearch.IsLoading && _noteSearch.HasMore && !_noteSearch.RequiresRefresh && !SearchFailed
                ? Visibility.Visible
                : Visibility.Collapsed;
        ServerSearchRetryButton.Visibility =
            canRetryConnection || (canRetry && !continued) ? Visibility.Visible : Visibility.Collapsed;
        ServerSearchMoreFailureText.Visibility =
            SearchFailed && continued ? Visibility.Visible : Visibility.Collapsed;
        ServerSearchMoreRetryButton.Visibility =
            canRetry && continued ? Visibility.Visible : Visibility.Collapsed;
        ServerSearchOpenButton.IsEnabled =
            !_noteSearch.IsLoading
            && ServerSearchResultsList.SelectedItem is ServerSearchResultRow;
    }

    private void UpdateSearchSourceChoices(SearchFieldLocation? previous = null)
    {
        previous ??= (ServerSearchSourceBox.SelectedItem as ComboBoxItem)?.Tag as SearchFieldLocation;
        ServerSearchSourceBox.Items.Clear();
        if (ServerSearchResultsList.SelectedItem is not ServerSearchResultRow row)
        {
            ServerSearchSourceBox.IsEnabled = false;
            return;
        }

        var seen = new HashSet<(string Field, int? Index, string Label)>();
        foreach (var location in row.Item.FieldLocations ?? [])
        {
            if (!seen.Add((location.Field, location.Index, location.Label)))
            {
                continue;
            }

            ServerSearchSourceBox.Items.Add(new ComboBoxItem
            {
                Content = SearchSourceLabel(location),
                Tag = location,
            });
        }
        ServerSearchSourceBox.IsEnabled = ServerSearchSourceBox.Items.Count > 1;
        if (ServerSearchSourceBox.Items.Count == 0)
        {
            return;
        }

        var selectedIndex = 0;
        if (previous is { } wanted)
        {
            for (var index = 0; index < ServerSearchSourceBox.Items.Count; index++)
            {
                if (ServerSearchSourceBox.Items[index] is ComboBoxItem
                    {
                        Tag: SearchFieldLocation candidate,
                    }
                    && SameSearchSource(candidate, wanted))
                {
                    selectedIndex = index;
                    break;
                }
            }
        }
        ServerSearchSourceBox.SelectedIndex = selectedIndex;
    }

    private SearchFieldLocation? SelectedSearchSource(SearchResult item)
    {
        if (ServerSearchResultsList.SelectedItem is not ServerSearchResultRow row
            || !ReferenceEquals(row.Item, item)
            || ServerSearchSourceBox.SelectedItem is not ComboBoxItem
            {
                Tag: SearchFieldLocation location,
            })
        {
            return null;
        }

        return item.FieldLocations?.Any(candidate => SameSearchSource(candidate, location)) == true
            ? location
            : null;
    }

    private static bool SameSearchSource(SearchFieldLocation candidate, SearchFieldLocation source)
        => string.Equals(candidate.Field, source.Field, StringComparison.Ordinal)
            && candidate.Index == source.Index
            && string.Equals(candidate.Label, source.Label, StringComparison.Ordinal);

    private static string SearchSourceLabel(SearchFieldLocation location)
        => location.Index is { } index && index > 0
            ? $"{location.Label} · 第 {index} 块"
            : location.Label;

    private async Task OpenSelectedServerSearchResultAsync()
    {
        if (_noteSearch.IsLoading || ServerSearchResultsList.SelectedItem is not ServerSearchResultRow row)
        {
            return;
        }
        await OpenServerSearchRowAsync(row, confirmLocalCopy: () =>
            MessageBox.Show(
                this,
                "这篇云端笔记还没有本机副本。\n\n是否读取服务器当前内容并生成本机副本？"
                + "生成本机副本不会覆盖或替换服务器内容。",
                "打开云端笔记",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes);
    }

    private async Task OpenServerSearchRowAsync(
        ServerSearchResultRow row,
        Func<bool> confirmLocalCopy)
    {
        if (_noteSearch.Account is not { } searchAccount || !IsSearchScopeCurrent())
        {
            MessageBox.Show(
                this,
                "该结果来自已切换的账号或服务器。请重新搜索后再打开。",
                "PIM 全文搜索",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }
        if (!Guid.TryParse(row.Item.Id, out var serverNoteId) || serverNoteId == Guid.Empty)
        {
            MessageBox.Show(
                this,
                "搜索结果缺少有效的笔记身份，未打开内容。",
                "PIM 全文搜索",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var choice = ++_noteChoiceGeneration;
        var request = _noteSearch.RequestGeneration;
        var accountGeneration = _noteSearch.AccountGeneration;
        bool CanOpen() => IsCurrentNoteChoice(choice) && CanApplySearchRequest(request);

        var selectedSource = SelectedSearchSource(row.Item);
        var target = new SearchOpenTarget(
            serverNoteId,
            _noteSearch.Criteria?.Query ?? string.Empty,
            selectedSource?.Field ?? PreferredServerSearchField(row.Item),
            selectedSource is null ? PreferredServerSearchIndex(row.Item) : selectedSource.Index,
            Snippet: row.Item.Snippet,
            OpenConflict: string.Equals(row.Item.SourceState, "conflict", StringComparison.Ordinal),
            Source: selectedSource,
            MaterialSnapshot: LookupSearchMaterialSnapshot(serverNoteId));
        try
        {
            Guid? localNoteId = null;
            if (_noteSearch.IsLocalCache
                && _localSearchNoteIds.TryGetValue(row.Item.Id, out var cachedLocalNoteId))
            {
                localNoteId = cachedLocalNoteId;
            }
            else
            {
                localNoteId = await _store.FindLocalNoteIdForCloudScopeAsync(
                    serverNoteId,
                    searchAccount.ServerUrl,
                    searchAccount.AccountId);
            }
            if (!CanOpen())
            {
                return;
            }
            if (localNoteId is { } existingNoteId)
            {
                await OpenLocalSearchResultAsync(
                    existingNoteId,
                    target with { ExistingLocalCopy = true },
                    choice,
                    CanOpen);
                return;
            }

            if (!confirmLocalCopy() || !CanOpen())
            {
                return;
            }

            var current = await _cloud.GetCurrentSearchTargetAsync(
                serverNoteId,
                expectedAccountScope: searchAccount,
                expectedAccountGeneration: accountGeneration);
            if (!CanOpen())
            {
                return;
            }

            var restored = await _cloud.RestoreVersionAsync(
                current.VersionId,
                userConfirmedLocalCopy: true,
                expectedAccountScope: current.Account,
                expectedAccountGeneration: current.AccountGeneration);
            await OpenLocalSearchResultAsync(
                restored.Import.NoteId,
                target,
                choice,
                CanOpen);
        }
        catch (Exception ex)
        {
            if (CanOpen())
            {
                ShowFailure("打开全文搜索结果失败；本机内容未切换", ex);
            }
        }
    }

    private async Task OpenLocalSearchResultAsync(
        Guid localNoteId,
        SearchOpenTarget target,
        long choice,
        Func<bool> canOpen)
    {
        await EnsureInitialLibraryLoadAsync();
        if (!canOpen()
            || (_current?.NoteId != localNoteId && _cloudUi.IsDraftDirty && !ConfirmDiscardCloudDraft("切换笔记")))
        {
            return;
        }

        var view = new SearchReturnView(
            target,
            _serverSearchRows.Select(row => row.Item.Id).ToArray(),
            FindVisualChild<ScrollViewer>(ServerSearchResultsList)?.VerticalOffset ?? 0,
            FindVisualChild<ScrollViewer>(NotesList)?.VerticalOffset ?? 0);

        var wasLoading = _loading;
        _loading = true;
        try
        {
            SearchBox.Clear();
        }
        finally
        {
            _loading = wasLoading;
        }
        if (!await RefreshNotesAsync(applyGuard: canOpen) || !canOpen())
        {
            return;
        }
        if (FindNoteRow(localNoteId) is not { } summary)
        {
            throw new InvalidDataException("本机笔记列表中没有找到搜索结果对应的笔记。");
        }

        _searchReturnPending = true;
        _searchReturnView = view;
        SearchReturnButton.Visibility = Visibility.Visible;
        _pendingSearchTarget = target with { LocalNoteId = localNoteId };
        RestoreSelectedNote(localNoteId);

        if (_current?.NoteId == localNoteId)
        {
            ApplyPendingSearchTarget(_current);
            if (target.OpenConflict)
            {
                await RevealConflictResolutionAsync();
            }
            return;
        }

        var selectionGeneration = _cloudUi.BeginNoteSelection();
        var artifactGeneration = _cloudUi.BeginArtifactSelection();
        var opened = await LoadNoteThroughBarrierAsync(
            summary.Note,
            choice,
            selectionGeneration,
            artifactGeneration,
            _current?.NoteId,
            applyGuard: canOpen);
        if (opened && canOpen() && target.OpenConflict)
        {
            await RevealConflictResolutionAsync();
        }
    }

    private async Task RevealConflictResolutionAsync()
    {
        if (_current is null || _closed)
        {
            return;
        }
        if (!_layout.Current.CloudVisible)
        {
            _layout.ToggleCloud(noteAvailable: true);
            ApplyResponsiveLayout();
        }
        await RefreshCloudVersionsAsync(showErrors: false);
        var conflict = _cloudVersions.FirstOrDefault(version =>
            version.HasConflict
            || string.Equals(version.Phase, "Conflict", StringComparison.OrdinalIgnoreCase));
        if (conflict is null)
        {
            CloudStatusText.Text = "搜索结果来自本机待确认改动；当前未从服务器读到冲突状态。";
            return;
        }

        ConflictChoicePanel.Visibility = Visibility.Visible;
        ConflictSummaryText.Text = "发现服务器内容和此设备的改动。请选择要保留的内容，另一侧仍会保存在云端。";
        CloudStatusText.Text = "已定位待确认改动，请选择服务器当前内容或此设备的改动。";
    }

    internal async Task ReturnToSearchAsync()
    {
        if (!_searchReturnPending || _searchReturnView is not { } view
            || _noteSearch.Criteria is not { } criteria)
        {
            return;
        }

        _searchReturnView = view with { StaleTarget = _appliedSearchTargetStale };
        _searchReturnPending = false;
        _pendingSearchTarget = null;
        ClearAppliedSearchTarget();
        SearchReturnButton.Visibility = Visibility.Collapsed;
        SearchTargetNotice.Visibility = Visibility.Collapsed;
        _layout.SetLibraryExpanded(true);
        ApplyResponsiveLayout();
        ServerSearchExpander.IsExpanded = true;
        var request = _noteSearch.BeginRefresh();
        await ExecuteServerSearchAsync(request, criteria, page: 1, stage: "return");
    }

    private async Task RestoreSearchReturnViewAsync(long request, SearchReturnView view, bool refreshed)
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (!CanApplySearchRequest(request))
        {
            return;
        }

        var list = ServerSearchResultsList;
        list.UpdateLayout();
        FindVisualChild<ScrollViewer>(list)?.ScrollToVerticalOffset(view.ResultsOffset);
        NotesList.UpdateLayout();
        FindVisualChild<ScrollViewer>(NotesList)?.ScrollToVerticalOffset(view.NotesOffset);
        if (refreshed && list.SelectedItem is ServerSearchResultRow selected
            && !view.ResultIds.SequenceEqual(_serverSearchRows.Select(row => row.Item.Id), StringComparer.OrdinalIgnoreCase))
        {
            list.ScrollIntoView(selected);
        }

        var target = view.Target;
        var latest = _noteSearch.Items.FirstOrDefault(item => Guid.TryParse(item.Id, out var id) && id == target.ServerNoteId);
        var hasSource = latest is not null && (latest.FieldLocations is { Count: > 0 } locations
            ? locations.Any(location => target.Source is { } source
                ? SameSearchSource(location, source)
                : location.Field == target.Field && location.Index == target.Index)
            : latest.MatchedFields?.Contains(target.Field, StringComparer.Ordinal) == true);
        if (view.StaleTarget || (refreshed && !hasSource))
        {
            ServerSearchBox.Focus();
            // Bringing the input into view can move the outer library. Preserve
            // the two independently scrolled lists after focus has been applied.
            NotesList.UpdateLayout();
            FindVisualChild<ScrollViewer>(NotesList)?.ScrollToVerticalOffset(view.NotesOffset);
        }
        if (refreshed)
        {
            _searchReturnView = null;
        }
    }

    private void ApplyPendingSearchTarget(LocalNoteDocument note)
    {
        if (_pendingSearchTarget is not { } target)
        {
            return;
        }
        if (target.LocalNoteId is { } localId && localId != note.NoteId)
        {
            return;
        }

        _pendingSearchTarget = null;
        ClearAppliedSearchTarget();
        _appliedSearchTarget = target;
        var label = ServerSearchFieldLabel(target.Field);
        switch (target.Field)
        {
            case "title":
            case "tags":
                NoteContentTabs.SelectedIndex = 1;
                ApplySummaryHeaderSearchTarget(target, label);
                break;
            case "summary":
                NoteContentTabs.SelectedIndex = 1;
                ApplySourcePageSearchTarget(target, label, SummaryBox, "总结");
                break;
            case "overview":
                NoteContentTabs.SelectedIndex = 2;
                ApplySourcePageSearchTarget(target, label, OverviewBox, "概览");
                break;
            case "transcript":
                NoteContentTabs.SelectedIndex = 3;
                ApplyTranscriptSearchTarget(target, label);
                break;
            case "body":
            case "note":
                NoteContentTabs.SelectedIndex = 0;
                ApplyBodySearchTarget(target, label);
                break;
            default:
                NoteContentTabs.SelectedIndex = 0;
                ApplyMaterialSearchTarget(target, label);
                break;
        }
        if (target.ExistingLocalCopy)
        {
            SearchTargetNoticeText.Text +=
                " 本机已有这篇笔记的副本，本次直接打开本机内容，不会自动覆盖服务器内容。";
        }

        SearchTargetNotice.Visibility = Visibility.Visible;
        if (!_appliedSearchTargetStale)
        {
            _appliedSearchLocatedNotice = SearchTargetNoticeText.Text;
        }
    }

    private void ApplySummaryHeaderSearchTarget(SearchOpenTarget target, string label)
    {
        var box = target.Field == "tags" ? TagsBox : TitleBox;
        box.Focus();
        if (FirstSearchTerm(box.Text, target.Query) is { } match)
        {
            SelectTextBoxMatch(box, match);
            _appliedSearchTargetStale = false;
            SummaryHitText.Text =
                $"命中来源：{label} · 已在总结页头部标出真实命中。";
            SummaryHitText.Visibility = Visibility.Visible;
            SearchTargetNoticeText.Text =
                $"来自服务器全文搜索，命中“{label}”。已进入总结页并在头部标出真实命中；"
                + "返回后搜索条件与已加载结果仍保留。";
            return;
        }

        box.SelectionLength = 0;
        _appliedSearchTargetStale = true;
        SummaryHitText.Text =
            $"命中来源：{label} · 当前内容中已没有原关键词，未高亮过期位置。";
        SummaryHitText.Visibility = Visibility.Visible;
        SearchTargetNoticeText.Text =
            $"来自服务器全文搜索，命中“{label}”。"
            + $"该处已更新：当前内容中已没有“{ShortenForNotice(target.Query)}”；"
            + "未高亮过期位置，可返回搜索或重新检索。";
    }

    private void ApplyBodySearchTarget(SearchOpenTarget target, string label)
    {
        var located = LocateSearchTermInDocumentFlow(
            target.Query,
            target.Snippet,
            target.Index,
            out var blockText,
            out var blockId);
        var location = target.Index is { } block
            ? $"服务端第 {block} 块"
            : "正文";
        if (located is not null
            && blockId is not null
            && FindFlowEditor(blockId) is { } editor)
        {
            _appliedSearchBlockId = blockId;
            _appliedSearchLineCount = CountContentLines(editor.Text);
            _appliedSearchTargetStale = false;
            SearchTargetNoticeText.Text =
                $"来自服务器全文搜索，命中“{label}”（{location}）。"
                + "已在本机正文的对应段落中定位并选中关键词。"
                + (blockText is null
                    ? string.Empty
                    : $" 命中段落：{ShortenForNotice(blockText)}");
            return;
        }

        _appliedSearchBlockId = null;
        _appliedSearchTargetStale = true;
        SearchTargetNoticeText.Text =
            $"来自服务器全文搜索，命中“{label}”（{location}）。"
            + $"该处已更新：本机最新内容中已没有“{ShortenForNotice(target.Query)}”；"
            + "未高亮过期位置，可返回搜索或重新检索。";
    }

    private void ApplySourcePageSearchTarget(
        SearchOpenTarget target,
        string label,
        TextBox box,
        string pageName)
    {
        if (FirstSearchTerm(box.Text, target.Query) is { } match)
        {
            SelectTextBoxMatch(box, match);
            _appliedSearchTargetStale = false;
            SearchTargetNoticeText.Text =
                $"来自服务器全文搜索，命中“{label}”。已进入{pageName}页，并已定位、选中真实内容；"
                + "返回后搜索条件与已加载结果仍保留。";
            return;
        }

        box.SelectionLength = 0;
        _appliedSearchTargetStale = true;
        SearchTargetNoticeText.Text =
            $"来自服务器全文搜索，命中“{label}”。"
            + $"该处已更新：当前{pageName}中没有“{ShortenForNotice(target.Query)}”；"
            + "未高亮过期位置，可返回搜索或重新检索。";
    }

    private void ApplyTranscriptSearchTarget(SearchOpenTarget target, string label)
    {
        if (_current?.ServerSource is null)
        {
            // A local-only note has no server transcript to read. Its real
            // searchable identity is the recording material card.
            NoteContentTabs.SelectedIndex = 0;
            ApplyMaterialSearchTarget(target, label);
            return;
        }

        if (FindTranscriptMatch(target.Query, target.Index) is { } match)
        {
            SelectTextBoxMatch(TranscriptBox, match);
            _appliedSearchTargetStale = false;
            SearchTargetNoticeText.Text =
                $"来自服务器全文搜索，命中“{label}”。已进入转写页，并已定位、选中真实转写内容；"
                + "返回后搜索条件与已加载结果仍保留。";
            return;
        }

        TranscriptBox.SelectionLength = 0;
        _appliedSearchTargetStale = true;
        if (_current?.ServerSource is { } source
            && (string.IsNullOrEmpty(TranscriptBox.Text) || _transcriptLoadError is not null))
        {
            TranscriptStateText.Text = "正在读取服务器当前转写…";
            SearchTargetNoticeText.Text =
                $"来自服务器全文搜索，命中“{label}”。正在读取该篇当前转写；"
                + "返回后搜索条件与已加载结果仍保留。";
            var key = TranscriptKey(source);
            if (string.Equals(
                    _transcriptLoadedFor,
                    "loading:" + key,
                    StringComparison.Ordinal))
            {
                _transcriptTargetForLoad = target;
            }
            else
            {
                StartTranscriptLoad(source, target);
            }
            return;
        }

        SearchTargetNoticeText.Text =
            $"来自服务器全文搜索，命中“{label}”。"
            + (_transcriptLoadError is { } error
                ? $"该处已更新：{error}，未高亮过期位置。"
                : $"该处已更新：当前转写中没有“{ShortenForNotice(target.Query)}”；"
                    + "未高亮过期位置，可返回搜索或重新检索。");
    }

    private void ApplyMaterialSearchTarget(SearchOpenTarget target, string label)
    {
        var card = LocateSearchMaterialCard(target);
        _appliedSearchTargetStale = card is null;
        ClearMaterialSearchSnippet();
        if (card is null)
        {
            MaterialsList.SelectedItem = null;
        }
        else if (!string.IsNullOrWhiteSpace(target.Snippet)
            && FindSearchMaterial(target) is { } material)
        {
            _materialSearchSnippetMaterialId = material.MaterialId;
            _materialSearchSnippetText = ShortenForNotice(target.Snippet);
            _materialSearchSnippetElement = AttachMaterialSearchSnippet(material);
        }
        SearchTargetNoticeText.Text =
            $"来自服务器全文搜索，命中“{label}”"
            + (target.Index is { } block ? $"，服务端第 {block} 块" : string.Empty)
            + (card is null
                ? "。原命中材料已变化或不存在：本机材料卡片中没有找到对应条目；"
                    + "可到右侧“云端记录与分析”核对服务器结果。"
                : $"。已定位并滚动到本机材料卡片：{card}（材料内容不参与本机文字编辑）。")
            + (card is null || string.IsNullOrWhiteSpace(target.Snippet)
                ? string.Empty
                : $" 命中识别片段：{ShortenForNotice(target.Snippet)}");
    }

    private (int Index, int Length)? LocateSearchTermInDocumentFlow(
        string query,
        string? snippet,
        int? serverIndex,
        out string? blockText,
        out string? blockId)
    {
        blockText = null;
        blockId = null;
        var ordered = (_flow?.Blocks ?? [])
            .Where(block => block.IsEditableText && block.BlockId is not null)
            .Select(block => (
                BlockId: block.BlockId!,
                Editor: FindFlowEditor(block.BlockId!)))
            .Where(pair => pair.Editor is not null)
            .Select(pair => (pair.BlockId, Editor: pair.Editor!))
            .ToArray();
        if (SearchSnippetCore(snippet, query) is { } snippetCore)
        {
            foreach (var pair in ordered)
            {
                if (!pair.Editor.Text.Contains(
                        snippetCore,
                        StringComparison.OrdinalIgnoreCase)
                    || FirstSearchTerm(pair.Editor.Text, query) is not { } snippetMatch)
                {
                    continue;
                }

                blockText = pair.Editor.Text;
                blockId = pair.BlockId;
                SelectFlowMatch(pair.Editor, snippetMatch);
                return snippetMatch;
            }
        }

        if (serverIndex is > 0 && _flow is not null)
        {
            var blockOrdinal = serverIndex.Value - 1;
            if (blockOrdinal >= 0 && blockOrdinal < _flow.Blocks.Count)
            {
                var block = _flow.Blocks[blockOrdinal];
                if (block.IsEditableText
                    && block.BlockId is { } indexedBlockId
                    && FindFlowEditor(indexedBlockId) is { } indexedEditor
                    && FirstSearchTerm(indexedEditor.Text, query) is { } indexedMatch)
                {
                    blockText = indexedEditor.Text;
                    blockId = indexedBlockId;
                    SelectFlowMatch(indexedEditor, indexedMatch);
                    return indexedMatch;
                }
            }
        }

        foreach (var pair in ordered)
        {
            if (FirstSearchTerm(pair.Editor.Text, query) is not { } match)
            {
                continue;
            }

            blockText = pair.Editor.Text;
            blockId = pair.BlockId;
            SelectFlowMatch(pair.Editor, match);
            return match;
        }

        return null;
    }

    private static string? SearchSnippetCore(string? snippet, string query)
    {
        if (string.IsNullOrWhiteSpace(snippet))
        {
            return null;
        }

        var normalized = snippet.Replace("...", "…", StringComparison.Ordinal);
        return normalized
            .Split('…', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => part.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(part => part.Length)
            .FirstOrDefault();
    }

    private static void SelectTextBoxMatch(
        TextBox box,
        (int Index, int Length) match)
    {
        box.Focus();
        box.Select(match.Index, match.Length);
        var line = box.GetLineIndexFromCharacterIndex(match.Index);
        if (line >= 0)
        {
            box.ScrollToLine(line);
        }
        box.BringIntoView();
    }

    private (string BlockId, TextBox Editor, (int Index, int Length) Match)?
        FindSearchTermInDocumentFlow(string query)
    {
        foreach (var pair in _flowEditors)
        {
            if (FirstSearchTerm(pair.Value.Text, query) is { } match)
            {
                return (pair.Key, pair.Value, match);
            }
        }

        return null;
    }

    private static void SelectFlowMatch(
        TextBox editor,
        (int Index, int Length) match)
    {
        editor.Focus();
        editor.Select(match.Index, match.Length);
        var line = editor.GetLineIndexFromCharacterIndex(match.Index);
        if (line >= 0)
        {
            editor.ScrollToLine(line);
        }
        editor.BringIntoView();
    }

    private void RevalidateAppliedSearchTargetAfterEdit(string blockId)
    {
        if (_appliedSearchTarget is not { } target
            || _current is null
            || target.LocalNoteId != _current.NoteId
            || target.Field is not ("body" or "note")
            || !string.Equals(_appliedSearchBlockId, blockId, StringComparison.Ordinal)
            || FindFlowEditor(blockId) is not { } editor)
        {
            return;
        }

        if (FirstSearchTerm(editor.Text, target.Query) is not null)
        {
            _appliedSearchLineCount = CountContentLines(editor.Text);
            if (_appliedSearchTargetStale)
            {
                _appliedSearchTargetStale = false;
                RestoreAppliedSearchNotice();
            }
            return;
        }

        if (FindSearchTermInDocumentFlow(target.Query) is { } relocated)
        {
            _appliedSearchBlockId = relocated.BlockId;
            _appliedSearchLineCount = CountContentLines(relocated.Editor.Text);
            _appliedSearchTargetStale = false;
            SelectFlowMatch(relocated.Editor, relocated.Match);
            SetSearchTargetNotice(
                $"来自服务器全文搜索，命中“{ServerSearchFieldLabel(target.Field)}”。"
                + "内容已更新：关键词已移到最新段落，已重新定位并选中；"
                + "返回后搜索条件与已加载结果仍保留。");
            _appliedSearchLocatedNotice = SearchTargetNoticeText.Text;
            return;
        }

        var deleted = string.IsNullOrWhiteSpace(editor.Text)
            || CountContentLines(editor.Text) < _appliedSearchLineCount;
        _appliedSearchTargetStale = true;
        editor.SelectionLength = 0;
        SetSearchTargetNotice(deleted
            ? "该段已删除：已保留相邻段落与阅读位置，原命中的过期高亮已撤回；"
                + "返回后搜索条件与已加载结果仍保留。"
            : "该处已更新：最新内容中已没有原关键词，已撤回过期高亮；"
                + "返回后搜索条件与已加载结果仍保留。");
        BringNearestFlowContextIntoView(blockId);
    }

    private void RevalidateAppliedSearchTargetAfterTitleEdit()
    {
        if (_appliedSearchTarget is not { } target
            || _current is null
            || target.Field != "title"
            || target.LocalNoteId != _current.NoteId)
        {
            return;
        }

        if (FirstSearchTerm(TitleBox.Text, target.Query) is { } match)
        {
            if (_appliedSearchTargetStale)
            {
                SelectTextBoxMatch(TitleBox, match);
                _appliedSearchTargetStale = false;
                SummaryHitText.Text =
                    "命中来源：标题 · 已在总结页头部标出真实命中。";
                SummaryHitText.Visibility = Visibility.Visible;
                RestoreAppliedSearchNotice();
            }
            return;
        }

        _appliedSearchTargetStale = true;
        _appliedSearchLocatedNotice = null;
        TitleBox.SelectionLength = 0;
        SummaryHitText.Text =
            "命中来源：标题 · 当前内容中已没有原关键词，未高亮过期位置。";
        SummaryHitText.Visibility = Visibility.Visible;
        SetSearchTargetNotice(
            "该处已更新：最新标题中已没有原关键词，已撤回过期高亮；"
            + "返回后搜索条件与已加载结果仍保留。");
    }

    private void RevalidateAppliedSearchTargetAfterFlowRebuild()
    {
        if (_appliedSearchTarget is not { } target || _current is null)
        {
            return;
        }
        if (target.LocalNoteId != _current.NoteId)
        {
            ClearAppliedSearchTarget();
            return;
        }
        if (target.Field is not ("body" or "note"))
        {
            return;
        }

        if (FindSearchTermInDocumentFlow(target.Query) is { } relocated)
        {
            _appliedSearchBlockId = relocated.BlockId;
            _appliedSearchLineCount = CountContentLines(relocated.Editor.Text);
            _appliedSearchTargetStale = false;
            SelectFlowMatch(relocated.Editor, relocated.Match);
            SetSearchTargetNotice(
                $"来自服务器全文搜索，命中“{ServerSearchFieldLabel(target.Field)}”。"
                + "已按最新内容重新定位并选中关键词；返回后搜索条件与已加载结果仍保留。");
            _appliedSearchLocatedNotice = SearchTargetNoticeText.Text;
            return;
        }

        var tracked = _appliedSearchBlockId is { } blockId
            ? FindFlowEditor(blockId)
            : null;
        var deleted = tracked is null
            || string.IsNullOrWhiteSpace(tracked.Text)
            || CountContentLines(tracked.Text) < _appliedSearchLineCount;
        _appliedSearchTargetStale = true;
        if (tracked is not null)
        {
            tracked.SelectionLength = 0;
            BringNearestFlowContextIntoView(tracked.Tag as string);
        }
        SetSearchTargetNotice(deleted
            ? "该段已删除：已保留相邻段落与阅读位置，原命中的过期高亮已撤回；"
                + "返回后搜索条件与已加载结果仍保留。"
            : "该处已更新：最新内容中已没有原关键词，已撤回过期高亮；"
                + "返回后搜索条件与已加载结果仍保留。");
    }

    private void RestoreAppliedSearchNotice()
    {
        if (string.IsNullOrWhiteSpace(_appliedSearchLocatedNotice))
        {
            return;
        }

        SetSearchTargetNotice(_appliedSearchLocatedNotice);
    }

    private void SetSearchTargetNotice(string text)
    {
        SearchTargetNoticeText.Text = text;
        SearchTargetNotice.Visibility = Visibility.Visible;
    }

    private void BringNearestFlowContextIntoView(string? blockId)
    {
        var editableIds = _flow?.Blocks
            .Where(block => block.IsEditableText && block.BlockId is not null)
            .Select(block => block.BlockId!)
            .ToArray() ?? [];
        if (editableIds.Length == 0)
        {
            return;
        }

        var index = blockId is null ? -1 : Array.IndexOf(editableIds, blockId);
        if (index < 0)
        {
            index = 0;
        }
        var neighborId = editableIds[Math.Min(index, editableIds.Length - 1)];
        FindFlowEditor(neighborId)?.BringIntoView();
    }

    private static int CountContentLines(string text)
        => text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => !string.IsNullOrWhiteSpace(line));

    private void ClearAppliedSearchTarget()
    {
        _appliedSearchTarget = null;
        _appliedSearchBlockId = null;
        _appliedSearchLineCount = 0;
        _appliedSearchTargetStale = false;
        _appliedSearchLocatedNotice = null;
        _transcriptTargetForLoad = null;
        ClearMaterialSearchSnippet();
        if (SummaryHitText is not null)
        {
            SummaryHitText.Text = string.Empty;
            SummaryHitText.Visibility = Visibility.Collapsed;
        }
    }

    private string? LocateSearchMaterialCard(SearchOpenTarget target)
    {
        if (_current is null || FindSearchMaterial(target) is not { } material)
        {
            return null;
        }

        MaterialsList.SelectedItem = material;
        var host = FindInlineHandwritingHost(material.MaterialId)
            ?? FindVisualChildren<FrameworkElement>(DocumentFlowPanel)
                .FirstOrDefault(element =>
                    element.Tag is LocalNoteMaterial tagged
                    && tagged.MaterialId == material.MaterialId);
        host?.BringIntoView();
        return $"{MaterialKindLabel(material.Kind)} · {material.DisplayName}";
    }

    private TextBlock? AttachMaterialSearchSnippet(LocalNoteMaterial material)
    {
        if (!TryGetMaterialSearchSnippet(material, out var snippet))
        {
            return null;
        }

        var card = DocumentFlowPanel.Children
            .OfType<Border>()
            .FirstOrDefault(candidate =>
                candidate.Tag is LocalNoteMaterial tagged
                && tagged.MaterialId == material.MaterialId);
        if (card is null)
        {
            return null;
        }

        var text = CreateMaterialSearchSnippetText(snippet);
        if (card.Child is DockPanel dock
            && dock.Children.OfType<StackPanel>().LastOrDefault() is { } details)
        {
            details.Children.Add(text);
            return text;
        }
        if (card.Child is StackPanel stack)
        {
            stack.Children.Insert(Math.Min(1, stack.Children.Count), text);
            return text;
        }

        return null;
    }

    private bool TryGetMaterialSearchSnippet(
        LocalNoteMaterial material,
        out string snippet)
    {
        snippet = string.Empty;
        if (_materialSearchSnippetMaterialId != material.MaterialId
            || string.IsNullOrWhiteSpace(_materialSearchSnippetText))
        {
            return false;
        }

        snippet = _materialSearchSnippetText;
        return true;
    }

    private TextBlock CreateMaterialSearchSnippetText(string snippet)
        => new()
        {
            Text = $"命中识别片段：{snippet}",
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(6, 4, 6, 4),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("PimActivityBrush"),
            Background = (System.Windows.Media.Brush)FindResource("PimMutedSurfaceBrush"),
        };

    private void ClearMaterialSearchSnippet()
    {
        if (_materialSearchSnippetElement is { } element
            && element.Parent is Panel parent)
        {
            parent.Children.Remove(element);
        }

        _materialSearchSnippetElement = null;
        _materialSearchSnippetMaterialId = null;
        _materialSearchSnippetText = null;
    }

    private LocalNoteMaterial? FindSearchMaterial(SearchOpenTarget target)
    {
        if (_current is null)
        {
            return null;
        }

        if (IsMaterialSearchField(target.Field))
        {
            // The pre-#633 contract has no stable sourceId/evidenceId. Keep the
            // identity captured with the result: both the local fixed version
            // and the material id must still match, otherwise fail closed.
            if (target.Index is not { } materialIndex
                || materialIndex < 0
                || target.MaterialSnapshot is not { } snapshot
                || snapshot.VersionId != _current.CurrentVersionId
                || !snapshot.TryResolve(target.Field, materialIndex, out var materialId))
            {
                return null;
            }

            return _current.Materials.FirstOrDefault(
                material => material.MaterialId == materialId);
        }

        static bool KindMatches(string field, LocalNoteMaterialKind kind) => field switch
        {
            "record" or "transcript" or "analysis" or "summary" or "overview"
                => kind is LocalNoteMaterialKind.Recording
                    or LocalNoteMaterialKind.RecordingSegment,
            _ => false,
        };

        var matches = _current.Materials
            .Where(material => KindMatches(target.Field, material.Kind))
            .OrderBy(material => material.AddedAt)
            .ThenBy(material => material.MaterialId)
            .ToList();
        // Text sources (body blocks and ASR segments) report a one-based
        // position; material identities are resolved by the snapshot above.
        var ordinal = target.Index.GetValueOrDefault();
        if (target.Index is not null)
        {
            if (ordinal <= 0)
            {
                return null;
            }
            ordinal--;
        }
        return ordinal >= 0 && ordinal < matches.Count ? matches[ordinal] : null;
    }

    private static string ShortenForNotice(string text)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ');
        return single.Length > 90 ? single[..90] + "…" : single;
    }

    private static string SelectedComboTag(ComboBox combo, string fallback)
        => (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

    private static (
        string Message,
        string? Code,
        string? CorrelationId,
        string Kind,
        string? HttpStatus,
        bool Retryable) DescribeSearchFailure(Exception error)
    {
        if (error is NoteApiResponseException response)
        {
            var status = $"HTTP {(int)response.StatusCode!.Value}";
            return (CloudNoteErrorMessage.Describe(response),
                response.Code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? status,
                response.CorrelationId, "http", status, true);
        }
        if (error is System.Net.Http.HttpRequestException http)
        {
            var status = http.StatusCode is { } code ? $"HTTP {(int)code}" : null;
            return (
                CloudNoteErrorMessage.Describe(http),
                status,
                null,
                http.StatusCode is null ? "network" : "http",
                status,
                true);
        }
        if (error is TaskCanceledException)
        {
            return ("搜索请求超时；已加载结果仍保留。", null, null, "timeout", null, true);
        }
        if (error is InvalidDataException or System.Text.Json.JsonException)
        {
            return ("服务器响应无法解析，未采用本次结果。", null, null, "parse", null, true);
        }
        if (error is InvalidOperationException)
        {
            return ("搜索请求未能完成；请重试。", null, null, "invalid", null, true);
        }

        return (
            CloudNoteErrorMessage.Describe(error),
            null,
            null,
            "unexpected",
            null,
            true);
    }

    private static string PreferredServerSearchField(SearchResult item)
    {
        var locations = item.FieldLocations;
        if (locations is null || locations.Count == 0)
        {
            return item.MatchedFields?.FirstOrDefault() ?? "note";
        }

        string[] priority =
        [
            "title", "tags", "body", "summary", "overview",
            "record", "analysis", "transcript", "image", "handwriting",
        ];
        foreach (var field in priority)
        {
            var found = locations.FirstOrDefault(location =>
                string.Equals(location.Field, field, StringComparison.Ordinal));
            if (found is not null)
            {
                return found.Field;
            }
        }

        return locations[0].Field;
    }

    private static int? PreferredServerSearchIndex(SearchResult item)
    {
        var field = PreferredServerSearchField(item);
        return item.FieldLocations?
            .FirstOrDefault(location =>
                string.Equals(location.Field, field, StringComparison.Ordinal))
            ?.Index;
    }

    private static string ServerSearchFieldLabel(string field) => field switch
    {
        "title" => "标题",
        "tags" => "标签",
        "body" => "正文",
        "summary" => "总结",
        "overview" => "概览",
        "record" => "完整记录",
        "analysis" => "独立分析",
        "transcript" => "转写",
        "image" => "图片文字",
        "handwriting" => "手写文字",
        _ => "笔记",
    };

    private static string ServerSearchResultLabel(SearchResult item)
    {
        var fields = item.FieldLocations?
            .Select(location => location.Index is { } index && index > 0
                ? $"{location.Label} · 第 {index} 块"
                : location.Label)
            .ToArray()
            ?? item.MatchedFields?.ToArray()
            ?? [];
        var snippet = (item.Snippet ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
        if (snippet.Length > 180)
        {
            snippet = snippet[..180] + "…";
        }
        var fieldText = fields.Length == 0 ? "未标注字段" : string.Join("、", fields);
        var label = $"{item.Title}\n{snippet}\n命中：{fieldText}";
        var sourceStatus = item.SourceState switch
        {
            "pending" => "正在同步",
            "conflict" => "冲突待确认 · 待确认改动",
            "local-cache" => "本机缓存",
            _ => null,
        };
        if (sourceStatus is not null)
        {
            label += $"\n来源：{sourceStatus}";
        }
        // 服务端对没有内容编辑时钟的旧笔记返回 null；行内明示未知，不能把排序回落值当时间。
        return item.UpdatedAt is null ? label + "\n编辑时间未知" : label;
    }

    private static (int Index, int Length)? FirstSearchTerm(string text, string query)
        => query
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(value => (Index: text.IndexOf(value, StringComparison.OrdinalIgnoreCase), Length: value.Length))
            .Where(value => value.Index >= 0)
            .OrderBy(value => value.Index)
            .Select(value => ((int Index, int Length)?)value)
            .FirstOrDefault();

    private async Task RefreshNotesAfterScopeChangeAsync()
    {
        if (_closed)
        {
            return;
        }

        await RefreshNotesAsync(SearchBox.Text);
        await InitializeOrganizationAsync();
    }

    private async void OnNoteSelected(object sender, SelectionChangedEventArgs e)
    {
        if (NotesList.SelectedItem is not NativeNoteListRow row)
        {
            return;
        }

        if (IsOrganizationMultiSelectMode)
        {
            RestoreSelectedNote(_current?.NoteId);
            return;
        }

        if (_current is { } current
            && row.Note.NoteId != current.NoteId
            && HasOpenInlineHandwritingEditor())
        {
            // This must run before the _loading guard: a programmatic
            // selection can arrive while the window is refreshing, and an
            // open draft still must not be abandoned.
            ShowNotice("正文内还有未保存的手写；请先保存或取消，再切换笔记。");
            RestoreSelectedNote(current.NoteId);
            await RestoreSelectedNoteAfterSelectionAsync(current.NoteId);
            return;
        }

        if (_loading)
        {
            return;
        }

        if (row.IsOrganizationDirectoryOnly)
        {
            await OpenOrganizationDirectoryRowAsync(row);
            return;
        }

        if (row.Presentation.IsReadFailure)
        {
            NotesListStatePanel.Visibility = Visibility.Visible;
            NotesListStatePanel.State = PimFeedbackState.Error;
            NotesListStatePanel.Message = row.Presentation.ReadErrorText
                + " 当前内容没有切换；修复文件或重试读取后再打开。";
            NotesListStatePanel.Details = "修复文件后可重新读取当前笔记。";
            NotesListStatePanel.ActionText = string.Empty;
            RestoreSelectedNote(_current?.NoteId);
            return;
        }

        var summary = row.Note;
        if (_finishing)
        {
            RestoreSelectedNote(_current?.NoteId);
            return;
        }

        if (_pendingSearchTarget is null
            || _pendingSearchTarget.LocalNoteId != summary.NoteId)
        {
            _pendingSearchTarget = null;
            SearchTargetNotice.Visibility = Visibility.Collapsed;
            ClearAppliedSearchTarget();
            if (_searchReturnPending)
            {
                _searchReturnPending = false;
                _searchReturnView = null;
                SearchReturnButton.Visibility = Visibility.Collapsed;
            }
        }

        var choice = ++_noteChoiceGeneration;
        if (_current?.NoteId == summary.NoteId)
        {
            CollapseOverlayLibrary();
            return;
        }

        var previousNoteId = _current?.NoteId;
        var selectionGeneration = _cloudUi.BeginNoteSelection();
        var artifactGeneration = _cloudUi.BeginArtifactSelection();
        if (_cloudUi.IsDraftDirty && !ConfirmDiscardCloudDraft("切换笔记"))
        {
            RestoreSelectedNote(previousNoteId);
            RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
            return;
        }

        if (await LoadNoteThroughBarrierAsync(
                summary,
                choice,
                selectionGeneration,
                artifactGeneration,
                previousNoteId))
        {
            CollapseOverlayLibrary();
        }
    }

    private async Task<bool> LoadNoteThroughBarrierAsync(
        LocalNoteSummary summary,
        long choice,
        long selectionGeneration,
        long artifactGeneration,
        Guid? previousNoteId,
        Func<bool>? applyGuard = null)
    {
        await WaitForUploadSettlementAsync(summary.NoteId);
        var lease = _operations.TryBeginOperation();
        if (lease is null)
        {
            RestoreSelectedNote(previousNoteId);
            RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
            ShowNotice("正在结束并保存当前笔记，本次切换未生效。");
            return false;
        }

        var entered = false;
        try
        {
            await lease.EnterSerializedAsync();
            entered = true;
            if (!IsCurrentNoteOpen(choice, selectionGeneration, applyGuard))
            {
                return false;
            }

            if (_operations.IsFinishing)
            {
                RestoreSelectedNote(previousNoteId);
                RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
                ShowNotice("正在结束并保存当前笔记，本次切换未生效。");
                return false;
            }

            if (HasOpenInlineHandwritingEditor())
            {
                ShowNotice("正文内还有未保存的手写；请先保存或取消，再切换笔记。");
                RestoreSelectedNote(previousNoteId);
                await RestoreSelectedNoteAfterSelectionAsync(previousNoteId);
                RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
                return false;
            }

            if (!await SavePendingCoreAsync(() => RetryOpenNoteAsync(summary.NoteId)))
            {
                if (IsCurrentNoteOpen(choice, selectionGeneration, applyGuard))
                {
                    RestoreSelectedNote(previousNoteId);
                    RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
                }
                return false;
            }

            if (!IsCurrentNoteOpen(choice, selectionGeneration, applyGuard))
            {
                return false;
            }

            RestoreSelectedNote(summary.NoteId);
            return await LoadNoteAsync(summary, choice, selectionGeneration, artifactGeneration, applyGuard: applyGuard);
        }
        finally
        {
            if (entered)
            {
                lease.ExitSerialized();
            }

            lease.Dispose();
        }
    }

    private void RestoreSelectedNote(Guid? noteId)
        => ApplySelectedNote(noteId);

    private async Task RestoreSelectedNoteAfterSelectionAsync(Guid? noteId)
    {
        ApplySelectedNote(noteId);
        await Dispatcher.InvokeAsync(
            () => ApplySelectedNote(noteId),
            DispatcherPriority.Loaded);
        if (NotesList.SelectedItem is not NativeNoteListRow selected
            || selected.Note.NoteId != noteId)
        {
            await Dispatcher.InvokeAsync(
                () => ApplySelectedNote(noteId),
                DispatcherPriority.Input);
        }
    }

    private int _selectionRestoreAttempts;
    private int _lastSelectionRestoreIndex = int.MinValue;
    private string _lastSelectionRestoreTarget = "none";

    private void ApplySelectedNote(Guid? noteId)
    {
        _selectionRestoreAttempts++;
        var wasLoading = _loading;
        _loading = true;
        try
        {
            NativeNoteListRow? target = null;
            if (noteId is { } id)
            {
                foreach (var item in NotesList.Items)
                {
                    if (item is NativeNoteListRow row
                        && row.Note.NoteId == id)
                    {
                        target = row;
                        break;
                    }
                }
            }

            var index = target is null
                ? -1
                : NotesList.Items.IndexOf(target);
            _lastSelectionRestoreIndex = index;
            _lastSelectionRestoreTarget = target is null
                ? "none"
                : $"{target.Note.NoteId}@{index}";
            if (target is null)
            {
                NotesList.SelectedItem = null;
                return;
            }

            if (!ReferenceEquals(NotesList.SelectedItem, target))
            {
                NotesList.SelectedItem = null;
                NotesList.SelectedItem = target;
            }

            if (!ReferenceEquals(NotesList.SelectedItem, target))
            {
                NotesList.SelectedIndex = index;
            }
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private async Task<bool> LoadNoteAsync(
        LocalNoteSummary summary,
        long choice,
        long selectionGeneration,
        long artifactGeneration,
        Func<Task>? retry = null,
        Func<bool>? applyGuard = null)
    {
        var previousNoteId = _current?.NoteId;
        var retryOpen = retry ?? (() => RetryOpenNoteAsync(summary.NoteId));
        ShowEditorLoading("正在打开笔记…", "正在读取正文、内容和本机材料。");
        LocalNoteDocument note;
        try
        {
            note = await _store.LoadAsync(summary.NoteId);
        }
        catch (Exception ex)
        {
            if (IsCurrentNoteOpen(choice, selectionGeneration, applyGuard))
            {
                RestoreSelectedNote(previousNoteId);
                if (previousNoteId is null)
                {
                    ShowEditorError(
                        "无法打开这篇笔记",
                        "原笔记没有被改动。可以重试读取。",
                        retryOpen,
                        NativeNoteFailure.Describe("打开笔记", ex));
                }
                else
                {
                    ShowDocument();
                }

                ShowFailure("打开笔记失败；原笔记没有被改动", ex, retryOpen);
            }
            else
            {
                RestoreEditorAfterAbandonedOpen();
            }

            RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
            return false;
        }

        while (IsCurrentNoteOpen(choice, selectionGeneration, applyGuard))
        {
            var title = TitleBox.Text;
            var markdown = GetDocumentMarkdown();
            if (!await SavePendingCoreAsync(retryOpen))
            {
                if (IsCurrentNoteOpen(choice, selectionGeneration, applyGuard))
                {
                    RestoreSelectedNote(previousNoteId);
                }

                RestoreEditorAfterAbandonedOpen();
                RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
                return false;
            }

            if (string.Equals(title, TitleBox.Text, StringComparison.Ordinal)
                && string.Equals(markdown, GetDocumentMarkdown(), StringComparison.Ordinal))
            {
                break;
            }
        }

        if (!IsCurrentNoteOpen(choice, selectionGeneration, applyGuard))
        {
            RestoreEditorAfterAbandonedOpen();
            RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
            return false;
        }

        _saveTimer.Stop();
        _cloudUi.ClearDraft();
        CloudResultBox.IsEnabled = true;
        _loading = true;
        try
        {
            SaveStateText.Text = "正在读取笔记内容…";
            _current = note;
            TitleBox.Text = note.Title;
            SetDocumentFlow(note.Markdown);
            RestoreSelectedNote(note.NoteId);
            UpdateMaterials();
            ShowDocument();
            if (_noteCreation.NoteId == note.NoteId)
            {
                _noteCreation.NoteId = null;
            }
        }
        finally
        {
            _loading = false;
        }

        try
        {
            await RefreshNoteDetailsAsync(note, selectionGeneration);
        }
        catch (Exception ex)
        {
            if (IsCurrentNoteOpen(choice, selectionGeneration, applyGuard))
            {
                ShowFailure(
                    "笔记已打开，但同步状态暂未刷新",
                    ex,
                    () => RetryRefreshLoadedNoteAsync(
                        note.NoteId,
                        note.CurrentVersionId,
                        selectionGeneration));
            }
        }
        finally
        {
            RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
        }

        return true;
    }

    private void RestoreEditorAfterAbandonedOpen()
    {
        if (_closed || _closing)
        {
            return;
        }

        if (_current is null)
        {
            ShowEditorEmpty();
        }
        else
        {
            ShowDocument();
        }
    }

    private async Task RefreshNoteDetailsAsync(LocalNoteDocument note, long selectionGeneration)
    {
        ResetProcessingStatus("正在读取服务端处理状态…");
        if (IsCurrentNoteSelection(selectionGeneration, note.NoteId))
        {
            await RefreshCloudVersionsAsync(showErrors: false, selectionGeneration);
            await RefreshProcessingStatusAsync(showErrors: false, selectionGeneration);
            await RefreshCloudResultsAsync(showErrors: false, selectionGeneration);
        }

        if (!_closed && !_closing && IsCurrentNoteSelection(selectionGeneration, note.NoteId))
        {
            SaveStateText.Text = note.IsLocalPayloadCleaned
                ? "本机材料副本已清理，可从服务器目录恢复副本"
                : "已加载笔记内容";
            ApplyPendingSearchTarget(note);
            ClearNotice();
        }
    }

    private async Task RetryRefreshLoadedNoteAsync(
        Guid noteId,
        Guid versionId,
        long selectionGeneration)
    {
        if (_current?.NoteId != noteId || _current.CurrentVersionId != versionId)
        {
            return;
        }

        try
        {
            await RefreshNoteDetailsAsync(_current, selectionGeneration);
        }
        catch (Exception ex)
        {
            if (selectionGeneration == _cloudUi.NoteGeneration)
            {
                ShowFailure(
                    "笔记已打开，但内容信息仍未能刷新",
                    ex,
                    () => RetryRefreshLoadedNoteAsync(noteId, versionId, selectionGeneration));
            }
        }
    }

    private async Task RetryOpenNoteAsync(Guid noteId)
    {
        var summary = FindNoteRow(noteId);
        if (summary is null)
        {
            await RefreshNotesAsync(SearchBox.Text);
            return;
        }

        var choice = ++_noteChoiceGeneration;
        var selectionGeneration = _cloudUi.BeginNoteSelection();
        var artifactGeneration = _cloudUi.BeginArtifactSelection();
        var previousNoteId = _current?.NoteId;
        RestoreSelectedNote(summary.Note.NoteId);
        await LoadNoteThroughBarrierAsync(
            summary.Note,
            choice,
            selectionGeneration,
            artifactGeneration,
            previousNoteId);
    }

    private void OnEditorChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || _current is null || _closing || _finishing)
        {
            return;
        }

        if (ReferenceEquals(sender, TitleBox))
        {
            RevalidateAppliedSearchTargetAfterTitleEdit();
        }
        UpdateWindowChrome();
        SaveStateText.Text = "正在等待本机自动保存…";
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private async void OnSaveTimer(object? sender, EventArgs e)
    {
        _saveTimer.Stop();
        await SavePendingAsync();
    }

    private async void OnSaveNote(object sender, RoutedEventArgs e)
    {
        if (_current is null || _loading || _finishing || _closing)
        {
            return;
        }

        await SavePendingAsync();
    }

    private void AttachTouchKeyboardEvents()
    {
        if (_touchKeyboardInputPane is not null)
        {
            return;
        }

        var windowHandle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (windowHandle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            _touchKeyboardInputPane = InputPaneInterop.GetForWindow(windowHandle);
            _touchKeyboardInputPane.Showing += OnTouchKeyboardShowing;
            _touchKeyboardInputPane.Hiding += OnTouchKeyboardHiding;
        }
        catch (COMException)
        {
            _touchKeyboardInputPane = null;
            Services.Logger.Info("Touch keyboard occlusion events are unavailable for this notes window.");
        }
    }

    private void OnTouchKeyboardShowing(
        InputPane sender,
        InputPaneVisibilityEventArgs args)
    {
        // InputPane reports the occluded area in window-client DIPs.
        var rect = args.OccludedRect;
        ApplySystemTouchKeyboardOcclusion(
            new Rect(rect.X, rect.Y, rect.Width, rect.Height));
    }

    private void OnTouchKeyboardHiding(
        InputPane sender,
        InputPaneVisibilityEventArgs args)
        => ApplySystemTouchKeyboardOcclusion(Rect.Empty);

    private void ApplySystemTouchKeyboardOcclusion(Rect windowClientRect)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                new Action(() => ApplySystemTouchKeyboardOcclusion(windowClientRect)));
            return;
        }

        _touchKeyboardOcclusion.RefreshFromSystem(windowClientRect);
        UpdateTouchKeyboardDock();
        if (HasKeyboardDockOcclusion(_touchKeyboardOcclusion.Current))
        {
            QueueFocusedEditorReveal();
        }
    }

    internal void SetTouchKeyboardOcclusionForTest(Rect? windowClientRect)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                new Action(() => SetTouchKeyboardOcclusionForTest(windowClientRect)));
            return;
        }

        _touchKeyboardOcclusion.SetTestOverride(windowClientRect);
        UpdateTouchKeyboardDock();
        if (HasKeyboardDockOcclusion(_touchKeyboardOcclusion.Current))
        {
            QueueFocusedEditorReveal();
        }
    }

    internal bool FocusedEditorRevealQueuedForTest => _focusedEditorRevealQueued;

    private void UpdateTouchKeyboardDock()
    {
        if (EditorActionDock.Visibility != Visibility.Visible
            || !HasKeyboardDockOcclusion(_touchKeyboardOcclusion.Current)
            || !EditorColumnGrid.IsLoaded
            || EditorColumnGrid.ActualWidth <= 0
            || EditorColumnGrid.ActualHeight <= 0)
        {
            EditorActionDock.Margin = new Thickness(0);
            return;
        }

        var editorOrigin = EditorColumnGrid.TranslatePoint(new Point(0, 0), this);
        var editorBoundsInWindow = new Rect(
            editorOrigin,
            new System.Windows.Size(
                EditorColumnGrid.ActualWidth,
                EditorColumnGrid.ActualHeight));
        var inset = CalculateKeyboardDockInset(
            editorBoundsInWindow,
            _touchKeyboardOcclusion.Current);
        EditorActionDock.Margin = new Thickness(0, 0, 0, inset);
    }

    private void RefreshTouchKeyboardDock()
    {
        if (_touchKeyboardInputPane is { } inputPane)
        {
            var rect = inputPane.OccludedRect;
            _touchKeyboardOcclusion.RefreshFromSystem(new Rect(
                rect.X,
                rect.Y,
                rect.Width,
                rect.Height));
        }

        UpdateTouchKeyboardDock();
        if (HasKeyboardDockOcclusion(_touchKeyboardOcclusion.Current))
        {
            QueueFocusedEditorReveal();
        }
    }

    private static bool HasKeyboardDockOcclusion(Rect occlusionBounds)
        // InputPane uses Top == 0 when the app is not occluded and Height == 0
        // for a floating keyboard without docked client-area occlusion.
        => !occlusionBounds.IsEmpty
            && occlusionBounds.Width > 0
            && occlusionBounds.Height > 0
            && occlusionBounds.Top > 0;

    internal static double CalculateKeyboardDockInset(
        Rect editorBounds,
        Rect occlusionBounds)
    {
        if (editorBounds.IsEmpty || !HasKeyboardDockOcclusion(occlusionBounds))
        {
            return 0;
        }

        var horizontalOverlap = Math.Min(editorBounds.Right, occlusionBounds.Right)
            - Math.Max(editorBounds.Left, occlusionBounds.Left);
        var verticalOverlap = Math.Min(editorBounds.Bottom, occlusionBounds.Bottom)
            - Math.Max(editorBounds.Top, occlusionBounds.Top);
        if (horizontalOverlap <= 0 || verticalOverlap <= 0)
        {
            return 0;
        }

        return Math.Max(
            0,
            editorBounds.Bottom - Math.Max(editorBounds.Top, occlusionBounds.Top));
    }

    private void OnKeyboardFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (HasKeyboardDockOcclusion(_touchKeyboardOcclusion.Current)
            && e.NewFocus is TextBox editor
            && IsNativeNoteTextEditor(editor))
        {
            QueueFocusedEditorReveal();
        }
    }

    private bool IsNativeNoteTextEditor(TextBox editor)
        => ReferenceEquals(editor, TitleBox)
            || _flowEditors.Values.Contains(editor);

    private void QueueFocusedEditorReveal()
    {
        if (_focusedEditorRevealQueued)
        {
            return;
        }

        _focusedEditorRevealQueued = true;
        Dispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new Action(() =>
            {
                _focusedEditorRevealQueued = false;
                KeepFocusedEditorVisible();
            }));
    }

    private void KeepFocusedEditorVisible()
    {
        if (_closed
            || DocumentScroll.Visibility != Visibility.Visible
            || DocumentScroll.ViewportHeight <= 0
            || Keyboard.FocusedElement is not TextBox editor
            || !IsNativeNoteTextEditor(editor))
        {
            return;
        }

        var caretRect = editor.GetRectFromCharacterIndex(editor.CaretIndex);
        if (caretRect.IsEmpty && editor.CaretIndex > 0)
        {
            caretRect = editor.GetRectFromCharacterIndex(editor.CaretIndex - 1);
        }

        if (caretRect.IsEmpty)
        {
            editor.BringIntoView();
            return;
        }

        var caretInViewport = editor
            .TransformToAncestor(DocumentScroll)
            .TransformBounds(caretRect);
        const double edgePadding = 8;
        var visibleBottom = DocumentScroll.ViewportHeight - edgePadding;
        if (caretInViewport.Bottom > visibleBottom)
        {
            DocumentScroll.ScrollToVerticalOffset(
                DocumentScroll.VerticalOffset
                + caretInViewport.Bottom
                - visibleBottom);
        }
        else if (caretInViewport.Top < edgePadding)
        {
            DocumentScroll.ScrollToVerticalOffset(
                Math.Max(
                    0,
                    DocumentScroll.VerticalOffset
                    + caretInViewport.Top
                    - edgePadding));
        }
    }

    private async void OnAddPhoto(object sender, RoutedEventArgs e)
    {
        if (_current is null || _finishing || _materialImportInFlight)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选择照片材料",
            Filter = "照片|*.png;*.jpg;*.jpeg|所有文件|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await ImportFilesAsync(dialog.FileNames, LocalNoteMaterialKind.Photo);
    }

    private async void OnAddRecording(object sender, RoutedEventArgs e)
    {
        if (_current is null || _finishing || _materialImportInFlight)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "添加已有音频材料",
            Filter = "录音音频|*.wav;*.opus;*.ogg|WAV 音频|*.wav|Opus/Ogg 音频|*.opus;*.ogg|所有音频/文件|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await ImportFilesAsync(dialog.FileNames, LocalNoteMaterialKind.Recording);
    }

    private async void OnImportPackage(object sender, RoutedEventArgs e)
    {
        if (_finishing)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "导入 PIM 笔记包",
            Filter = "PIM 笔记包|*.pimnote.zip|ZIP 压缩包|*.zip",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            await TryRunNoteOperationAsync(
                async () =>
                {
                    if (!await SavePendingCoreAsync())
                    {
                        return;
                    }

                    var imported = await _store.ImportAsync(dialog.FileName);
                    await RefreshNotesAsync();
                    NotesList.SelectedItem = FindNoteRow(imported.NoteId);
                    SaveStateText.Text =
                        $"已导入笔记包，{imported.Materials.Count} 项材料已校验";
                },
                "正在结束并保存当前笔记，笔记包导入未开始。");
        }
        catch (Exception ex)
        {
            ShowFailure("导入笔记包失败；原笔记库未切换", ex);
        }
    }

    private async void OnAddHandwriting(object sender, RoutedEventArgs e)
    {
        if (_current is null || _finishing)
        {
            return;
        }

        if (_materialImportInFlight)
        {
            ShowNotice("正在导入材料；请等待导入完成后再手写。");
            return;
        }

        if (HasOpenInlineHandwritingEditor() || _inlineHandwritingOpenInFlight > 0)
        {
            ShowNotice("正文内还有未保存的手写；请先保存或取消。");
            return;
        }

        if (_current.IsServerSourceReadOnly)
        {
            ShowNotice("服务器混排原件当前只读；不能在本机新增笔迹。");
            return;
        }

        var insertionPoint = CaptureInlineInsertionPoint();
        BeginInsertInlineHandwriting(insertionPoint);
    }

    private (InlineHandwritingEditor Editor, ContentControl Host) BeginInsertInlineHandwriting(
        NativeNoteInsertionPoint insertionPoint)
    {
        var placement = PrepareInlineHandwritingDraftPlacement(insertionPoint);
        var host = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        var editor = new InlineHandwritingEditor(
            null,
            InlineHandwritingAvailableWidth);
        editor.SaveRequested += async (_, capture) =>
        {
            editor.SetBusy(true, "正在把正文内手写写入本机内容…");
            try
            {
                await SaveNewInlineHandwritingAsync(
                    capture,
                    editor,
                    host,
                    insertionPoint);
            }
            catch (Exception ex)
            {
                editor.SetBusy(false, "保存失败，笔迹仍保留在正文内。");
                ShowFailure("正文内手写未能保存；原内容未修改", ex);
            }
        };
        editor.CancelRequested += (_, _) =>
        {
            DocumentFlowPanel.Children.Remove(host);
            RestoreInlineHandwritingDraftPlacement(placement);
            ApplyEditorInteractionState();
        };
        host.Content = editor;
        InsertInlineHandwritingHost(host, placement);
        ApplyEditorInteractionState();
        host.BringIntoView();
        editor.Focus();
        return (editor, host);
    }

    private async Task SaveNewInlineHandwritingAsync(
        HandwritingCapture capture,
        InlineHandwritingEditor editor,
        ContentControl host,
        NativeNoteInsertionPoint insertionPoint)
    {
        if (_current is null)
        {
            return;
        }

        var noteId = _current.NoteId;
        var noteGeneration = _cloudUi.NoteGeneration;
        var account = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        var committed = false;
        try
        {
            var started = await RunInlineHandwritingOperationAsync(
                async () =>
                {
                    if (!await SavePendingCoreAsync()
                        || !IsHandwritingSourceCurrent(
                            noteId,
                            noteGeneration,
                            account,
                            accountGeneration)
                        || _current is null)
                    {
                        return;
                    }

                    var fence = CaptureHandwritingFence(_current);
                    var insertionOffset = ResolveInlineInsertionOffset(
                        insertionPoint);
                    var displaySize = new NativeNoteBlockSize(
                        capture.Width,
                        capture.Height);
                    using var png = new MemoryStream(capture.PngBytes, writable: false);
                    var added = await _store.AddHandwritingAsync(
                        noteId,
                        png,
                        capture.VectorJson,
                        $"正文手写 {DateTime.Now:MM-dd HHmmss}",
                        capture.Width,
                        capture.Height,
                        expectedCurrentVersionId: fence.VersionId,
                        insertMarkerAtIndex: insertionOffset,
                        markerWidth: displaySize.Width,
                        markerHeight: displaySize.Height);
                    if (!IsHandwritingSourceCurrent(
                            noteId,
                            noteGeneration,
                            account,
                            accountGeneration))
                    {
                        return;
                    }

                    _current = added;
                    var savedFence = fence with { VersionId = _current.CurrentVersionId };
                    if (!IsHandwritingFenceCurrent(savedFence))
                    {
                        return;
                    }

                    SetDocumentFlow(_current.Markdown);
                    UpdateMaterials(rebuildFlow: false);
                    committed = true;
                    await RefreshNotesAsync(
                        SearchBox.Text,
                        () => IsHandwritingFenceCurrent(savedFence));
                    if (!IsHandwritingFenceCurrent(savedFence))
                    {
                        return;
                    }

                    SaveStateText.Text = "正文内手写墨迹与 PNG 已保存";
                },
                "正在结束并保存当前笔记，正文内手写未写入。");
            if (started && committed)
            {
                host.Content = null;
            }
            else
            {
                editor.SetBusy(false, InlineHandwritingNotSavedMessage());
            }
        }
        catch (Exception ex) when (IsHandwritingSourceCurrent(
            noteId,
            noteGeneration,
            account,
            accountGeneration))
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    internal async Task LoadNoteForTestAsync(Guid noteId)
    {
        var started = await _operations.TryRunExclusiveAsync(async () =>
        {
            var note = await _store.LoadAsync(noteId);
            _loading = true;
            try
            {
                _current = note;
                TitleBox.Text = note.Title;
                SetDocumentFlow(note.Markdown);
                RestoreSelectedNote(note.NoteId);
                UpdateMaterials(rebuildFlow: false);
                ShowDocument();
            }
            finally
            {
                _loading = false;
            }
        });
        if (!started)
        {
            throw new InvalidOperationException("当前笔记正在结束，测试无法加载指定笔记。");
        }
    }

    internal async Task AwaitInitializationForTestAsync()
    {
        await EnsureInitialLibraryLoadAsync();
    }

    internal IReadOnlyList<TextBox> FlowEditorsForTest()
        => _flowEditors.Values.ToArray();

    internal LocalNoteDocument? CurrentNoteForTest => _current;

    internal IReadOnlyList<UIElement> DocumentFlowChildrenForTest()
        => DocumentFlowPanel.Children.Cast<UIElement>().ToArray();

    internal ContentControl? InlineHandwritingHostForTest(Guid materialId)
        => FindInlineHandwritingHost(materialId);

    internal IReadOnlyList<HandwritingResizeHandle> InlineHandwritingResizeHandlesForTest()
        => FindVisualChildren<HandwritingResizeHandle>(DocumentFlowPanel).ToArray();

    internal InlineHandwritingEditor? InlineHandwritingEditorForTest()
        => FindVisualChildren<InlineHandwritingEditor>(DocumentFlowPanel)
            .FirstOrDefault();

    internal bool HasOpenInlineHandwritingEditorForTest()
        => HasOpenInlineHandwritingEditor();

    internal double InlineHandwritingAvailableWidthForTest()
        => InlineHandwritingAvailableWidth();

    internal void StopAutoSaveTimerForTest()
        => _saveTimer.Stop();

    internal NativeNoteInsertionPoint CaptureInlineInsertionPointForTest()
        => CaptureInlineInsertionPoint();

    internal void SetFlowCaretForTest(string blockId, int caretIndex)
    {
        if (FindFlowEditor(blockId) is not { } editor)
        {
            throw new InvalidOperationException($"正文块 {blockId} 不存在。");
        }

        editor.Focus();
        editor.SelectionStart = Math.Clamp(caretIndex, 0, editor.Text.Length);
        editor.SelectionLength = 0;
        UpdateActiveFlowCaret(blockId, editor);
    }

    internal (
        InlineHandwritingEditor Editor,
        ContentControl Host,
        NativeNoteInsertionPoint InsertionPoint) InsertNewInlineHandwritingForTest()
    {
        var insertionPoint = CaptureInlineInsertionPoint();
        var (editor, host) = BeginInsertInlineHandwriting(insertionPoint);
        return (editor, host, insertionPoint);
    }

    internal Task SaveNewInlineHandwritingForTestAsync(
        HandwritingCapture capture,
        InlineHandwritingEditor editor,
        ContentControl host,
        NativeNoteInsertionPoint insertionPoint)
        => SaveNewInlineHandwritingAsync(
            capture,
            editor,
            host,
            insertionPoint);

    internal Task<bool> SaveInlineHandwritingForTestAsync(
        LocalNoteMaterial material,
        HandwritingCapture capture,
        HandwritingEditFence fence)
        => SaveInlineHandwritingAsync(material, capture, fence);

    private string InlineHandwritingNotSavedMessage()
        => _operations.IsFinishing
            ? "未保存：结束流程正在进行，笔迹仍保留在正文内，请稍后重试。"
            : "未保存：笔迹仍保留在正文内，请按提示处理后再试。";

    private async void OnEditHandwriting(object sender, RoutedEventArgs e)
    {
        if (_finishing
            || _current is null
            || MaterialsList.SelectedItem is not LocalNoteMaterial selected
            || selected.Kind != LocalNoteMaterialKind.Handwriting)
        {
            MessageBox.Show(this, "请先选择一项手写材料。", "编辑手写", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_current.IsServerSourceReadOnly)
        {
            MessageBox.Show(this, "服务器混排原件当前为只读，不能在本机编辑笔迹。", "编辑手写", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await OpenInlineHandwritingEditorAsync(selected);
    }

    private async void OnDeleteHandwriting(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            MessageBox.Show(this, "请先选择或新建一篇可编辑的本机笔记。", "删除手写",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MaterialsList.SelectedItem is not LocalNoteMaterial selected)
        {
            MessageBox.Show(this, "请先在材料列表选择要删除的手写预览（.png）。", "删除手写",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (selected.Kind == LocalNoteMaterialKind.HandwritingSource)
        {
            MessageBox.Show(
                this,
                "所选材料是笔迹源，不能单独删除；请选择与它配对的 PNG 预览。",
                "删除手写",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (selected.Kind != LocalNoteMaterialKind.Handwriting)
        {
            MessageBox.Show(
                this,
                "所选材料不是手写预览；删除手写不会删除照片、录音或其他材料。请改选 PNG 手写预览。",
                "删除手写",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (_current.IsServerSourceReadOnly)
        {
            MessageBox.Show(this, "服务器混排原件当前为只读，不能删除手写材料。", "删除手写",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        LocalNoteMaterial source;
        try
        {
            source = LocalInkMaterialPairing.ResolveSource(selected.MaterialId, _current.Materials);
        }
        catch (InvalidDataException ex)
        {
            MessageBox.Show(
                this,
                "所选手写预览没有唯一配对的笔迹源，已拒绝删除。请刷新材料列表后重试。",
                "删除手写",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show(
                this,
                $"从当前内容移除手写「{selected.DisplayName}」及其笔迹源？\n\n"
                + "这会创建新的内容；照片、录音和其他手写材料仍会保留。",
                "删除手写材料",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        var previewMaterialId = selected.MaterialId;
        var sourceMaterialId = source.MaterialId;
        try
        {
            await TryRunNoteOperationAsync(
                () => DeleteHandwritingAsync(previewMaterialId, sourceMaterialId),
                "正在结束并保存当前笔记，手写删除未执行。");
        }
        catch (Exception ex)
        {
            ShowFailure("手写材料未能删除；当前内容仍保留该材料", ex);
        }
    }

    private async Task DeleteHandwritingAsync(Guid previewMaterialId, Guid sourceMaterialId)
    {
        if (!await SavePendingCoreAsync()
            || _current is null)
        {
            return;
        }

        var note = _current;
        var noteId = note.NoteId;
        var selectionGeneration = _cloudUi.NoteGeneration;
        var account = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        var selectionFence = _materialSelection.Capture(previewMaterialId);
        var deleteCommitted = false;
        try
        {
            if (!IsHandwritingSourceCurrent(noteId, selectionGeneration, account, accountGeneration))
            {
                ShowHandwritingDeleteNotApplied("删除未执行：当前笔记或账号已变化，请重新打开目标笔记后重试。");
                return;
            }

            if (!selectionFence.IsCurrent(
                    MaterialsList.SelectedItem as LocalNoteMaterial,
                    _materialSelection.Generation))
            {
                ShowHandwritingDeleteNotApplied("删除未执行：材料选择已变化，请重新确认要删除的手写。");
                return;
            }

            if (!TrySelectHandwritingPair(previewMaterialId, sourceMaterialId))
            {
                ShowHandwritingDeleteNotApplied(
                    "删除未执行：保存正文后，所选手写预览或笔迹源已不在当前内容；请重新选择后再试。");
                return;
            }

            var fence = new HandwritingEditFence(
                note.NoteId,
                note.CurrentVersionId,
                selectionGeneration,
                account,
                accountGeneration);
            var saved = await _store.RemoveHandwritingAsync(
                note.NoteId,
                previewMaterialId,
                expectedCurrentVersionId: fence.VersionId);
            deleteCommitted = true;
            if (!IsHandwritingFenceCurrent(fence))
            {
                if (!_closed)
                {
                    ShowHandwritingDeleteNotApplied(
                        "手写材料已从原笔记移除，但窗口状态已变化；请重新加载该笔记确认。");
                }

                return;
            }

            _inlineHandwritingSessions.Remove(previewMaterialId);
            if (_selectedInlineHandwritingMaterialId == previewMaterialId)
            {
                _selectedInlineHandwritingMaterialId = null;
            }

            _current = saved;
            var savedFence = fence with { VersionId = saved.CurrentVersionId };
            MaterialsList.SelectedItem = null;
            UpdateMaterials();
            await RefreshNotesAsync(SearchBox.Text, () => IsHandwritingFenceCurrent(savedFence));
            if (!IsHandwritingFenceCurrent(savedFence))
            {
                if (!_closed)
                {
                    ShowHandwritingDeleteNotApplied(
                        "手写材料已从当前内容移除，但刷新过程中窗口状态已变化；请重新加载笔记确认。");
                }

                return;
            }

            SaveStateText.Text = "已移除所选手写材料；其他设备仍保留云端内容";
        }
        catch (Exception ex)
        {
            if (deleteCommitted)
            {
                if (!_closed)
                {
                    ShowFailure(
                        "手写材料已从当前内容移除，但笔记列表刷新失败；请重新加载笔记确认",
                        ex);
                }
            }
            else if (IsHandwritingSourceCurrent(noteId, selectionGeneration, account, accountGeneration))
            {
                ShowFailure("手写材料未能删除；当前内容仍保留该材料", ex);
            }
        }
    }

    private bool TrySelectHandwritingPair(Guid previewMaterialId, Guid sourceMaterialId)
    {
        if (_current is null)
        {
            return false;
        }

        var preview = _current.Materials.FirstOrDefault(material =>
            material.MaterialId == previewMaterialId
            && material.Kind == LocalNoteMaterialKind.Handwriting);
        if (preview is null)
        {
            return false;
        }

        LocalNoteMaterial pairedSource;
        try
        {
            pairedSource = LocalInkMaterialPairing.ResolveSource(previewMaterialId, _current.Materials);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        if (pairedSource.MaterialId != sourceMaterialId)
        {
            return false;
        }

        return _materialBinding.Select(previewMaterialId);
    }

    private void ShowHandwritingDeleteNotApplied(string message)
    {
        SaveStateText.Text = message;
        MessageBox.Show(
            this,
            message,
            "删除手写",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private bool IsHandwritingSourceCurrent(
        Guid noteId,
        long selectionGeneration,
        CloudNoteAccountScope? account,
        long accountGeneration)
        => _current?.NoteId == noteId
           && !_closed
           && selectionGeneration == _cloudUi.NoteGeneration
           && account == _cloud.CurrentAccountScope
           && accountGeneration == _cloud.AccountGeneration;

    private bool IsHandwritingFenceCurrent(HandwritingEditFence fence)
        => fence.IsCurrent(
            _current?.NoteId,
            _current?.CurrentVersionId,
            _cloudUi.NoteGeneration,
            _cloud.CurrentAccountScope,
            _cloud.AccountGeneration,
            _closed);

    private static async Task<byte[]> ReadVerifiedMaterialAsync(LocalNoteMaterialFile file, long maxBytes)
    {
        var material = file.Material;
        if (material.Length is <= 0 || material.Length > maxBytes || material.Length > int.MaxValue)
        {
            throw new InvalidDataException($"材料超过安全读取上限：{material.DisplayName}");
        }

        await using var stream = new FileStream(
            file.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != material.Length)
        {
            throw new InvalidDataException($"材料长度与固定清单不一致：{material.DisplayName}");
        }

        var bytes = new byte[(int)material.Length];
        await stream.ReadExactlyAsync(bytes);
        if (stream.ReadByte() != -1
            || !string.Equals(
                Convert.ToHexString(SHA256.HashData(bytes)),
                material.ContentSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"材料摘要校验失败：{material.DisplayName}");
        }

        return bytes;
    }


    private async void OnFinishNote(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            MessageBox.Show(
                this,
                "请先选择或新建一篇笔记。",
                "结束记录",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (HasOpenInlineHandwritingEditor())
        {
            ShowNotice("正文内还有未保存的手写；请先保存或取消，再结束记录。");
            return;
        }

        var noteId = _current.NoteId;
        var choice = _noteChoiceGeneration;
        if (!_confirm(
                "结束这次记录？\n\n"
                + "会先停止当前录音，并把最新正文和材料保存为本机内容。"
                + "如果已开启当前账号和服务器的完整材料自动上传授权，封口后完整固定材料会加入后台上传队列，离线时保留并等待联网。"
                + "本次不会自动启动转写或模型任务。",
                "结束这次记录",
                MessageBoxImage.Question))
        {
            return;
        }

        if (_current?.NoteId == noteId && IsCurrentNoteChoice(choice))
        {
            await FinishCurrentNoteAsync(noteId, choice);
        }
    }

    internal Task FinishCurrentNoteForTestAsync()
        => _current is { } note
            ? FinishCurrentNoteAsync(note.NoteId, _noteChoiceGeneration)
            : Task.CompletedTask;

    private async Task FinishCurrentNoteAsync(Guid expectedNoteId, long expectedChoice)
    {
        if (_current?.NoteId != expectedNoteId
            || !IsCurrentNoteChoice(expectedChoice)
            || _finishing)
        {
            return;
        }

        if (HasOpenInlineHandwritingEditor())
        {
            ShowNotice("正文内还有未保存的手写；请先保存或取消，再结束记录。");
            return;
        }

        _finishing = true;
        _saveTimer.Stop();
        ApplyEditorInteractionState();
        var automaticUploadQueued = false;
        string? automaticUploadError = null;
        Guid? sealedRecordingVersionId = null;
        NativeNoteFinishResult result;
        try
        {
            result = await _operations.FinishAsync(async () =>
            {
                if (_current?.NoteId != expectedNoteId
                    || !IsCurrentNoteChoice(expectedChoice))
                {
                    throw new InvalidOperationException("结束确认已失效；当前笔记或录音归属已经变化。请在当前笔记重新结束记录。");
                }

                if (_recording.IsRecording)
                {
                    if (_recording.CurrentNoteId != _current.NoteId)
                    {
                        throw new InvalidOperationException(
                            "当前录音属于另一篇笔记。请先切回那篇笔记结束后再结束本篇；"
                            + "本篇正文仍保留在窗口中。");
                    }

                    var previousMaterialIds = _current.Materials
                        .Select(material => material.MaterialId)
                        .ToHashSet();
                    var recording = await _recording.StopAsync();
                    if (recording is null)
                    {
                        RecordingStatusText.Text = "本段没有生成可用音频，继续保存正文。";
                    }
                    else
                    {
                        _current = recording.Note;
                        sealedRecordingVersionId = recording.VersionId;
                        automaticUploadQueued = recording.AutomaticUploadQueued;
                        automaticUploadError = recording.AutomaticUploadError;
                        var recordingMaterialIds = recording.Note.Materials
                            .Where(material => !previousMaterialIds.Contains(material.MaterialId))
                            .Where(material => material.Kind is LocalNoteMaterialKind.Recording
                                or LocalNoteMaterialKind.RecordingSegment)
                            .GroupBy(material => material.RecordingId ?? material.MaterialId)
                            .Select(group => group
                                .OrderBy(material => material.RecordingSegment ?? 1)
                                .ThenBy(material => material.RecordingChunkIndex ?? 1)
                                .First()
                                .MaterialId)
                            .ToArray();
                        SetMarkdownWithInsertedMarkers(recordingMaterialIds);
                        RecordingStatusText.Text =
                            $"本段录音 {NativeNotePresentation.RecordingClock(recording.Wave.Duration)} 已保存到本机。";
                    }
                }

                var noteId = _current.NoteId;
                var finishedTitle = TitleBox.Text;
                var finishedMarkdown = GetDocumentMarkdown();
                var finishedNote = sealedRecordingVersionId == _current.CurrentVersionId
                    && _current.CurrentVersionId != Guid.Empty
                    && string.Equals(_current.Title, finishedTitle, StringComparison.Ordinal)
                    && string.Equals(_current.Markdown, finishedMarkdown, StringComparison.Ordinal)
                    ? _current
                    : await _store.FinalizeAsync(noteId, finishedTitle, finishedMarkdown);
                _current = finishedNote;
                UpdateMaterials();
                UpdateWindowChrome();
                ShowDocument();
                RecordingStatusText.Text = automaticUploadQueued
                    ? "本次记录已结束；封口录音已加入后台自动上传队列。"
                    : automaticUploadError is not null
                        ? $"本次记录已结束；自动上传暂未启动：{automaticUploadError}"
                        : "本次记录已结束；可继续补录或手动上传。";
                ClearNotice();

                await RefreshNotesAsync(SearchBox.Text);
                SaveStateText.Text = NativeNotePresentation.SessionFinished();
                var hasNewerEdits = !string.Equals(TitleBox.Text, finishedNote.Title, StringComparison.Ordinal)
                    || !string.Equals(GetDocumentMarkdown(), finishedNote.Markdown, StringComparison.Ordinal);
                if (hasNewerEdits)
                {
                    SaveStateText.Text += " 当前窗口仍有新的未保存修改。";
                    _saveTimer.Start();
                }
            });
        }
        finally
        {
            _finishing = false;
            if (_current is not null)
            {
                UpdateMaterials();
            }
            else
            {
                FinishButton.IsEnabled = false;
            }

            ApplyEditorInteractionState();
        }

        if (!result.Started)
        {
            return;
        }

        if (!result.Succeeded)
        {
            if (result.Failure is InvalidOperationException failure
                && failure.Message.StartsWith("结束确认已失效", StringComparison.Ordinal))
            {
                ShowNotice(failure.Message);
                return;
            }

            RecordingStatusText.Text = "结束未完成；正文仍保留在窗口中";
            ShowFailure(
                "结束记录失败；正文仍保留在窗口中，可以重试",
                result.Failure ?? new InvalidOperationException("结束流程未能完成。"),
                () => FinishCurrentNoteAsync(expectedNoteId, expectedChoice));
        }
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_current is null || _finishing)
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出笔记包",
            Filter = "PIM 笔记包|*.pimnote.zip",
            FileName = MakeExportName(_current.Title),
            AddExtension = true,
            DefaultExt = ".pimnote.zip",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            await TryRunNoteOperationAsync(
                async () =>
                {
                    if (!await SavePendingCoreAsync() || _current is null)
                    {
                        return;
                    }

                    var result = await _store.ExportAsync(
                        _current.NoteId,
                        _current.CurrentVersionId,
                        dialog.FileName);
                    MessageBox.Show(
                        $"笔记包已导出，包含正文和 {result.Materials.Count} 项原始材料。",
                        "笔记包已导出",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                },
                "正在结束并保存当前笔记，导出未开始。");
        }
        catch (Exception ex)
        {
            ShowFailure("导出失败；原笔记与材料未修改", ex);
        }
    }

    private async void OnToggleRecording(object sender, RoutedEventArgs e)
    {
        StopTranscriptPlayback(deleteWave: true);
        await ToggleRecordingAsync();
    }

    private async void OnAddRecordingMarker(object sender, RoutedEventArgs e)
    {
        var state = _recording.CurrentState;
        if (state.RecordingId is { } recordingId)
        {
            await BeginRecordingMarkerAsync(recordingId, state.RecordedSamples);
        }
    }

    internal async Task<bool> SaveCurrentDraftBeforeStopAsync()
    {
        if (_recording.IsRecording
            && _recording.CurrentNoteId is { } recordingNoteId
            && recordingNoteId != _current?.NoteId)
        {
            _saveTimer.Stop();
            return await SavePendingCoreAsync();
        }

        return true;
    }

    private async void OnReturnToRecordingNote(object sender, RoutedEventArgs e)
    {
        if (_recording.CurrentState is { IsRecording: true, NoteId: { } noteId })
        {
            await OpenNoteAsync(noteId);
        }
    }

    internal Task<bool> OpenNoteForTestAsync(Guid noteId)
        => OpenNoteAsync(noteId, reloadCurrent: true);

    internal Task<bool> SavePendingForTestAsync()
        => SavePendingAsync();

    internal async Task<bool> OpenNoteAsync(Guid noteId, bool reloadCurrent = false)
    {
        await WaitForUploadSettlementAsync(noteId);
        var choice = ++_noteChoiceGeneration;
        var opened = false;
        try
        {
            await EnsureInitialLibraryLoadAsync();
            await TryRunNoteOperationAsync(
                async () =>
                {
                    if (!IsCurrentNoteChoice(choice))
                    {
                        return;
                    }

                    if (_current?.NoteId == noteId && !reloadCurrent)
                    {
                        CollapseOverlayLibrary();
                        opened = true;
                        return;
                    }

                    if (HasOpenInlineHandwritingEditor())
                    {
                        ShowNotice("正文内还有未保存的手写；请先保存或取消，再切换笔记。");
                        return;
                    }

                    if ((_cloudUi.IsDraftDirty && !ConfirmDiscardCloudDraft("切换笔记"))
                        || !await SavePendingCoreAsync(() => OpenNoteAsync(noteId, reloadCurrent)))
                    {
                        return;
                    }

                    opened = await OpenNoteFromEntryCoreAsync(
                        noteId,
                        choice,
                        () => OpenNoteAsync(noteId, reloadCurrent));
                },
                "正在结束并保存当前笔记，本次切换未生效。");
        }
        catch (Exception ex)
        {
            if (IsCurrentNoteChoice(choice))
            {
                ShowFailure("打开笔记失败", ex, () => OpenNoteAsync(noteId, reloadCurrent));
            }
        }

        return opened;
    }

    private async Task<bool> OpenNoteFromEntryCoreAsync(Guid noteId, long choice, Func<Task> retry)
    {
        if (!IsCurrentNoteChoice(choice))
        {
            return false;
        }

        var wasLoading = _loading;
        _loading = true;
        try
        {
            SearchBox.Clear();
        }
        finally
        {
            _loading = wasLoading;
        }

        if (!await RefreshNotesAsync(applyGuard: () => IsCurrentNoteChoice(choice)))
        {
            if (IsCurrentNoteChoice(choice) && _library.Error is { } error)
            {
                ShowFailure("暂时无法打开目标笔记", new IOException(error), retry);
            }
            return false;
        }

        if (!IsCurrentNoteChoice(choice))
        {
            return false;
        }

        var summary = FindNoteRow(noteId);
        if (summary is null)
        {
            ShowFailure("暂时无法打开目标笔记", new IOException("本机列表中没有目标笔记。"), retry);
            return false;
        }

        var selectionGeneration = _cloudUi.BeginNoteSelection();
        var artifactGeneration = _cloudUi.BeginArtifactSelection();
        RestoreSelectedNote(noteId);
        if (!await LoadNoteAsync(
                summary.Note,
                choice,
                selectionGeneration,
                artifactGeneration,
                retry))
        {
            return false;
        }

        CollapseOverlayLibrary();
        return true;
    }

    internal async Task<CloudNoteMaterialSyncResult> UploadCurrentVersionForTestAsync()
    {
        CloudNoteMaterialSyncResult? result = null;
        var started = await _operations.TryRunExclusiveAsync(
            async () => await RunWithPayloadReceiptFreezeAsync(async () =>
            {
                result = await UploadCurrentVersionCoreAsync();
            }));
        if (!started)
        {
            throw new InvalidOperationException("当前笔记操作尚未结束，上传未开始。");
        }

        return result
            ?? throw new InvalidOperationException("上传没有返回内容回执。");
    }

    internal async Task<LocalNotePayloadCleanupResult?> ReconcileCleanupFromRetryEntryForTestAsync()
    {
        LocalNotePayloadCleanupResult? result = null;
        var started = await _operations.TryRunExclusiveAsync(
            async () => await RunWithPayloadReceiptFreezeAsync(async () =>
            {
                result = await ReconcileCleanupCoreAsync();
            }));
        if (!started)
        {
            throw new InvalidOperationException("当前笔记操作尚未结束，清理核对未开始。");
        }

        return result;
    }

    internal async Task RefreshCloudForTestAsync()
    {
        var started = await _operations.TryRunExclusiveAsync(
            () => RefreshCloudVersionsAsync(showErrors: true));
        if (!started)
        {
            throw new InvalidOperationException("当前笔记操作尚未结束，云端刷新未开始。");
        }
    }

    internal Task ClickConflictChoiceForTestAsync(bool keepDeviceChanges)
    {
        var button = keepDeviceChanges
            ? KeepDeviceChangesButton
            : UseServerContentButton;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return _conflictChoiceTask;
    }

    private bool IsCurrentNoteChoice(long choice)
        => !_closed && !_closing && choice == _noteChoiceGeneration;

    private async Task WaitForUploadSettlementAsync(Guid noteId)
    {
        if (_uploadOperations.TryGetValue(noteId, out var operation))
        {
            await operation.Settled.Task;
        }
    }

    private bool IsCurrentNoteOpen(long choice, long selectionGeneration, Func<bool>? applyGuard = null)
        => IsCurrentNoteChoice(choice)
           && selectionGeneration == _cloudUi.NoteGeneration
           && (applyGuard?.Invoke() ?? true);

    /// <summary>
    /// 照片/音频文件的真实入口是 <see cref="OnAddPhoto"/> 与
    /// <see cref="OnAddRecording"/>：两者在系统文件对话框选定路径后都进入
    /// <see cref="ImportFilesAsync"/>。系统对话框无法在无交互的测试会话里驱动，
    /// 这里只跳过对话框本身，材料入库、正文标记写回与两次保存和点击按钮一致。
    /// </summary>
    internal Task ImportFilesForTestAsync(
        IReadOnlyList<string> paths,
        LocalNoteMaterialKind kind)
        => ImportFilesAsync(paths, kind);

    internal async Task<int> SearchForTestAsync(
        string query,
        string match = "all",
        string sort = "relevance")
    {
        ServerSearchBox.Text = query;
        ServerSearchMatchBox.SelectedIndex = match == "any" ? 1 : 0;
        ServerSearchSortBox.SelectedIndex = sort switch
        {
            "recent_edited" => 1,
            "recent_created" => 2,
            _ => 0,
        };
        await StartServerSearchAsync();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        return _noteSearch.Items.Count;
    }

    internal async Task<bool> RetrySearchForTestAsync()
    {
        if (_noteSearch.Criteria is null || _noteSearch.IsLoading)
        {
            return false;
        }

        await RetryServerSearchAsync();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        return _noteSearch.ErrorMessage is null && _noteSearch.Failure is null;
    }

    internal async Task<bool> LoadMoreSearchForTestAsync()
    {
        if (_noteSearch.Criteria is null
            || _noteSearch.IsLoading
            || _noteSearch.RequiresRefresh
            || !_noteSearch.HasMore)
        {
            return false;
        }

        await LoadMoreServerSearchAsync();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        return _noteSearch.ErrorMessage is null && _noteSearch.Failure is null;
    }

    internal async Task<bool> OpenSearchResultForTestAsync(Guid serverNoteId)
    {
        var row = _serverSearchRows.FirstOrDefault(candidate =>
            Guid.TryParse(candidate.Item.Id, out var id) && id == serverNoteId);
        if (row is null)
        {
            return false;
        }

        await OpenServerSearchRowAsync(row, confirmLocalCopy: () => true);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        return _current is not null && SearchTargetNotice.Visibility == Visibility.Visible;
    }

    internal IReadOnlyList<SearchResult> SearchItemsForTest => _noteSearch.Items;
    internal int SearchTotalCountForTest => _noteSearch.TotalCount;
    internal string SearchStatusForTest => ServerSearchMoreFailureText.Visibility == Visibility.Visible
        ? ServerSearchMoreFailureText.Text
        : ServerSearchStatusText.Text;
    internal string? SearchRowLabelForTest(string serverNoteId)
        => _serverSearchRows
            .FirstOrDefault(row => string.Equals(row.Item.Id, serverNoteId, StringComparison.Ordinal))
            ?.Label;
    internal string? SearchNoticeForTest => SearchTargetNotice.Visibility == Visibility.Visible
        ? SearchTargetNoticeText.Text
        : null;
    internal bool SearchReturnVisibleForTest => SearchReturnButton.Visibility == Visibility.Visible;
    internal bool SearchRetryVisibleForTest => ServerSearchRetryButton.Visibility == Visibility.Visible
        || ServerSearchMoreRetryButton.Visibility == Visibility.Visible;
    internal bool SearchMoreVisibleForTest => ServerSearchMoreButton.Visibility == Visibility.Visible;
    internal string SearchQueryForTest => ServerSearchBox.Text;
    internal string? SelectedSearchResultIdForTest
        => (ServerSearchResultsList.SelectedItem as ServerSearchResultRow)?.Item.Id;
    internal IReadOnlyList<string> SearchResultRowIdsForTest
        => _serverSearchRows.Select(row => row.Item.Id).ToArray();
    internal double SearchResultsScrollOffsetForTest
        => FindVisualChild<ScrollViewer>(ServerSearchResultsList)?.VerticalOffset ?? 0;
    internal double NotesListScrollOffsetForTest
        => FindVisualChild<ScrollViewer>(NotesList)?.VerticalOffset ?? 0;
    internal double DocumentScrollOffsetForTest => DocumentScroll.VerticalOffset;
    internal Guid? CurrentNoteIdForTest => _current?.NoteId;
    internal int SettledSearchRequestsForTest
        => Volatile.Read(ref _settledSearchRequests);
    internal int DiscardedSearchResponsesForTest
        => Volatile.Read(ref _discardedSearchResponses);
    internal bool CloudPanelVisibleForTest => CloudPanel.Visibility == Visibility.Visible;
    internal bool ConflictChoiceVisibleForTest => ConflictChoicePanel.Visibility == Visibility.Visible;
    internal string CloudStatusForTest => CloudStatusText.Text;

    internal async Task ReturnToSearchForTestAsync()
        => await ReturnToSearchAsync();

    internal async Task ToggleRecordingAsync()
    {
        if (_current is null)
        {
            MessageBox.Show(this, "请先选择或新建笔记。", "PIM 笔记", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_recording.CurrentState.Phase == WindowsRecordingPhase.StopFailed)
        {
            await RetryRecordingStopAsync();
            return;
        }

        if (_pendingRecordingCommit is { } pendingCommit)
        {
            await RetryPendingRecordingCommitAsync(pendingCommit);
            return;
        }

        if (_current.IsServerSourceReadOnly && !_recording.IsRecording)
        {
            MessageBox.Show(
                this,
                "该云端内容在当前编辑器中只读。请导出完整原件后，在本机笔记中开始录音。",
                "云端内容只读",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var lease = _operations.TryBeginOperation();
        if (lease is null)
        {
            ShowNotice("正在结束并保存当前笔记，录音操作未开始。");
            return;
        }

        await lease.EnterSerializedAsync();
        try
        {
            if (_recording.IsRecording)
            {
                var baselineIds = _recordingBaselineMaterialIds.Count > 0
                    ? _recordingBaselineMaterialIds
                    : _current.Materials.Select(material => material.MaterialId).ToHashSet();
                var recordingNumber = _recording.CurrentState.SegmentNumber;
                var boundToAnotherNote = _recording.CurrentNoteId != _current.NoteId;
                if (boundToAnotherNote && !await SaveCurrentDraftBeforeStopAsync())
                {
                    return;
                }

                await StopAndCommitRecordingAsync(baselineIds, recordingNumber, boundToAnotherNote);
                return;
            }

            if (!await SavePendingCoreAsync())
            {
                return;
            }

            _recordingBaselineMaterialIds = _current.Materials
                .Select(material => material.MaterialId)
                .ToHashSet();
            await _recording.StartAsync(_current.NoteId);
            if (_recording.CurrentState is
                { NoteId: { } noteId, RecordingId: { } recordingId })
            {
                await EnsureRecordingLeaseAsync(noteId, recordingId, showFailure: true);
            }
            RecordButton.Content = "■ 停止本次录音";
        }
        catch (Exception ex)
        {
            var state = _recording.CurrentState;
            RecordingStatusText.Text = state.NeedsMicrophonePrivacySettings
                ? state.Error ?? "麦克风预检未通过；正文仍保留"
                : "录音操作未完成；正文仍保留";
            ShowFailure(
                state.NeedsMicrophonePrivacySettings
                    ? "麦克风预检未通过；正文仍保留"
                    : "主动录音失败",
                ex);
        }
        finally
        {
            lease.ExitSerialized();
            lease.Dispose();
        }
    }

    private static Guid[] NewRecordingMaterialIds(
        LocalNoteDocument note,
        IReadOnlySet<Guid> baselineIds,
        Guid? recordingId)
        => note.Materials
            .Where(material => !baselineIds.Contains(material.MaterialId))
            .Where(material => material.Kind is LocalNoteMaterialKind.Recording
                or LocalNoteMaterialKind.RecordingSegment)
            .Where(material => recordingId is null || material.RecordingId == recordingId)
            .GroupBy(material => material.RecordingId ?? material.MaterialId)
            .Select(group => group
                .OrderBy(material => material.RecordingSegment ?? 1)
                .ThenBy(material => material.RecordingChunkIndex ?? 1)
                .First()
                .MaterialId)
            .ToArray();

    private async Task StopAndCommitRecordingAsync(
        IReadOnlySet<Guid> baselineIds,
        int recordingNumber,
        bool boundToAnotherNote)
    {
        WindowsRecordingResult? recording;
        var leaseNoteId = _recordingLeaseNoteId;
        var leaseRecordingId = _recordingLeaseId;
        try
        {
            recording = await _recording.StopAsync();
        }
        catch (Exception ex)
        {
            var retryable = _recording.CurrentState.Phase == WindowsRecordingPhase.StopFailed;
            Func<Task>? retry = retryable ? RetryRecordingStopAsync : null;
            RecordingStatusText.Text = retryable
                ? "录音已停止，但保存未完成；原始音频仍在，可点“重试保存录音”再试。"
                : "录音停止时遇到异常；本次录音没有可重试的原始材料。";
            ShowFailure(
                retryable
                    ? "录音保存失败；原始音频已保留，可在停止按钮重试"
                    : "录音停止失败；请检查输入设备后重新录音",
                ex,
                retry);
            return;
        }

        if (recording is null)
        {
            if (leaseNoteId is { } emptyStopNoteId
                && leaseRecordingId is { } emptyStopRecordingId)
            {
                await ReleaseRecordingLeaseAsync(emptyStopNoteId, emptyStopRecordingId);
            }
            _recordingBaselineMaterialIds = [];
            SaveStateText.Text = "本次录音没有产生可用音频；正文仍保留在窗口中";
            RecordingStatusText.Text = "本次录音未生成音频，可以继续记录或结束整篇。";
            return;
        }

        await ReleaseRecordingLeaseAsync(recording.NoteId, recording.RecordingId ?? leaseRecordingId ?? Guid.Empty);

        var commit = new PendingRecordingCommit(
            recording.NoteId,
            recording.RecordingId ?? Guid.Empty,
            recordingNumber,
            recording.Wave.Duration,
            NewRecordingMaterialIds(recording.Note, baselineIds, recording.RecordingId),
            boundToAnotherNote,
            recording.AutomaticUploadQueued,
            recording.AutomaticUploadError);
        await CompletePendingRecordingCommitAsync(commit);
    }

    private async Task RetryRecordingStopAsync()
    {
        if (_recording.CurrentState.Phase != WindowsRecordingPhase.StopFailed)
        {
            await RetryPendingRecordingCommitAsync(_pendingRecordingCommit);
            return;
        }

        var lease = _operations.TryBeginOperation();
        if (lease is null)
        {
            ShowNotice("正在结束并保存当前笔记，录音保存重试未开始。");
            return;
        }

        await lease.EnterSerializedAsync();
        try
        {
            var boundToAnotherNote = _recording.CurrentNoteId is { } recordingNoteId
                && recordingNoteId != _current?.NoteId;
            if (boundToAnotherNote && !await SaveCurrentDraftBeforeStopAsync())
            {
                return;
            }

            await StopAndCommitRecordingAsync(
                _recordingBaselineMaterialIds,
                _recording.CurrentState.SegmentNumber,
                boundToAnotherNote);
        }
        finally
        {
            lease.ExitSerialized();
            lease.Dispose();
        }
    }

    private async Task RetryPendingRecordingCommitAsync(PendingRecordingCommit? commit)
    {
        if (commit is null)
        {
            return;
        }

        var lease = _operations.TryBeginOperation();
        if (lease is null)
        {
            ShowNotice("正在结束并保存当前笔记，录音收尾重试未开始。");
            return;
        }

        await lease.EnterSerializedAsync();
        try
        {
            await CompletePendingRecordingCommitAsync(commit);
        }
        finally
        {
            lease.ExitSerialized();
            lease.Dispose();
        }
    }

    private async Task CompletePendingRecordingCommitAsync(PendingRecordingCommit? commit)
    {
        if (commit is null)
        {
            return;
        }

        try
        {
            var note = await _store.LoadAsync(commit.NoteId);
            var recordingIds = commit.NewMaterialIds.Length > 0
                ? commit.NewMaterialIds
                : NewRecordingMaterialIds(note, new HashSet<Guid>(), commit.RecordingId);
            if (commit.BoundToAnotherNote || _current?.NoteId != commit.NoteId)
            {
                var insertion = NativeNoteDocumentLayout.InsertMarkers(
                    note.Markdown,
                    note.Markdown.Length,
                    note.Materials,
                    recordingIds);
                if (!string.Equals(insertion.Markdown, note.Markdown, StringComparison.Ordinal))
                {
                    await _store.SaveDraftAsync(commit.NoteId, note.Title, insertion.Markdown);
                }

                _pendingRecordingCommit = null;
                _recordingBaselineMaterialIds = [];
                RecordingStatusText.Text = commit.AutomaticUploadQueued
                    ? "录音已保存到开始时的笔记并加入自动上传；当前窗口草稿未改动。"
                    : commit.AutomaticUploadError is not null
                        ? $"录音已保存到开始时的笔记；自动上传暂未启动：{commit.AutomaticUploadError}"
                        : commit.RecordingNumber > 0
                            ? $"录音 {commit.RecordingNumber} 已保存到开始时的笔记；当前窗口草稿未改动"
                            : "录音已保存到开始时的笔记；当前窗口草稿未改动";
                SaveStateText.Text = "录音已保存到开始时的笔记；当前窗口草稿保持不变";
                return;
            }

            _current = note;
            var marked = NativeNoteDocumentLayout.ReferencedMaterialIds(GetDocumentMarkdown());
            var unmarkedRecordingIds = recordingIds
                .Where(materialId => !marked.Contains(materialId))
                .ToArray();
            SetMarkdownWithInsertedMarkers(unmarkedRecordingIds);
            _saveTimer.Stop();
            _current = await _store.SaveDraftAsync(
                _current.NoteId,
                TitleBox.Text,
                GetDocumentMarkdown());

            _pendingRecordingCommit = null;
            _recordingBaselineMaterialIds = [];
            UpdateMaterials(rebuildFlow: false);
            RecordingStatusText.Text = commit.AutomaticUploadQueued
                ? $"录音 {NativeNotePresentation.RecordingClock(commit.Duration)} 已保存并加入后台自动上传。"
                : commit.AutomaticUploadError is not null
                    ? $"录音已保存；自动上传暂未启动：{commit.AutomaticUploadError}"
                    : commit.RecordingNumber > 0
                        ? $"录音 {commit.RecordingNumber} · {NativeNotePresentation.RecordingClock(commit.Duration)} 已保存；可继续写或补录。"
                        : $"本次录音 {NativeNotePresentation.RecordingClock(commit.Duration)} 已保存；可继续写或补录。";
            SaveStateText.Text = "本次录音已保存到本机笔记草稿；整篇结束才统一内容";
            if (_current.EffectiveInterruptedRecordings.Count > 0)
            {
                ApplyRecoveredRecordingPresentation();
            }

            try
            {
                var markerMaterials = await _store.ResolveVersionMaterialsAsync(
                    _current.NoteId,
                    _current.CurrentVersionId);
                await LoadRecordingMarkersForCurrentNoteAsync(
                    _current.NoteId,
                    markerMaterials);
            }
            catch (Exception markerException)
            {
                Services.Logger.Warn(
                    $"Native recording markers refresh after save failed: {markerException.GetType().Name}");
            }

            try
            {
                await RefreshNotesAsync(SearchBox.Text);
            }
            catch (Exception refreshException)
            {
                ShowFailure(
                    "录音草稿已保存，但笔记列表暂未刷新",
                    refreshException,
                    () => RefreshNotesAsync(SearchBox.Text));
            }
        }
        catch (Exception ex)
        {
            _pendingRecordingCommit = commit;
            RecordingStatusText.Text = "录音已写入本机材料，但正文标记或草稿未保存；可重试完成本段收尾。";
            ShowFailure(
                "录音已保留，但未能完成正文标记与草稿保存；可重试",
                ex,
                () => RetryPendingRecordingCommitAsync(commit));
        }
    }

    private void OnRecordingStateChanged(object? sender, WindowsRecordingState state)
    {
        if (Dispatcher.CheckAccess())
        {
            ApplyRecordingState(state);
            return;
        }

        Dispatcher.InvokeAsync(() => ApplyRecordingState(state));
    }

    private void ApplyRecoveredRecordingPresentation()
    {
        if (_current is null || _recording.IsRecording)
        {
            return;
        }

        var interrupted = _current.EffectiveInterruptedRecordings;
        if (interrupted.Count == 0)
        {
            ContinueRecordingButton.Visibility = Visibility.Collapsed;
            InterruptedRecordingPicker.Visibility = Visibility.Collapsed;
            InterruptedRecordingPicker.ItemsSource = null;
            return;
        }

        var previousId = (InterruptedRecordingPicker.SelectedItem as
            InterruptedRecordingOption)?.RecordingId;
        var markers = interrupted
            .OrderBy(recording => recording.RecordingNumber)
            .ThenBy(recording => recording.InterruptedAt)
            .ToArray();
        var duplicateNumbers = markers
            .GroupBy(recording => recording.RecordingNumber)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet();
        var options = markers
            .Select(recording => new InterruptedRecordingOption(
                recording,
                duplicateNumbers.Contains(recording.RecordingNumber)
                    ? $"录音 {recording.RecordingNumber} · "
                        + recording.RecordingId.ToString("N")[..8]
                    : $"录音 {recording.RecordingNumber}"))
            .ToArray();
        InterruptedRecordingPicker.ItemsSource = options;
        InterruptedRecordingPicker.Visibility = options.Length > 1
            ? Visibility.Visible
            : Visibility.Collapsed;
        var selected = options.FirstOrDefault(option =>
                option.RecordingId == previousId)
            ?? options[0];
        InterruptedRecordingPicker.SelectedItem = selected;
        ContinueRecordingButton.Visibility = Visibility.Visible;
        ContinueRecordingButton.IsEnabled = !_finishing;
        RecordingStatusText.Text = DescribeInterruptedRecording(selected.Marker);
    }

    private string DescribeInterruptedRecording(
        LocalNoteInterruptedRecording interrupted)
    {
        var recoveredSegments = interrupted.RecoveredSegmentCount ?? 0;
        var pendingSegments = interrupted.PendingSegmentCount ?? 0;
        if (recoveredSegments > 0 && pendingSegments > 0)
        {
            return $"录音 {interrupted.RecordingNumber} 已中断；"
                + $"已恢复 {recoveredSegments} 段，{pendingSegments} 段待恢复；"
                + "已入库材料可回放，也可手动继续。";
        }

        var hasRecoveredMaterial = _current?.Materials.Any(material =>
            material.RecordingId == interrupted.RecordingId
            && material.Kind is LocalNoteMaterialKind.Recording
                or LocalNoteMaterialKind.RecordingSegment) == true;
        return hasRecoveredMaterial
            ? $"录音 {interrupted.RecordingNumber} 已中断；已恢复本机材料，可回放或手动继续。"
            : $"录音 {interrupted.RecordingNumber} 已中断；已保留原件，尚未恢复，可稍后重试或手动继续。";
    }

    private void OnInterruptedRecordingSelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (_current is null || _recording.IsRecording)
        {
            return;
        }

        if (InterruptedRecordingPicker.SelectedItem is InterruptedRecordingOption selected)
        {
            RecordingStatusText.Text = DescribeInterruptedRecording(selected.Marker);
        }
    }

    private void ApplyRecordingState(WindowsRecordingState state)
    {
        var captureActive = IsRecordingCaptureActive(state);
        if (captureActive
            && (_transcriptPlaybackOpening
                || _transcriptPlaybackPath is not null
                || _transcriptPlayer.Source is not null))
        {
            StopTranscriptPlayback(deleteWave: true);
        }
        if (_transcriptLinksDisabledForRecording != captureActive)
        {
            _transcriptLinksDisabledForRecording = captureActive;
            foreach (var block in TranscriptRecordingsPanel.Children.OfType<TextBlock>())
            {
                foreach (var link in block.Inlines.OfType<Hyperlink>())
                {
                    link.IsEnabled = !captureActive;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(state.Notice))
        {
            RecordingStatusText.Text = state.Notice;
        }

        EnsureStorageManagementButton().Visibility = IsStorageRefusal(state)
            ? Visibility.Visible
            : Visibility.Collapsed;
        MicrophonePrivacySettingsButton.Visibility = state.NeedsMicrophonePrivacySettings
            ? Visibility.Visible
            : Visibility.Collapsed;

        var otherNote = _current is not null
            && state.NoteId is { } recordingNoteId
            && recordingNoteId != _current.NoteId;
        var clock = NativeNotePresentation.RecordingClock(state.Elapsed);
        PauseRecordingButton.Visibility = state.IsRecording
            && state.Phase is WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (state.IsRecording)
        {
            if (RecordButton is not null)
            {
                RecordButton.Content = state.Phase switch
                {
                    WindowsRecordingPhase.Stopping => "正在保存录音…",
                    WindowsRecordingPhase.StopFailed => state.SegmentNumber > 0
                        ? $"■ 重试保存录音 {state.SegmentNumber}"
                        : "■ 重试保存本次录音",
                    _ => state.SegmentNumber > 0
                        ? $"■ 停止录音 {state.SegmentNumber}"
                        : "■ 停止本次录音",
                };
            }

            if (PauseRecordingButton is not null)
            {
                PauseRecordingButton.Visibility =
                    state.Phase is WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed
                        ? Visibility.Visible
                        : Visibility.Collapsed;
            }

            if (ContinueRecordingButton is not null)
            {
                ContinueRecordingButton.Visibility =
                    state.Phase is WindowsRecordingPhase.Suspended or WindowsRecordingPhase.Interrupted
                        ? Visibility.Visible
                        : Visibility.Collapsed;
            }

            if (InterruptedRecordingPicker is not null)
            {
                InterruptedRecordingPicker.Visibility = Visibility.Collapsed;
            }

            if (string.IsNullOrWhiteSpace(state.Notice))
            {
                RecordingStatusText.Text = otherNote
                    ? $"另一篇笔记正在录音 · {DescribeRecordingState(state)} {clock}；停止会保存回开始时的笔记"
                    : $"{DescribeRecordingState(state)} {clock}";
            }
        }
        else
        {
            var interrupted = (InterruptedRecordingPicker.SelectedItem as
                    InterruptedRecordingOption)?.Marker
                ?? _current?.EffectiveInterruptedRecordings.FirstOrDefault();
            if (RecordButton is not null)
            {
                RecordButton.Content = "● 开始录音";
            }

            if (PauseRecordingButton is not null)
            {
                PauseRecordingButton.Visibility = Visibility.Collapsed;
            }

            if (ContinueRecordingButton is not null)
            {
                ContinueRecordingButton.Visibility = interrupted is not null
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (InterruptedRecordingPicker is not null)
            {
                InterruptedRecordingPicker.Visibility =
                    _current?.EffectiveInterruptedRecordings.Count > 1
                        ? Visibility.Visible
                        : Visibility.Collapsed;
            }

            if (string.IsNullOrWhiteSpace(state.Notice))
            {
                if (interrupted is not null && state.RecordingId is null)
                {
                    RecordingStatusText.Text = DescribeInterruptedRecording(interrupted);
                }
                else
                {
                    RecordingStatusText.Text = state.Phase == WindowsRecordingPhase.Completed
                        ? $"录音已结束 · {clock}"
                        : state.Error ?? string.Empty;
                }
            }
        }

        ApplyRecordingToRows(state);
        ApplyEditorInteractionState();
        ApplyRecordingMarkerState(state);
        UpdateWindowChrome();
    }

    private void ApplyRecordingToRows(WindowsRecordingState state)
    {
        _activeRecordingNoteId = state.IsRecording ? state.NoteId : null;
        _activeRecordingElapsed = state.IsRecording ? state.Elapsed : default;
        _activeRecordingPaused = state.Phase == WindowsRecordingPhase.Suspended;
        foreach (var row in _notes)
        {
            var isRecording = state.IsRecording && state.NoteId == row.Note.NoteId;
            row.SetRecording(isRecording, isRecording ? state.Elapsed : default, isRecording && _activeRecordingPaused);
        }
    }

    private static string DescribeRecordingState(WindowsRecordingState state)
        => state.Phase switch
        {
            WindowsRecordingPhase.Suspended => "录音已暂停",
            WindowsRecordingPhase.Resumed => "录音中（已自动续接）",
            WindowsRecordingPhase.Interrupted => "录音已中断；可手动继续",
            WindowsRecordingPhase.Stopping => "正在保存录音",
            WindowsRecordingPhase.StopFailed => "录音已停止，待重试保存",
            _ => state.SegmentNumber > 0
                ? $"录音 {state.SegmentNumber} 中"
                : "本次录音中",
        };

    private void OnPauseRecording(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            return;
        }

        try
        {
            if (!_recording.Pause())
            {
                RecordingStatusText.Text = "录音未能暂停；已采集的音频仍会保留。";
            }
            else if (_recording.CurrentNoteId != _current.NoteId)
            {
                RecordingStatusText.Text =
                    $"已暂停录音 {_recording.CurrentState.SegmentNumber}；录音仍保存在开始时绑定的笔记。";
            }
        }
        catch
        {
            RecordingStatusText.Text = "录音未能暂停；已采集的音频仍会保留。";
        }
    }

    private async void OnContinueRecording(object sender, RoutedEventArgs e)
    {
        StopTranscriptPlayback(deleteWave: true);
        if (_current is null)
        {
            return;
        }

        try
        {
            var selected = InterruptedRecordingPicker.SelectedItem as
                InterruptedRecordingOption;
            var started = _recording.IsRecording
                ? _recording.TryContinue()
                : selected is not null
                    ? await _recording.ContinueInterruptedRecordingAsync(
                        _current.NoteId,
                        selected.RecordingId)
                    : await _recording.ContinueInterruptedRecordingAsync(
                        _current.NoteId);
            if (!started)
            {
                var currentState = _recording.CurrentState;
                if (IsStorageRefusal(currentState))
                {
                    RecordingStatusText.Text = currentState.Error
                        ?? currentState.Notice
                        ?? RecordingStatusText.Text;
                    EnsureStorageManagementButton().Visibility = Visibility.Visible;
                }
                else if (currentState.NeedsMicrophonePrivacySettings)
                {
                    RecordingStatusText.Text = currentState.Error
                        ?? currentState.Notice
                        ?? "麦克风预检未通过；请在 Windows 麦克风隐私设置中允许访问后再次点击继续录音。";
                    MicrophonePrivacySettingsButton.Visibility = Visibility.Visible;
                }
                else
                {
                    RecordingStatusText.Text = "录音未能继续；已采集的音频仍会保留。";
                }
            }
            else if (_recording.CurrentNoteId != _current.NoteId)
            {
                if (_recording.CurrentState is
                    { NoteId: { } noteId, RecordingId: { } recordingId })
                {
                    await EnsureRecordingLeaseAsync(noteId, recordingId, showFailure: true);
                }
                RecordingStatusText.Text =
                    $"已继续录音 {_recording.CurrentState.SegmentNumber}；录音仍保存在开始时绑定的笔记。";
            }
            else
            {
                if (_recording.CurrentState is
                    { NoteId: { } noteId, RecordingId: { } recordingId })
                {
                    await EnsureRecordingLeaseAsync(noteId, recordingId, showFailure: true);
                }
                ApplyRecordingState(_recording.CurrentState);
            }
        }
        catch
        {
            RecordingStatusText.Text = "录音未能继续；已采集的音频仍会保留。";
        }
    }

    private static bool IsStorageRefusal(WindowsRecordingState state)
        => (state.Notice?.Contains("管理存储", StringComparison.Ordinal) ?? false)
            || (state.Error?.Contains("管理存储", StringComparison.Ordinal) ?? false);

    private Button EnsureStorageManagementButton()
    {
        if (_storageManagementButton is not null)
        {
            return _storageManagementButton;
        }

        var button = new Button
        {
            Content = "管理存储",
            Margin = new Thickness(0, 0, 6, 6),
            Visibility = Visibility.Collapsed,
        };
        if (ContinueRecordingButton.Style is { } style)
        {
            button.Style = style;
        }

        button.Click += OnOpenStorageManagement;
        if (ContinueRecordingButton.Parent is Panel panel)
        {
            var index = panel.Children.IndexOf(ContinueRecordingButton);
            panel.Children.Insert(index + 1, button);
        }

        _storageManagementButton = button;
        return button;
    }

    private void OnOpenStorageManagement(object sender, RoutedEventArgs e)
        => _recording.OpenStorageManagement();

    private void OnOpenMicrophonePrivacySettings(object sender, RoutedEventArgs e)
        => _recording.OpenMicrophonePrivacySettings();

    private async Task ImportFilesAsync(IReadOnlyList<string> paths, LocalNoteMaterialKind kind)
    {
        if (_materialImportInFlight)
        {
            ShowNotice("材料正在导入；请等待当前导入完成。");
            return;
        }

        if (HasOpenInlineHandwritingEditor() || _inlineHandwritingOpenInFlight > 0)
        {
            ShowNotice("正文内还有未保存的手写；请先保存或取消，再导入材料。");
            return;
        }

        _materialImportInFlight = true;
        ApplyEditorInteractionState();
        try
        {
            var lease = _operations.TryBeginOperation();
            if (lease is null)
            {
                ShowNotice("正在结束并保存当前笔记，材料导入未开始。");
                return;
            }

            var entered = false;
            try
            {
                await lease.EnterSerializedAsync();
                entered = true;
                if (!await SavePendingCoreAsync() || _current is null)
                {
                    return;
                }

                if (HasOpenInlineHandwritingEditor() || _inlineHandwritingOpenInFlight > 0)
                {
                    ShowNotice("正文内还有未保存的手写；请先保存或取消，再导入材料。");
                    return;
                }

                var beforeIds = _current.Materials
                    .Select(material => material.MaterialId)
                    .ToHashSet();
                var inputs = paths.Select(path => new LocalNoteMaterialInput(
                    File.OpenRead(path),
                    Path.GetFileName(path),
                    kind,
                    InferMediaType(path))).ToArray();
                try
                {
                    _current = await _store.AddMaterialsAsync(_current!.NoteId, inputs);
                }
                finally
                {
                    foreach (var input in inputs)
                    {
                        await input.Content.DisposeAsync();
                    }
                }

                UpdateMaterials(rebuildFlow: false);
                var caretBeforeMarker = GetActiveDocumentOffset();
                var newMaterialIds = _current.Materials
                    .Where(material => !beforeIds.Contains(material.MaterialId))
                    .Where(material => kind == LocalNoteMaterialKind.Photo
                        ? material.Kind == LocalNoteMaterialKind.Photo
                        : material.Kind is LocalNoteMaterialKind.Recording
                            or LocalNoteMaterialKind.RecordingSegment)
                    .Select(material => material.MaterialId)
                    .Distinct()
                    .ToArray();
                var markerInsertion = SetMarkdownWithInsertedMarkers(newMaterialIds);
                if (!await SavePendingCoreAsync())
                {
                    _current = await _store.LoadAsync(_current.NoteId);
                    var bodyAfterMarkerFailure = markerInsertion is null
                        ? GetDocumentMarkdown()
                        : RemoveInsertedMarkerBlock(
                            GetDocumentMarkdown(),
                            markerInsertion);
                    _trackedMarkerInsertion = null;
                    RememberPendingMarkerRetryOffsets(
                        _current.NoteId,
                        newMaterialIds,
                        caretBeforeMarker);
                    SetDocumentFlow(bodyAfterMarkerFailure);
                    RestoreActiveCaret(
                        Math.Min(caretBeforeMarker, bodyAfterMarkerFailure.Length));
                    UpdateMaterials(rebuildFlow: false);
                    UpdateWindowChrome();
                    SaveStateText.Text =
                        "材料已保存，但正文定位未保存";
                    ShowNotice(
                        $"{(kind == LocalNoteMaterialKind.Photo ? "照片" : "录音")}已保存为材料，"
                        + "但未能插入正文；请在正文卡片中选择“插入正文”重试。");
                    await RefreshNotesAsync(SearchBox.Text);
                    return;
                }

                _trackedMarkerInsertion = null;
                await RefreshNotesAsync(SearchBox.Text);
                SaveStateText.Text = "材料已保存";
            }
            catch (Exception ex)
            {
                _trackedMarkerInsertion = null;
                ShowFailure("材料未能完整保存", ex);
            }
            finally
            {
                if (entered)
                {
                    lease.ExitSerialized();
                }

                lease.Dispose();
            }
        }
        finally
        {
            _materialImportInFlight = false;
            ApplyEditorInteractionState();
        }
    }

    private async Task<bool> TryRunNoteOperationAsync(
        Func<Task> operation,
        string busyMessage)
    {
        var started = await _operations.TryRunExclusiveAsync(operation);
        if (!started)
        {
            ShowNotice(busyMessage);
        }

        return started;
    }

    private bool PayloadReceiptInFlight => _payloadReceiptFreezeDepth > 0;

    /// <summary>
    /// Upload and cleanup-reconcile receipts are whole-version decisions.
    /// Editing is frozen for the duration so a title or body typed in the
    /// window cannot stay outside the fixed version that the receipt and the
    /// material cleanup are checked against.
    /// </summary>
    private async Task RunWithPayloadReceiptFreezeAsync(Func<Task> operation)
    {
        _payloadReceiptFreezeDepth++;
        ApplyEditorInteractionState();
        try
        {
            await operation();
        }
        finally
        {
            _payloadReceiptFreezeDepth--;
            ApplyEditorInteractionState();
        }
    }

    /// <summary>
    /// Runs a body-embedded handwriting write through the same Finish barrier
    /// as every other lifecycle entry. The lease is acquired before the save
    /// starts, so Finish either waits for the complete ink save or rejects it
    /// before any material is written.
    /// </summary>
    private async Task<bool> RunInlineHandwritingOperationAsync(
        Func<Task> operation,
        string busyMessage)
    {
        var lease = _operations.TryBeginOperation();
        if (lease is null)
        {
            ShowNotice(busyMessage);
            return false;
        }

        var entered = false;
        try
        {
            await lease.EnterSerializedAsync();
            entered = true;
            if (_operations.IsFinishing)
            {
                ShowNotice(busyMessage);
                return false;
            }

            await operation();
            return true;
        }
        finally
        {
            if (entered)
            {
                lease.ExitSerialized();
            }

            lease.Dispose();
        }
    }

    internal async Task PrepareDraftForExitAsync(CancellationToken cancellationToken = default)
    {
        if (_loading || _closing || _finishing || _materialImportInFlight || _operations.IsFinishing)
            throw new InvalidOperationException("笔记正在打开、保存或导入材料，请稍后重试。");
        if (_inlineHandwritingOpenInFlight > 0 || HasOpenInlineHandwritingEditor())
            throw new InvalidOperationException("请先保存或取消当前手写原稿。");
        if (_cloudUi.IsDraftDirty)
            throw new InvalidOperationException("云端结果还有未保存的人工修订，请先保存或取消。");
        _saveTimer.Stop();
        var result = await _operations.FinishAsync(async () =>
        {
            if (!await SavePendingCoreAsync(null, cancellationToken))
                throw new IOException("笔记正文未保存，原输入仍保留。" + NoticeDetailsText.Text);
        }, cancellationToken);
        if (!result.Succeeded)
            throw result.Failure ?? new InvalidOperationException("笔记仍在保存，尚不能退出。");
    }

    internal async Task PrepareUploadsForExitAsync(CancellationToken cancellationToken)
    {
        var ui = Task.WhenAll(_uploadOperations.Values.Select(upload => upload.Settled.Task));
        await _cloud.PrepareUploadsForExitAsync(cancellationToken);
        await ui.WaitAsync(cancellationToken);
    }

    private async Task<bool> SavePendingAsync()
    {
        _saveTimer.Stop();
        if (_current is null || _loading)
        {
            return true;
        }

        var lease = _operations.TryBeginOperation();
        if (lease is null)
        {
            return false;
        }

        await lease.EnterSerializedAsync();
        try
        {
            return await SavePendingCoreAsync();
        }
        finally
        {
            lease.ExitSerialized();
            lease.Dispose();
        }
    }

    private async Task<bool> SavePendingCoreAsync(
        Func<Task>? retry = null,
        CancellationToken cancellationToken = default)
    {
        if (_current is null || _loading)
        {
            return true;
        }

        CommitFlowEditors();
        var title = TitleBox.Text;
        var markdown = GetDocumentMarkdown();
        var orderedMaterials = _current.ServerSource is { } serverSource
            ? NativeNoteDocumentLayout.OrderServerSourceMaterials(
                serverSource,
                _current.Materials)
            : NativeNoteDocumentLayout.OrderMaterials(
                markdown,
                _current.Materials);
        if (string.Equals(_current.Title, title, StringComparison.Ordinal)
            && string.Equals(_current.Markdown, markdown, StringComparison.Ordinal)
            && _current.Materials.Select(material => material.MaterialId)
                .SequenceEqual(orderedMaterials.Select(material => material.MaterialId)))
        {
            return true;
        }

        _savingEditorContents = true;
        try
        {
            _current = await _store.SaveAsync(_current.NoteId, title, markdown, cancellationToken);
            UpdateMaterials(rebuildFlow: false);
            UpdateWindowChrome();
            SaveStateText.Text = "已保存本机内容";
            ClearNotice();
            await RefreshNotesAsync(SearchBox.Text);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SaveStateText.Text = "保存失败，当前正文仍保留在窗口中";
            ShowFailure("本机自动保存失败；正文仍在窗口中", ex, retry ?? SavePendingAsync);
            return false;
        }
        finally
        {
            _savingEditorContents = false;
        }
    }

    private void CommitFlowEditors()
    {
        foreach (var pair in _flowEditors)
        {
            _flowTexts[pair.Key] = pair.Value.Text;
        }
    }

    private async Task<bool> RefreshNotesAsync(
        string? query = null,
        Func<bool>? applyGuard = null,
        long? requestGeneration = null)
    {
        if (!_recoveryAttempted)
        {
            _recoveryAttempted = true;
            try
            {
                var recovery = await _recording.RecoverInterruptedRecordingsAsync();
                if (recovery.Items.Any(item => item.Status is
                    RecordingRecoveryItemStatus.Corrupted
                    or RecordingRecoveryItemStatus.MissingNote
                    or RecordingRecoveryItemStatus.Failed))
                {
                    RecordingStatusText.Text =
                        "部分录音恢复失败；录音原件与恢复清单已保留，可在原笔记中查看。";
                }
            }
            catch (Exception ex)
            {
                RecordingStatusText.Text = "本机录音恢复暂未完成；原始文件已保留。";
                BootstrapLog.Write($"Interrupted recording recovery failed: {ex}");
            }
        }

        var wasShowingLoadError = _library.Error is not null;
        var querySnapshot = query ?? SearchBox.Text;
        var generation = requestGeneration ?? _library.BeginRefresh(querySnapshot);
        if (!_library.IsCurrent(generation))
        {
            return false;
        }

        var listGeneration = Interlocked.Increment(ref _notesLoadGeneration);
        CancelNoteStatusLoading();
        var account = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        _lastNotesQuery = querySnapshot;
        _notesBusy = true;
        UpdateNotesState();

        var cancellation = new CancellationTokenSource();
        var previousCancellation = Interlocked.Exchange(
            ref _notesRefreshCancellation,
            cancellation);
        previousCancellation?.Cancel();
        ApplyNotesPresentation();
        try
        {
            var listResult = await _store.ListWithFailuresAsync(
                querySnapshot.Length == 0 ? null : querySnapshot,
                SelectedNoteSort,
                cancellation.Token);

            if (_closed)
            {
                _library.TryAbandon(generation);
                return false;
            }

            if (applyGuard is not null && !applyGuard()
                || !IsNotesListContextCurrent(listGeneration, account, accountGeneration))
            {
                _library.TryAbandon(generation);
                return false;
            }

            if (!_library.TryApply(generation, listResult.Notes))
            {
                return false;
            }

            var selectedAtApply = _current?.NoteId
                ?? (NotesList.SelectedItem as NativeNoteListRow)?.Note.NoteId;
            var viewport = CaptureNotesViewport(selectedAtApply);
            _libraryView.Capture(
                _notes.Select(row => row.Note.NoteId).ToArray(),
                selectedAtApply,
                viewport.AnchorNoteId,
                viewport.AnchorOffsetPixels,
                viewport.SelectedVisible);

            IReadOnlyList<LocalNoteCloudBinding> bindings = [];
            var bindingDataAvailable = true;
            string? bindingError = null;
            if (account is not null)
            {
                try
                {
                    bindings = await _store.ListCloudBindingsAsync(
                        account.ServerUrl,
                        account.AccountId,
                        cancellation.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (!IsNotesListContextCurrent(listGeneration, account, accountGeneration))
                    {
                        return false;
                    }

                    bindingDataAvailable = false;
                    bindingError = FriendlyStatusError(ex);
                    Services.Logger.Error("读取本机笔记云端绑定失败", ex);
                }
            }

            if (applyGuard is not null && !applyGuard()
                || !IsNotesListContextCurrent(listGeneration, account, accountGeneration))
            {
                return false;
            }

            var bindingByNote = bindings
                .GroupBy(binding => binding.NoteId)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(binding => binding.UpdatedAt).First());
            var notesForOrganization = MergeOrganizationDirectoryItems(
                listResult.Notes,
                bindingByNote,
                querySnapshot,
                SelectedNoteSort);
            var rows = notesForOrganization.Select(summary =>
            {
                LocalNoteCloudBinding? binding = null;
                if (summary.NoteId != Guid.Empty)
                {
                    bindingByNote.TryGetValue(summary.NoteId, out binding);
                }

                var isRecording = _activeRecordingNoteId == summary.NoteId
                    && _recording.IsRecording;
                var isUploadActive = summary.NoteId != Guid.Empty
                    && _uploadOperations.TryGetValue(summary.NoteId, out var uploadOperation)
                    && !uploadOperation.IsFinalizing;
                var row = new NativeNoteListRow(
                    summary,
                    binding,
                    account is not null,
                    bindingDataAvailable,
                    isRecording,
                    isRecording ? _activeRecordingElapsed : default,
                    isUploadActive,
                    isRecording && _activeRecordingPaused,
                    IsOrganizationDirectoryOnlySummary(summary));
                row.SetStatusExpanded(summary.NoteId == _expandedNoteStatusId);
                if (StatusCacheKeyFor(row, account, accountGeneration) is { } cacheKey
                    && _noteStatusCache.TryGetValue(cacheKey, out var cachedStatus))
                {
                    row.SetProcessingStatus(cachedStatus);
                }

                return row;
            }).ToArray();
            PruneNoteStatusCache(rows, account, accountGeneration);

            _notes.Clear();
            foreach (var row in rows)
            {
                _notes.Add(row);
            }
            ApplyOrganizationRows(rows);

            RestoreSelectedNote(selectedAtApply);

            if (_libraryView.CreateRestorePlan(
                    rows.Select(row => row.Note.NoteId).ToArray(),
                    selectedAtApply) is { } restorePlan)
            {
                await RestoreNotesViewportAsync(restorePlan, generation);
            }

            _hasLoadedNotes = true;
            _notesBusy = false;
            _notesReadFailures = listResult.Failures;
            foreach (var failure in _notesReadFailures)
            {
                Services.Logger.Warn($"读取单篇本机笔记失败（{failure.NoteId:D}）：{failure.Message}");
            }
            _notesReadError = bindingError is null
                ? null
                : $"读取本机云端绑定失败：{bindingError}";
            UpdateNotesState();

            if (_notes.Count > 0)
            {
                await RefreshNoteStatusSummariesAsync(
                    listGeneration,
                    account,
                    accountGeneration);
            }
            else
            {
                _notesStatusFailureCount = 0;
            }

            if (wasShowingLoadError && _library.IsCurrent(generation))
            {
                ClearNotice();
            }

            return _library.IsCurrent(generation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _library.TryAbandon(generation);
            return false;
        }
        catch (Exception ex)
        {
            if (IsNotesListContextCurrent(listGeneration, account, accountGeneration)
                && (applyGuard is null || applyGuard()))
            {
                RecordNotesReadFailure(generation, ex);
            }

            return false;
        }
        finally
        {
            Interlocked.CompareExchange(
                ref _notesRefreshCancellation,
                null,
                cancellation);
            cancellation.Dispose();

            if (listGeneration == Interlocked.Read(ref _notesLoadGeneration))
            {
                _notesBusy = false;
                UpdateNotesState();
            }

            if (!_closed && _library.IsCurrent(generation))
            {
                ApplyNotesPresentation();
            }
        }
    }

    private bool RecordNotesReadFailure(long generation, Exception exception)
    {
        if (!_library.TryFail(generation, FriendlyStatusError(exception)))
        {
            return false;
        }

        const string operation = "读取本机笔记库失败";
        _notesReadError = FriendlyStatusError(exception);
        _notesReadFailures = [];
        _notesReadFailureHistory.Add(new NotesReadFailureRecord(
            ++_notesReadFailureAttempt,
            NativeNoteFailure.Details(operation, exception)));
        _notesErrorDetails = string.Join(
            Environment.NewLine + Environment.NewLine,
            _notesReadFailureHistory.Select(record =>
                $"第 {record.Attempt} 次读取失败{Environment.NewLine}{record.Details}"));
        Services.Logger.Error(operation, exception);
        return true;
    }

    private (Guid? AnchorNoteId, double AnchorOffsetPixels, bool SelectedVisible)
        CaptureNotesViewport(Guid? selectedNoteId)
    {
        if (_notes.Count == 0)
        {
            return (null, 0, false);
        }

        var scrollViewer = FindVisualChild<ScrollViewer>(NotesList);
        if (scrollViewer is null)
        {
            return (selectedNoteId, 0, selectedNoteId is not null);
        }

        Guid? anchorNoteId = null;
        var anchorOffset = 0d;
        var selectedVisible = false;
        for (var index = 0; index < _notes.Count; index++)
        {
            if (NotesList.ItemContainerGenerator.ContainerFromIndex(index)
                    is not FrameworkElement container
                || !container.IsVisible)
            {
                continue;
            }

            var top = container.TranslatePoint(new Point(0, 0), scrollViewer).Y;
            var bottom = top + container.ActualHeight;
            if (bottom <= 0 || top >= scrollViewer.ViewportHeight)
            {
                continue;
            }

            if (anchorNoteId is null || top < anchorOffset)
            {
                anchorNoteId = _notes[index].Note.NoteId;
                anchorOffset = top;
            }

            if (_notes[index].Note.NoteId == selectedNoteId)
            {
                selectedVisible = true;
            }
        }

        return (
            anchorNoteId ?? selectedNoteId,
            anchorNoteId is null ? 0 : anchorOffset,
            selectedVisible);
    }

    private async Task RestoreNotesViewportAsync(
        NativeNoteLibraryViewportPlan plan,
        long requestGeneration)
    {
        if (_closed)
        {
            return;
        }

        await Dispatcher.InvokeAsync(
            () =>
            {
                if (_closed || !_library.IsCurrent(requestGeneration))
                {
                    return;
                }

                NotesList.UpdateLayout();
                var scrollViewer = FindVisualChild<ScrollViewer>(NotesList);
                if (scrollViewer is null)
                {
                    return;
                }

                if (plan.ScrollTargetNoteId is { } targetId
                    && FindNoteRow(targetId) is { } target)
                {
                    NotesList.ScrollIntoView(target);
                    NotesList.UpdateLayout();
                    if (NotesList.ItemContainerGenerator.ContainerFromItem(target)
                        is FrameworkElement targetContainer)
                    {
                        var currentTop = targetContainer.TranslatePoint(new Point(0, 0), scrollViewer).Y;
                        scrollViewer.ScrollToVerticalOffset(
                            scrollViewer.VerticalOffset
                            + currentTop
                            - plan.ScrollTargetOffsetPixels);
                        NotesList.UpdateLayout();
                    }
                }

                if (plan.EnsureVisibleNoteId is { } selectedId
                    && FindNoteRow(selectedId) is { } selected)
                {
                    var selectedContainer =
                        NotesList.ItemContainerGenerator.ContainerFromItem(selected)
                        as FrameworkElement;
                    if (selectedContainer is null
                        || !IsElementVisibleInViewport(selectedContainer, scrollViewer))
                    {
                        NotesList.ScrollIntoView(selected);
                    }
                }
            },
            DispatcherPriority.Loaded);
    }

    private static bool IsElementVisibleInViewport(
        FrameworkElement element,
        ScrollViewer scrollViewer)
    {
        var top = element.TranslatePoint(new Point(0, 0), scrollViewer).Y;
        var bottom = top + element.ActualHeight;
        return bottom > 0 && top < scrollViewer.ViewportHeight;
    }

    private static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                return match;
            }

            if (FindVisualChild<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject? parent)
        where T : DependencyObject
    {
        if (parent is null)
        {
            yield break;
        }

        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is null)
            {
                continue;
            }

            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in FindVisualChildren<T>(child))
            {
                yield return nested;
            }
        }
    }

    private void ApplyNotesPresentation()
    {
        var presentation = _library.Presentation;
        var isError = presentation.State == NativeNoteLibraryState.Error;
        NotesList.Visibility = presentation.ShowList ? Visibility.Visible : Visibility.Collapsed;
        NotesStatePanel.Visibility = presentation.ShowOverlay
            ? Visibility.Visible
            : Visibility.Collapsed;
        NotesRefreshBar.Visibility = presentation.ShowInlineProgress
            ? Visibility.Visible
            : Visibility.Collapsed;
        NotesInlineErrorPanel.Visibility = presentation.ShowInlineError
            ? Visibility.Visible
            : Visibility.Collapsed;
        NotesInlineRetryButton.Visibility = presentation.ShowRetryAction
            ? Visibility.Visible
            : Visibility.Collapsed;
        NotesStateFeedback.State = presentation.State switch
        {
            NativeNoteLibraryState.Loading => PimFeedbackState.Loading,
            NativeNoteLibraryState.EmptyLibrary or NativeNoteLibraryState.EmptySearch => PimFeedbackState.Empty,
            NativeNoteLibraryState.Error => PimFeedbackState.Error,
            _ => PimFeedbackState.Ready,
        };
        NotesStateFeedback.Message = presentation.Title;
        var reason = _notesReadError ?? _library.Error ?? presentation.Detail;
        NotesStateFeedback.Details = isError ? reason : presentation.Detail;
        NotesStateFeedback.ActionText = presentation.ShowRetryAction ? "重试读取" : string.Empty;
        NotesStateCreateButton.Visibility =
            presentation.ShowCreateAction ? Visibility.Visible : Visibility.Collapsed;
        NotesStateClearSearchButton.Visibility =
            presentation.ShowClearSearchAction ? Visibility.Visible : Visibility.Collapsed;
        NotesInlineErrorText.Text = presentation.ShowInlineError ? $"更新失败：{reason}" : string.Empty;
        var hasErrorDetails = IsAdministrator
            && isError
            && !string.IsNullOrWhiteSpace(_notesErrorDetails);
        var detailsVisibility = hasErrorDetails ? Visibility.Visible : Visibility.Collapsed;
        var detailsText = IsAdministrator
            ? _notesErrorDetails ?? string.Empty
            : string.Empty;
        NotesStateErrorDetails.Visibility = detailsVisibility;
        NotesInlineErrorDetails.Visibility = detailsVisibility;
        NotesStateErrorDetailsText.Text = detailsText;
        NotesInlineErrorDetailsText.Text = detailsText;
        if (!hasErrorDetails)
        {
            NotesStateErrorDetails.IsExpanded = false;
            NotesInlineErrorDetails.IsExpanded = false;
        }
        var showHistoryDetails = IsAdministrator
            && !isError
            && _notesReadFailureHistory.Count > 0;
        NotesHistoryErrorPanel.Visibility = showHistoryDetails
            ? Visibility.Visible
            : Visibility.Collapsed;
        NotesHistoryErrorDetails.Visibility = showHistoryDetails
            ? Visibility.Visible
            : Visibility.Collapsed;
        NotesHistoryErrorDetailsText.Text = detailsText;
        if (!showHistoryDetails)
        {
            NotesHistoryErrorDetails.IsExpanded = false;
        }
        if (IsOrganizationRecycleBinView)
        {
            NotesList.Visibility = Visibility.Collapsed;
            NotesStatePanel.Visibility = Visibility.Collapsed;
            NotesRefreshBar.Visibility = Visibility.Collapsed;
            NotesInlineErrorPanel.Visibility = Visibility.Collapsed;
        }
    }

    private LocalNoteSort SelectedNoteSort
        => NotesSortBox.SelectedIndex == 1
            ? LocalNoteSort.CreatedAtDescending
            : LocalNoteSort.UpdatedAtDescending;

    private bool IsNotesListContextCurrent(
        long listGeneration,
        CloudNoteAccountScope? account,
        long accountGeneration)
        => !_closed
           && listGeneration == Interlocked.Read(ref _notesLoadGeneration)
           && account == _cloud.CurrentAccountScope
           && accountGeneration == _cloud.AccountGeneration;

    private NativeNoteListRow? FindNoteRow(Guid? noteId)
        => noteId is { } id && id != Guid.Empty
            ? _notes.FirstOrDefault(row => row.Note.NoteId == id)
            : null;

    private void UpdateNotesState()
    {
        if (IsOrganizationRecycleBinView)
        {
            NotesListStatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (_notesBusy || _library.Error is not null
            || (_hasLoadedNotes && _notes.Count == 0 && _notesReadError is null
                && _notesReadFailures.Count == 0 && _notesStatusFailureCount == 0))
        {
            NotesListStatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        var state = NativeNoteListStateView.Build(
            _notesBusy,
            _hasLoadedNotes,
            _notes.Count,
            _lastNotesQuery,
            _notesReadError,
            _notesReadFailures,
            _notesStatusFailureCount);
        var isEmptyState = state.Text is "还没有笔记。" or "没有匹配的笔记。";
        NotesListStatePanel.Visibility = state.Show ? Visibility.Visible : Visibility.Collapsed;
        NotesListStatePanel.State = state.ShowRetry
            ? PimFeedbackState.Error
            : isEmptyState
                ? PimFeedbackState.Empty
                : PimFeedbackState.Ready;
        NotesListStatePanel.Message = state.Text;
        NotesListStatePanel.Details = state.ShowRetry
            ? "确认本机文件或账号状态后可以重试读取。"
            : string.Empty;
        NotesListStatePanel.ActionText = state.ShowRetry ? "重试" : string.Empty;
        NotesListStatePanel.IsActionEnabled = !_notesBusy;
    }

    private static string FriendlyStatusError(Exception exception)
        => CloudNoteErrorMessage.Describe(exception);

    private static NativeNoteStatusCacheKey? StatusCacheKeyFor(
        NativeNoteListRow row,
        CloudNoteAccountScope? account,
        long accountGeneration)
        => row.Presentation.ProcessingTarget is { } target && account is not null
            ? new NativeNoteStatusCacheKey(
                row.Note.NoteId,
                row.Note.CurrentVersionId,
                target,
                account,
                accountGeneration)
            : null;

    private void PruneNoteStatusCache(
        IReadOnlyList<NativeNoteListRow> rows,
        CloudNoteAccountScope? account,
        long accountGeneration)
    {
        var keep = rows
            .Select(row => StatusCacheKeyFor(row, account, accountGeneration))
            .OfType<NativeNoteStatusCacheKey>()
            .ToHashSet();
        foreach (var key in _noteStatusCache.Keys
                     .Where(key =>
                         !keep.Contains(key)
                         || key.Account != account
                         || key.AccountGeneration != accountGeneration)
                     .ToArray())
        {
            _noteStatusCache.Remove(key);
        }
    }

    private void CancelNoteStatusLoading()
    {
        var cts = Interlocked.Exchange(ref _noteStatusCts, null);
        cts?.Cancel();
    }

    private async Task RefreshNoteStatusSummariesAsync(
        long listGeneration,
        CloudNoteAccountScope? account,
        long accountGeneration)
    {
        CancelNoteStatusLoading();
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _noteStatusCts, cts);
        if (account is null)
        {
            _notesStatusFailureCount = 0;
            UpdateNotesState();
            return;
        }

        var jobs = _notes
            .Where(row => row.NeedsProcessingStatusLoad)
            .Select(row => new NativeNoteStatusJob(
                row,
                row.CreateStatusRequest(listGeneration, account, accountGeneration)))
            .Where(job => job.Request is not null)
            .ToArray();
        if (jobs.Length == 0)
        {
            _notesStatusFailureCount = 0;
            UpdateNotesState();
            return;
        }

        foreach (var job in jobs)
        {
            job.Row.SetProcessingStatusLoading();
        }

        var results = new ConcurrentBag<NativeNoteStatusResult>();
        try
        {
            await Parallel.ForEachAsync(
                jobs,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4,
                    CancellationToken = cts.Token,
                },
                async (job, cancellationToken) =>
                {
                    var request = job.Request!;
                    try
                    {
                        var status = await _cloud.GetProcessingStatusAsync(
                            request.Target.NoteId,
                            request.Target.VersionId,
                            cancellationToken);
                        results.Add(new NativeNoteStatusResult(request, status, null));
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        results.Add(new NativeNoteStatusResult(request, null, ex));
                    }
                });
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return;
        }

        if (_closed
            || !IsNotesListContextCurrent(listGeneration, account, accountGeneration))
        {
            return;
        }

        foreach (var result in results)
        {
            var row = FindNoteRow(result.Request.LocalNoteId);
            if (row is null
                || row.Note.CurrentVersionId != result.Request.LocalVersionId
                || !result.Request.IsCurrent(
                    Interlocked.Read(ref _notesLoadGeneration),
                    row.Note.NoteId,
                    row.Note.CurrentVersionId,
                    row.Presentation.ProcessingTarget,
                    account,
                    accountGeneration,
                    _closed))
            {
                continue;
            }

            if (result.Status is not null)
            {
                row.SetProcessingStatus(result.Status);
                if (StatusCacheKeyFor(row, account, accountGeneration) is { } cacheKey)
                {
                    _noteStatusCache[cacheKey] = result.Status;
                }
            }
            else
            {
                row.SetProcessingStatusFailure(
                    FriendlyStatusError(result.Exception ?? new InvalidOperationException()));
                if (StatusCacheKeyFor(row, account, accountGeneration) is { } cacheKey)
                {
                    _noteStatusCache.Remove(cacheKey);
                }
            }
        }

        _notesStatusFailureCount = _notes.Count(row => row.StatusLoadFailed);
        UpdateNotesState();
    }

    private void UpdateMaterials(bool rebuildFlow = true)
    {
        if (_current is null)
        {
            MaterialsText.Text = "材料 · 尚无材料";
            _materialBinding.Bind([]);
            DeleteHandwritingButton.IsEnabled = false;
            ContinueRecordingButton.Visibility = Visibility.Collapsed;
            InterruptedRecordingPicker.Visibility = Visibility.Collapsed;
            InterruptedRecordingPicker.ItemsSource = null;
            SetDocumentFlow(string.Empty);
            ApplyEditorInteractionState();
            return;
        }

        _materialBinding.Bind(_current.Materials);
        UpdateMaterialPresentation(rebuildFlow);
        ApplyRecoveredRecordingPresentation();
    }

    private void UpdateMaterialPresentation(bool rebuildFlow = true)
    {
        if (_current is null)
        {
            return;
        }

        var recordings = NoteRecordingMetrics.CountRecordings(_current.Materials);
        var photos = _current.Materials.Count(item => item.Kind == LocalNoteMaterialKind.Photo);
        var handwriting = _current.Materials.Count(item => item.Kind == LocalNoteMaterialKind.Handwriting);
        MaterialsText.Text = $"材料 · 照片 {photos} · 手写 {handwriting} · 音频 {recordings}";
        if (_current.IsServerSourceReadOnly)
        {
            MaterialsText.Text += " · 云端混排原件只读，导出保留完整块序";
        }

        UpdateDeleteHandwritingButtonState();
        if (rebuildFlow)
        {
            SetDocumentFlow(GetDocumentMarkdown());
        }

        ApplyEditorInteractionState();
        UpdateWindowChrome();
    }

    private void UpdateDeleteHandwritingButtonState()
    {
        DeleteHandwritingButton.IsEnabled = _current is
            { IsServerSourceReadOnly: false, IsLocalPayloadCleaned: false }
            && !_finishing
            && !_closing
            && MaterialsList.SelectedItem is LocalNoteMaterial { Kind: LocalNoteMaterialKind.Handwriting };
    }

    private void ApplyEditorInteractionState()
    {
        var hasCurrent = _current is not null;
        var readOnly = hasCurrent
            && (_current!.IsServerSourceReadOnly || _current.IsLocalPayloadCleaned);
        var canInteract = !_finishing && !_closing;
        var canEdit = hasCurrent
            && canInteract
            && !PayloadReceiptInFlight;
        var recordingState = _recording.CurrentState;
        var stopping = recordingState.Phase == WindowsRecordingPhase.Stopping;
        var hasInlineDraft =
            HasOpenInlineHandwritingEditor() || _inlineHandwritingOpenInFlight > 0;
        TitleBox.IsEnabled = canEdit;
        TitleBox.IsReadOnly = readOnly || PayloadReceiptInFlight;
        foreach (var editor in _flowEditors.Values)
        {
            editor.IsEnabled = canEdit;
            editor.IsReadOnly = readOnly || PayloadReceiptInFlight;
        }
        var canResize = canEdit && !readOnly && !hasInlineDraft;
        foreach (var resizeHandle in FindVisualChildren<HandwritingResizeHandle>(
                     DocumentFlowPanel))
        {
            if (resizeHandle.IsInlineEditorHandle)
            {
                resizeHandle.IsEnabled = canEdit && !readOnly;
                continue;
            }

            var selected = resizeHandle.Tag is Guid materialId
                && materialId == _selectedInlineHandwritingMaterialId;
            resizeHandle.IsEnabled = canResize && selected;
            resizeHandle.Visibility = resizeHandle.IsEnabled
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (resizeHandle.Parent is Grid
                {
                    Tag: InlineHandwritingCardResizeBinding,
                } decor)
            {
                decor.Visibility = resizeHandle.Visibility;
            }
        }
        RefreshInlineHandwritingCardVisuals(canResize);
        var canStartMaterialImport = canEdit
            && !readOnly
            && !hasInlineDraft
            && !_materialImportInFlight;
        AddPhotoButton.IsEnabled = canStartMaterialImport;
        AddHandwritingButton.IsEnabled = canStartMaterialImport;
        AddRecordingButton.IsEnabled = canStartMaterialImport;
        ImportPackageButton.IsEnabled = canInteract && !_materialImportInFlight;
        ExportButton.IsEnabled = canEdit;
        RecordButton.IsEnabled = canInteract
            && !stopping
            && (recordingState.IsRecording || canEdit && !readOnly);
        PauseRecordingButton.IsEnabled = canInteract
            && !stopping
            && recordingState.Phase is WindowsRecordingPhase.Recording
                or WindowsRecordingPhase.Resumed;
        ContinueRecordingButton.IsEnabled = canInteract
            && !stopping
            && (recordingState.Phase is WindowsRecordingPhase.Suspended
                or WindowsRecordingPhase.Interrupted
                || _current?.EffectiveInterruptedRecordings.Count > 0
                    && !recordingState.IsRecording);
        var recordingNoteId = recordingState.IsRecording ? recordingState.NoteId : null;
        var recordingInAnotherNote = recordingNoteId.HasValue && recordingNoteId != _current?.NoteId;
        ReturnToRecordingButton.Visibility = recordingInAnotherNote ? Visibility.Visible : Visibility.Collapsed;
        ReturnToRecordingButton.IsEnabled = canInteract;
        if (recordingInAnotherNote)
        {
            var recordingTitle = FindNoteRow(recordingNoteId)?.Note.Title;
            ReturnToRecordingButton.Content = recordingTitle is { Length: > 0 }
                ? $"返回录音：{recordingTitle}"
                : "返回正在录音的笔记";
        }
        UpdateFloatingRecordingControl(recordingState, hasCurrent);
        FinishButton.IsEnabled = canEdit && !readOnly;
        EditorSaveButton.IsEnabled = canEdit && !readOnly && !hasInlineDraft;
        CloudPanelToggleButton.IsEnabled = canEdit;
        NotesList.IsEnabled = canInteract;
        SearchBox.IsEnabled = canInteract;
        NewNoteButton.IsEnabled = canInteract;
        LibraryToggleButton.IsEnabled = canInteract;
        DocumentFlowPanel.IsEnabled = canInteract;
        MaterialsList.IsEnabled = canInteract;
        CloudPanel.IsEnabled = canInteract && !PayloadReceiptInFlight;
        UpdateDeleteHandwritingButtonState();
        ApplyRecordingMarkerState(recordingState);
    }

    private void UpdateFloatingRecordingControl(
        WindowsRecordingState state,
        bool hasCurrentNote)
    {
        var shouldShow = hasCurrentNote || state.IsRecording;
        if (!shouldShow)
        {
            if (FloatingRecordingControlRoot.Visibility == Visibility.Visible)
            {
                _recordingControlCollapseTimer.Stop();
                FloatingRecordingControlRoot.Visibility = Visibility.Collapsed;
                SetRecordingControlExpanded(expanded: true);
            }

            return;
        }

        var wasHidden = FloatingRecordingControlRoot.Visibility != Visibility.Visible;
        FloatingRecordingControlRoot.Visibility = Visibility.Visible;
        if (wasHidden)
        {
            ResetRecordingControlCollapseTimer();
        }

        var noteTitle = _current?.Title;
        if (state.IsRecording && state.NoteId is { } recordingNoteId)
        {
            if (_recordingControlNoteId != recordingNoteId)
            {
                _recordingControlNoteId = recordingNoteId;
                _recordingControlNoteTitle = null;
            }

            var visibleTitle = FindNoteRow(recordingNoteId)?.Note.Title
                ?? (_current?.NoteId == recordingNoteId ? _current.Title : null);
            if (!string.IsNullOrWhiteSpace(visibleTitle))
            {
                _recordingControlNoteTitle = visibleTitle;
            }

            noteTitle = _recordingControlNoteTitle;
        }
        else
        {
            _recordingControlNoteId = null;
            _recordingControlNoteTitle = null;
        }
        var displayTitle = string.IsNullOrWhiteSpace(noteTitle)
            ? "未命名笔记"
            : noteTitle;
        RecordingControlNoteText.Text = displayTitle;

        var status = state.IsRecording
            ? DescribeRecordingState(state)
            : state.Phase switch
            {
                WindowsRecordingPhase.Interrupted => "录音已中断，可继续",
                WindowsRecordingPhase.StopFailed => "录音停止，等待重试保存",
                _ when _current?.EffectiveInterruptedRecordings.Count > 0
                    => "有中断录音可继续",
                WindowsRecordingPhase.Completed => "录音已结束",
                _ => "未录音",
            };
        if (state.IsRecording
            && state.SegmentNumber > 0
            && state.Phase is not WindowsRecordingPhase.Recording)
        {
            status += $" · 录音 {state.SegmentNumber}";
        }

        RecordingControlStatusText.Text = status;
        var clock = NativeNotePresentation.RecordingClock(state.Elapsed);
        RecordingControlElapsedText.Text = $"累计 {clock}";
        RecordingControlExpandButton.ToolTip = $"{displayTitle} · {status} · 累计 {clock}";
        System.Windows.Automation.AutomationProperties.SetName(
            RecordingControlExpandButton,
            $"显示录音控制，{displayTitle}，{status}，累计 {clock}");
        SetRecordingWaveformBars(RecordingControlWaveformBars, state.WaveformPeaks);
        SetRecordingWaveformBars(RecordingControlCompactWaveformBars, state.WaveformPeaks);
    }

    private void AddRecordingWaveformBars(Panel panel, double width)
    {
        for (var index = 0; index < 12; index++)
        {
            panel.Children.Add(new Border
            {
                Width = width,
                Height = 2,
                Margin = new Thickness(width / 2, 0, width / 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = (WpfBrush)FindResource("PimActivityBrush"),
            });
        }
    }

    private static void SetRecordingWaveformBars(
        Panel panel,
        IReadOnlyList<double> peaks)
    {
        var firstPeakIndex = peaks.Count - panel.Children.Count;
        for (var index = 0; index < panel.Children.Count; index++)
        {
            var peakIndex = firstPeakIndex + index;
            var peak = peakIndex >= 0 && peakIndex < peaks.Count
                ? Math.Clamp(peaks[peakIndex], 0, 1)
                : 0;
            ((Border)panel.Children[index]).Height = 2 + Math.Sqrt(peak) * 24;
        }
    }

    private void ResetRecordingControlCollapseTimer()
    {
        if (_closed || FloatingRecordingControlRoot.Visibility != Visibility.Visible)
        {
            return;
        }

        SetRecordingControlExpanded(expanded: true);
        _recordingControlCollapseTimer.Stop();
        _recordingControlCollapseTimer.Start();
    }

    private void SetRecordingControlExpanded(bool expanded)
    {
        _recordingControlCollapsed = !expanded;
        RecordingControlExpanded.Visibility = expanded
            ? Visibility.Visible
            : Visibility.Collapsed;
        RecordingControlExpandButton.Visibility = expanded
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnRecordingControlCollapseTimerTick(object? sender, EventArgs e)
    {
        if (FloatingRecordingControlRoot.Visibility != Visibility.Visible)
        {
            _recordingControlCollapseTimer.Stop();
            return;
        }

        var restoreKeyboardFocus = FloatingRecordingControlRoot.IsKeyboardFocusWithin;
        _recordingControlCollapseTimer.Stop();
        SetRecordingControlExpanded(expanded: false);
        if (restoreKeyboardFocus)
        {
            RecordingControlExpandButton.Focus();
        }
    }

    private void OnRecordingControlMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_recordingControlCollapsed)
        {
            ResetRecordingControlCollapseTimer();
        }
    }

    private void OnRecordingControlTouchDown(object sender, TouchEventArgs e)
    {
        if (!_recordingControlCollapsed)
        {
            ResetRecordingControlCollapseTimer();
        }
    }

    private void OnRecordingControlKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _recordingControlCollapseTimer.Stop();
            SetRecordingControlExpanded(expanded: false);
            RecordingControlExpandButton.Focus();
            e.Handled = true;
            return;
        }

        ResetRecordingControlCollapseTimer();
    }

    private void OnRecordingControlLostKeyboardFocus(
        object sender,
        KeyboardFocusChangedEventArgs e)
    {
        if (!FloatingRecordingControlRoot.IsKeyboardFocusWithin
            && !_recordingControlCollapsed)
        {
            ResetRecordingControlCollapseTimer();
        }
    }

    private void OnCollapseRecordingControl(object sender, RoutedEventArgs e)
    {
        _recordingControlCollapseTimer.Stop();
        SetRecordingControlExpanded(expanded: false);
        RecordingControlExpandButton.Focus();
    }

    private void OnExpandRecordingControl(object sender, RoutedEventArgs e)
    {
        ResetRecordingControlCollapseTimer();
        var focusTarget = RecordButton.IsEnabled
            ? RecordButton
            : RecordingControlCollapseButton;
        if (PauseRecordingButton.Visibility == Visibility.Visible
            && PauseRecordingButton.IsEnabled)
        {
            focusTarget = PauseRecordingButton;
        }
        else if (ContinueRecordingButton.Visibility == Visibility.Visible
            && ContinueRecordingButton.IsEnabled)
        {
            focusTarget = ContinueRecordingButton;
        }
        else if (ReturnToRecordingButton.Visibility == Visibility.Visible
            && ReturnToRecordingButton.IsEnabled)
        {
            focusTarget = ReturnToRecordingButton;
        }

        focusTarget.Focus();
    }

    private void SetDocumentFlow(string markdown)
    {
        _trackedMarkerInsertion = null;
        if (_current is null)
        {
            _flow = null;
            _flowTexts.Clear();
            _flowEditors.Clear();
            _inlineHandwritingSessions.Clear();
            _inlineHandwritingSessionNoteId = null;
            _selectedInlineHandwritingMaterialId = null;
            DocumentFlowPanel.Children.Clear();
            RefreshNoteContentPages();
            return;
        }

        EnsureInlineHandwritingStateForNote(_current.NoteId);
        _flow = NativeNoteFlowDocument.Create(
            markdown,
            _current.Materials,
            _current.ServerSource);
        _flowTexts.Clear();
        foreach (var block in _flow.Blocks.Where(block => block.IsEditableText))
        {
            _flowTexts[block.BlockId!] = block.Text;
        }

        RenderDocumentFlow();
        RefreshNoteContentPages();
    }

    private void RefreshNoteContentPages()
    {
        var key = _current is null
            ? null
            : $"{_current.NoteId:D}|{_current.ServerSource?.SourceVersionId:D}";
        if (!string.Equals(key, _contentPageKey, StringComparison.Ordinal))
        {
            _contentPageKey = key;
            Interlocked.Increment(ref _transcriptLoadGeneration);
            _transcriptLoadedFor = null;
            _transcriptLoadError = null;
            _transcriptTargetForLoad = null;
            _transcriptSegments = [];
            _localRecordingPlaybackLoadedFor = null;
            _recordingMarkerCollections.Clear();
            RecordingMarkersPanel.Children.Clear();
            TranscriptRecordingsPanel.Children.Clear();
            StopTranscriptPlayback(deleteWave: true);
            TranscriptBox.Text = string.Empty;
            TranscriptBox.Visibility = Visibility.Collapsed;
            TranscriptStateText.Text = "转写来自服务器当前处理结果。";
            if (_appliedSearchTarget is { Field: "transcript" } applied
                && _current is not null
                && applied.LocalNoteId == _current.NoteId)
            {
                _appliedSearchTargetStale = true;
            }
        }

        ReadServerNotePageFields(
            _current?.ServerSource,
            out var summary,
            out var overview,
            out var tags);
        if (!string.Equals(SummaryBox.Text, summary, StringComparison.Ordinal))
        {
            SummaryBox.Text = summary;
        }
        if (!string.Equals(OverviewBox.Text, overview, StringComparison.Ordinal))
        {
            OverviewBox.Text = overview;
        }
        if (!string.Equals(TagsBox.Text, tags, StringComparison.Ordinal))
        {
            TagsBox.Text = tags;
        }

        if (_current is null)
        {
            TranscriptStateText.Text = "转写来自服务器当前处理结果。";
            NoteContentTabs.SelectedIndex = 0;
            return;
        }

        if (_current.ServerSource is not { } source)
        {
            TranscriptStateText.Text =
                "本机笔记没有服务器转写；本机录音可在此试听。";
            if (NoteContentTabs.SelectedIndex == 3)
            {
                _ = LoadLocalRecordingPlaybackAsync();
            }
            RevalidateAppliedSearchTargetAfterSourcePages();
            return;
        }

        if (NoteContentTabs.SelectedIndex == 3)
        {
            EnsureTranscriptLoad(source);
        }
        RevalidateAppliedSearchTargetAfterSourcePages();
    }

    private void OnNoteContentTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, NoteContentTabs)
            || NoteContentTabs.SelectedIndex != 3
            || _current is null)
        {
            return;
        }

        if (_current.ServerSource is { } source)
        {
            // Re-selecting the transcript tab retries a previous load failure.
            EnsureTranscriptLoad(source, retryFailed: true);
        }
        else
        {
            _ = LoadLocalRecordingPlaybackAsync();
        }
    }

    private async Task LoadLocalRecordingPlaybackAsync()
    {
        var current = _current;
        if (current is null || current.ServerSource is not null)
        {
            return;
        }

        var loadKey = $"{current.NoteId:D}|{current.CurrentVersionId:D}";
        if (_localRecordingPlaybackLoadedFor == loadKey
            || _localRecordingPlaybackLoadedFor == "loading:" + loadKey)
        {
            return;
        }

        _localRecordingPlaybackLoadedFor = "loading:" + loadKey;
        try
        {
            var materials = await _store.ResolveVersionMaterialsAsync(
                current.NoteId,
                current.CurrentVersionId);
            if (_closed
                || _current?.NoteId != current.NoteId
                || _current.CurrentVersionId != current.CurrentVersionId
                || NoteContentTabs.SelectedIndex != 3)
            {
                if (_localRecordingPlaybackLoadedFor == "loading:" + loadKey)
                {
                    _localRecordingPlaybackLoadedFor = null;
                }
                return;
            }

            TranscriptRecordingsPanel.Children.Clear();
            await LoadRecordingMarkersForCurrentNoteAsync(current.NoteId, materials);
            var recordings = materials
                .Where(material => material.Material.RecordingId is not null
                    && material.Material.Kind is LocalNoteMaterialKind.Recording
                        or LocalNoteMaterialKind.RecordingSegment)
                .GroupBy(material => material.Material.RecordingId!.Value)
                .OrderBy(group => group.Min(material => material.Material.AddedAt))
                .ThenBy(group => group.Min(material => material.Material.RecordingSegment ?? 1))
                .ToArray();
            for (var index = 0; index < recordings.Length; index++)
            {
                var recordingId = recordings[index].Key;
                var recordingMaterials = recordings[index]
                    .OrderBy(material => material.Material.RecordingSegment ?? 1)
                    .ThenBy(material => material.Material.RecordingChunkIndex ?? 1)
                    .ToArray();
                var group = new StackPanel { Margin = new Thickness(0, 8, 0, 4) };
                group.Children.Add(new TextBlock
                {
                    Text = $"录音 {index + 1} · 本地",
                    FontSize = 15,
                    FontWeight = FontWeights.SemiBold,
                });
                var play = new Button
                {
                    Content = "试听原音频",
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 4, 0, 0),
                    IsEnabled = !IsRecordingCaptureActive(_recording.CurrentState),
                };
                play.Click += async (_, _) => await PlayLocalRecordingAsync(
                    current.NoteId,
                    current.CurrentVersionId,
                    recordingId,
                    recordingMaterials);
                group.Children.Add(play);
                TranscriptRecordingsPanel.Children.Add(group);
            }

            TranscriptStateText.Text = recordings.Length == 0
                ? "当前内容没有可回放的本机录音。"
                : "本机录音可在此试听。";
            _localRecordingPlaybackLoadedFor = loadKey;
        }
        catch (Exception ex)
        {
            if (_current?.NoteId == current.NoteId
                && _current.CurrentVersionId == current.CurrentVersionId)
            {
                _localRecordingPlaybackLoadedFor = null;
                TranscriptStateText.Text = "本机录音材料暂不可用；可重新打开转写页后重试。";
            }
            Services.Logger.Warn(
                $"Native local recording list unavailable: {ex.GetType().Name}");
        }
    }

    private async Task PlayLocalRecordingAsync(
        Guid noteId,
        Guid versionId,
        Guid recordingId,
        IReadOnlyList<LocalNoteMaterialFile> recordingMaterials,
        long startOffsetSamples = 0)
    {
        if (IsRecordingCaptureActive(_recording.CurrentState))
        {
            RecordingStatusText.Text = "录音过程中无法回放。";
            return;
        }

        var current = _current;
        if (current is null
            || current.ServerSource is not null
            || current.NoteId != noteId
            || current.CurrentVersionId != versionId)
        {
            TranscriptStateText.Text = "本机笔记内容已变化，请重新打开转写后再播放。";
            return;
        }

        StopTranscriptPlayback(deleteWave: true);
        var cancellation = new CancellationTokenSource();
        _transcriptPlaybackCancellation = cancellation;
        var playbackGeneration = Interlocked.Read(ref _transcriptPlaybackGeneration);
        try
        {
            var orderedMaterials = recordingMaterials
                .Where(material => material.Material.RecordingId == recordingId
                    && material.Material.Kind is LocalNoteMaterialKind.Recording
                        or LocalNoteMaterialKind.RecordingSegment)
                .OrderBy(material => material.Material.AddedAt)
                .ThenBy(material => material.Material.RecordingSegment ?? 1)
                .ThenBy(material => material.Material.RecordingChunkIndex ?? 1)
                .ThenBy(material => material.Material.MaterialId)
                .ToArray();
            if (orderedMaterials.Length == 0)
            {
                throw new InvalidDataException("本机内容没有该录音的音频分片。");
            }

            AcquireTranscriptPlaybackMaterialLeases(orderedMaterials);
            var chunks = new List<TranscriptPlaybackChunk>(orderedMaterials.Length);
            long baseSample = 0;
            for (var index = 0; index < orderedMaterials.Length; index++)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var material = orderedMaterials[index];
                var mediaType = RecordingPlaybackWave.InferMediaType(material.Material.DisplayName);
                if (mediaType == "application/octet-stream")
                {
                    mediaType = material.Material.MediaType.ToLowerInvariant() switch
                    {
                        "audio/ogg" => "audio/ogg",
                        "audio/wav" or "audio/x-wav" => "audio/wav",
                        _ => "application/octet-stream",
                    };
                }
                if (mediaType is not ("audio/ogg" or "audio/wav"))
                {
                    throw new InvalidDataException("本机录音材料格式暂不受播放器支持。");
                }

                var playbackMaterial = material with
                {
                    Material = material.Material with { MediaType = mediaType },
                };
                var samples = playbackMaterial.Material.RecordingSamples
                    ?? await Task.Run(
                        () => RecordingPlaybackWave.GetSampleCount(playbackMaterial),
                        cancellation.Token);
                if (samples <= 0)
                {
                    throw new InvalidDataException("本机录音分片没有可播放样本。");
                }

                chunks.Add(new TranscriptPlaybackChunk(
                    index,
                    material.Material.RelativePath,
                    material.Material.ContentSha256,
                    material.Material.Length,
                    samples,
                    mediaType,
                    playbackMaterial,
                    material.Material.RecordingSegment ?? 1,
                    material.Material.RecordingChunkIndex ?? index + 1,
                    baseSample));
                baseSample = checked(baseSample + samples);
            }

            current = _current;
            if (!IsTranscriptPlaybackGenerationCurrent(playbackGeneration)
                || current is null
                || current.NoteId != noteId
                || current.CurrentVersionId != versionId
                || current.ServerSource is not null
                || IsRecordingCaptureActive(_recording.CurrentState))
            {
                ReleaseTranscriptPlaybackMaterialLeases();
                return;
            }

            var source = new TranscriptPlaybackSource(
                noteId,
                versionId,
                recordingId,
                chunks,
                baseSample);
            _transcriptPlaybackSource = source;
            _transcriptPlaybackRecordingId = recordingId;
            _transcriptPlaybackTotalSamples = baseSample;
            TranscriptStateText.Text = "本机录音播放器已准备。";
            var (startChunkIndex, startLocalSample) =
                ResolveTranscriptPlaybackOffset(source, startOffsetSamples);
            await StartTranscriptPlaybackChunkAsync(
                source,
                startChunkIndex,
                startLocalSample,
                Math.Clamp(startOffsetSamples, 0, source.TotalSamples),
                resumeAfterOpen: true,
                playbackGeneration);
        }
        catch (OperationCanceledException)
        {
            ReleaseTranscriptPlaybackMaterialLeases();
        }
        catch (Exception ex)
        {
            if (IsTranscriptPlaybackGenerationCurrent(playbackGeneration))
            {
                StopTranscriptPlayback(deleteWave: true);
                TranscriptStateText.Text = "本机录音暂时无法播放；原始材料仍保留。";
                Services.Logger.Warn(
                    $"Native local recording playback unavailable: {ex.GetType().Name}");
            }
        }
    }

    private void EnsureTranscriptLoad(
        LocalNoteServerSource source,
        bool retryFailed = false)
    {
        if (!string.IsNullOrEmpty(TranscriptBox.Text)
            || (!retryFailed && _transcriptLoadError is not null))
        {
            return;
        }

        var key = TranscriptKey(source);
        if (string.Equals(_transcriptLoadedFor, key, StringComparison.Ordinal)
            || string.Equals(
                _transcriptLoadedFor,
                "loading:" + key,
                StringComparison.Ordinal))
        {
            return;
        }

        var target = _appliedSearchTarget is { Field: "transcript" } applied
                     && _current is not null
                     && applied.LocalNoteId == _current.NoteId
            ? applied
            : null;
        StartTranscriptLoad(source, target);
    }

    private void RevalidateAppliedSearchTargetAfterSourcePages()
    {
        if (_appliedSearchTarget is not { } target
            || _current is null
            || target.LocalNoteId != _current.NoteId)
        {
            return;
        }

        TextBox? box = target.Field switch
        {
            "summary" => SummaryBox,
            "overview" => OverviewBox,
            "tags" => TagsBox,
            "title" => TitleBox,
            _ => null,
        };
        if (box is not null)
        {
            if (FirstSearchTerm(box.Text, target.Query) is { } match)
            {
                if (_appliedSearchTargetStale)
                {
                    SelectTextBoxMatch(box, match);
                    _appliedSearchTargetStale = false;
                    SummaryHitText.Text =
                        $"命中来源：{ServerSearchFieldLabel(target.Field)} · "
                        + "已在总结页头部标出真实命中。";
                    SummaryHitText.Visibility = Visibility.Visible;
                    RestoreAppliedSearchNotice();
                }
            }
            else
            {
                box.SelectionLength = 0;
                _appliedSearchTargetStale = true;
                if (target.Field is "title" or "tags")
                {
                    SummaryHitText.Text =
                        $"命中来源：{ServerSearchFieldLabel(target.Field)} · "
                        + "当前内容中已没有原关键词，未高亮过期位置。";
                    SummaryHitText.Visibility = Visibility.Visible;
                }
                SetSearchTargetNotice(
                    $"该处已更新：当前{ServerSearchFieldLabel(target.Field)}中没有"
                    + $"“{ShortenForNotice(target.Query)}”，已撤回过期高亮；"
                    + "返回后搜索条件与已加载结果仍保留。");
            }
            return;
        }

        if (target.Field == "transcript"
            && _appliedSearchTargetStale
            && !string.IsNullOrWhiteSpace(TranscriptBox.Text))
        {
            ReapplyTranscriptTargetAfterLoad(target);
        }
    }

    private static void ReadServerNotePageFields(
        LocalNoteServerSource? source,
        out string summary,
        out string overview,
        out string tags)
    {
        summary = string.Empty;
        overview = string.Empty;
        tags = string.Empty;
        if (source is null || string.IsNullOrWhiteSpace(source.NoteJson))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(source.NoteJson);
            var root = document.RootElement;
            if (root.TryGetProperty("summary", out var summaryValue)
                && summaryValue.ValueKind == JsonValueKind.String)
            {
                summary = summaryValue.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("overview", out var overviewValue)
                && overviewValue.ValueKind == JsonValueKind.String)
            {
                overview = overviewValue.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("tags", out var tagsValue)
                && tagsValue.ValueKind == JsonValueKind.Array)
            {
                tags = string.Join(
                    "、",
                    tagsValue
                        .EnumerateArray()
                        .Where(value => value.ValueKind == JsonValueKind.String)
                        .Select(value => value.GetString())
                        .Where(value => !string.IsNullOrWhiteSpace(value)));
            }
        }
        catch (JsonException)
        {
            // A malformed cached note.json is handled by the restore/integrity
            // checks; this projection only stays empty rather than inventing text.
        }
    }

    private static string TranscriptKey(LocalNoteServerSource source)
        => $"{source.SourceNoteId:D}|{source.SourceVersionId:D}";

    private void StartTranscriptLoad(
        LocalNoteServerSource source,
        SearchOpenTarget? target)
    {
        if (_current is null)
        {
            return;
        }

        if (target is not null)
        {
            _transcriptTargetForLoad = target;
        }
        var key = TranscriptKey(source);
        var localNoteId = _current.NoteId;
        var generation = Interlocked.Increment(ref _transcriptLoadGeneration);
        _transcriptLoadedFor = "loading:" + key;
        _transcriptLoadError = null;
        _ = LoadTranscriptAsync(
            source,
            target,
            localNoteId,
            generation,
            key);
    }

    private async Task LoadTranscriptAsync(
        LocalNoteServerSource source,
        SearchOpenTarget? target,
        Guid localNoteId,
        long generation,
        string key)
    {
        try
        {
            var status = await _cloud.GetProcessingStatusAsync(
                source.SourceNoteId,
                source.SourceVersionId);
            if (!IsTranscriptLoadCurrent(localNoteId, generation))
            {
                return;
            }
            if (!Guid.TryParse(status.Asr.TaskId, out var taskId)
                || taskId == Guid.Empty)
            {
                _transcriptLoadedFor = key;
                _transcriptSegments = [];
                _transcriptLoadError = "服务器尚未生成当前内容可读取的转写";
                TranscriptBox.Text = string.Empty;
                TranscriptStateText.Text =
                    "服务器尚未生成当前内容可读取的转写。";
                if ((_transcriptTargetForLoad ?? target) is { } unavailableTarget)
                {
                    ReapplyTranscriptTargetAfterLoad(unavailableTarget);
                }
                return;
            }

            // The formal segments operation rejects limit > 20, so read every
            // page before locating a search hit in the current transcript.
            const int segmentPageSize = 20;
            var segments = new List<NoteAsrSegmentDto>();
            var offset = 0;
            while (true)
            {
                var response = await _api.GetNoteAsrTaskSegmentsAsync(
                    taskId,
                    offset,
                    segmentPageSize);
                if (!IsTranscriptLoadCurrent(localNoteId, generation))
                {
                    return;
                }

                var page = response?.Data
                    ?? throw new InvalidDataException("服务器转写分页响应缺少内容。");
                if (page.Items.Count == 0)
                {
                    break;
                }

                segments.AddRange(page.Items);
                offset += page.Items.Count;
                if (offset >= page.Total)
                {
                    break;
                }
            }

            var orderedSegments = segments
                .OrderBy(segment => segment.Index)
                .Where(segment => !string.IsNullOrWhiteSpace(segment.Transcript))
                .Select(segment => (segment.Index, Text: segment.Transcript!))
                .ToArray();
            _transcriptSegments = orderedSegments;
            var text = string.Join(
                "\n",
                orderedSegments.Select(segment => segment.Text));
            TranscriptBox.Text = text;
            IReadOnlyList<LocalNoteMaterialFile> materialFiles;
            try
            {
                materialFiles = await _store.ResolveVersionMaterialsAsync(
                    localNoteId,
                    source.SourceVersionId);
            }
            catch (Exception ex) when (ex is LocalNoteStoreException or IOException)
            {
                materialFiles = [];
            }
            if (!IsTranscriptLoadCurrent(localNoteId, generation))
            {
                return;
            }
            RenderTranscriptSegments(
                taskId,
                segments,
                materialFiles,
                source);
            var completed = segments.Count(segment =>
                string.Equals(segment.Status, "Succeeded", StringComparison.OrdinalIgnoreCase));
            var failed = segments.Count(segment =>
                !string.Equals(segment.Status, "Succeeded", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(segment.Status, "Running", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(segment.Status, "Queued", StringComparison.OrdinalIgnoreCase));
            TranscriptStateText.Text = text.Length == 0
                ? $"服务器当前转写为空 · 已完成 {completed}/{segments.Count} 段 · 失败 {failed} 段。"
                : $"已按录音整理服务器当前转写 · 已完成 {completed}/{segments.Count} 段 · 失败 {failed} 段。";
            _transcriptLoadedFor = key;
            if ((_transcriptTargetForLoad ?? target) is { } loadedTarget)
            {
                ReapplyTranscriptTargetAfterLoad(loadedTarget);
            }
        }
        catch (Exception ex)
        {
            if (_closed)
            {
                return;
            }
            if (!IsTranscriptLoadCurrent(localNoteId, generation))
            {
                return;
            }

            _transcriptLoadedFor = null;
            _transcriptLoadError = "服务器转写暂不可用";
            TranscriptStateText.Text = "服务器转写暂不可用；可稍后重试。";
            TranscriptBox.SelectionLength = 0;
            if ((_transcriptTargetForLoad ?? target) is { } failedTarget)
            {
                _appliedSearchTargetStale = true;
                ReapplyTranscriptTargetAfterLoad(failedTarget);
            }
            Services.Logger.Warn(
                $"Native note transcript unavailable for note {source.SourceNoteId:D}:"
                + $" {ex.GetType().Name}");
        }
    }

    private bool IsTranscriptLoadCurrent(Guid localNoteId, long generation)
        => !_closed
           && Interlocked.Read(ref _transcriptLoadGeneration) == generation
           && _current?.NoteId == localNoteId;

    private void RenderTranscriptSegments(
        Guid taskId,
        IReadOnlyList<NoteAsrSegmentDto> segments,
        IReadOnlyList<LocalNoteMaterialFile> materials,
        LocalNoteServerSource serverSource)
    {
        TranscriptRecordingsPanel.Children.Clear();
        var recordingGroups = segments
            .Where(segment => Guid.TryParse(segment.RecordingId, out _))
            .GroupBy(segment => Guid.Parse(segment.RecordingId))
            .ToArray();
        var recordingNumber = 0;
        foreach (var recordingGroup in recordingGroups)
        {
            recordingNumber++;
            var recordingMaterials = materials
                .Where(material => material.Material.RecordingId == recordingGroup.Key
                    && material.Material.Kind is LocalNoteMaterialKind.Recording
                        or LocalNoteMaterialKind.RecordingSegment)
                .OrderBy(material => material.Material.RecordingSegment ?? 1)
                .ThenBy(material => material.Material.RecordingChunkIndex ?? 1)
                .ToArray();
            var heading = new TextBlock
            {
                Text = $"录音 {recordingNumber} · 已同步",
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 8, 0, 4),
            };
            TranscriptRecordingsPanel.Children.Add(heading);
            var transcriptBody = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8),
            };
            foreach (var segment in recordingGroup.OrderBy(item => item.RecordingOffsetSamples))
            {
                var offset = FormatRecordingTime(segment.RecordingOffsetSamples);
                var timeline = FormatRecordingTime(segment.TimelineOffsetSamples);
                var status = DescribeTranscriptSegmentStatus(segment.Status);
                transcriptBody.Inlines.Add(new Run
                {
                    Text = $"{offset} · 全篇 {timeline} · ",
                    FontSize = 10,
                    Foreground = (System.Windows.Media.Brush)FindResource("PimMutedTextBrush"),
                });
                var target = new TranscriptPlaybackTarget(
                    taskId,
                    serverSource.SourceNoteId,
                    serverSource.SourceVersionId,
                    recordingGroup.Key,
                    segment.SourceFileIndex,
                    segment.SourcePath,
                    segment.SourceSha256,
                    segment.SourceOffsetSamples,
                    segment.RecordingOffsetSamples,
                    recordingGroup.ToArray(),
                    recordingMaterials,
                    serverSource);
                if (!string.Equals(segment.Status, "Succeeded", StringComparison.OrdinalIgnoreCase))
                {
                    var reason = segment.Attempts.LastOrDefault()?.ErrorMessage;
                    transcriptBody.Inlines.Add(new Run
                    {
                        Text = string.IsNullOrWhiteSpace(reason)
                            ? $"{status} · "
                            : $"{status}：{reason} · ",
                        Foreground = (System.Windows.Media.Brush)FindResource("PimMutedTextBrush"),
                    });
                }

                var transcript = string.IsNullOrWhiteSpace(segment.Transcript)
                    ? "试听原音频"
                    : segment.Transcript;
                var link = new Hyperlink(new Run(transcript))
                {
                    Foreground = (System.Windows.Media.Brush)FindResource("PimTextBrush"),
                    TextDecorations = null,
                    IsEnabled = !IsRecordingCaptureActive(_recording.CurrentState),
                    ToolTip = string.IsNullOrWhiteSpace(segment.Transcript)
                        ? "从该片段起点试听录音"
                        : "从该片段起点播放录音",
                };
                link.Click += async (_, _) => await PlayTranscriptAtAsync(target);
                transcriptBody.Inlines.Add(link);
                if (segment.Attempts.Count > 0)
                {
                    var details = new Button
                    {
                        Content = "处理详情",
                        Margin = new Thickness(4, 0, 0, 0),
                        Padding = new Thickness(5, 1, 5, 1),
                        ToolTip = "按需查看该片段的处理尝试、请求编号和失败信息。",
                    };
                    details.Click += (_, _) => ShowTranscriptAttemptDetails(segment);
                    transcriptBody.Inlines.Add(new InlineUIContainer(details));
                }

                var hasPendingRetry = _pendingTranscriptRetries.ContainsKey((taskId, segment.Index));
                if (CanRetryTranscriptSegment(segment) || hasPendingRetry)
                {
                    var retry = new Button
                    {
                        Content = hasPendingRetry ? "核对恢复结果" : "重试此段",
                        Margin = new Thickness(6, 0, 0, 0),
                        Padding = new Thickness(7, 1, 7, 1),
                        IsEnabled = !IsRecordingCaptureActive(_recording.CurrentState),
                        ToolTip = hasPendingRetry
                            ? "使用原恢复标识核对请求结果，不会创建新的恢复任务。"
                            : "只重新处理此失败片段，已成功片段保持不变。",
                    };
                    retry.Click += async (_, _) =>
                    {
                        retry.IsEnabled = false;
                        var submitted = false;
                        try
                        {
                            submitted = await RetryTranscriptSegmentAsync(target, segment);
                        }
                        finally
                        {
                            retry.IsEnabled = !submitted
                                && !_closed
                                && !IsRecordingCaptureActive(_recording.CurrentState)
                                && (CanRetryTranscriptSegment(segment)
                                    || _pendingTranscriptRetries.ContainsKey((taskId, segment.Index)));
                        }
                    };
                    transcriptBody.Inlines.Add(new InlineUIContainer(retry));
                }
                transcriptBody.Inlines.Add(new Run(" "));
            }
            TranscriptRecordingsPanel.Children.Add(transcriptBody);
        }
    }

    private void ShowTranscriptAttemptDetails(NoteAsrSegmentDto segment)
    {
        var details = segment.Attempts.Count == 0
            ? "尚无处理尝试记录。"
            : string.Join(
                Environment.NewLine + Environment.NewLine,
                segment.Attempts.Select((attempt, index) =>
                {
                    var text = $"尝试 {index + 1} · {DescribeTranscriptSegmentStatus(attempt.Status)}"
                        + Environment.NewLine
                        + $"请求编号：{attempt.RequestId}";
                    if (!string.IsNullOrWhiteSpace(attempt.ErrorMessage))
                    {
                        text += Environment.NewLine + $"原因：{attempt.ErrorMessage}";
                    }

                    return text;
                }));
        MessageBox.Show(
            this,
            $"片段 {segment.Index + 1} · 共 {segment.Attempts.Count} 次尝试"
                + Environment.NewLine + Environment.NewLine + details,
            "转写处理详情",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    internal static bool CanRetryTranscriptSegment(NoteAsrSegmentDto segment)
        => CanRetryTranscriptSegment(segment.Status, segment.Attempts.Count);

    internal static bool CanRetryTranscriptSegment(string status, int attempts)
        => attempts < 10
           && status.ToUpperInvariant() is "FAILED"
               or "BLOCKED"
               or "TIMEDOUT"
               or "FAILEDVALIDATION"
               or "CANCELLED"
               or "INCOMPLETE"
               or "UNKNOWN";

    private async Task<bool> RetryTranscriptSegmentAsync(
        TranscriptPlaybackTarget target,
        NoteAsrSegmentDto segment)
    {
        var retryKey = (target.TaskId, segment.Index);
        if (_transcriptRetryInFlight.Contains(retryKey)
            || IsRecordingCaptureActive(_recording.CurrentState)
            || !CanRetryTranscriptSegment(segment)
                && !_pendingTranscriptRetries.ContainsKey(retryKey))
        {
            return false;
        }

        _transcriptRetryInFlight.Add(retryKey);
        var retryCancellation = new CancellationTokenSource();
        _transcriptRetryCancellations.Add(retryCancellation);
        var retryGateAcquired = false;
        try
        {
            await _transcriptRetryGate.WaitAsync(retryCancellation.Token);
            retryGateAcquired = true;
            var current = _current;
            var source = current?.ServerSource;
            if (current is null
                || source is null
                || source.SourceNoteId != target.SourceNoteId
                || source.SourceVersionId != target.SourceVersionId)
            {
                TranscriptStateText.Text = "笔记内容已变化，请重新打开转写后再恢复片段。";
                return false;
            }

            var auth = _auth;
            var accountScope = _cloud.CurrentAccountScope;
            if (auth is null
                || !auth.IsAuthenticated
                || !Guid.TryParse(auth.CurrentUserId, out var accountId)
                || accountScope is null
                || !string.Equals(accountScope.AccountId, accountId.ToString("D"), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    accountScope.ServerUrl,
                    ApiClient.NormalizeServerUrl(auth.ServerUrl),
                    StringComparison.OrdinalIgnoreCase))
            {
                TranscriptStateText.Text = "登录账号或服务器已变化，请重新登录并刷新笔记后再恢复片段。";
                return false;
            }

            var localNoteId = current.NoteId;
            var sourceVersionId = source.SourceVersionId;
            var transcriptGeneration = Interlocked.Read(ref _transcriptLoadGeneration);
            var cancellationToken = retryCancellation.Token;
            var segmentsResponse = await _api.GetNoteAsrTaskSegmentsAsync(
                target.TaskId,
                segment.Index,
                1,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var freshSegments = segmentsResponse is { Code: 0, Data: { } page }
                ? page.Items
                : throw new InvalidDataException(
                    segmentsResponse?.Message ?? "无法刷新当前转写片段状态。");
            var freshSegment = freshSegments.SingleOrDefault(item => item.Index == segment.Index);
            var hasPendingRequest = _pendingTranscriptRetries.TryGetValue(retryKey, out var pendingRequest);
            if (freshSegment is null
                || !CanRetryTranscriptSegment(freshSegment) && !hasPendingRequest
                || !string.Equals(freshSegment.RecordingId, segment.RecordingId, StringComparison.OrdinalIgnoreCase)
                || freshSegment.SourceFileIndex != segment.SourceFileIndex
                || !string.Equals(freshSegment.SourcePath, segment.SourcePath, StringComparison.Ordinal)
                || !string.Equals(freshSegment.SourceSha256, segment.SourceSha256, StringComparison.OrdinalIgnoreCase))
            {
                TranscriptStateText.Text = "该片段状态或来源已变化，未提交恢复请求；请刷新转写后核对。";
                return false;
            }
            segment = freshSegment;

            var taskResponse = await _api.GetNoteAsrTaskAsync(target.TaskId, cancellationToken);
            var task = taskResponse is { Code: 0 } successfulResponse
                ? successfulResponse.Data
                : throw new InvalidDataException(
                    taskResponse?.Message ?? "无法读取当前转写任务状态。");
            if (task is null
                || !Guid.TryParse(task.TaskId, out var returnedTaskId)
                || returnedTaskId != target.TaskId
                || !Guid.TryParse(task.NoteId, out var returnedNoteId)
                || returnedNoteId != target.SourceNoteId
                || !Guid.TryParse(task.VersionId, out var returnedVersionId)
                || returnedVersionId != target.SourceVersionId
                || !IsTranscriptRetryContextCurrent(
                    auth,
                    accountScope,
                    accountId,
                    localNoteId,
                    sourceVersionId,
                    transcriptGeneration))
            {
                TranscriptStateText.Text = "转写任务或登录范围已变化，请刷新后重新核对片段。";
                return false;
            }

            var isLocal = string.Equals(task.Route, "Local", StringComparison.OrdinalIgnoreCase);
            var retryConsent = task.Destination is null
                ? null
                : new AiAsrDestinationConsent
                {
                    Confirmed = task.Destination.Confirmed,
                    Endpoint = task.Destination.Endpoint,
                    ModelId = task.Destination.ModelId,
                    ModelRevision = task.Destination.ModelRevision,
                    PresetId = task.Destination.PresetId,
                    PresetVersion = task.Destination.PresetVersion,
                };
            if (!hasPendingRequest && !isLocal)
            {
                if (retryConsent is null || !retryConsent.Confirmed)
                {
                    TranscriptStateText.Text = "固定云端转写目标缺少有效确认信息，未提交恢复请求。";
                    return false;
                }

                var unknownResult = string.Equals(
                    segment.Status,
                    "Unknown",
                    StringComparison.OrdinalIgnoreCase);
                var warning = unknownResult
                    ? "上次调用结果未知，服务商可能已经处理并计费。再次提交可能重复计费。"
                    : "服务器会按原云端目标重新处理此片段，可能产生重复计费。";
                var targetLabel = $"{retryConsent.Endpoint} · {retryConsent.ModelId} {retryConsent.ModelRevision}";
                if (!_confirm(
                    $"只恢复片段 {segment.Index + 1}，保留已成功片段。{warning}\n\n原目标：{targetLabel}\n\n确认继续吗？",
                    "确认恢复转写片段",
                    MessageBoxImage.Warning))
                {
                    return false;
                }
            }

            RetryNoteAsrRequest request;
            if (hasPendingRequest && pendingRequest is not null)
            {
                if (!string.Equals(
                        pendingRequest.ExpectedUserId,
                        accountId.ToString("D"),
                        StringComparison.OrdinalIgnoreCase))
                {
                    _pendingTranscriptRetries.Remove(retryKey);
                    TranscriptStateText.Text = "登录账号已变化，旧恢复请求已丢弃，请刷新后重新确认。";
                    return false;
                }

                request = pendingRequest;
            }
            else
            {
                if (!Guid.TryParse(task.Revision, out _))
                {
                    TranscriptStateText.Text = "当前转写修订号无效，请刷新任务后重试。";
                    return false;
                }

                request = new RetryNoteAsrRequest
                {
                    AcknowledgePossibleDuplicateCharge = !isLocal,
                    Consent = isLocal ? null : retryConsent,
                    ExpectedRevision = task.Revision,
                    ExpectedUserId = accountId.ToString("D"),
                    RetryId = Guid.NewGuid().ToString("D"),
                    SegmentIndexes = [segment.Index],
                };
                _pendingTranscriptRetries[retryKey] = request;
            }

            if (!string.Equals(request.ExpectedUserId, accountId.ToString("D"), StringComparison.OrdinalIgnoreCase)
                || !Guid.TryParse(request.RetryId, out _)
                || request.SegmentIndexes.Count != 1
                || request.SegmentIndexes[0] != segment.Index)
            {
                _pendingTranscriptRetries.Remove(retryKey);
                TranscriptStateText.Text = "待恢复请求的账号或片段已变化，旧请求已丢弃，请重新确认。";
                return false;
            }

            if (!IsTranscriptRetryContextCurrent(
                auth,
                accountScope,
                accountId,
                localNoteId,
                sourceVersionId,
                transcriptGeneration))
            {
                TranscriptStateText.Text = "登录范围或笔记内容已变化，未提交恢复请求。";
                return false;
            }

            var retryResponse = await _api.RetryNoteAsrTaskAsync(target.TaskId, request, cancellationToken);
            if (retryResponse is null || retryResponse.Code != 0)
            {
                _pendingTranscriptRetries.Remove(retryKey);
                TranscriptStateText.Text = retryResponse?.Message ?? "恢复请求未被服务器接受。";
                return false;
            }

            if (retryResponse.Data is not { } retriedTask
                || !Guid.TryParse(retriedTask.TaskId, out var retriedTaskId)
                || retriedTaskId != target.TaskId
                || !Guid.TryParse(retriedTask.NoteId, out var retriedNoteId)
                || retriedNoteId != target.SourceNoteId
                || !Guid.TryParse(retriedTask.VersionId, out var retriedVersionId)
                || retriedVersionId != target.SourceVersionId)
            {
                throw new InvalidDataException("服务器恢复响应与原转写任务不一致。");
            }

            _pendingTranscriptRetries.Remove(retryKey);
            TranscriptStateText.Text = $"已提交片段 {segment.Index + 1} 的恢复请求，正在刷新处理状态…";
            if (IsTranscriptRetryContextCurrent(
                auth,
                accountScope,
                accountId,
                localNoteId,
                sourceVersionId,
                transcriptGeneration)
                && _current?.ServerSource is { } currentSource)
            {
                _transcriptLoadedFor = null;
                StartTranscriptLoad(currentSource, null);
            }
            return true;
        }
        catch (Exception ex)
        {
            if (!_closed && ex is not OperationCanceledException)
            {
                TranscriptStateText.Text = "恢复请求暂未确认；可重新尝试核对同一请求。";
                Services.Logger.Warn(
                    $"Native note single-segment retry unavailable: {ex.GetType().Name}");
            }
            return false;
        }
        finally
        {
            _transcriptRetryCancellations.Remove(retryCancellation);
            retryCancellation.Dispose();
            _transcriptRetryInFlight.Remove(retryKey);
            if (retryGateAcquired)
            {
                _transcriptRetryGate.Release();
            }
        }
    }

    private void CancelTranscriptRetries()
    {
        foreach (var cancellation in _transcriptRetryCancellations.ToArray())
        {
            cancellation.Cancel();
        }
    }

    private bool IsTranscriptRetryContextCurrent(
        AuthService auth,
        CloudNoteAccountScope accountScope,
        Guid accountId,
        Guid localNoteId,
        Guid sourceVersionId,
        long transcriptGeneration)
    {
        var currentScope = _cloud.CurrentAccountScope;
        return !_closed
            && _current?.NoteId == localNoteId
            && _current.ServerSource?.SourceVersionId == sourceVersionId
            && Interlocked.Read(ref _transcriptLoadGeneration) == transcriptGeneration
            && auth.IsAuthenticated
            && Guid.TryParse(auth.CurrentUserId, out var currentAccountId)
            && currentAccountId == accountId
            && currentScope is not null
            && string.Equals(currentScope.AccountId, accountScope.AccountId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(currentScope.ServerUrl, accountScope.ServerUrl, StringComparison.OrdinalIgnoreCase);
    }

    private async Task PlayTranscriptAtAsync(TranscriptPlaybackTarget target)
    {
        if (IsRecordingCaptureActive(_recording.CurrentState))
        {
            RecordingStatusText.Text = "录音过程中无法回放。";
            return;
        }

        if (_current?.ServerSource is not { } currentSource
            || currentSource.SourceNoteId != target.SourceNoteId
            || currentSource.SourceVersionId != target.SourceVersionId)
        {
            TranscriptStateText.Text = "笔记内容已变化，请刷新转写后再播放。";
            return;
        }

        var source = _transcriptPlaybackSource;
        if (source is null
            || source.SourceNoteId != target.SourceNoteId
            || source.SourceVersionId != target.SourceVersionId
            || source.RecordingId != target.RecordingId)
        {
            StopTranscriptPlayback(deleteWave: true);
            _transcriptPlaybackCancellation = new CancellationTokenSource();
            var generation = Interlocked.Read(ref _transcriptPlaybackGeneration);
            var localNoteId = _current.NoteId;
            var transcriptGeneration = Interlocked.Read(ref _transcriptLoadGeneration);
            try
            {
                TranscriptStateText.Text = "正在读取录音内容…";
                AcquireTranscriptPlaybackMaterialLeases(
                    target.Materials.Where(material =>
                        material.Material.RecordingId == target.RecordingId
                        && material.Material.Kind is LocalNoteMaterialKind.Recording
                            or LocalNoteMaterialKind.RecordingSegment));
                source = await CreateTranscriptPlaybackSourceAsync(
                    target,
                    _transcriptPlaybackCancellation.Token);
                if (!IsTranscriptPlaybackGenerationCurrent(generation)
                    || _current?.NoteId != localNoteId
                    || _current.ServerSource?.SourceVersionId != target.SourceVersionId
                    || Interlocked.Read(ref _transcriptLoadGeneration) != transcriptGeneration
                    || IsRecordingCaptureActive(_recording.CurrentState))
                {
                    ReleaseTranscriptPlaybackMaterialLeases();
                    return;
                }

                _transcriptPlaybackSource = source;
                _transcriptPlaybackRecordingId = source.RecordingId;
                _transcriptPlaybackTotalSamples = source.TotalSamples;
                TranscriptStateText.Text = "录音播放器已准备。";
            }
            catch (OperationCanceledException)
            {
                ReleaseTranscriptPlaybackMaterialLeases();
                return;
            }
            catch (Exception ex)
            {
                if (IsTranscriptPlaybackGenerationCurrent(generation))
                {
                    StopTranscriptPlayback(deleteWave: true);
                    TranscriptStateText.Text = "录音暂时无法播放；原始材料仍保留。";
                    Services.Logger.Warn(
                        $"Native note recording playback unavailable: {ex.GetType().Name}");
                }
                else
                {
                    ReleaseTranscriptPlaybackMaterialLeases();
                }
                return;
            }
        }

        try
        {
            var (chunkIndex, localSample) = ResolveTranscriptPlaybackOffset(source, target);
            var sourceGeneration = Interlocked.Read(ref _transcriptPlaybackGeneration);
            await StartTranscriptPlaybackChunkAsync(
                source,
                chunkIndex,
                localSample,
                target.RecordingOffsetSamples,
                resumeAfterOpen: true,
                sourceGeneration);
        }
        catch (Exception ex)
        {
            TranscriptStateText.Text = "转写片段的录音定位与内容不一致，未开始播放。";
            Services.Logger.Warn(
                $"Native note transcript playback target invalid: {ex.GetType().Name}");
        }
    }

    private async Task<TranscriptPlaybackSource> CreateTranscriptPlaybackSourceAsync(
        TranscriptPlaybackTarget target,
        CancellationToken cancellationToken)
    {
        var package = ServerNoteMaterialRestoreParser.Parse(
            target.ServerSource.InputJson,
            target.ServerSource.ManifestJson);
        if (package.NoteId != target.SourceNoteId
            || package.VersionId != target.SourceVersionId
            || target.ServerSource.SourceNoteId != target.SourceNoteId
            || target.ServerSource.SourceVersionId != target.SourceVersionId)
        {
            throw new InvalidDataException("内容录音材料清单身份与转写来源不一致。");
        }

        var packageFilesByPath = package.Files.ToDictionary(
            file => file.Path,
            StringComparer.Ordinal);
        var sourceFilesByPath = target.ServerSource.Files.ToDictionary(
            file => file.Path,
            StringComparer.Ordinal);
        var sourceFileIndexes = target.Segments
            .GroupBy(segment => segment.SourcePath, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var indexes = group.Select(segment => segment.SourceFileIndex).Distinct().ToArray();
                    var hashes = group.Select(segment => segment.SourceSha256).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    if (indexes.Length != 1 || hashes.Length != 1 || indexes[0] < 0)
                    {
                        throw new InvalidDataException("同一录音文件的转写来源索引不一致。");
                    }

                    return (Index: indexes[0], Sha256: hashes[0]);
                },
                StringComparer.Ordinal);
        var recordingFiles = package.Files
            .Where(file => IsRecordingMaterialKind(file.Kind)
                && string.Equals(
                    file.RecordingId,
                    target.RecordingId.ToString("D"),
                    StringComparison.OrdinalIgnoreCase))
            .OrderBy(file => file.Segment)
            .ThenBy(file => file.ChunkIndex)
            .ToArray();
        if (recordingFiles.Length == 0)
        {
            throw new InvalidDataException("内容中没有该录音的材料文件。");
        }

        var chunks = new List<TranscriptPlaybackChunk>(recordingFiles.Length);
        long baseSample = 0;
        foreach (var file in recordingFiles)
        {
            if (!string.Equals(file.Kind, "AudioChunk", StringComparison.OrdinalIgnoreCase)
                || !Guid.TryParse(file.RecordingId, out var recordingId)
                || recordingId != target.RecordingId
                || file.SizeBytes <= 0
                || file.Segment is not > 0
                || file.ChunkIndex is not > 0
                || !packageFilesByPath.TryGetValue(file.Path, out var packageFile)
                || packageFile.SizeBytes != file.SizeBytes
                || !string.Equals(packageFile.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase)
                || !sourceFilesByPath.TryGetValue(file.Path, out var sourceFile)
                || !string.Equals(sourceFile.Kind, "AudioChunk", StringComparison.OrdinalIgnoreCase)
                || sourceFile.SizeBytes != file.SizeBytes
                || !string.Equals(sourceFile.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase)
                || !sourceFileIndexes.TryGetValue(file.Path, out var sourceIndex)
                || !string.Equals(sourceIndex.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("服务器录音材料清单与内容文件索引不一致。");
            }

            var mediaType = RecordingPlaybackWave.InferMediaType(file.Path);
            if (mediaType is not ("audio/ogg" or "audio/wav"))
            {
                throw new InvalidDataException("录音材料格式暂不受播放器支持。");
            }

            var localMatch = RecordingPlaybackWave.FindVerifiedLocalFile(
                sourceFile.MaterialId,
                file.SizeBytes,
                file.Sha256,
                target.Materials);
            var localFile = localMatch is null
                ? null
                : CreatePlaybackMaterialFile(
                    file,
                    target.RecordingId,
                    mediaType,
                    localMatch.AbsolutePath);
            var samples = file.Samples ?? localMatch?.Material.RecordingSamples;
            if (samples is null && localFile is not null)
            {
                samples = await Task.Run(
                    () => RecordingPlaybackWave.GetSampleCount(localFile),
                    cancellationToken);
            }
            if (samples is not > 0)
            {
                throw new InvalidDataException("录音材料缺少可核对的 PCM 样本数。");
            }

            localFile = localMatch is null
                ? null
                : CreatePlaybackMaterialFile(
                    file,
                    target.RecordingId,
                    mediaType,
                    localMatch.AbsolutePath,
                    samples);
            chunks.Add(new TranscriptPlaybackChunk(
                sourceIndex.Index,
                file.Path,
                file.Sha256,
                file.SizeBytes,
                samples.Value,
                mediaType,
                localFile,
                file.Segment.Value,
                file.ChunkIndex.Value,
                baseSample));
            baseSample = checked(baseSample + samples.Value);
        }

        var source = new TranscriptPlaybackSource(
            target.SourceNoteId,
            target.SourceVersionId,
            target.RecordingId,
            chunks,
            baseSample);
        foreach (var segment in target.Segments)
        {
            _ = ResolveTranscriptPlaybackOffset(source, target.RecordingId, segment);
        }

        _ = ResolveTranscriptPlaybackOffset(source, target);
        return source;
    }

    private static LocalNoteMaterialFile CreatePlaybackMaterialFile(
        ServerNoteMaterialRestoreFile file,
        Guid recordingId,
        string mediaType,
        string absolutePath,
        long? samples = null)
        => new(
            new LocalNoteMaterial
            {
                MaterialId = Guid.NewGuid(),
                Kind = LocalNoteMaterialKind.RecordingSegment,
                DisplayName = Path.GetFileName(file.Path),
                ContentSha256 = file.Sha256,
                RelativePath = file.Path,
                MediaType = mediaType,
                Length = file.SizeBytes,
                AddedAt = DateTimeOffset.UtcNow,
                RecordingId = recordingId,
                RecordingSegment = file.Segment,
                RecordingChunkIndex = file.ChunkIndex,
                RecordingSamples = samples ?? file.Samples,
            },
            absolutePath);

    private void AcquireTranscriptPlaybackMaterialLeases(
        IEnumerable<LocalNoteMaterialFile> localFiles)
    {
        var acquired = new List<IDisposable>();
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var localFile in localFiles)
            {
                var identity = localFile.AbsolutePath + "|" + localFile.Material.ContentSha256;
                if (!identities.Add(identity))
                {
                    continue;
                }

                acquired.Add(_store.MaterialUsage.Acquire(
                    localFile.AbsolutePath,
                    localFile.Material.ContentSha256,
                    LocalNoteMaterialUsageKind.Playback,
                    "播放器占用"));
            }

            _transcriptPlaybackMaterialLeases.AddRange(acquired);
        }
        catch
        {
            foreach (var lease in acquired)
            {
                lease.Dispose();
            }

            throw;
        }
    }

    private void ReleaseTranscriptPlaybackMaterialLeases()
    {
        for (var index = _transcriptPlaybackMaterialLeases.Count - 1; index >= 0; index--)
        {
            _transcriptPlaybackMaterialLeases[index].Dispose();
        }

        _transcriptPlaybackMaterialLeases.Clear();
    }

    private void AcquireTranscriptPlaybackCacheLease(string path)
    {
        if (_transcriptPlaybackCacheLeases.ContainsKey(path))
        {
            return;
        }

        _transcriptPlaybackCacheLeases[path] = _store.MaterialUsage.Acquire(
            path,
            "playback-cache:" + path,
            LocalNoteMaterialUsageKind.Playback,
            "播放器缓存占用");
    }

    private void ReleaseTranscriptPlaybackCacheLease(string path)
    {
        if (_transcriptPlaybackCacheLeases.Remove(path, out var lease))
        {
            lease.Dispose();
        }
    }

    private static (int ChunkIndex, long LocalSample) ResolveTranscriptPlaybackOffset(
        TranscriptPlaybackSource source,
        TranscriptPlaybackTarget target)
        => ResolveTranscriptPlaybackOffset(
            source,
            target.RecordingId,
            target.SourceFileIndex,
            target.SourcePath,
            target.SourceSha256,
            target.SourceOffsetSamples,
            target.RecordingOffsetSamples);

    private static (int ChunkIndex, long LocalSample) ResolveTranscriptPlaybackOffset(
        TranscriptPlaybackSource source,
        long globalSample)
    {
        if (globalSample < 0 || globalSample > source.TotalSamples || source.Chunks.Count == 0)
        {
            throw new InvalidDataException("录音重点样本位置超出录音时间轴。");
        }

        for (var index = 0; index < source.Chunks.Count; index++)
        {
            var chunk = source.Chunks[index];
            if (globalSample < chunk.BaseSample + chunk.Samples
                || index == source.Chunks.Count - 1)
            {
                return (index, Math.Clamp(globalSample - chunk.BaseSample, 0, chunk.Samples));
            }
        }

        throw new InvalidDataException("录音重点样本位置无法映射到录音分片。");
    }

    private static (int ChunkIndex, long LocalSample) ResolveTranscriptPlaybackOffset(
        TranscriptPlaybackSource source,
        Guid recordingId,
        int sourceFileIndex,
        string sourcePath,
        string sourceSha256,
        long sourceOffsetSamples,
        long recordingOffsetSamples)
    {
        if (recordingId != source.RecordingId)
        {
            throw new InvalidDataException("转写片段所属录音与播放器不一致。");
        }

        var matchingChunk = source.Chunks
            .Select((chunk, index) => (chunk, index))
            .SingleOrDefault(pair => pair.chunk.SourceFileIndex == sourceFileIndex);
        if (matchingChunk.chunk is null
            || !string.Equals(matchingChunk.chunk.Path, sourcePath, StringComparison.Ordinal)
            || !string.Equals(matchingChunk.chunk.Sha256, sourceSha256, StringComparison.OrdinalIgnoreCase)
            || sourceOffsetSamples < 0
            || sourceOffsetSamples >= matchingChunk.chunk.Samples
            || matchingChunk.chunk.BaseSample + sourceOffsetSamples != recordingOffsetSamples)
        {
            throw new InvalidDataException("转写片段样本定位与内容录音时间轴不一致。");
        }

        return (matchingChunk.index, sourceOffsetSamples);
    }

    private static (int ChunkIndex, long LocalSample) ResolveTranscriptPlaybackOffset(
        TranscriptPlaybackSource source,
        Guid recordingId,
        NoteAsrSegmentDto segment)
    {
        var result = ResolveTranscriptPlaybackOffset(
            source,
            recordingId,
            segment.SourceFileIndex,
            segment.SourcePath,
            segment.SourceSha256,
            segment.SourceOffsetSamples,
            segment.RecordingOffsetSamples);
        if (segment.Samples <= 0
            || result.LocalSample + segment.Samples > source.Chunks[result.ChunkIndex].Samples)
        {
            throw new InvalidDataException("转写片段覆盖范围超出其内容录音分片。");
        }

        return result;
    }

    private async Task StartTranscriptPlaybackChunkAsync(
        TranscriptPlaybackSource source,
        int chunkIndex,
        long localSample,
        long globalSample,
        bool resumeAfterOpen,
        long sourceGeneration)
    {
        var operationGeneration = Interlocked.Increment(ref _transcriptPlaybackOperationGeneration);
        if (chunkIndex < 0 || chunkIndex >= source.Chunks.Count)
        {
            return;
        }

        _transcriptPlaybackChunkIndex = chunkIndex;
        PrunePreparedTranscriptPlaybackChunks(sourceGeneration, chunkIndex);
        _transcriptPlaybackTimer.Stop();
        _transcriptPlayer.Pause();
        TranscriptPlaybackButton.Content = "正在准备…";
        TranscriptPlaybackButton.IsEnabled = false;
        TranscriptPlaybackPosition.IsEnabled = false;
        _transcriptPlaybackOpening = true;
        _transcriptPlaybackResumeAfterOpen = resumeAfterOpen;
        try
        {
            var prepared = await PrepareTranscriptPlaybackChunkAsync(source, chunkIndex, sourceGeneration);
            if (!IsTranscriptPlaybackOperationCurrent(source, sourceGeneration, operationGeneration))
            {
                return;
            }
            if (localSample < 0 || localSample > prepared.TotalSamples
                || prepared.TotalSamples != source.Chunks[chunkIndex].Samples)
            {
                throw new InvalidDataException("录音播放器样本范围与内容索引不一致。");
            }

            _transcriptPlaybackPath = prepared.Path;
            _pendingTranscriptPlaybackSample = localSample;
            _pendingTranscriptPlaybackGlobalSample = globalSample;
            _transcriptPlaybackPositionSamples = globalSample;
            _transcriptPlaybackTotalSamples = source.TotalSamples;
            TranscriptPlaybackPosition.Maximum = Math.Max(1, source.TotalSamples);
            TranscriptPlaybackPosition.Value = Math.Clamp(globalSample, 0, source.TotalSamples);
            MergeTranscriptPlaybackWaveform(chunkIndex, prepared.WaveformPeaks);
            RenderTranscriptPlaybackWaveform(globalSample);
            ReplaceTranscriptPlaybackPlayer();
            PrunePreparedTranscriptPlaybackChunks(sourceGeneration, chunkIndex);
            _transcriptPlayer.Open(new Uri(prepared.Path));

            var nextChunkIndex = chunkIndex + 1;
            if (nextChunkIndex < source.Chunks.Count)
            {
                _ = PrefetchTranscriptPlaybackChunkAsync(source, nextChunkIndex, sourceGeneration);
            }
        }
        catch (OperationCanceledException)
        {
            if (IsTranscriptPlaybackOperationCurrent(source, sourceGeneration, operationGeneration))
            {
                _transcriptPlaybackOpening = false;
                TranscriptPlaybackButton.IsEnabled = true;
                TranscriptPlaybackPosition.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            if (IsTranscriptPlaybackOperationCurrent(source, sourceGeneration, operationGeneration))
            {
                StopTranscriptPlayback(deleteWave: true);
                TranscriptStateText.Text = "录音暂时无法播放；原始材料仍保留。";
                Services.Logger.Warn(
                    $"Native note recording chunk playback unavailable: {ex.GetType().Name}");
            }
        }
    }

    private async Task<RecordingPlaybackWaveFile> PrepareTranscriptPlaybackChunkAsync(
        TranscriptPlaybackSource source,
        int chunkIndex,
        long sourceGeneration)
    {
        if (!IsTranscriptPlaybackGenerationCurrent(sourceGeneration)
            || !ReferenceEquals(_transcriptPlaybackSource, source))
        {
            throw new OperationCanceledException();
        }

        var key = (sourceGeneration, chunkIndex);
        if (_transcriptPlaybackPrepared.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (!_transcriptPlaybackPreparing.TryGetValue(key, out var preparation))
        {
            var cancellation = _transcriptPlaybackCancellation is { } sourceCancellation
                ? CancellationTokenSource.CreateLinkedTokenSource(sourceCancellation.Token)
                : new CancellationTokenSource();
            _transcriptPlaybackChunkCancellations[key] = cancellation;
            preparation = CreateTranscriptPlaybackWaveAsync(
                source.Chunks[chunkIndex],
                source.RecordingId,
                source.SourceVersionId,
                cancellation.Token);
            _transcriptPlaybackPreparing[key] = preparation;
        }

        try
        {
            var wave = await preparation;
            if (!IsTranscriptPlaybackGenerationCurrent(sourceGeneration)
                || !ReferenceEquals(_transcriptPlaybackSource, source)
                || chunkIndex < _transcriptPlaybackChunkIndex
                || chunkIndex > _transcriptPlaybackChunkIndex + 1)
            {
                DeletePlaybackWaveFile(wave.Path);
                throw new OperationCanceledException();
            }

            try
            {
                AcquireTranscriptPlaybackCacheLease(wave.Path);
                _transcriptPlaybackPrepared[key] = wave;
                _transcriptPlaybackWavePaths.Add(wave.Path);
                return wave;
            }
            catch
            {
                DeletePlaybackWaveFile(wave.Path);
                throw;
            }
        }
        catch
        {
            _transcriptPlaybackPreparing.Remove(key);
            throw;
        }
        finally
        {
            if (preparation.IsCompleted)
            {
                _transcriptPlaybackPreparing.Remove(key);
                if (_transcriptPlaybackChunkCancellations.Remove(key, out var cancellation))
                {
                    cancellation.Dispose();
                }
            }
        }
    }

    private async Task<RecordingPlaybackWaveFile> CreateTranscriptPlaybackWaveAsync(
        TranscriptPlaybackChunk chunk,
        Guid recordingId,
        Guid sourceVersionId,
        CancellationToken cancellationToken)
    {
        if (chunk.LocalFile is { } localFile)
        {
            return await Task.Run(
                () => RecordingPlaybackWave.CreateChunk(localFile, startSample: 0),
                cancellationToken);
        }

        var directory = Path.Combine(
            Path.GetTempPath(),
            "pim-recording-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "recording.bin");
        try
        {
            AcquireTranscriptPlaybackCacheLease(path);
            var download = await _api.DownloadNoteMaterialFileAsync(
                sourceVersionId,
                chunk.SourceFileIndex,
                chunk.LengthBytes,
                cancellationToken);
            if (download is null)
            {
                throw new InvalidDataException("服务器没有返回录音材料文件。");
            }

            await using (download)
            {
                if (!string.Equals(
                        download.Headers.FileName,
                        Path.GetFileName(chunk.Path),
                        StringComparison.Ordinal)
                    || !string.Equals(
                        download.Headers.Sha256,
                        chunk.Sha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("录音材料下载响应与内容清单不一致。");
                }

                await CopyPlaybackMaterialAsync(
                    download,
                    path,
                    chunk.LengthBytes,
                    chunk.Sha256,
                    cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var material = CreatePlaybackMaterialFile(
                new ServerNoteMaterialRestoreFile(
                    chunk.Path,
                    "AudioChunk",
                    chunk.Sha256,
                    chunk.LengthBytes,
                    null,
                    recordingId.ToString("D"),
                    chunk.RecordingSegment,
                    chunk.RecordingChunkIndex,
                    chunk.Samples),
                recordingId,
                chunk.MediaType,
                path,
                chunk.Samples);
            return await Task.Run(
                () => RecordingPlaybackWave.CreateChunk(material, startSample: 0),
                cancellationToken);
        }
        finally
        {
            ReleaseTranscriptPlaybackCacheLease(path);
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private async Task PrefetchTranscriptPlaybackChunkAsync(
        TranscriptPlaybackSource source,
        int chunkIndex,
        long sourceGeneration)
    {
        try
        {
            _ = await PrepareTranscriptPlaybackChunkAsync(source, chunkIndex, sourceGeneration);
            if (_transcriptPlaybackPrepared.TryGetValue((sourceGeneration, chunkIndex), out var prepared))
            {
                MergeTranscriptPlaybackWaveform(chunkIndex, prepared.WaveformPeaks);
                RenderTranscriptPlaybackWaveform(_transcriptPlaybackPositionSamples);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsTranscriptPlaybackGenerationCurrent(sourceGeneration))
            {
                Services.Logger.Warn(
                    $"Native note next recording chunk prefetch unavailable: {ex.GetType().Name}");
            }
        }
    }

    private bool IsTranscriptPlaybackGenerationCurrent(long generation)
        => !_closed && Interlocked.Read(ref _transcriptPlaybackGeneration) == generation;

    private bool IsTranscriptPlaybackOperationCurrent(
        TranscriptPlaybackSource source,
        long sourceGeneration,
        long operationGeneration)
        => IsTranscriptPlaybackGenerationCurrent(sourceGeneration)
            && ReferenceEquals(_transcriptPlaybackSource, source)
            && Interlocked.Read(ref _transcriptPlaybackOperationGeneration) == operationGeneration;

    private void PrunePreparedTranscriptPlaybackChunks(long sourceGeneration, int currentChunkIndex)
    {
        foreach (var pair in _transcriptPlaybackChunkCancellations.ToArray())
        {
            if (pair.Key.Generation == sourceGeneration
                && pair.Key.ChunkIndex != currentChunkIndex
                && pair.Key.ChunkIndex != currentChunkIndex + 1)
            {
                pair.Value.Cancel();
            }
        }

        foreach (var pair in _transcriptPlaybackPrepared.ToArray())
        {
            if (pair.Key.Generation != sourceGeneration)
            {
                continue;
            }

            var index = pair.Key.ChunkIndex;
            if (index == currentChunkIndex || index == currentChunkIndex + 1)
            {
                continue;
            }

            DeletePlaybackWaveFile(pair.Value.Path);
            _transcriptPlaybackPrepared.Remove(pair.Key);
        }
    }

    private static bool IsRecordingMaterialKind(string kind)
        => string.Equals(kind, "AudioChunk", StringComparison.OrdinalIgnoreCase);

    private static async Task CopyPlaybackMaterialAsync(
        NoteMaterialFileDownload download,
        string path,
        long expectedLength,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[64 * 1024];
        long totalLength = 0;
        while (true)
        {
            var read = await download.Content.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalLength = checked(totalLength + read);
            if (totalLength > expectedLength)
            {
                throw new InvalidDataException("录音材料下载超过内容清单长度。");
            }

            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        var actualSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (totalLength != expectedLength
            || !string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("录音材料下载内容与内容清单不一致。");
        }
    }

    private void DeletePlaybackWaveFile(string path)
    {
        try
        {
            File.Delete(path);
            _transcriptPlaybackWavePaths.Remove(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Services.Logger.Warn("Could not remove a temporary native note playback file.");
        }
        finally
        {
            ReleaseTranscriptPlaybackCacheLease(path);
        }
    }

    private void ReplaceTranscriptPlaybackPlayer()
    {
        CloseTranscriptPlaybackPlayer();
        var player = new MediaPlayer();
        _transcriptPlayer = player;
        var session = Interlocked.Read(ref _transcriptPlaybackPlayerSession);
        _transcriptPlayerMediaOpenedHandler = (_, args) =>
            OnTranscriptPlaybackMediaOpened(player, session, args);
        _transcriptPlayerMediaEndedHandler = (_, args) =>
            OnTranscriptPlaybackMediaEnded(player, session, args);
        _transcriptPlayerMediaFailedHandler = (_, args) =>
            OnTranscriptPlaybackMediaFailed(player, session, args);
        player.MediaOpened += _transcriptPlayerMediaOpenedHandler;
        player.MediaEnded += _transcriptPlayerMediaEndedHandler;
        player.MediaFailed += _transcriptPlayerMediaFailedHandler;
    }

    private void CloseTranscriptPlaybackPlayer()
    {
        Interlocked.Increment(ref _transcriptPlaybackPlayerSession);
        if (_transcriptPlayerMediaOpenedHandler is { } openedHandler)
        {
            _transcriptPlayer.MediaOpened -= openedHandler;
            _transcriptPlayerMediaOpenedHandler = null;
        }
        if (_transcriptPlayerMediaEndedHandler is { } endedHandler)
        {
            _transcriptPlayer.MediaEnded -= endedHandler;
            _transcriptPlayerMediaEndedHandler = null;
        }
        if (_transcriptPlayerMediaFailedHandler is { } failedHandler)
        {
            _transcriptPlayer.MediaFailed -= failedHandler;
            _transcriptPlayerMediaFailedHandler = null;
        }

        _transcriptPlayer.Stop();
        _transcriptPlayer.Close();
    }

    private bool IsTranscriptPlaybackPlayerCurrent(MediaPlayer player, long session)
        => ReferenceEquals(player, _transcriptPlayer)
            && Interlocked.Read(ref _transcriptPlaybackPlayerSession) == session;

    private void OnTranscriptPlaybackMediaOpened(
        MediaPlayer player,
        long session,
        EventArgs e)
    {
        if (!IsTranscriptPlaybackPlayerCurrent(player, session)
            || !_transcriptPlaybackOpening
            || _transcriptPlaybackSource is null
            || _transcriptPlaybackPath is null
            || !string.Equals(
                _transcriptPlayer.Source?.LocalPath,
                _transcriptPlaybackPath,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _transcriptPlaybackOpening = false;
        player.SpeedRatio = SelectedTranscriptPlaybackSpeed();
        player.Position = TimeSpan.FromSeconds(
            _pendingTranscriptPlaybackSample / (double)RecordingPlaybackWave.SampleRate);
        _transcriptPlaybackPositionSamples = _pendingTranscriptPlaybackGlobalSample;
        TranscriptPlaybackButton.IsEnabled = true;
        TranscriptPlaybackPosition.IsEnabled = true;
        TranscriptPlaybackPosition.Maximum = Math.Max(1, _transcriptPlaybackTotalSamples);
        TranscriptPlaybackPosition.Value = Math.Clamp(
            _transcriptPlaybackPositionSamples,
            0,
            _transcriptPlaybackTotalSamples);
        UpdateTranscriptPlaybackClock(_transcriptPlaybackPositionSamples);
        UpdateTranscriptPlaybackWaveform(_pendingTranscriptPlaybackGlobalSample);
        if (_transcriptPlaybackResumeAfterOpen)
        {
            player.Play();
            TranscriptPlaybackButton.Content = "暂停";
            _transcriptPlaybackTimer.Start();
        }
        else
        {
            player.Pause();
            TranscriptPlaybackButton.Content = "继续";
            _transcriptPlaybackTimer.Stop();
        }
    }

    private async void OnTranscriptPlaybackMediaEnded(
        MediaPlayer player,
        long session,
        EventArgs e)
    {
        if (!IsTranscriptPlaybackPlayerCurrent(player, session))
        {
            return;
        }

        var source = _transcriptPlaybackSource;
        if (_transcriptPlaybackOpening
            || source is null
            || _transcriptPlaybackChunkIndex < 0
            || _transcriptPlaybackChunkIndex >= source.Chunks.Count)
        {
            return;
        }

        _transcriptPlaybackTimer.Stop();
        var currentChunk = source.Chunks[_transcriptPlaybackChunkIndex];
        _transcriptPlaybackPositionSamples = currentChunk.BaseSample + currentChunk.Samples;
        var nextChunkIndex = _transcriptPlaybackChunkIndex + 1;
        if (nextChunkIndex < source.Chunks.Count)
        {
            await StartTranscriptPlaybackChunkAsync(
                source,
                nextChunkIndex,
                0,
                source.Chunks[nextChunkIndex].BaseSample,
                resumeAfterOpen: true,
                Interlocked.Read(ref _transcriptPlaybackGeneration));
            return;
        }

        _transcriptPlaybackPositionSamples = source.TotalSamples;
        TranscriptPlaybackPosition.Value = source.TotalSamples;
        TranscriptPlaybackButton.Content = "重播";
        UpdateTranscriptPlaybackClock(source.TotalSamples);
        UpdateTranscriptPlaybackWaveform(source.TotalSamples);
    }

    private void OnTranscriptPlaybackMediaFailed(
        MediaPlayer player,
        long session,
        ExceptionEventArgs e)
    {
        if (!IsTranscriptPlaybackPlayerCurrent(player, session))
        {
            return;
        }

        StopTranscriptPlayback(deleteWave: true);
        TranscriptStateText.Text = "Windows 音频播放暂不可用；录音原件已保留。";
        Services.Logger.Warn(
            $"Native note recording playback failed: {e.ErrorException?.GetType().Name ?? "Unknown"}");
    }

    private void OnTranscriptPlaybackTimerTick(object? sender, EventArgs e)
    {
        var source = _transcriptPlaybackSource;
        if (source is null || _transcriptPlaybackChunkIndex >= source.Chunks.Count)
        {
            return;
        }

        var chunk = source.Chunks[_transcriptPlaybackChunkIndex];
        var localSamples = Math.Clamp(
            checked((long)Math.Round(
                _transcriptPlayer.Position.TotalSeconds * RecordingPlaybackWave.SampleRate)),
            0,
            chunk.Samples);
        var globalSamples = Math.Clamp(chunk.BaseSample + localSamples, 0, source.TotalSamples);
        _transcriptPlaybackPositionSamples = globalSamples;
        if (!_transcriptPlaybackSeeking)
        {
            TranscriptPlaybackPosition.Maximum = Math.Max(1, source.TotalSamples);
            TranscriptPlaybackPosition.Value = globalSamples;
        }
        UpdateTranscriptPlaybackClock(globalSamples);
        UpdateTranscriptPlaybackWaveform(globalSamples);
    }

    private void OnTranscriptPlaybackToggle(object sender, RoutedEventArgs e)
    {
        var source = _transcriptPlaybackSource;
        if (source is null || _transcriptPlaybackOpening)
        {
            return;
        }

        if (TranscriptPlaybackButton.Content?.ToString() == "暂停")
        {
            _transcriptPlayer.Pause();
            _transcriptPlaybackTimer.Stop();
            TranscriptPlaybackButton.Content = "继续";
            return;
        }

        if (_transcriptPlaybackPositionSamples >= source.TotalSamples)
        {
            _ = StartTranscriptPlaybackChunkAsync(
                source,
                0,
                0,
                0,
                resumeAfterOpen: true,
                Interlocked.Read(ref _transcriptPlaybackGeneration));
            return;
        }

        if (_transcriptPlayer.Source is null)
        {
            SeekTranscriptPlayback(_transcriptPlaybackPositionSamples, resumeAfterSeek: true);
            return;
        }

        if (_transcriptPlaybackPositionSamples >= source.Chunks[_transcriptPlaybackChunkIndex].BaseSample
                + source.Chunks[_transcriptPlaybackChunkIndex].Samples)
        {
            SeekTranscriptPlayback(_transcriptPlaybackPositionSamples, resumeAfterSeek: true);
            return;
        }

        _transcriptPlayer.Play();
        _transcriptPlaybackTimer.Start();
        TranscriptPlaybackButton.Content = "暂停";
    }

    private void OnTranscriptPlaybackSpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_transcriptPlayer.Source is not null)
        {
            _transcriptPlayer.SpeedRatio = SelectedTranscriptPlaybackSpeed();
        }
    }

    private void OnTranscriptPlaybackSeek(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _transcriptPlaybackSeeking = false;
        SeekTranscriptPlayback(
            checked((long)TranscriptPlaybackPosition.Value),
            TranscriptPlaybackButton.Content?.ToString() == "暂停");
    }

    private void OnTranscriptPlaybackSeekStart(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => _transcriptPlaybackSeeking = true;

    private void SeekTranscriptPlayback(long samples, bool resumeAfterSeek = false)
    {
        var source = _transcriptPlaybackSource;
        if (source is null)
        {
            return;
        }

        var bounded = Math.Clamp(samples, 0, source.TotalSamples);
        Interlocked.Increment(ref _transcriptPlaybackOperationGeneration);
        _transcriptPlaybackSeeking = false;
        if (bounded >= source.TotalSamples)
        {
            _transcriptPlaybackTimer.Stop();
            _transcriptPlayer.Pause();
            CloseTranscriptPlaybackPlayer();
            _transcriptPlaybackPath = null;
            _transcriptPlaybackOpening = false;
            _transcriptPlaybackPositionSamples = source.TotalSamples;
            TranscriptPlaybackPosition.Value = source.TotalSamples;
            TranscriptPlaybackButton.Content = "重播";
            UpdateTranscriptPlaybackClock(source.TotalSamples);
            UpdateTranscriptPlaybackWaveform(source.TotalSamples);
            return;
        }

        var chunkIndex = RecordingPlaybackWave.FindChunkIndex(
            source.Chunks.Select(chunk => (chunk.BaseSample, chunk.Samples)).ToArray(),
            bounded);

        var selectedChunk = source.Chunks[chunkIndex];
        var localSample = bounded - selectedChunk.BaseSample;
        if (chunkIndex == _transcriptPlaybackChunkIndex
            && _transcriptPlayer.Source is not null
            && !_transcriptPlaybackOpening)
        {
            _transcriptPlayer.Position = TimeSpan.FromSeconds(
                localSample / (double)RecordingPlaybackWave.SampleRate);
            _transcriptPlaybackPositionSamples = bounded;
            TranscriptPlaybackPosition.Value = bounded;
            UpdateTranscriptPlaybackClock(bounded);
            UpdateTranscriptPlaybackWaveform(bounded);
            if (resumeAfterSeek)
            {
                _transcriptPlayer.Play();
                _transcriptPlaybackTimer.Start();
                TranscriptPlaybackButton.Content = "暂停";
            }
            return;
        }

        _ = StartTranscriptPlaybackChunkAsync(
            source,
            chunkIndex,
            localSample,
            bounded,
            resumeAfterSeek,
            Interlocked.Read(ref _transcriptPlaybackGeneration));
    }

    private void MergeTranscriptPlaybackWaveform(
        int chunkIndex,
        IReadOnlyList<double> peaks)
    {
        if (peaks.Count > 0 && !_transcriptPlaybackWaveformPeaks.ContainsKey(chunkIndex))
        {
            _transcriptPlaybackWaveformPeaks.Add(chunkIndex, peaks);
        }
    }

    private void RenderTranscriptPlaybackWaveform(long currentSample)
    {
        TranscriptPlaybackWaveform.Children.Clear();
        TranscriptPlaybackWaveform.ColumnDefinitions.Clear();
        _transcriptPlaybackWaveformBars.Clear();
        var source = _transcriptPlaybackSource;
        if (source is null || source.TotalSamples <= 0)
        {
            return;
        }

        var remainingBrush = (WpfBrush)FindResource("PimMutedTextBrush");
        var timelineChunks = source.Chunks
            .Select(chunk => (chunk.BaseSample, chunk.Samples))
            .ToArray();
        for (var index = 0; index < RecordingPlaybackWave.WaveformPeakCount; index++)
        {
            TranscriptPlaybackWaveform.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var sample = (long)((index + 0.5) * source.TotalSamples
                / RecordingPlaybackWave.WaveformPeakCount);
            var chunkIndex = RecordingPlaybackWave.FindChunkIndex(timelineChunks, sample);
            var peak = chunkIndex >= 0
                && _transcriptPlaybackWaveformPeaks.TryGetValue(chunkIndex, out var peaks)
                ? Math.Clamp(
                    peaks[Math.Clamp(
                        (int)((sample - source.Chunks[chunkIndex].BaseSample)
                            * peaks.Count / source.Chunks[chunkIndex].Samples),
                        0,
                        peaks.Count - 1)],
                    0,
                    1)
                : 0;
            var bar = new Border
            {
                Width = 3,
                Height = Math.Clamp(3 + peak * 27, 3, 30),
                Margin = new Thickness(1, 0, 1, 0),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = remainingBrush,
                CornerRadius = new CornerRadius(1.5),
            };
            Grid.SetColumn(bar, index);
            TranscriptPlaybackWaveform.Children.Add(bar);
            _transcriptPlaybackWaveformBars.Add(bar);
        }

        UpdateTranscriptPlaybackWaveform(currentSample);
    }

    private void UpdateTranscriptPlaybackWaveform(long globalSample)
    {
        var source = _transcriptPlaybackSource;
        if (source is null || _transcriptPlaybackWaveformBars.Count == 0)
        {
            return;
        }

        var progress = source.TotalSamples <= 0
            ? 0
            : Math.Clamp(globalSample / (double)source.TotalSamples, 0, 1);
        var playedBars = (int)Math.Floor(progress * _transcriptPlaybackWaveformBars.Count);
        var playedBrush = (WpfBrush)FindResource("PimTextBrush");
        var remainingBrush = (WpfBrush)FindResource("PimMutedTextBrush");
        for (var index = 0; index < _transcriptPlaybackWaveformBars.Count; index++)
        {
            _transcriptPlaybackWaveformBars[index].Background = index < playedBars
                ? playedBrush
                : remainingBrush;
        }
    }

    private double SelectedTranscriptPlaybackSpeed()
        => TranscriptPlaybackSpeed.SelectedItem is ComboBoxItem { Tag: string value }
            && double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var speed)
                ? speed
                : 1.0;

    private void UpdateTranscriptPlaybackClock(long currentSamples)
        => TranscriptPlaybackClock.Text =
            $"{FormatRecordingTime(currentSamples)} / {FormatRecordingTime(_transcriptPlaybackTotalSamples)}";

    private void StopTranscriptPlayback(bool deleteWave)
    {
        Interlocked.Increment(ref _transcriptPlaybackGeneration);
        Interlocked.Increment(ref _transcriptPlaybackOperationGeneration);
        if (_transcriptPlaybackCancellation is { } cancellation)
        {
            cancellation.Cancel();
            cancellation.Dispose();
            _transcriptPlaybackCancellation = null;
        }
        _transcriptPlaybackTimer.Stop();
        _transcriptPlaybackOpening = false;
        _transcriptPlaybackSeeking = false;
        foreach (var chunkCancellation in _transcriptPlaybackChunkCancellations.Values)
        {
            chunkCancellation.Cancel();
        }
        CloseTranscriptPlaybackPlayer();
        ReleaseTranscriptPlaybackMaterialLeases();
        _transcriptPlaybackSource = null;
        _transcriptPlaybackRecordingId = null;
        _transcriptPlaybackTotalSamples = 0;
        _transcriptPlaybackPositionSamples = 0;
        _transcriptPlaybackChunkIndex = 0;
        _pendingTranscriptPlaybackSample = 0;
        _pendingTranscriptPlaybackGlobalSample = 0;
        _transcriptPlaybackResumeAfterOpen = false;
        TranscriptPlaybackButton.Content = "播放";
        TranscriptPlaybackButton.IsEnabled = false;
        TranscriptPlaybackPosition.Value = 0;
        TranscriptPlaybackPosition.Maximum = 1;
        TranscriptPlaybackPosition.IsEnabled = false;
        TranscriptPlaybackClock.Text = "00:00 / 00:00";
        TranscriptPlaybackWaveform.Children.Clear();
        TranscriptPlaybackWaveform.ColumnDefinitions.Clear();
        _transcriptPlaybackWaveformBars.Clear();
        _transcriptPlaybackWaveformPeaks.Clear();
        _transcriptPlaybackPreparing.Clear();
        if (deleteWave)
        {
            foreach (var path in _transcriptPlaybackWavePaths.ToArray())
            {
                DeletePlaybackWaveFile(path);
            }
            _transcriptPlaybackPrepared.Clear();
        }

        _transcriptPlaybackPath = null;
    }

    private static string DescribeTranscriptSegmentStatus(string status)
        => status.ToUpperInvariant() switch
        {
            "SUCCEEDED" => "已完成",
            "RUNNING" => "处理中",
            "QUEUED" => "等待处理",
            "FAILED" => "处理失败",
            "FAILEDVALIDATION" => "输入校验失败",
            "BLOCKED" => "暂不可处理",
            "TIMEDOUT" => "处理超时",
            "CANCELLED" => "已取消",
            "INCOMPLETE" => "处理未完成",
            _ => "状态待确认",
        };

    private static bool IsRecordingCaptureActive(WindowsRecordingState state)
        => state.IsRecording
            && state.Phase is WindowsRecordingPhase.Recording or WindowsRecordingPhase.Resumed;

    private static string FormatRecordingTime(long samples)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, samples) / (double)RecordingPlaybackWave.SampleRate);
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}"
            : $"{time.Minutes:D2}:{time.Seconds:D2}";
    }

    private void ReapplyTranscriptTargetAfterLoad(SearchOpenTarget target)
    {
        if (_appliedSearchTarget is not { } applied
            || applied.Field != "transcript"
            || applied.LocalNoteId != target.LocalNoteId
            || _current?.NoteId != target.LocalNoteId)
        {
            return;
        }

        TranscriptBox.Visibility = Visibility.Collapsed;
        if (FindTranscriptMatch(applied.Query, applied.Index) is { } match)
        {
            TranscriptBox.Visibility = Visibility.Visible;
            SelectTextBoxMatch(TranscriptBox, match);
            _appliedSearchTargetStale = false;
            SearchTargetNoticeText.Text =
                "来自服务器全文搜索，命中“转写”。已进入转写页，并已定位、选中真实转写内容；"
                + "返回后搜索条件与已加载结果仍保留。";
            _appliedSearchLocatedNotice = SearchTargetNoticeText.Text;
            return;
        }

        TranscriptBox.SelectionLength = 0;
        _appliedSearchTargetStale = true;
        SetSearchTargetNotice(
            "来自服务器全文搜索，命中“转写”。"
            + (_transcriptLoadError is { } error
                ? $"该处已更新：{error}；"
                : $"该处已更新：当前转写中没有“{ShortenForNotice(applied.Query)}”；")
            + "未高亮过期位置，可返回搜索或重新检索。");
    }

    private (int Index, int Length)? FindTranscriptMatch(string query, int? segmentIndex)
    {
        if (segmentIndex is > 0 && _transcriptSegments.Count > 0)
        {
            var searchStart = 0;
            foreach (var segment in _transcriptSegments)
            {
                var segmentStart = TranscriptBox.Text.IndexOf(
                    segment.Text,
                    searchStart,
                    StringComparison.Ordinal);
                if (segmentStart < 0)
                {
                    segmentStart = searchStart;
                }
                if (segment.Index + 1 == segmentIndex)
                {
                    return FirstSearchTerm(segment.Text, query) is { } match
                        ? (segmentStart + match.Index, match.Length)
                        : null;
                }

                searchStart = segmentStart + segment.Text.Length;
            }

            // The server named one ASR step. If that step no longer exists or
            // no longer carries the term, another segment's same word is not
            // the original hit and must not be highlighted as if it were.
            return null;
        }

        return FirstSearchTerm(TranscriptBox.Text, query);
    }

    private string GetDocumentMarkdown()
        => _flow?.ReplaceTextBlocks(_flowTexts)
            ?? (_current?.Markdown ?? string.Empty);

    private void RenderDocumentFlow()
    {
        _renderingFlow = true;
        try
        {
            DocumentFlowPanel.Children.Clear();
            _flowEditors.Clear();
            _activeFlowBlockId = null;
            _activeFlowCaret = 0;
            if (_current is null || _flow is null)
            {
                return;
            }

            foreach (var block in _flow.Blocks)
            {
                switch (block.Kind)
                {
                    case NativeNoteFlowBlockKind.Text:
                        AddEditableDocumentText(block);
                        break;
                    case NativeNoteFlowBlockKind.Photo
                        or NativeNoteFlowBlockKind.Handwriting
                        or NativeNoteFlowBlockKind.Recording
                        when block.Material is not null:
                        AddMaterialCard(
                            block.Material,
                            isUnplaced: false,
                            block.DisplayWidth,
                            block.DisplayHeight);
                        break;
                    case NativeNoteFlowBlockKind.UnresolvedMaterial:
                        AddUnresolvedMarker(new NativeNoteDocumentSegment(
                            NativeNoteDocumentSegmentKind.UnresolvedMaterial,
                            block.Text,
                            block.MaterialId,
                            null));
                        break;
                }
            }

            if (_flow.UnplacedMaterials.Count > 0)
            {
                DocumentFlowPanel.Children.Add(new TextBlock
                {
                    Text = "未定位材料 · 旧笔记、服务器录音或尚未插入正文的材料按保存顺序显示",
                    Margin = new Thickness(0, 18, 0, 6),
                    FontSize = 12,
                    Foreground = (System.Windows.Media.Brush)FindResource("PimMutedTextBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
                foreach (var material in _flow.UnplacedMaterials)
                {
                    AddMaterialCard(material, isUnplaced: true);
                }
            }

            if (DocumentFlowPanel.Children.Count == 0)
            {
                AddEmptyDocumentHint();
            }
        }
        finally
        {
            _renderingFlow = false;
        }

        RevalidateAppliedSearchTargetAfterFlowRebuild();
    }

    private void AddEmptyDocumentHint()
    {
        DocumentFlowPanel.Children.Add(new TextBlock
        {
            Text = "正文为空。直接输入文字，或使用上方按钮在当前光标处插入照片、手写和录音。",
            Margin = new Thickness(0, 6, 0, 8),
            FontSize = 13,
            Foreground = (System.Windows.Media.Brush)FindResource("PimMutedTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
    }

    private void AddEditableDocumentText(NativeNoteFlowBlock block)
    {
        var editor = new TextBox
        {
            Text = block.Text,
            Tag = block.BlockId,
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            BorderThickness = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 4, 0, 10),
            MinHeight = block.Text.Length == 0 ? 28 : 0,
            FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI"),
            FontSize = 15,
            Foreground = (System.Windows.Media.Brush)FindResource("PimTextBrush"),
            IsReadOnly = _current?.IsServerSourceReadOnly == true,
        };
        TextBlock.SetLineHeight(editor, 24);
        editor.TextChanged += OnDocumentTextChanged;
        editor.GotKeyboardFocus += OnDocumentTextFocused;
        editor.LostKeyboardFocus += OnDocumentTextLostFocus;
        editor.SelectionChanged += OnDocumentTextSelectionChanged;
        _flowEditors[block.BlockId!] = editor;
        DocumentFlowPanel.Children.Add(editor);
    }

    private void OnDocumentTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_renderingFlow || sender is not TextBox { Tag: string blockId } editor)
        {
            return;
        }

        _flowTexts[blockId] = editor.Text;
        if (_trackedMarkerInsertion is { } trackedInsertion)
        {
            var changes = e.Changes.ToArray();
            foreach (var tracking in trackedInsertion.TrackedTexts)
            {
                if (string.Equals(tracking.BlockId, blockId, StringComparison.Ordinal))
                {
                    tracking.ApplyChanges(changes, editor.Text, e.UndoAction);
                }
            }
        }

        RevalidateAppliedSearchTargetAfterEdit(blockId);
        OnEditorChanged(sender, e);
    }

    private void OnDocumentTextFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { Tag: string blockId } editor)
        {
            UpdateActiveFlowCaret(blockId, editor);
        }
    }

    private void OnDocumentTextLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox { Tag: string blockId } editor
            || FindFlowEditor(blockId) is not { } tracked
            || !ReferenceEquals(tracked, editor))
        {
            return;
        }

        // Clicking "正文内手写" moves focus off the body before the button's
        // Click handler runs. Capture the caret here so insertion still lands
        // at the last real editing position.
        UpdateActiveFlowCaret(blockId, editor);
    }

    private void OnDocumentTextSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox { Tag: string blockId } editor
            || FindFlowEditor(blockId) is not { } tracked
            || !ReferenceEquals(tracked, editor))
        {
            return;
        }

        UpdateActiveFlowCaret(blockId, editor);
    }

    private void UpdateActiveFlowCaret(string blockId, TextBox editor)
    {
        _activeFlowBlockId = blockId;
        _activeFlowCaret = Math.Clamp(editor.SelectionStart, 0, editor.Text.Length);
    }

    private string? ActiveFlowBlockId()
    {
        if (_flowEditors.Values.FirstOrDefault(editor => editor.IsKeyboardFocusWithin) is { } focused)
        {
            return focused.Tag as string;
        }

        if (string.IsNullOrWhiteSpace(_activeFlowBlockId)
            && _flowEditors.Count > 0
            && _flowEditors.Values.FirstOrDefault() is { } first)
        {
            _activeFlowBlockId = first.Tag as string;
            _activeFlowCaret = first.SelectionStart;
        }

        return _activeFlowBlockId;
    }

    private TextBox? FindFlowEditor(string blockId)
        => _flowEditors.TryGetValue(blockId, out var editor) ? editor : null;

    private NativeNoteInsertionPoint CaptureInlineInsertionPoint()
    {
        var blockId = ActiveFlowBlockId();
        var editor = blockId is null ? null : FindFlowEditor(blockId);
        var caret = editor is null
            ? 0
            : Math.Clamp(
                string.Equals(_activeFlowBlockId, blockId, StringComparison.Ordinal)
                    ? _activeFlowCaret
                    : editor.SelectionStart,
                0,
                editor.Text.Length);
        var offset = _flow?.ResolveOffset(blockId, caret, _flowTexts)
            ?? GetDocumentMarkdown().Length;
        return new NativeNoteInsertionPoint(blockId, caret, offset);
    }

    private int ResolveInlineInsertionOffset(NativeNoteInsertionPoint point)
    {
        if (_flow is null)
        {
            return Math.Clamp(point.DocumentOffset, 0, (_current?.Markdown.Length ?? 0));
        }

        if (point.BlockId is { } blockId
            && _flow.Blocks.Any(block => block.IsEditableText
                && string.Equals(block.BlockId, blockId, StringComparison.Ordinal)))
        {
            return _flow.ResolveOffset(blockId, point.CaretIndex, _flowTexts);
        }

        return Math.Clamp(
            point.DocumentOffset,
            0,
            GetDocumentMarkdown().Length);
    }

    private InlineHandwritingDraftPlacement PrepareInlineHandwritingDraftPlacement(
        NativeNoteInsertionPoint insertionPoint)
    {
        if (_flow is null
            || insertionPoint.BlockId is not { } blockId
            || FindFlowEditor(blockId) is not { } editor)
        {
            return new InlineHandwritingDraftPlacement(null, null, null);
        }

        var caret = Math.Clamp(insertionPoint.CaretIndex, 0, editor.Text.Length);
        if (caret <= 0)
        {
            return new InlineHandwritingDraftPlacement(blockId, null, null);
        }

        if (caret >= editor.Text.Length)
        {
            return new InlineHandwritingDraftPlacement(null, blockId, null);
        }

        var blocks = _flow.Blocks.ToList();
        var blockIndex = blocks.FindIndex(block =>
            block.IsEditableText
            && string.Equals(block.BlockId, blockId, StringComparison.Ordinal));
        if (blockIndex < 0)
        {
            return new InlineHandwritingDraftPlacement(null, blockId, null);
        }

        var prefix = editor.Text[..caret];
        var suffix = editor.Text[caret..];
        var suffixBlockId = $"text:draft:{Guid.NewGuid():N}";
        blocks[blockIndex] = blocks[blockIndex] with { Text = prefix };
        blocks.Insert(
            blockIndex + 1,
            new NativeNoteFlowBlock(
                NativeNoteFlowBlockKind.Text,
                suffixBlockId,
                suffix,
                null,
                null));
        _flow = _flow with { Blocks = blocks };
        _flowTexts[blockId] = prefix;
        _flowTexts[suffixBlockId] = suffix;
        RenderDocumentFlow();
        _activeFlowBlockId = blockId;
        _activeFlowCaret = caret;
        return new InlineHandwritingDraftPlacement(
            null,
            blockId,
            suffixBlockId);
    }

    private void InsertInlineHandwritingHost(
        ContentControl host,
        InlineHandwritingDraftPlacement placement)
    {
        if (placement.InsertBeforeBlockId is { } beforeBlockId
            && FindFlowEditor(beforeBlockId) is { } beforeEditor)
        {
            DocumentFlowPanel.Children.Insert(
                DocumentFlowPanel.Children.IndexOf(beforeEditor),
                host);
            return;
        }

        if (placement.InsertAfterBlockId is { } afterBlockId
            && FindFlowEditor(afterBlockId) is { } afterEditor)
        {
            DocumentFlowPanel.Children.Insert(
                DocumentFlowPanel.Children.IndexOf(afterEditor) + 1,
                host);
            return;
        }

        DocumentFlowPanel.Children.Add(host);
    }

    private void RestoreInlineHandwritingDraftPlacement(
        InlineHandwritingDraftPlacement placement)
    {
        if (placement.SuffixBlockId is not { } suffixBlockId
            || placement.InsertAfterBlockId is not { } prefixBlockId
            || _flow is null
            || FindFlowEditor(prefixBlockId) is not { } prefix
            || FindFlowEditor(suffixBlockId) is not { } suffix)
        {
            return;
        }

        var merged = prefix.Text + suffix.Text;
        _flowEditors.Remove(suffixBlockId);
        _flowTexts.Remove(suffixBlockId);
        DocumentFlowPanel.Children.Remove(suffix);
        prefix.Text = merged;
        _flowTexts[prefixBlockId] = merged;
        var blocks = _flow.Blocks
            .Where(block => !string.Equals(
                block.BlockId,
                suffixBlockId,
                StringComparison.Ordinal))
            .Select(block => string.Equals(
                    block.BlockId,
                    prefixBlockId,
                    StringComparison.Ordinal)
                ? block with { Text = merged }
                : block)
            .ToArray();
        _flow = _flow with { Blocks = blocks };
        _activeFlowBlockId = prefixBlockId;
        _activeFlowCaret = merged.Length;
    }

    private void AddUnresolvedMarker(NativeNoteDocumentSegment segment)
    {
        DocumentFlowPanel.Children.Add(new Border
        {
            Margin = new Thickness(0, 6, 0, 12),
            Padding = new Thickness(12, 9, 12, 9),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = (System.Windows.Media.Brush)FindResource("PimDangerBrush"),
            Background = (System.Windows.Media.Brush)FindResource("PimMutedSurfaceBrush"),
            Child = new TextBlock
            {
                Text = segment.MaterialId is { } id
                    ? $"无法定位材料标记 {id.ToString("N")[..8]}；材料可能已被此前内容移除。"
                    : "无法解析材料标记；原文仍保留在 Markdown 中。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (System.Windows.Media.Brush)FindResource("PimDangerBrush"),
            },
        });
    }

    private void AddMaterialCard(
        LocalNoteMaterial material,
        bool isUnplaced,
        int? displayWidth = null,
        int? displayHeight = null)
    {
        if (material.Kind == LocalNoteMaterialKind.Handwriting)
        {
            AddInlineHandwritingBlock(
                material,
                isUnplaced,
                displayWidth,
                displayHeight);
            return;
        }

        var card = new Border
        {
            Tag = material,
            Margin = new Thickness(0, 6, 0, 12),
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = (System.Windows.Media.Brush)FindResource("PimBorderBrush"),
            Background = (System.Windows.Media.Brush)FindResource("PimMutedSurfaceBrush"),
        };
        var content = new DockPanel { LastChildFill = true };
        var icon = new TextBlock
        {
            Text = material.Kind switch
            {
                LocalNoteMaterialKind.Photo => "▧",
                LocalNoteMaterialKind.Handwriting or LocalNoteMaterialKind.HandwritingSource => "✎",
                LocalNoteMaterialKind.Recording or LocalNoteMaterialKind.RecordingSegment => "◉",
                _ => "◇",
            },
            Width = 34,
            FontSize = 23,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (System.Windows.Media.Brush)FindResource("PimPrimaryBrush"),
        };
        DockPanel.SetDock(icon, Dock.Left);
        content.Children.Add(icon);

        var actions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(8, 6, 0, 0),
        };
        actions.Children.Add(CreateMaterialButton("打开", material, OnOpenInlineMaterial));
        if (material.Kind == LocalNoteMaterialKind.Handwriting
            && !_current!.IsServerSourceReadOnly)
        {
            actions.Children.Add(CreateMaterialButton(
                "在正文中编辑笔迹",
                material,
                OnEditInlineMaterial));
        }

        if (isUnplaced && !_current!.IsServerSourceReadOnly)
        {
            actions.Children.Add(CreateMaterialButton("插入正文", material, OnInsertInlineMaterial));
        }

        DockPanel.SetDock(actions, Dock.Bottom);
        content.Children.Add(actions);

        var details = new StackPanel();
        details.Children.Add(new TextBlock
        {
            Text = $"{MaterialKindLabel(material.Kind)} · {material.DisplayName}",
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("PimTextBrush"),
        });
        details.Children.Add(new TextBlock
        {
            Text = MaterialDetail(material),
            Margin = new Thickness(0, 3, 0, 0),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("PimMutedTextBrush"),
        });
        if (TryGetMaterialSearchSnippet(material, out var snippet))
        {
            var text = CreateMaterialSearchSnippetText(snippet);
            details.Children.Add(text);
            _materialSearchSnippetElement = text;
        }
        content.Children.Add(details);
        card.Child = content;
        DocumentFlowPanel.Children.Add(card);
    }

    private void AddInlineHandwritingBlock(
        LocalNoteMaterial material,
        bool isUnplaced,
        int? displayWidth,
        int? displayHeight)
    {
        var displaySize = NativeNoteBlockLayout.ResolveDisplaySize(
            displayWidth,
            displayHeight,
            material.Width,
            material.Height);
        var card = new Border
        {
            Tag = material,
            Margin = new Thickness(0, 6, 0, 12),
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = (System.Windows.Media.Brush)FindResource("PimBorderBrush"),
            Background = (System.Windows.Media.Brush)FindResource("PimMutedSurfaceBrush"),
            Focusable = true,
        };
        card.AddHandler(
            Mouse.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnInlineHandwritingCardPreviewMouseDown),
            handledEventsToo: true);
        card.GotKeyboardFocus += OnInlineHandwritingCardGotKeyboardFocus;
        card.LostKeyboardFocus += OnInlineHandwritingCardLostKeyboardFocus;
        var content = new StackPanel();
        content.Children.Add(new TextBlock
        {
            Text = $"手写 · {material.DisplayName}",
            FontWeight = FontWeights.SemiBold,
            Foreground = (System.Windows.Media.Brush)FindResource("PimTextBrush"),
        });
        if (TryGetMaterialSearchSnippet(material, out var snippet))
        {
            var text = CreateMaterialSearchSnippetText(snippet);
            content.Children.Add(text);
            _materialSearchSnippetElement = text;
        }
        var previewPlaceholder = new TextBlock
        {
            Text = "正在加载手写预览…",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("PimMutedTextBrush"),
        };
        var editorHost = new ContentControl
        {
            Tag = material,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = previewPlaceholder,
        };
        var previewSurface = new Grid
        {
            Margin = new Thickness(0, 6, 0, 0),
        };
        previewSurface.Children.Add(editorHost);
        content.Children.Add(previewSurface);
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var undoResize = CreateMaterialButton(
            "撤销尺寸调整",
            material,
            OnUndoInlineHandwritingResize);
        undoResize.Visibility = Visibility.Collapsed;
        actions.Children.Add(undoResize);
        if (!_current!.IsServerSourceReadOnly)
        {
            actions.Children.Add(CreateMaterialButton(
                "在正文中编辑笔迹",
                material,
                OnEditInlineHandwriting));
        }

        if (isUnplaced && !_current!.IsServerSourceReadOnly)
        {
            actions.Children.Add(CreateMaterialButton(
                "插入正文",
                material,
                OnInsertInlineMaterial));
        }

        actions.Children.Add(CreateMaterialButton("打开原图", material, OnOpenInlineMaterial));
        content.Children.Add(actions);
        card.Child = content;

        DocumentFlowPanel.Children.Add(card);
        _ = LoadInlineHandwritingPreviewAsync(
            material,
            editorHost,
            previewSurface,
            previewPlaceholder,
            displaySize,
            canResize: !isUnplaced && !_current.IsServerSourceReadOnly);
    }

    private async Task LoadInlineHandwritingPreviewAsync(
        LocalNoteMaterial material,
        ContentControl host,
        Grid previewSurface,
        UIElement placeholder,
        NativeNoteBlockSize displaySize,
        bool canResize)
    {
        var noteId = _current?.NoteId;
        if (noteId is null)
        {
            return;
        }

        try
        {
            await _store.ResolveMaterialFileAsync(noteId.Value, material.MaterialId);
            if (_closed || _current?.NoteId != noteId || !ReferenceEquals(host.Content, placeholder))
            {
                return;
            }

            var preview = NativeNoteMaterialPreview.TryCreate(
                _store.Root,
                material);
            if (!preview.IsSuccess || preview.Image is null)
            {
                throw new InvalidDataException(
                    preview.Error ?? "手写预览暂时无法读取或解码。");
            }

            var image = new System.Windows.Controls.Image
            {
                Source = preview.Image,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                Tag = displaySize,
            };
            host.Content = new Border
            {
                Background = System.Windows.Media.Brushes.White,
                BorderBrush = (System.Windows.Media.Brush)FindResource("PimBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Child = image,
            };
            ApplyInlineHandwritingPreviewSize(image);
            if (canResize)
            {
                await AttachInlineHandwritingResizeAsync(
                    material,
                    previewSurface,
                    image,
                    displaySize);
            }
        }
        catch (Exception ex)
        {
            if (_closed || _current?.NoteId != noteId || !ReferenceEquals(host.Content, placeholder))
            {
                return;
            }

            var failure = new StackPanel();
            failure.Children.Add(new TextBlock
            {
                Text = NativeNoteFailure.Describe("手写预览暂不可用", ex)
                    + " 原稿与材料索引仍保留。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = (System.Windows.Media.Brush)FindResource("PimDangerBrush"),
            });
            var retry = new Button
            {
                Content = "重试预览",
                Style = (Style)FindResource("PimSecondaryButton"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 8, 0, 0),
                Padding = new Thickness(9, 4, 9, 4),
            };
            retry.Click += async (_, _) =>
            {
                if (_closed || _current?.NoteId != noteId)
                {
                    return;
                }

                var loading = new TextBlock
                {
                    Text = "正在重新加载手写预览…",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (System.Windows.Media.Brush)FindResource(
                        "PimMutedTextBrush"),
                };
                host.Content = loading;
                retry.IsEnabled = false;
                await LoadInlineHandwritingPreviewAsync(
                    material,
                    host,
                    previewSurface,
                    loading,
                    displaySize,
                    canResize);
            };
            failure.Children.Add(retry);
            host.Content = failure;
        }
    }

    private void ApplyInlineHandwritingPreviewSizes()
    {
        if (_flow is null)
        {
            return;
        }

        foreach (var image in FindVisualChildren<System.Windows.Controls.Image>(
            DocumentFlowPanel))
        {
            ApplyInlineHandwritingPreviewSize(image);
        }
    }

    private void ApplyInlineHandwritingPreviewSize(
        System.Windows.Controls.Image image)
    {
        if (image.Tag is not NativeNoteBlockSize displaySize)
        {
            return;
        }

        var available = DocumentFlowPanel.ActualWidth > 0
            ? DocumentFlowPanel.ActualWidth - 56
            : Width - 96;
        var fitted = NativeNoteBlockLayout.FitPreviewSize(
            displaySize,
            Math.Max(1, available));
        image.Width = fitted.Width;
        image.Height = fitted.Height;
        image.MaxWidth = fitted.Width;
        image.MaxHeight = fitted.Height;
        if (image.Parent is Border { Parent: ContentControl { Parent: Grid surface } })
        {
            surface.Width = fitted.Width;
            surface.HorizontalAlignment = HorizontalAlignment.Left;
        }
    }

    private Button CreateMaterialButton(
        string label,
        LocalNoteMaterial material,
        RoutedEventHandler handler)
    {
        var button = new Button
        {
            Content = label,
            Tag = material,
            Style = (Style)FindResource("PimSecondaryButton"),
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 6, 0),
        };
        button.Click += handler;
        return button;
    }

    private static string MaterialKindLabel(LocalNoteMaterialKind kind) => kind switch
    {
        LocalNoteMaterialKind.Photo => "照片",
        LocalNoteMaterialKind.Handwriting => "手写",
        LocalNoteMaterialKind.HandwritingSource => "手写源",
        LocalNoteMaterialKind.Recording => "录音",
        LocalNoteMaterialKind.RecordingSegment => "录音分片",
        _ => "材料",
    };

    private static string MaterialDetail(LocalNoteMaterial material)
    {
        var parts = new List<string>();
        if (material.Width is { } width && material.Height is { } height)
        {
            parts.Add($"{width} × {height}");
        }

        if (material.DurationMilliseconds is { } duration)
        {
            parts.Add(TimeSpan.FromMilliseconds(duration).ToString(@"mm\:ss"));
        }

        parts.Add($"{material.Length:N0} 字节");
        return string.Join(" · ", parts);
    }

    private async void OnOpenInlineMaterial(object sender, RoutedEventArgs e)
    {
        if (_current is null
            || sender is not FrameworkElement { Tag: LocalNoteMaterial material })
        {
            return;
        }

        try
        {
            var noteId = _current.NoteId;
            await TryRunNoteOperationAsync(
                async () =>
                {
                    var resolved = await _store.ResolveMaterialFileAsync(
                        noteId,
                        material.MaterialId);
                    System.Diagnostics.Process.Start(
                        new System.Diagnostics.ProcessStartInfo(resolved.AbsolutePath)
                        {
                            UseShellExecute = true,
                        });
                },
                "正在结束并保存当前笔记，材料未打开。");
        }
        catch (Exception ex)
        {
            ShowFailure("无法打开材料", ex);
        }
    }

    private void OnEditInlineMaterial(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: LocalNoteMaterial material })
        {
            return;
        }

        OnEditInlineHandwriting(sender, e);
    }

    private async void OnEditInlineHandwriting(object sender, RoutedEventArgs e)
    {
        if (_current is null
            || _finishing
            || sender is not FrameworkElement { Tag: LocalNoteMaterial material })
        {
            return;
        }

        if (material.Kind != LocalNoteMaterialKind.Handwriting)
        {
            ShowNotice("所选材料不是手写预览，未打开正文内编辑。");
            return;
        }

        if (_current.IsServerSourceReadOnly)
        {
            ShowNotice("服务器混排原件当前只读；不能在本机编辑笔迹。");
            return;
        }

        await OpenInlineHandwritingEditorAsync(material);
    }

    private double InlineHandwritingAvailableWidth()
        => DocumentFlowPanel.ActualWidth > 0
            ? Math.Max(
                NativeNoteBlockLayout.MinWidth,
                DocumentFlowPanel.ActualWidth - 56)
            : NativeNoteBlockLayout.MaxWidth;

    private async Task AttachInlineHandwritingResizeAsync(
        LocalNoteMaterial material,
        Grid previewSurface,
        System.Windows.Controls.Image image,
        NativeNoteBlockSize displaySize)
    {
        if (_current is null
            || previewSurface.Children
                .OfType<Grid>()
                .Any(child => child.Tag is InlineHandwritingCardResizeBinding))
        {
            return;
        }

        var noteId = _current.NoteId;
        var versionId = _current.CurrentVersionId;
        var materials = _current.Materials.ToArray();
        LocalInkDocument source;
        try
        {
            source = await LoadInlineHandwritingSourceAsync(
                noteId,
                material.MaterialId,
                materials);
        }
        catch (Exception)
        {
            // The preview can still be opened/read; only live card resizing
            // needs the vector source and its exact content bounds.
            return;
        }

        if (_closed
            || _current?.NoteId != noteId
            || _current.CurrentVersionId != versionId
            || image.Tag is not NativeNoteBlockSize
            || image.Parent is not Border { Parent: ContentControl contentHost }
            || !ReferenceEquals(contentHost.Parent, previewSurface))
        {
            return;
        }

        var editor = GetOrCreateInlineHandwritingEditor(
            noteId,
            material.MaterialId,
            source);
        var binding = new InlineHandwritingCardResizeBinding(
            displaySize,
            NativeNoteBlockLayout.MinimumContentSize(editor.Strokes),
            InlineHandwritingAvailableWidth,
            size =>
            {
                image.Tag = size;
                ApplyInlineHandwritingPreviewSize(image);
            },
            target => ResizeInlineHandwritingAsync(material, editor, target),
            () => image.Tag is NativeNoteBlockSize authored
                && authored.Width > 0
                && image.Width > 0
                ? image.Width / authored.Width
                : 1);
        void Release() => ApplyEditorInteractionState();

        binding.Accepted += (_, _) => Release();
        var decor = new Grid
        {
            Width = 28,
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = System.Windows.Media.Brushes.Transparent,
            Tag = binding,
        };
        decor.Children.Add(new TextBlock
        {
            Text = "◢",
            FontSize = 18,
            Foreground = (System.Windows.Media.Brush)FindResource("PimMutedTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        });
        binding.Handle.Margin = new Thickness(0);
        binding.Handle.HorizontalAlignment = HorizontalAlignment.Stretch;
        binding.Handle.VerticalAlignment = VerticalAlignment.Stretch;
        binding.Handle.Tag = material.MaterialId;
        decor.Children.Add(binding.Handle);
        previewSurface.Children.Add(decor);

        ApplyEditorInteractionState();
        if (_selectedInlineHandwritingMaterialId == material.MaterialId)
        {
            FindInlineHandwritingCard(material.MaterialId)?.Focus();
        }
    }

    private async Task<LocalInkDocument> LoadInlineHandwritingSourceAsync(
        Guid noteId,
        Guid previewMaterialId,
        IReadOnlyList<LocalNoteMaterial> materials)
    {
        var source = LocalInkMaterialPairing.ResolveSource(
            previewMaterialId,
            materials);
        var sourceFile = await _store.ResolveMaterialFileAsync(
            noteId,
            source.MaterialId);
        return LocalInkDocumentCodec.Parse(
            new UTF8Encoding(false, true).GetString(
                await ReadVerifiedMaterialAsync(
                    sourceFile,
                    LocalInkDocumentCodec.MaxDocumentBytes)));
    }

    private async Task<bool> ResizeInlineHandwritingAsync(
        LocalNoteMaterial material,
        LocalInkEditor editor,
        NativeNoteBlockSize target)
    {
        if (_current is null
            || _finishing
            || material.Kind != LocalNoteMaterialKind.Handwriting
            || !_current.Materials.Any(item =>
                item.MaterialId == material.MaterialId
                && item.Kind == LocalNoteMaterialKind.Handwriting))
        {
            return false;
        }

        var source = LocalInkMaterialPairing.ResolveSource(
            material.MaterialId,
            _current.Materials);
        var persistedCanvas = new NativeNoteBlockSize(
            source.Width ?? editor.Width,
            source.Height ?? editor.Height);
        var block = _flow?.Blocks.FirstOrDefault(item =>
            item.Kind == NativeNoteFlowBlockKind.Handwriting
            && item.MaterialId == material.MaterialId);
        var current = NativeNoteBlockLayout.ResolveDisplaySize(
            block?.DisplayWidth,
            block?.DisplayHeight,
            material.Width,
            material.Height);
        var canvas = new NativeNoteBlockSize(editor.Width, editor.Height);
        if (target == current && canvas == persistedCanvas)
        {
            return true;
        }

        var previous = new InlineHandwritingGeometry(canvas, current);
        var changed = false;
        try
        {
            changed = editor.ResizeCanvas(target.Width, target.Height);
            var recordResize = changed || target != current;
            var saved = await PersistInlineHandwritingCanvasAsync(
                material,
                editor,
                target,
                afterMaterialMoved: recordResize
                    ? () => PushInlineHandwritingResize(editor, previous)
                    : null);
            if (saved)
            {
                if (recordResize)
                {
                    ApplyEditorInteractionState();
                }
            }
            else if (changed)
            {
                RestoreInlineHandwritingCanvas(editor, canvas);
            }

            return saved;
        }
        catch (Exception ex)
        {
            if (changed)
            {
                RestoreInlineHandwritingCanvas(editor, canvas);
            }

            ShowFailure(
                "手写尺寸未能保存；卡片仍保持原尺寸",
                ex,
                () => ResizeInlineHandwritingAsync(material, editor, target));
            return false;
        }
    }

    private async Task<bool> PersistInlineHandwritingCanvasAsync(
        LocalNoteMaterial material,
        LocalInkEditor editor,
        NativeNoteBlockSize markerSize,
        bool allowRestoringAuthoredSize = false,
        Action? afterMaterialMoved = null)
    {
        if (_current is null)
        {
            return false;
        }

        var target = new NativeNoteBlockSize(editor.Width, editor.Height);
        var capture = InlineHandwritingEditor.TryCapture(editor.CreateDocument());
        if (capture is null
            || capture.Width != target.Width
            || capture.Height != target.Height)
        {
            throw new InvalidDataException(
                "手写原稿未生成目标尺寸的预览。");
        }

        var saved = false;
        var started = await TryRunNoteOperationAsync(
            async () =>
            {
                if (!await SavePendingCoreAsync() || _current is null)
                {
                    return;
                }

                var note = _current;
                if (!note.Materials.Any(item =>
                        item.MaterialId == material.MaterialId
                        && item.Kind == LocalNoteMaterialKind.Handwriting))
                {
                    throw new InvalidOperationException(
                        "手写预览已不在当前内容中；尺寸未写入。");
                }

                var fence = CaptureHandwritingFence(note);
                using var png = new MemoryStream(
                    capture.PngBytes,
                    writable: false);
                var updated = await _store.ResizeHandwritingAsync(
                    note.NoteId,
                    material.MaterialId,
                    png,
                    capture.VectorJson,
                    capture.Width,
                    capture.Height,
                    expectedCurrentVersionId: fence.VersionId,
                    markerWidth: markerSize.Width,
                    markerHeight: markerSize.Height,
                    allowRestoringAuthoredSize: allowRestoringAuthoredSize);
                if (!IsHandwritingSourceCurrent(
                        fence.NoteId,
                        fence.NoteSelectionGeneration,
                        fence.Account,
                        fence.AccountGeneration))
                {
                    return;
                }

                MoveInlineHandwritingSession(material, note, updated, editor);
                afterMaterialMoved?.Invoke();
                _current = updated;
                var savedFence = fence with
                {
                    VersionId = _current.CurrentVersionId,
                };
                if (!IsHandwritingFenceCurrent(savedFence))
                {
                    return;
                }

                _loading = true;
                try
                {
                    SetDocumentFlow(_current.Markdown);
                }
                finally
                {
                    _loading = false;
                }

                UpdateMaterials(rebuildFlow: false);
                await RefreshNotesAsync(
                    SearchBox.Text,
                    () => IsHandwritingFenceCurrent(savedFence));
                if (!IsHandwritingFenceCurrent(savedFence))
                {
                    return;
                }

                SaveStateText.Text =
                    $"手写原稿与 PNG 已保存为 {target.Width} × {target.Height}";
                ClearNotice();
                saved = true;
            },
            "正在结束并保存当前笔记，手写尺寸未调整。");
        if (started && !saved)
        {
            ShowNotice("手写尺寸未保存；卡片仍保持原尺寸，可重新拖拽。");
        }

        return started && saved;
    }

    private async void OnUndoInlineHandwritingResize(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is FrameworkElement
            {
                Tag: LocalNoteMaterial
                {
                    Kind: LocalNoteMaterialKind.Handwriting,
                } material,
            })
        {
            await UndoInlineHandwritingResizeAsync(material);
        }
    }

    private async Task<bool> UndoInlineHandwritingResizeAsync(
        LocalNoteMaterial material)
    {
        if (_current is null
            || _finishing
            || !_inlineHandwritingSessions.TryGetValue(
                material.MaterialId,
                out var session)
            || session.NoteId != _current.NoteId
            || session.Resizes.Count == 0)
        {
            return false;
        }

        if (!_current.Materials.Any(item =>
                item.MaterialId == material.MaterialId
                && item.Kind == LocalNoteMaterialKind.Handwriting))
        {
            _inlineHandwritingSessions.Remove(material.MaterialId);
            ApplyEditorInteractionState();
            return false;
        }

        var previous = session.Resizes[^1];
        var canvas = new NativeNoteBlockSize(
            session.Editor.Width,
            session.Editor.Height);
        var canvasChanged = canvas != previous.Canvas;
        if (canvasChanged)
        {
            try
            {
                session.Editor.RestoreCanvasSize(
                    previous.Canvas.Width,
                    previous.Canvas.Height);
            }
            catch (Exception ex)
            {
                ShowFailure(
                    "手写尺寸撤销未保存；当前内容未修改",
                    ex);
                return false;
            }
        }

        try
        {
            var saved = await PersistInlineHandwritingCanvasAsync(
                material,
                session.Editor,
                previous.Marker,
                allowRestoringAuthoredSize: true);
            if (saved)
            {
                session.Resizes.RemoveAt(session.Resizes.Count - 1);
                ApplyEditorInteractionState();
            }
            else if (canvasChanged)
            {
                RestoreInlineHandwritingCanvas(session.Editor, canvas);
            }

            return saved;
        }
        catch (Exception ex)
        {
            if (canvasChanged)
            {
                RestoreInlineHandwritingCanvas(session.Editor, canvas);
            }

            ShowFailure("手写尺寸撤销未保存；当前内容未修改", ex);
            return false;
        }
    }

    private static void RestoreInlineHandwritingCanvas(
        LocalInkEditor editor,
        NativeNoteBlockSize canvas)
    {
        if (editor.Width == canvas.Width && editor.Height == canvas.Height)
        {
            return;
        }

        editor.RestoreCanvasSize(canvas.Width, canvas.Height);
    }

    private void PushInlineHandwritingResize(
        LocalInkEditor editor,
        InlineHandwritingGeometry previous)
    {
        var session = _inlineHandwritingSessions.Values.FirstOrDefault(item =>
            ReferenceEquals(item.Editor, editor));
        session?.Resizes.Add(previous);
    }

    private async Task OpenInlineHandwritingEditorAsync(LocalNoteMaterial material)
    {
        if (_current is null || _finishing)
        {
            return;
        }

        if (_materialImportInFlight)
        {
            ShowNotice("正在导入材料；请等待导入完成后再手写。");
            return;
        }

        var host = FindInlineHandwritingHost(material.MaterialId);
        if (host is null)
        {
            ShowNotice("该手写尚未定位到正文；请先在材料索引选择“插入正文”。");
            return;
        }

        _inlineHandwritingOpenInFlight++;
        ApplyEditorInteractionState();
        var lease = _operations.TryBeginOperation();
        if (lease is null)
        {
            _inlineHandwritingOpenInFlight--;
            ApplyEditorInteractionState();
            ShowNotice("正在结束并保存当前笔记，正文内手写未打开。");
            return;
        }

        var entered = false;
        try
        {
            await lease.EnterSerializedAsync();
            entered = true;
            if (_materialImportInFlight || _operations.IsFinishing || _current is null)
            {
                ShowNotice(_materialImportInFlight
                    ? "正在导入材料；请等待导入完成后再手写。"
                    : "正在结束并保存当前笔记，正文内手写未打开。");
                return;
            }

            var readFence = CaptureHandwritingFence(_current);
            var versions = _current.Materials.ToArray();
            var source = LocalInkMaterialPairing.ResolveSource(
                material.MaterialId,
                versions);
            var sourceFile = await _store.ResolveMaterialFileAsync(
                _current.NoteId,
                source.MaterialId);
            if (!IsHandwritingFenceCurrent(readFence))
            {
                return;
            }

            var ink = LocalInkDocumentCodec.Parse(
                new UTF8Encoding(false, true).GetString(
                    await ReadVerifiedMaterialAsync(
                        sourceFile,
                        LocalInkDocumentCodec.MaxDocumentBytes)));
            if (source.Width != ink.Width
                || source.Height != ink.Height
                || material.Width != ink.Width
                || material.Height != ink.Height)
            {
                throw new InvalidDataException("手写源尺寸与材料清单不一致。");
            }

            if (!IsHandwritingFenceCurrent(readFence))
            {
                return;
            }

            ReplaceFlowBlockWithEditor(material, ink, host, readFence);
        }
        catch (Exception ex)
        {
                ShowFailure("无法在正文中打开手写笔迹；原内容未修改", ex);
        }
        finally
        {
            if (entered)
            {
                lease.ExitSerialized();
            }

            lease.Dispose();
            _inlineHandwritingOpenInFlight--;
            ApplyEditorInteractionState();
        }
    }

    private ContentControl? FindInlineHandwritingHost(Guid materialId)
    {
        foreach (var host in FindVisualChildren<ContentControl>(DocumentFlowPanel))
        {
            if (host.Tag is LocalNoteMaterial material
                && material.MaterialId == materialId)
            {
                return host;
            }
        }

        return null;
    }

    private void EnsureInlineHandwritingStateForNote(Guid noteId)
    {
        if (_inlineHandwritingSessionNoteId == noteId)
        {
            return;
        }

        _inlineHandwritingSessionNoteId = noteId;
        _inlineHandwritingSessions.Clear();
        _selectedInlineHandwritingMaterialId = null;
    }

    private LocalInkEditor GetOrCreateInlineHandwritingEditor(
        Guid noteId,
        Guid previewMaterialId,
        LocalInkDocument source)
    {
        if (_inlineHandwritingSessions.TryGetValue(
                previewMaterialId,
                out var existing)
            && existing.NoteId == noteId
            && existing.Editor.Width == source.Width
            && existing.Editor.Height == source.Height)
        {
            return existing.Editor;
        }

        var editor = new LocalInkEditor(source);
        _inlineHandwritingSessions[previewMaterialId] =
            new InlineHandwritingInkSession(noteId, editor, []);
        return editor;
    }

    private void MoveInlineHandwritingSession(
        LocalNoteMaterial previousMaterial,
        LocalNoteDocument previousNote,
        LocalNoteDocument updatedNote,
        LocalInkEditor editor)
    {
        var resizes = _inlineHandwritingSessions.TryGetValue(
                previousMaterial.MaterialId,
                out var previousSession)
            ? previousSession.Resizes
            : new List<InlineHandwritingGeometry>();
        _inlineHandwritingSessions.Remove(previousMaterial.MaterialId);
        var replacement = FindReplacementHandwritingPreview(
            previousMaterial,
            previousNote,
            updatedNote);
        if (replacement is not null)
        {
            _inlineHandwritingSessions[replacement.MaterialId] =
                new InlineHandwritingInkSession(
                    updatedNote.NoteId,
                    editor,
                    resizes);
        }

        if (_selectedInlineHandwritingMaterialId == previousMaterial.MaterialId)
        {
            _selectedInlineHandwritingMaterialId = replacement?.MaterialId;
        }
    }

    private static LocalNoteMaterial? FindReplacementHandwritingPreview(
        LocalNoteMaterial previousMaterial,
        LocalNoteDocument previousNote,
        LocalNoteDocument updatedNote)
    {
        var previousIds = previousNote.Materials
            .Select(material => material.MaterialId)
            .ToHashSet();
        var added = updatedNote.Materials
            .Where(material =>
                material.Kind == LocalNoteMaterialKind.Handwriting
                && !previousIds.Contains(material.MaterialId))
            .ToArray();
        return added.Length == 1
            ? added[0]
            : added.FirstOrDefault(material =>
                string.Equals(
                    material.DisplayName,
                    previousMaterial.DisplayName,
                    StringComparison.Ordinal));
    }

    private Border? FindInlineHandwritingCard(Guid materialId)
        => FindVisualChildren<Border>(DocumentFlowPanel)
            .FirstOrDefault(card =>
                card.Tag is LocalNoteMaterial
                {
                    Kind: LocalNoteMaterialKind.Handwriting,
                } material
                && material.MaterialId == materialId);

    private void SelectInlineHandwritingCard(Guid materialId)
    {
        if (_current is null
            || _finishing
            || !_current.Materials.Any(material =>
                material.MaterialId == materialId
                && material.Kind == LocalNoteMaterialKind.Handwriting))
        {
            return;
        }

        _selectedInlineHandwritingMaterialId = materialId;
        ApplyEditorInteractionState();
    }

    private void ClearInlineHandwritingSelection()
    {
        if (_selectedInlineHandwritingMaterialId is null)
        {
            return;
        }

        _selectedInlineHandwritingMaterialId = null;
        ApplyEditorInteractionState();
    }

    private void OnDocumentFlowPreviewMouseLeftButtonDown(
        object sender,
        MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (FindInlineHandwritingMaterial(e.OriginalSource as DependencyObject) is null)
        {
            ClearInlineHandwritingSelection();
        }
    }

    private void OnInlineHandwritingCardPreviewMouseDown(
        object sender,
        MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left
            || sender is not Border
            {
                Tag: LocalNoteMaterial
                {
                    Kind: LocalNoteMaterialKind.Handwriting,
                } material,
            } card)
        {
            return;
        }

        SelectInlineHandwritingCard(material.MaterialId);
        var source = e.OriginalSource as DependencyObject;
        if (FindVisualAncestor<Button>(source) is null
            && FindVisualAncestor<HandwritingResizeHandle>(source) is null)
        {
            card.Focus();
        }
    }

    private void OnInlineHandwritingCardGotKeyboardFocus(
        object sender,
        KeyboardFocusChangedEventArgs e)
    {
        if (sender is Border
            {
                Tag: LocalNoteMaterial
                {
                    Kind: LocalNoteMaterialKind.Handwriting,
                } material,
            })
        {
            SelectInlineHandwritingCard(material.MaterialId);
        }
    }

    private void OnInlineHandwritingCardLostKeyboardFocus(
        object sender,
        KeyboardFocusChangedEventArgs e)
    {
        if (sender is not Border
            {
                Tag: LocalNoteMaterial
                {
                    Kind: LocalNoteMaterialKind.Handwriting,
                } material,
            }
            || _selectedInlineHandwritingMaterialId != material.MaterialId)
        {
            return;
        }

        if (e.NewFocus is DependencyObject newFocus
            && FindInlineHandwritingMaterial(newFocus) is not null)
        {
            return;
        }

        ClearInlineHandwritingSelection();
    }

    private void RefreshInlineHandwritingCardVisuals(bool canResize)
    {
        var normalBorder =
            (System.Windows.Media.Brush)FindResource("PimBorderBrush");
        var selectedBorder =
            (System.Windows.Media.Brush)FindResource("PimPrimaryBrush");
        foreach (var card in FindVisualChildren<Border>(DocumentFlowPanel))
        {
            if (card.Tag is not LocalNoteMaterial
                {
                    Kind: LocalNoteMaterialKind.Handwriting,
                } material)
            {
                continue;
            }

            var selected = material.MaterialId
                == _selectedInlineHandwritingMaterialId;
            card.BorderBrush = selected ? selectedBorder : normalBorder;
            card.BorderThickness = new Thickness(selected ? 2 : 1);
            var undo = FindVisualChildren<Button>(card)
                .FirstOrDefault(button =>
                    Equals(button.Content, "撤销尺寸调整"));
            if (undo is null)
            {
                continue;
            }

            var canUndo = selected
                && canResize
                && _inlineHandwritingSessions.TryGetValue(
                    material.MaterialId,
                    out var session)
                && session.NoteId == _current?.NoteId
                && session.Resizes.Count > 0;
            undo.IsEnabled = canUndo;
            undo.Visibility = canUndo ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static LocalNoteMaterial? FindInlineHandwritingMaterial(
        DependencyObject? source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is FrameworkElement
                {
                    Tag: LocalNoteMaterial
                    {
                        Kind: LocalNoteMaterialKind.Handwriting,
                    } material,
                })
            {
                return material;
            }

            current = ParentOf(current);
        }

        return null;
    }

    private static T? FindVisualAncestor<T>(DependencyObject? source)
        where T : DependencyObject
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = ParentOf(current);
        }

        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject current)
        => current is Visual
            ? VisualTreeHelper.GetParent(current)
                ?? LogicalTreeHelper.GetParent(current)
            : LogicalTreeHelper.GetParent(current);

    private bool HasOpenInlineHandwritingEditor()
        => FindVisualChildren<ContentControl>(DocumentFlowPanel)
                .Any(host => host.Content is InlineHandwritingEditor)
            || FindVisualChildren<InlineHandwritingEditor>(DocumentFlowPanel).Any();

    internal string InlineHandwritingDebugForTest()
    {
        var session = _selectedInlineHandwritingMaterialId is { } materialId
            && _inlineHandwritingSessions.TryGetValue(materialId, out var selected)
                ? selected
                : null;
        return $"editor={InlineHandwritingEditorForTest() is not null}; "
            + $"draft={HasOpenInlineHandwritingEditor()}; "
            + $"loading={_loading}; notes={_notes.Count}; items={NotesList.Items.Count}; "
            + $"listSelected={(NotesList.SelectedItem as NativeNoteListRow)?.Note.NoteId}; "
            + $"restores={_selectionRestoreAttempts}; restoreIndex={_lastSelectionRestoreIndex}; "
            + $"restoreTarget={_lastSelectionRestoreTarget}; "
            + $"noteIds={string.Join(",", _notes.Select(note => note.Note.NoteId))}; "
            + $"itemIds={string.Join(",", NotesList.Items.Cast<object>()
                .OfType<NativeNoteListRow>()
                .Select(note => note.Note.NoteId))}; "
            + $"selectedIndex={NotesList.SelectedIndex}; "
            + $"current={_current?.NoteId}; selected={_selectedInlineHandwritingMaterialId}; "
            + $"session={session is not null}; resizes={session?.Resizes.Count ?? -1}; "
            + $"sessionNote={session?.NoteId}; finishing={_finishing}; "
            + $"closing={_closing}; readOnly={_current?.IsServerSourceReadOnly}";
    }

    private HandwritingEditFence CaptureHandwritingFence(LocalNoteDocument note)
        => new(
            note.NoteId,
            note.CurrentVersionId,
            _cloudUi.NoteGeneration,
            _cloud.CurrentAccountScope,
            _cloud.AccountGeneration);

    private void ReplaceFlowBlockWithEditor(
        LocalNoteMaterial material,
        LocalInkDocument? ink,
        ContentControl host,
        HandwritingEditFence fence)
    {
        var editor = new InlineHandwritingEditor(
            ink,
            InlineHandwritingAvailableWidth);
        var previousContent = host.Content;
        if (host.Parent is Grid previewSurface)
        {
            previewSurface.Width = double.NaN;
            previewSurface.HorizontalAlignment = HorizontalAlignment.Stretch;
        }

        var resizeHandle = host.Parent is DependencyObject parent
            ? FindVisualChildren<HandwritingResizeHandle>(parent).FirstOrDefault()
            : null;
        if (resizeHandle is not null)
        {
            resizeHandle.IsEnabled = false;
            resizeHandle.Visibility = Visibility.Collapsed;
        }

        editor.SaveRequested += async (_, capture) =>
        {
            editor.SetBusy(true, "正在保存正文内手写…");
            try
            {
                if (await SaveInlineHandwritingAsync(material, capture, fence))
                {
                    host.Content = previousContent;
                }
                else
                {
                    editor.SetBusy(false, InlineHandwritingNotSavedMessage());
                }
            }
            catch (Exception ex)
            {
                editor.SetBusy(false, "保存失败，笔迹仍保留在当前正文内。");
                ShowFailure("正文内手写保存失败；原内容未修改", ex);
            }
        };
        editor.CancelRequested += (_, _) =>
        {
            host.Content = previousContent;
            ApplyInlineHandwritingPreviewSizes();
            if (resizeHandle is not null)
            {
                resizeHandle.IsEnabled = true;
                resizeHandle.Visibility = Visibility.Visible;
            }

            ApplyEditorInteractionState();
        };
        host.Content = editor;
        ApplyEditorInteractionState();
        editor.Focus();
    }

    private async Task<bool> SaveInlineHandwritingAsync(
        LocalNoteMaterial material,
        HandwritingCapture capture,
        HandwritingEditFence initialFence)
    {
        if (_current is null)
        {
            return false;
        }

        if (!IsHandwritingFenceCurrent(initialFence))
        {
            throw new InvalidOperationException(
                "当前笔记、内容或账号已变化；未写入手写，请重新打开后再编辑。");
        }

        var noteId = initialFence.NoteId;
        var stem = Path.GetFileNameWithoutExtension(
            Path.GetFileNameWithoutExtension(material.DisplayName));
        var saved = false;
        var started = await TryRunNoteOperationAsync(
            async () =>
            {
                if (!await SavePendingCoreAsync()
                    || _current is null
                    || !IsHandwritingFenceCurrent(initialFence with
                    {
                        VersionId = _current.CurrentVersionId,
                    }))
                {
                    return;
                }

                var writeFence = CaptureHandwritingFence(_current);
                var replaced = await _store.AddHandwritingAsync(
                    noteId,
                    new MemoryStream(capture.PngBytes, writable: false),
                    capture.VectorJson,
                    string.IsNullOrWhiteSpace(stem) ? "正文手写" : stem,
                    capture.Width,
                    capture.Height,
                    expectedCurrentVersionId: writeFence.VersionId,
                    replaceHandwritingMaterialId: material.MaterialId,
                    markerWidth: capture.Width,
                    markerHeight: capture.Height);
                if (!IsHandwritingSourceCurrent(
                        initialFence.NoteId,
                        initialFence.NoteSelectionGeneration,
                        initialFence.Account,
                        initialFence.AccountGeneration))
                {
                    return;
                }

                var previousNote = _current!;
                _current = replaced;
                _inlineHandwritingSessions.Remove(material.MaterialId);
                var replacement = FindReplacementHandwritingPreview(
                    material,
                    previousNote,
                    replaced);
                if (_selectedInlineHandwritingMaterialId == material.MaterialId)
                {
                    _selectedInlineHandwritingMaterialId =
                        replacement?.MaterialId;
                }

                var savedFence = writeFence with
                {
                    VersionId = _current.CurrentVersionId,
                };
                if (!IsHandwritingFenceCurrent(savedFence))
                {
                    return;
                }

                SetDocumentFlow(_current.Markdown);
                UpdateMaterials(rebuildFlow: false);
                await RefreshNotesAsync(
                    SearchBox.Text,
                    () => IsHandwritingFenceCurrent(savedFence));
                if (!IsHandwritingFenceCurrent(savedFence))
                {
                    return;
                }

                SaveStateText.Text = "手写已作为正文内材料保存";
                saved = true;
            },
            "正在结束并保存当前笔记，正文内手写未写入。");
        return started && saved;
    }

    private async void OnInsertInlineMaterial(object sender, RoutedEventArgs e)
    {
        if (_current is null
            || _finishing
            || sender is not FrameworkElement { Tag: LocalNoteMaterial material })
        {
            return;
        }

        if (HasOpenInlineHandwritingEditor() || _inlineHandwritingOpenInFlight > 0)
        {
            ShowNotice("正文内还有未保存的手写；请先保存或取消，再插入材料。");
            return;
        }

        var lease = _operations.TryBeginOperation();
        if (lease is null)
        {
            ShowNotice("正在结束并保存当前笔记，材料未插入正文。");
            return;
        }

        await lease.EnterSerializedAsync();
        try
        {
            if (HasOpenInlineHandwritingEditor() || _inlineHandwritingOpenInFlight > 0)
            {
                ShowNotice("正文内还有未保存的手写；请先保存或取消，再插入材料。");
                return;
            }

            var retryKey = (_current.NoteId, material.MaterialId);
            var retryOffset = _pendingMarkerRetryOffsets.TryGetValue(
                retryKey,
                out var pendingOffset)
                ? pendingOffset
                : (int?)null;
            SetMarkdownWithInsertedMarkers(
                [material.MaterialId],
                retryOffset);
            if (await SavePendingCoreAsync())
            {
                _pendingMarkerRetryOffsets.Remove(retryKey);
            }
        }
        finally
        {
            _trackedMarkerInsertion = null;
            lease.ExitSerialized();
            lease.Dispose();
        }
    }

    private void RememberPendingMarkerRetryOffsets(
        Guid noteId,
        IEnumerable<Guid> materialIds,
        int offset)
    {
        foreach (var materialId in materialIds.Distinct())
        {
            _pendingMarkerRetryOffsets[(noteId, materialId)] = offset;
        }
    }

    private InsertedMarkerBlock? SetMarkdownWithInsertedMarkers(
        IEnumerable<Guid> materialIds,
        int? caretOverride = null)
    {
        _trackedMarkerInsertion = null;
        var insertedIds = materialIds.Distinct().ToArray();
        var markdown = GetDocumentMarkdown();
        var caret = Math.Clamp(
            caretOverride ?? GetActiveDocumentOffset(),
            0,
            markdown.Length);
        var insertion = _current is { } current
            ? NativeNoteDocumentLayout.InsertMarkers(
                markdown,
                caret,
                current.Materials,
                insertedIds)
            : NativeNoteDocumentLayout.InsertMarkers(
                markdown,
                caret,
                insertedIds);
        if (string.Equals(insertion.Markdown, markdown, StringComparison.Ordinal))
        {
            return null;
        }

        _loading = true;
        try
        {
            SetDocumentFlow(insertion.Markdown);
            RestoreActiveCaret(insertion.CaretIndex);
        }
        finally
        {
            _loading = false;
        }

        SaveStateText.Text = "材料已插入正文，正在等待自动保存…";
        var anchors = new List<InsertedMarkerAnchor>();
        var trackedTexts = new List<TrackedInsertionText>();
        CaptureInsertedMarkerParts(caret, insertion.CaretIndex, anchors, trackedTexts);
        _trackedMarkerInsertion = new InsertedMarkerBlock(anchors, trackedTexts, insertedIds);
        return _trackedMarkerInsertion;
    }

    private void CaptureInsertedMarkerParts(
        int start,
        int end,
        List<InsertedMarkerAnchor> anchors,
        List<TrackedInsertionText> trackedTexts)
    {
        if (_flow is null || start >= end)
        {
            return;
        }

        var blockStart = 0;
        foreach (var block in _flow.Blocks)
        {
            var blockText = block.IsEditableText
                && block.BlockId is { } currentBlockId
                && _flowTexts.TryGetValue(currentBlockId, out var currentText)
                    ? currentText
                    : block.Text;
            var blockEnd = blockStart + blockText.Length;
            if (block.IsEditableText && block.BlockId is { } blockId)
            {
                var overlapStart = Math.Max(start, blockStart);
                var overlapEnd = Math.Min(end, blockEnd);
                if (overlapStart < overlapEnd)
                {
                    trackedTexts.Add(new TrackedInsertionText(
                        blockId,
                        overlapStart - blockStart,
                        blockText.Substring(
                            overlapStart - blockStart,
                            overlapEnd - overlapStart)));
                }
            }
            else if (block.BlockId is { } anchorBlockId
                && blockStart >= start
                && blockEnd <= end)
            {
                anchors.Add(new InsertedMarkerAnchor(anchorBlockId, blockText));
            }

            blockStart = blockEnd;
        }
    }

    private string RemoveInsertedMarkerBlock(
        string markdown,
        InsertedMarkerBlock insertion)
    {
        if (_flow is null
            || (insertion.Anchors.Count == 0 && insertion.TrackedTexts.Count == 0))
        {
            return RemoveMaterialMarkers(markdown, insertion.MaterialIds);
        }

        var removals = new List<(int Index, int Length)>();
        foreach (var anchor in insertion.Anchors)
        {
            if (TryFindMarkerBlock(anchor, out var markerIndex, out var markerLength))
            {
                removals.Add((markerIndex, markerLength));
                continue;
            }

            var fallbackIndex = markdown.IndexOf(anchor.Marker, StringComparison.Ordinal);
            if (fallbackIndex >= 0)
            {
                removals.Add((fallbackIndex, anchor.Marker.Length));
            }
        }

        foreach (var tracking in insertion.TrackedTexts)
        {
            AddTrackedRemovals(markdown, tracking, removals);
        }

        var removedIndexes = new HashSet<int>();
        foreach (var removal in removals.OrderByDescending(item => item.Index))
        {
            if (removal.Length == 0 || !removedIndexes.Add(removal.Index))
            {
                continue;
            }

            markdown = markdown.Remove(removal.Index, removal.Length);
        }

        return markdown;
    }

    private bool TryFindMarkerBlock(
        InsertedMarkerAnchor anchor,
        out int index,
        out int length)
    {
        index = -1;
        length = 0;
        if (_flow is null)
        {
            return false;
        }

        var blockStart = 0;
        foreach (var block in _flow.Blocks)
        {
            var blockText = block.IsEditableText
                && block.BlockId is { } currentBlockId
                && _flowTexts.TryGetValue(currentBlockId, out var currentText)
                    ? currentText
                    : block.Text;
            if (!block.IsEditableText
                && string.Equals(block.BlockId, anchor.BlockId, StringComparison.Ordinal))
            {
                index = blockStart;
                length = blockText.Length;
                return true;
            }

            blockStart += blockText.Length;
        }

        return false;
    }

    private void AddTrackedRemovals(
        string markdown,
        TrackedInsertionText tracking,
        List<(int Index, int Length)> removals)
    {
        if (_flow is null || tracking.Offsets.Count == 0)
        {
            return;
        }

        var blockStart = 0;
        foreach (var block in _flow.Blocks)
        {
            var blockText = block.IsEditableText
                && block.BlockId is { } currentBlockId
                && _flowTexts.TryGetValue(currentBlockId, out var currentText)
                    ? currentText
                    : block.Text;
            if (block.IsEditableText
                && string.Equals(
                    block.BlockId,
                    tracking.BlockId,
                    StringComparison.Ordinal))
            {
                for (var index = 0; index < tracking.Offsets.Count; index++)
                {
                    var offset = tracking.Offsets[index];
                    var absolute = blockStart + offset;
                    if (offset < 0
                        || offset >= blockText.Length
                        || absolute < 0
                        || absolute >= markdown.Length
                        || markdown[absolute] != tracking.Characters[index])
                    {
                        continue;
                    }

                    removals.Add((absolute, 1));
                }

                return;
            }

            blockStart += blockText.Length;
        }
    }

    private static string RemoveMaterialMarkers(
        string markdown,
        IEnumerable<Guid> materialIds)
    {
        foreach (var materialId in materialIds.Distinct())
        {
            markdown = markdown.Replace(
                NativeNoteDocumentLayout.CreateMarker(materialId),
                string.Empty,
                StringComparison.Ordinal);
        }

        return markdown;
    }

    private int GetActiveDocumentOffset()
    {
        if (_flow is null)
        {
            return 0;
        }

        var offset = 0;
        foreach (var block in _flow.Blocks)
        {
            var text = block.IsEditableText
                && block.BlockId is { } blockId
                && _flowTexts.TryGetValue(blockId, out var currentText)
                    ? currentText
                    : block.Text;
            if (block.BlockId == _activeFlowBlockId)
            {
                return offset + Math.Clamp(_activeFlowCaret, 0, text.Length);
            }

            offset += text.Length;
        }

        return GetDocumentMarkdown().Length;
    }

    private void RestoreActiveCaret(int markdownOffset)
    {
        if (_flow is null)
        {
            return;
        }

        var offset = 0;
        foreach (var block in _flow.Blocks)
        {
            if (block.IsEditableText && block.BlockId is { } blockId)
            {
                var text = _flowTexts.TryGetValue(blockId, out var currentText)
                    ? currentText
                    : block.Text;
                if (markdownOffset <= offset + text.Length
                    && _flowEditors.TryGetValue(blockId, out var editor))
                {
                    _activeFlowBlockId = blockId;
                    _activeFlowCaret = Math.Clamp(markdownOffset - offset, 0, editor.Text.Length);
                    editor.Focus();
                    editor.CaretIndex = _activeFlowCaret;
                    return;
                }

                offset += text.Length;
            }
            else
            {
                offset += block.Text.Length;
            }
        }
    }

    private void ShowEditorLoading(string title, string detail)
    {
        DocumentScroll.Visibility = Visibility.Collapsed;
        EditorActionDock.Visibility = Visibility.Collapsed;
        EditorActionDock.Margin = new Thickness(0);
        EditorStatePanel.Visibility = Visibility.Visible;
        EditorStateProgress.Visibility = Visibility.Visible;
        EditorStateTitleText.Text = title;
        EditorStateTitleText.Foreground =
            (System.Windows.Media.Brush)FindResource("PimTextBrush");
        EditorStateDetailText.Text = detail;
        EditorStateCreateButton.Visibility = Visibility.Collapsed;
        EditorStateRetryButton.Visibility = Visibility.Collapsed;
        ApplyEditorInteractionState();
        _editorStateRetry = null;
    }

    private void ShowEditorEmpty()
    {
        DocumentScroll.Visibility = Visibility.Collapsed;
        EditorActionDock.Visibility = Visibility.Collapsed;
        EditorActionDock.Margin = new Thickness(0);
        EditorStatePanel.Visibility = Visibility.Visible;
        EditorStateProgress.Visibility = Visibility.Collapsed;
        EditorStateTitleText.Text = "从一页空白开始";
        EditorStateTitleText.Foreground =
            (System.Windows.Media.Brush)FindResource("PimTextBrush");
        EditorStateDetailText.Text = string.Empty;
        EditorStateCreateButton.Visibility = Visibility.Visible;
        EditorStateRetryButton.Visibility = Visibility.Collapsed;
        ApplyEditorInteractionState();
        _editorStateRetry = null;
    }

    private void ShowEditorError(
        string title,
        string detail,
        Func<Task> retry,
        string? failureDetail = null)
    {
        DocumentScroll.Visibility = Visibility.Collapsed;
        EditorActionDock.Visibility = Visibility.Collapsed;
        EditorActionDock.Margin = new Thickness(0);
        EditorStatePanel.Visibility = Visibility.Visible;
        EditorStateProgress.Visibility = Visibility.Collapsed;
        EditorStateTitleText.Text = title;
        EditorStateTitleText.Foreground =
            (System.Windows.Media.Brush)FindResource("PimDangerBrush");
        EditorStateDetailText.Text = string.IsNullOrWhiteSpace(failureDetail)
            ? detail
            : $"{detail}\n\n具体错误：{failureDetail}";
        EditorStateCreateButton.Visibility = Visibility.Collapsed;
        EditorStateRetryButton.Visibility = Visibility.Visible;
        ApplyEditorInteractionState();
        _editorStateRetry = retry;
    }

    private void ShowDocument()
    {
        DocumentScroll.Visibility = Visibility.Visible;
        EditorActionDock.Visibility = Visibility.Visible;
        EditorStatePanel.Visibility = Visibility.Collapsed;
        ApplyEditorInteractionState();
        UpdateTouchKeyboardDock();
        UpdateWindowChrome();
        _editorStateRetry = null;
    }

    private void ClearNotice()
    {
        _noticeRetry = null;
        EditorNoticePanel.Visibility = Visibility.Collapsed;
        RetryNoticeButton.Visibility = Visibility.Collapsed;
        EditorNoticeText.Text = string.Empty;
        NoticeDetailsText.Text = string.Empty;
        NoticeDetailsExpander.IsExpanded = false;
        NoticeDetailsExpander.Visibility = Visibility.Collapsed;
    }

    private void OnDismissNotice(object sender, RoutedEventArgs e)
        => ClearNotice();

    private async void OnRetryNotice(object sender, RoutedEventArgs e)
    {
        if (_noticeRetry is not { } retry)
        {
            return;
        }

        RetryNoticeButton.IsEnabled = false;
        try
        {
            await retry();
        }
        catch (Exception ex)
        {
            ShowFailure("重试未完成", ex, retry);
        }
        finally
        {
            RetryNoticeButton.IsEnabled = true;
        }
    }

    private async void OnRetryEditorState(object sender, RoutedEventArgs e)
    {
        if (_editorStateRetry is not { } retry)
        {
            return;
        }

        EditorStateRetryButton.IsEnabled = false;
        try
        {
            await retry();
        }
        catch (Exception ex)
        {
            ShowFailure("重试未完成", ex, retry);
        }
        finally
        {
            EditorStateRetryButton.IsEnabled = true;
        }
    }

    private void OnClearSearch(object sender, RoutedEventArgs e)
        => SearchBox.Text = string.Empty;

    private async void OnRetryNotes(object sender, RoutedEventArgs e)
    {
        _noteStatusCache.Clear();
        var refreshed = await RefreshNotesAsync(SearchBox.Text);
        if (!refreshed)
        {
            return;
        }

        ClearNotice();
        if (_current is not null)
        {
            return;
        }

        if (_notes.Count > 0)
        {
            NotesList.SelectedIndex = 0;
        }
        else if (string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            ShowEmptyEditor();
        }
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout();
        if (_touchKeyboardInputPane is not null)
        {
            Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                new Action(RefreshTouchKeyboardDock));
        }
    }

    private void OnWindowLocationChanged(object? sender, EventArgs e)
    {
        if (_touchKeyboardInputPane is not null)
        {
            RefreshTouchKeyboardDock();
        }
    }

    private void OnToggleLibrary(object sender, RoutedEventArgs e)
    {
        if (_finishing)
        {
            return;
        }

        _layout.ToggleLibrary();
        ApplyResponsiveLayout();
    }

    private async void OnToggleCloudPanel(object sender, RoutedEventArgs e)
    {
        if (_current is null || _finishing)
        {
            return;
        }

        _layout.ToggleCloud(noteAvailable: true);
        ApplyResponsiveLayout();
        await RefreshAutomaticUploadAuthorizationUiAsync();
    }

    private async void OnToggleAutomaticUploadAuthorization(object sender, RoutedEventArgs e)
    {
        var account = _cloud.CurrentAccountScope;
        if (account is null)
        {
            CloudStatusText.Text = "请先登录并确认服务器，再设置完整材料自动上传。";
            return;
        }

        try
        {
            var authorization = await _cloud.GetAutomaticUploadAuthorizationAsync();
            var enabledForCurrent = authorization is { Enabled: true }
                && string.Equals(authorization.ServerUrl, account.ServerUrl, StringComparison.Ordinal)
                && string.Equals(authorization.AccountId, account.AccountId, StringComparison.Ordinal);
            var enable = !enabledForCurrent;
            var message = enable
                ? "开启后，当前账号和服务器将获得持续授权。停止录音时，完整固定材料会自动加入后台上传，包括笔记正文、照片、手写材料及录音原件。离线任务会等待联网并自动重试。不会自动启动付费转写或 AI 分析。撤销授权只阻止之后创建的任务，已入队任务仍会继续。\n\n是否开启？"
                : "撤销后，之后停止的录音不会自动加入上传队列。已经入队的任务仍会继续上传到原账号和服务器。\n\n是否撤销？";
            if (!_confirm(message, "完整材料自动上传授权", MessageBoxImage.Warning))
            {
                return;
            }

            await _cloud.SetAutomaticRecordingUploadAuthorizationAsync(enable);
            await RefreshAutomaticUploadAuthorizationUiAsync();
            CloudStatusText.Text = enable
                ? "持续授权已保存到当前账号和服务器。之后录音固定版本会加入后台上传队列。"
                : "已撤销当前账号和服务器的持续授权；已入队任务会继续。";
        }
        catch (Exception ex)
        {
            CloudStatusText.Text = $"未能保存自动上传授权：{CloudNoteErrorMessage.Describe(ex)}";
        }
    }

    private async Task RefreshAutomaticUploadAuthorizationUiAsync()
    {
        var account = _cloud.CurrentAccountScope;
        if (account is null)
        {
            AutomaticUploadAuthorizationButton.IsEnabled = false;
            AutomaticUploadAuthorizationText.Text = "默认只保存在本机。登录后可为当前账号和服务器开启完整固定材料自动上传。";
            return;
        }

        try
        {
            var authorization = await _cloud.GetAutomaticUploadAuthorizationAsync();
            var enabledForCurrent = authorization is { Enabled: true }
                && string.Equals(authorization.ServerUrl, account.ServerUrl, StringComparison.Ordinal)
                && string.Equals(authorization.AccountId, account.AccountId, StringComparison.Ordinal);
            AutomaticUploadAuthorizationButton.IsEnabled = true;
            AutomaticUploadAuthorizationButton.Content = enabledForCurrent
                ? "撤销完整材料自动上传"
                : authorization is { Enabled: true }
                    ? "切换授权到当前账号和服务器"
                    : "开启完整材料自动上传";
            AutomaticUploadAuthorizationText.Text = enabledForCurrent
                ? "当前账号和服务器已授权。停止录音会自动上传完整固定材料。撤销授权只影响之后创建的任务，已入队任务仍会继续。"
                : authorization is { Enabled: true }
                    ? "自动上传授权绑定在其他账号和服务器，当前目标不会使用该授权。"
                    : "默认只保存在本机。开启后，停止录音会把笔记正文、照片、手写材料及录音原件作为完整固定版本上传到当前账号和服务器。";
        }
        catch (Exception ex)
        {
            AutomaticUploadAuthorizationButton.IsEnabled = false;
            AutomaticUploadAuthorizationText.Text =
                $"无法读取本机自动上传授权状态，录音不会加入自动上传队列。{CloudNoteErrorMessage.Describe(ex)}";
        }
    }

    private void CollapseOverlayLibrary()
    {
        if (!_layout.Current.LibraryOverlay)
        {
            return;
        }

        _layout.SetLibraryExpanded(false);
        ApplyResponsiveLayout();
    }

    private void ApplyResponsiveLayout()
    {
        var width = RootLayoutGrid.ActualWidth > 0
            ? RootLayoutGrid.ActualWidth
            : Math.Max(0, Width - 36);
        _layout.Resize(width);
        var layout = _layout.Current;
        var libraryDocked = layout.LibraryVisible && !layout.LibraryOverlay;
        LibraryColumn.Width = new GridLength(
            libraryDocked ? NativeNoteLayoutState.LibraryWidth : 0);
        LibraryGapColumn.Width = new GridLength(
            libraryDocked ? NativeNoteLayoutState.LibraryGap : 0);
        MainColumn.Width = new GridLength(1, GridUnitType.Star);

        NoteLibraryPanel.Visibility = layout.LibraryVisible
            ? Visibility.Visible
            : Visibility.Collapsed;
        Grid.SetColumn(NoteLibraryPanel, 0);
        Grid.SetColumnSpan(NoteLibraryPanel, layout.LibraryOverlay ? 3 : 1);
        Panel.SetZIndex(NoteLibraryPanel, layout.LibraryOverlay ? 30 : 0);

        CloudColumn.Width = new GridLength(
            layout.CloudVisible && !layout.CloudOverlay
                ? NativeNoteLayoutState.CloudWidth + NativeNoteLayoutState.CloudGap
                : 0);
        CloudPanel.Visibility = layout.CloudVisible
            ? Visibility.Visible
            : Visibility.Collapsed;
        Grid.SetColumn(CloudPanel, layout.CloudOverlay ? 0 : 1);
        Grid.SetColumnSpan(CloudPanel, layout.CloudOverlay ? 2 : 1);
        CloudPanel.HorizontalAlignment = layout.CloudOverlay
            ? HorizontalAlignment.Right
            : HorizontalAlignment.Stretch;
        CloudPanel.Margin = layout.CloudOverlay
            ? new Thickness(0)
            : new Thickness(NativeNoteLayoutState.CloudGap, 0, 0, 0);
        Panel.SetZIndex(CloudPanel, layout.CloudOverlay ? 30 : 0);

        LibraryToggleButton.Content = layout.LibraryVisible ? "隐藏列表" : "笔记列表";
        CloudPanelToggleButton.Content = layout.CloudVisible ? "隐藏同步与处理" : "同步与处理";

        ApplyRecordingControlPlacement();
        Dispatcher.BeginInvoke(
            DispatcherPriority.Render,
            new Action(ApplyRecordingControlPlacement));
    }

    private void OnEditorColumnSizeChanged(object sender, SizeChangedEventArgs e)
        => ApplyRecordingControlPlacement();

    private void ApplyRecordingControlPlacement()
    {
        var width = EditorColumnGrid.ActualWidth > 0
            ? EditorColumnGrid.ActualWidth
            : RootLayoutGrid.ActualWidth > 0
                ? RootLayoutGrid.ActualWidth
                : Math.Max(0, Width - 36);
        var narrowEditor = width < RecordingControlWideEditorWidth;
        var horizontalAlignment = narrowEditor
            ? HorizontalAlignment.Left
            : HorizontalAlignment.Right;
        var verticalAlignment = narrowEditor
            ? VerticalAlignment.Bottom
            : VerticalAlignment.Top;
        var margin = narrowEditor
            ? new Thickness(18, 0, 0, 18)
            : new Thickness(0, 14, 18, 0);
        RecordingControlExpanded.HorizontalAlignment = horizontalAlignment;
        RecordingControlExpanded.VerticalAlignment = verticalAlignment;
        RecordingControlExpanded.Margin = margin;
        RecordingControlExpandButton.HorizontalAlignment = horizontalAlignment;
        RecordingControlExpandButton.VerticalAlignment = verticalAlignment;
        RecordingControlExpandButton.Margin = margin;
    }

    private void ShowEmptyEditor()
    {
        _cloudUi.BeginNoteSelection();
        _cloudUi.BeginArtifactSelection();
        Interlocked.Increment(ref _taskSourceSelectionGeneration);
        _loadedTaskSourceFence = null;
        ClearAppliedSearchTarget();
        SearchTargetNotice.Visibility = Visibility.Collapsed;
        _loading = true;
        _current = null;
        _flow = null;
        _flowTexts.Clear();
        _flowEditors.Clear();
        NoteContentTabs.SelectedIndex = 0;
        RefreshNoteContentPages();
        TitleBox.Text = string.Empty;
        DocumentFlowPanel.Children.Clear();
        TitleBox.IsEnabled = false;
        TitleBox.IsReadOnly = false;
        AddPhotoButton.IsEnabled = false;
        AddHandwritingButton.IsEnabled = false;
        AddRecordingButton.IsEnabled = false;
        RecordButton.IsEnabled = _recording.IsRecording;
        FinishButton.IsEnabled = false;
        CloudPanelToggleButton.IsEnabled = false;
        DeleteHandwritingButton.IsEnabled = false;
        _layout.CollapseCloud();
        ApplyResponsiveLayout();
        CloudPanelToggleButton.Content = "同步与处理";
        _loading = false;
        MaterialsText.Text = "选择或新建笔记以开始";
        _materialBinding.Bind([]);
        _cloudVersions = [];
        ConflictChoicePanel.Visibility = Visibility.Collapsed;
        ConflictSummaryText.Text = string.Empty;
        CloudDiagnosticsText.Text = string.Empty;
        UpdateRoleRestrictedVisibility();
        _selectedArtifact = null;
        _selectedDerivedVersion = null;
        _selectedDerivedVersionSummary = null;
        ResetProcessingStatus("未选择笔记");
        _cloudUi.ClearDraft();
        _loadingCloudResult = true;
        CloudResultBox.Text = string.Empty;
        _loadingCloudResult = false;
        CloudResultStateText.Text = "未选择笔记";
        SaveStateText.Text = "";
        ClearNotice();
        ShowEditorEmpty();
        ApplyEditorInteractionState();
        UpdateWindowChrome();
    }

    private void UpdateWindowChrome()
    {
        var state = _recording.CurrentState;
        var recordingCurrentNote = state.IsRecording
            && (_current is null || state.NoteId == _current.NoteId);
        _windowState.SetRecording(recordingCurrentNote, state.SegmentNumber);
        if (_current is null)
        {
            _windowState.ShowLibrary(_notes.Count > 0);
            return;
        }

        _windowState.OpenNote(_current.NoteId, TitleBox.Text);
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        if (_closing)
        {
            e.Cancel = true;
            return;
        }

        if (_finishing)
        {
            e.Cancel = true;
            ShowNotice("正在保存本机内容，请稍候再关闭窗口。");
            return;
        }

        if (_materialImportInFlight)
        {
            e.Cancel = true;
            ShowNotice("正在导入材料；请等待导入完成后再关闭窗口。");
            return;
        }

        _saveTimer.Stop();
        if (HasOpenInlineHandwritingEditor())
        {
            e.Cancel = true;
            ShowNotice("正文内还有未保存的手写；请先保存或取消，再关闭窗口。");
            return;
        }

        if (_recording.IsRecording)
        {
            var keepRecording = _confirm(
                "录音仍在进行。关闭窗口会保留录音，可从托盘「停止并保存本次录音」结束。\n\n是否继续关闭窗口？",
                "本次录音仍在进行",
                MessageBoxImage.Warning);
            if (!keepRecording)
            {
                e.Cancel = true;
                return;
            }
        }

        if (_cloudUi.IsDraftDirty
            && MessageBox.Show(
                this,
                "云端结果编辑框中有尚未保存的人工修订。仍要关闭并放弃这份草稿吗？",
                "未保存的云端修订",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        _cloudUi.ClearDraft();

        // An in-flight save can still change the saved copy even if the editor matches it now.
        if (_current is not null
            && (_savingEditorContents
                || !string.Equals(_current.Title, TitleBox.Text, StringComparison.Ordinal)
                || !string.Equals(_current.Markdown, GetDocumentMarkdown(), StringComparison.Ordinal)))
        {
            e.Cancel = true;
            _closing = true;
            ApplyEditorInteractionState();
            SaveStateText.Text = "正在保存后关闭…";
            if (await SavePendingAsync())
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    _allowClose = true;
                    Close();
                });
                return;
            }

            _closing = false;
            RestoreSelectedNote(_current?.NoteId);
            ShowDocument();
            SaveStateText.Text = "保存失败，窗口保持打开以保护当前正文";
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        Keyboard.RemoveGotKeyboardFocusHandler(this, OnKeyboardFocusChanged);
        if (_touchKeyboardInputPane is { } inputPane)
        {
            try
            {
                inputPane.Showing -= OnTouchKeyboardShowing;
                inputPane.Hiding -= OnTouchKeyboardHiding;
            }
            catch (COMException)
            {
                Services.Logger.Warn("Could not detach touch keyboard events from the closed notes window.");
            }

            _touchKeyboardInputPane = null;
        }

        CloseUploadHistory();
        Interlocked.Increment(ref _processingStatusGeneration);
        Interlocked.Increment(ref _notesLoadGeneration);
        _saveTimer.Stop();
        _recordingControlCollapseTimer.Stop();
        _notesRefreshCancellation?.Cancel();
        CancelOrganizationRequest();
        _noteStatusCache.Clear();
        CancelNoteStatusLoading();
        CancelAllUploads();
        _cloud.UploadStateChanged -= OnCloudUploadStateChanged;
        if (_auth is not null)
        {
            _auth.SessionChanged -= OnAuthSessionChanged;
        }
        NetworkChange.NetworkAvailabilityChanged -= OnOrganizationNetworkAvailabilityChanged;
        _api.ExternalScopeChanged -= OnExternalScopeChanged;
        _recording.StateChanged -= OnRecordingStateChanged;
        _transcriptPlaybackTimer.Tick -= OnTranscriptPlaybackTimerTick;
        _recordingControlCollapseTimer.Tick -= OnRecordingControlCollapseTimerTick;
        EditorColumnGrid.SizeChanged -= OnEditorColumnSizeChanged;
        CancelTranscriptRetries();
        StopTranscriptPlayback(deleteWave: true);
    }

    private async void OnMaterialDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_current is null || MaterialsList.SelectedItem is not LocalNoteMaterial material)
        {
            return;
        }

        try
        {
            var noteId = _current.NoteId;
            await TryRunNoteOperationAsync(
                async () =>
                {
                    var resolved = await _store.ResolveMaterialFileAsync(
                        noteId,
                        material.MaterialId);
                    System.Diagnostics.Process.Start(
                        new System.Diagnostics.ProcessStartInfo(resolved.AbsolutePath)
                        {
                            UseShellExecute = true,
                        });
                },
                "正在结束并保存当前笔记，材料未打开。");
        }
        catch (Exception ex)
        {
            ShowFailure("无法打开材料", ex);
        }
    }

    private async void OnUploadCloudVersion(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            MessageBox.Show(this, "请先选择或新建笔记。", "PIM 笔记", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(
                this,
                "将当前笔记内容和原始材料上传到已登录服务器？\n\n"
                + "包含当前正文、照片、手写预览与可编辑笔迹、录音原件；不会启动付费模型。",
                "确认云端材料存储",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await TryRunNoteOperationAsync(
                () => RunWithPayloadReceiptFreezeAsync(async () =>
                {
                    await UploadCurrentVersionCoreAsync();
                }),
                "正在结束并保存当前笔记，云端上传未开始。");
        }
        catch (Exception ex)
        {
            CloudStatusText.Text = "云端上传未完成；本机内容未修改。";
            ShowFailure("上传当前内容失败", ex);
        }
    }

    private async Task<CloudNoteMaterialSyncResult> UploadCurrentVersionCoreAsync()
    {
        if (!await SavePendingCoreAsync() || _current is null)
        {
            throw new InvalidOperationException("当前笔记没有可上传的内容。");
        }

        CloudStatusText.Text = "正在校验并上传当前内容…";
        var result = await _cloud.UploadVersionAsync(
            _current.NoteId,
            _current.CurrentVersionId,
            userConfirmedStorage: true);
        CloudStatusText.Text = (result.Upload.HasConflict
            ? $"已上传，但服务器内容已被另一端更新。双方内容均保留，请选择要采用的一侧。"
            : $"内容已上传并同步。")
            + (result.Cleanup is { Attempted: true } cleanup
                ? " " + DescribeCleanup(cleanup)
                : string.Empty);
        if (result.Cleanup is { } completedCleanup)
        {
            await ReloadCurrentAfterPayloadChangeAsync(completedCleanup);
        }
        await RefreshCloudVersionsAsync(showErrors: false);
        await RefreshProcessingStatusAsync(showErrors: false);
        await RefreshCloudResultsAsync(showErrors: false);
        return result;
    }

    private async void OnRefreshCloud(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            return;
        }

        try
        {
            await TryRunNoteOperationAsync(
                async () =>
                {
                    await RefreshCloudVersionsAsync(showErrors: true);
                    await RefreshProcessingStatusAsync(showErrors: false);
                },
                "正在结束并保存当前笔记，同步状态未刷新。");
        }
        catch (Exception ex)
        {
            ShowFailure("读取同步状态失败", ex);
        }
    }

    private async void OnRefreshProcessingStatus(object sender, RoutedEventArgs e)
    {
        try
        {
            await TryRunNoteOperationAsync(
                () => RefreshProcessingStatusAsync(showErrors: true),
                "正在结束并保存当前笔记，处理状态未刷新。");
        }
        catch (Exception ex)
        {
            ShowFailure("读取笔记处理状态失败", ex);
        }
    }

    private async void OnOpenCloudSources(object sender, RoutedEventArgs e)
    {
        if (!IsAdministrator)
        {
            return;
        }

        var dialog = new CloudNoteSourcesWindow(_operations) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedNoteId is not { } noteId)
        {
            return;
        }

        try
        {
            await TryRunNoteOperationAsync(
                async () =>
                {
                    _loading = true;
                    SearchBox.Text = string.Empty;
                    _loading = false;
                    await RefreshNotesAsync();
                    NotesList.SelectedItem = FindNoteRow(noteId);
                },
                "正在结束并保存当前笔记，云端来源切换未生效。");
        }
        catch (Exception ex)
        {
            ShowFailure("打开云端来源失败", ex);
        }
    }

    private async Task<bool> RefreshCloudVersionsAsync(
        bool showErrors,
        long? expectedSelectionGeneration = null,
        bool reconcileCleanup = true)
    {
        if (_current is null)
        {
            _cloudVersions = [];
            ConflictChoicePanel.Visibility = Visibility.Collapsed;
            CloudDiagnosticsText.Text = string.Empty;
            UpdateRoleRestrictedVisibility();
            return true;
        }

        var noteId = _current.NoteId;
        var accountScope = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        try
        {
            var versions = await _cloud.GetVersionsAsync(noteId);
            if (!IsCurrentCloudRequest(
                    expectedSelectionGeneration,
                    noteId,
                    accountScope,
                    accountGeneration))
            {
                return false;
            }

            _cloudVersions = versions;
            var current = versions.FirstOrDefault(version => version.IsCurrent);
            var conflict = versions.FirstOrDefault(version =>
                version.HasConflict
                || string.Equals(version.Phase, "Conflict", StringComparison.OrdinalIgnoreCase));
            ConflictChoicePanel.Visibility = conflict is null
                ? Visibility.Collapsed
                : Visibility.Visible;
            ConflictSummaryText.Text = conflict is null
                ? string.Empty
                : "发现服务器内容和此设备的改动。请选择要保留的内容，另一侧仍会保存在云端。";
            CloudDiagnosticsText.Text = BuildCloudDiagnostics(current, conflict);
            UpdateRoleRestrictedVisibility();
            CloudStatusText.Text = !_cloud.IsAvailable
                ? "当前未登录；本机笔记仍可离线编辑和录音。"
                : conflict is not null
                    ? "有一处改动需要确认。选择一侧后，另一侧仍会保留。"
                    : current is null
                        ? "尚未上传内容。上传后可以查看处理状态。"
                        : "内容已同步。上传不会自动启动模型。";
            if (!reconcileCleanup)
            {
                return true;
            }

            try
            {
                LocalNotePayloadCleanupResult? cleanup = null;
                await RunWithPayloadReceiptFreezeAsync(async () =>
                {
                    if (!await SavePendingCoreAsync())
                    {
                        return;
                    }

                    cleanup = await _cloud.ReconcileResolvedCleanupAsync(noteId);
                });
                if (!IsCurrentCloudRequest(
                        expectedSelectionGeneration,
                        noteId,
                        accountScope,
                        accountGeneration))
                {
                    return false;
                }

                if (cleanup is not null
                    && cleanup.Outcome is LocalNotePayloadCleanupOutcome.Cleaned
                        or LocalNotePayloadCleanupOutcome.PartlyCleaned)
                {
                    await ReloadCurrentAfterPayloadChangeAsync(cleanup);
                    CloudStatusText.Text += " " + DescribeCleanup(cleanup);
                }
            }
            catch (Exception ex)
            {
                if (!IsCurrentCloudRequest(
                        expectedSelectionGeneration,
                        noteId,
                        accountScope,
                        accountGeneration))
                {
                    return false;
                }

                CloudStatusText.Text += " 本机清理核对未完成；本机原件仍保留，可刷新后重试。";
                if (showErrors)
                {
                    ShowFailure(
                        "核对本机清理失败；本机原件仍保留",
                        ex,
                        () => RefreshCloudVersionsAsync(showErrors: true, expectedSelectionGeneration));
                }
                else
                {
                    Services.Logger.Error("刷新同步状态时核对本机清理失败", ex);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            if (!IsCurrentCloudRequest(
                    expectedSelectionGeneration,
                    noteId,
                    accountScope,
                    accountGeneration))
            {
                return false;
            }

            _cloudVersions = [];
            ConflictChoicePanel.Visibility = Visibility.Collapsed;
            CloudDiagnosticsText.Text = string.Empty;
            UpdateRoleRestrictedVisibility();
            CloudStatusText.Text = "同步状态暂不可用；本机内容不受影响。";
            if (showErrors)
            {
                ShowFailure("读取同步状态失败", ex);
            }

            return false;
        }
    }

    private async Task RefreshProcessingStatusAsync(
        bool showErrors,
        long? expectedSelectionGeneration = null)
    {
        var target = ResolveProcessingStatusTarget();
        if (target is null)
        {
            ShowProcessingStatusUnavailable(
                _current is null
                    ? "未选择笔记"
                    : "当前笔记尚无已上传内容；上传后可读取服务端处理状态。");
            return;
        }

        var accountScope = _cloud.CurrentAccountScope;
        if (accountScope is null)
        {
            ShowProcessingStatusUnavailable("请先登录云端账号，再读取服务端处理状态。");
            return;
        }

        var noteId = _current?.NoteId;
        var accountGeneration = _cloud.AccountGeneration;
        var generation = Interlocked.Increment(ref _processingStatusGeneration);
        var request = new NoteProcessingStatusRequest(
            generation,
            target.NoteId,
            target.VersionId,
            accountScope,
            accountGeneration);
        _processingStatusTarget = target;
        ProcessingTargetText.Text = $"目标：{target.Label}";
        ProcessingOverallText.Text = "正在读取服务端处理状态…";
        ProcessingAsrText.Text = string.Empty;
        ProcessingDerivedText.Text = string.Empty;
        ProcessingArtifactsText.Text = string.Empty;
        ProcessingHintText.Text = string.Empty;
        ProcessingIssuesText.Text = string.Empty;
        ProcessingIssuesText.Visibility = Visibility.Collapsed;
        ProcessingUpdatedText.Text = string.Empty;
        RefreshProcessingStatusButton.IsEnabled = false;
        try
        {
            var status = await _cloud.GetProcessingStatusAsync(target.NoteId, target.VersionId);
            if (!IsCurrentProcessingStatusRequest(
                    request,
                    target,
                    noteId,
                    expectedSelectionGeneration)
                || _closed)
            {
                return;
            }

            var view = NoteProcessingStatusView.From(status);
            ProcessingOverallText.Text = view.OverallText;
            ProcessingAsrText.Text = view.AsrText;
            ProcessingDerivedText.Text = view.DerivedText;
            ProcessingArtifactsText.Text = view.ArtifactsText;
            ProcessingHintText.Text = view.HintText;
            ProcessingIssuesText.Text = view.IssuesText;
            ProcessingIssuesText.Visibility = string.IsNullOrWhiteSpace(view.IssuesText)
                ? Visibility.Collapsed
                : Visibility.Visible;
            ProcessingUpdatedText.Text =
                $"服务端更新于 {view.UpdatedAt.ToLocalTime():MM-dd HH:mm:ss}";
        }
        catch (Exception ex)
        {
            if (_closed)
            {
                return;
            }

            if (!IsCurrentProcessingStatusRequest(
                    request,
                    target,
                    noteId,
                    expectedSelectionGeneration))
            {
                if (request.Generation == Interlocked.Read(ref _processingStatusGeneration))
                {
                    ShowProcessingStatusUnavailable(
                        _cloud.CurrentAccountScope is null
                            ? "登录状态已切换；请重新登录后刷新服务端处理状态。"
                            : "账号、笔记或内容已切换；请重新选择笔记后再刷新。");
                }
                return;
            }

            ProcessingOverallText.Text = "服务端处理状态暂不可用；本机笔记与导出不受影响。";
            ProcessingAsrText.Text = string.Empty;
            ProcessingDerivedText.Text = string.Empty;
            ProcessingArtifactsText.Text = string.Empty;
            ProcessingHintText.Text = string.Empty;
            ProcessingIssuesText.Text = string.Empty;
            ProcessingIssuesText.Visibility = Visibility.Collapsed;
            ProcessingUpdatedText.Text = string.Empty;
            if (showErrors)
            {
                ShowFailure("读取笔记处理状态失败", ex);
            }
        }
        finally
        {
            if (!_closed
                && IsCurrentProcessingStatusRequest(
                    request,
                    target,
                    noteId,
                    expectedSelectionGeneration))
            {
                RefreshProcessingStatusButton.IsEnabled = true;
            }
        }
    }

    private NoteProcessingStatusTarget? ResolveProcessingStatusTarget()
    {
        if (_current is null)
        {
            return null;
        }

        if (_current.ServerSource is { } source)
        {
            return NoteProcessingStatusTarget.FromServerSource(source);
        }

        var current = _cloudVersions.FirstOrDefault(version => version.IsCurrent);
        if (current is null
            || !Guid.TryParse(current.NoteId, out var noteId)
            || !Guid.TryParse(current.VersionId, out var versionId))
        {
            return null;
        }

        return NoteProcessingStatusTarget.ForUploadedVersion(
            _current.NoteId,
            noteId,
            versionId);
    }

    private bool IsCurrentProcessingStatusRequest(
        NoteProcessingStatusRequest request,
        NoteProcessingStatusTarget target,
        Guid? currentNoteId,
        long? expectedSelectionGeneration)
        => (expectedSelectionGeneration is null
            || expectedSelectionGeneration.Value == _cloudUi.NoteGeneration)
           && _current?.NoteId == currentNoteId
           && Equals(_processingStatusTarget, target)
           && request.IsCurrent(
               Interlocked.Read(ref _processingStatusGeneration),
               target.NoteId,
               target.VersionId,
               _cloud.CurrentAccountScope,
               _cloud.AccountGeneration);

    private void ResetProcessingStatus(string overallText)
    {
        Interlocked.Increment(ref _processingStatusGeneration);
        _processingStatusTarget = null;
        ProcessingTargetText.Text = string.Empty;
        ProcessingOverallText.Text = overallText;
        ProcessingAsrText.Text = string.Empty;
        ProcessingDerivedText.Text = string.Empty;
        ProcessingArtifactsText.Text = string.Empty;
        ProcessingHintText.Text = string.Empty;
        ProcessingIssuesText.Text = string.Empty;
        ProcessingIssuesText.Visibility = Visibility.Collapsed;
        ProcessingUpdatedText.Text = string.Empty;
        RefreshProcessingStatusButton.IsEnabled = false;
    }

    private void ShowProcessingStatusUnavailable(string message)
        => ResetProcessingStatus(message);

    private void OnUseServerContent(object sender, RoutedEventArgs e)
        => _conflictChoiceTask = UseServerContentAsync();

    private async Task UseServerContentAsync()
    {
        if (_current is null)
        {
            CloudStatusText.Text = "服务器当前内容暂不可用，请刷新同步状态后重试。";
            return;
        }

        if (!_confirm(
                "采用服务器当前内容会在此设备生成一份本机副本。此设备当前的改动仍会保留在云端。",
                "采用服务器当前内容",
                MessageBoxImage.Question))
        {
            return;
        }

        try
        {
            await TryRunNoteOperationAsync(
                async () =>
                {
                    if (!await SavePendingCoreAsync() || _current is null)
                    {
                        return;
                    }

                    if (!await RefreshCloudVersionsAsync(showErrors: true) || _current is null)
                    {
                        return;
                    }

                    var hasConflict = _cloudVersions.Any(version =>
                        version.HasConflict
                        || string.Equals(version.Phase, "Conflict", StringComparison.OrdinalIgnoreCase));
                    var current = _cloudVersions.FirstOrDefault(version => version.IsCurrent);
                    if (!hasConflict
                        || current is null
                        || !Guid.TryParse(current.VersionId, out var versionId))
                    {
                        CloudStatusText.Text = "冲突状态已变化；请刷新同步状态后重试。";
                        return;
                    }

                    var restored = await _cloud.RestoreVersionAsync(
                        versionId,
                        userConfirmedLocalCopy: true,
                        expectedAccountScope: _cloud.CurrentAccountScope,
                        expectedAccountGeneration: _cloud.AccountGeneration);
                    var choice = ++_noteChoiceGeneration;
                    if (!await OpenNoteFromEntryCoreAsync(
                            restored.Import.NoteId,
                            choice,
                            () => OpenNoteAsync(restored.Import.NoteId, reloadCurrent: true)))
                    {
                        CloudStatusText.Text =
                            "服务器内容已恢复为本机副本，但窗口尚未加载；请重新打开这篇笔记。";
                        return;
                    }

                    CloudStatusText.Text = "已采用服务器当前内容。此设备的改动仍保留在云端。";
                },
                "正在结束并保存当前笔记，服务器内容未采用。");
        }
        catch (Exception ex)
        {
            ShowFailure("采用服务器当前内容失败；此设备内容未修改", ex);
        }
    }

    private void OnKeepDeviceChanges(object sender, RoutedEventArgs e)
        => _conflictChoiceTask = KeepDeviceChangesAsync();

    private async Task KeepDeviceChangesAsync()
    {
        if (_current is null)
        {
            CloudStatusText.Text = "此设备的改动暂不可用，请刷新同步状态后重试。";
            return;
        }

        if (!_confirm(
                "保留此设备的改动会将它作为服务器当前内容。服务器原来的内容仍会保留。",
                "保留此设备的改动",
                MessageBoxImage.Question))
        {
            return;
        }

        try
        {
            await TryRunNoteOperationAsync(
                () => RunWithPayloadReceiptFreezeAsync(async () =>
                {
                    if (!await SavePendingCoreAsync() || _current is null)
                    {
                        return;
                    }

                    if (!await RefreshCloudVersionsAsync(showErrors: true) || _current is null)
                    {
                        return;
                    }

                    var conflict = _cloudVersions.FirstOrDefault(version =>
                        version.HasConflict
                        || string.Equals(version.Phase, "Conflict", StringComparison.OrdinalIgnoreCase));
                    if (conflict is null
                        || !Guid.TryParse(conflict.VersionId, out var conflictVersionId))
                    {
                        CloudStatusText.Text = "冲突状态已变化；请刷新同步状态后重试。";
                        return;
                    }

                    var resolvedVersionId = conflictVersionId;
                    var current = _cloudVersions.FirstOrDefault(version => version.IsCurrent);
                    if (current is null
                        || !Guid.TryParse(current.VersionId, out var currentVersionId)
                        || currentVersionId == Guid.Empty)
                    {
                        throw new InvalidDataException(
                            "服务器当前版本暂不可用；请刷新同步状态后重试。");
                    }

                    var expectedCurrent = currentVersionId;
                    var cleanupWarning = false;
                    if (_current.CurrentVersionId != conflictVersionId)
                    {
                        CloudStatusText.Text = "正在上传此设备的最新内容…";
                        var uploaded = await _cloud.UploadVersionAsync(
                            _current.NoteId,
                            _current.CurrentVersionId,
                            userConfirmedStorage: true);
                        if (!Guid.TryParse(uploaded.Upload.VersionId, out resolvedVersionId))
                        {
                            throw new InvalidDataException("服务器返回的设备内容身份无效。");
                        }

                        if (uploaded.Upload.HasConflict)
                        {
                            if (!Guid.TryParse(
                                    uploaded.Upload.CurrentVersionId,
                                    out var uploadedCurrentVersionId)
                                || uploadedCurrentVersionId == Guid.Empty)
                            {
                                throw new InvalidDataException(
                                    "服务器冲突回执缺少当前版本；请刷新同步状态后重试。");
                            }

                            var promoted = await _cloud.PromoteVersionAsync(
                                _current.NoteId,
                                resolvedVersionId,
                                uploadedCurrentVersionId);
                            EnsureResolvedVersionIsCurrent(promoted, resolvedVersionId);
                        }
                        else
                        {
                            EnsureResolvedVersionIsCurrent(uploaded.Upload, resolvedVersionId);
                        }
                    }
                    else
                    {
                        var promoted = await _cloud.PromoteVersionAsync(
                            _current.NoteId,
                            resolvedVersionId,
                            expectedCurrent);
                        EnsureResolvedVersionIsCurrent(promoted, resolvedVersionId);
                    }

                    try
                    {
                        var cleanup = await _cloud.ReconfirmResolvedVersionAsync(
                            _current.NoteId,
                            resolvedVersionId,
                            allowWhenAutomaticCleanupDisabled: true);
                        cleanupWarning = cleanup.Outcome is LocalNotePayloadCleanupOutcome.Retained
                            or LocalNotePayloadCleanupOutcome.PartlyCleaned;
                        await ReloadCurrentAfterPayloadChangeAsync(cleanup);
                    }
                    catch (Exception ex)
                    {
                        cleanupWarning = true;
                        Services.Logger.Error("保留设备改动后的本机清理核对失败", ex);
                        CloudStatusText.Text = "已保留此设备的改动。本机原件仍保留，清理核对失败，请稍后重试。";
                    }

                    var cloudRefreshSucceeded = await RefreshCloudVersionsAsync(
                        showErrors: false,
                        reconcileCleanup: false);
                    await RefreshProcessingStatusAsync(showErrors: false);
                    if (!cloudRefreshSucceeded)
                    {
                        CloudStatusText.Text =
                            "设备改动已提交；当前同步状态暂不可用，请刷新后核对。";
                        return;
                    }

                    var refreshedCurrent = _cloudVersions.FirstOrDefault(version => version.IsCurrent);
                    if (refreshedCurrent is null
                        || !IsResolvedVersionCurrent(refreshedCurrent, resolvedVersionId))
                    {
                        CloudStatusText.Text = cleanupWarning
                            ? "设备改动已提交；服务器当前内容已变化，本机清理核对也未完成，请刷新后重新核对。"
                            : "设备改动已提交；服务器当前内容已变化，请刷新后重新核对。";
                        return;
                    }

                    CloudStatusText.Text = cleanupWarning
                        ? "已保留此设备的改动。本机原件仍保留或未全部清理，请稍后重试清理。"
                        : "已保留此设备的改动，内容已同步。";
                }),
                "正在结束并保存当前笔记，此设备的改动未切换为服务器当前内容。");
        }
        catch (Exception ex)
        {
            ShowFailure("保留此设备的改动失败；服务器内容未切换", ex);
        }
    }

    private static void EnsureResolvedVersionIsCurrent(
        NoteMaterialUploadDto upload,
        Guid expectedVersionId)
    {
        if (!IsResolvedVersionCurrent(upload, expectedVersionId))
        {
            throw new InvalidDataException(
                "服务器尚未确认此设备的内容为当前版本；请刷新同步状态后重试。");
        }
    }

    private static bool IsResolvedVersionCurrent(
        NoteMaterialUploadDto upload,
        Guid expectedVersionId)
        => Guid.TryParse(upload.VersionId, out var versionId)
            && versionId == expectedVersionId
            && Guid.TryParse(upload.CurrentVersionId, out var currentVersionId)
            && currentVersionId == expectedVersionId
            && upload.IsCurrent
            && !upload.HasConflict;

    private static string BuildCloudDiagnostics(
        NoteMaterialUploadDto? current,
        NoteMaterialUploadDto? conflict)
    {
        var lines = new List<string>();
        if (current is not null)
        {
            lines.Add($"服务器当前内容：{current.VersionId} · {current.Phase}");
        }

        if (conflict is not null)
        {
            lines.Add($"此设备改动：{conflict.VersionId} · {conflict.Phase}");
            lines.Add($"冲突回执中的当前内容：{conflict.CurrentVersionId ?? "未返回"}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private async void OnReconcileCleanup(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            return;
        }

        try
        {
            await TryRunNoteOperationAsync(
                () => RunWithPayloadReceiptFreezeAsync(async () =>
                {
                    await ReconcileCleanupCoreAsync();
                }),
                "正在结束并保存当前笔记，本机清理核对未开始。");
        }
        catch (Exception ex)
        {
            ShowFailure("核对本机清理失败；本机原件未被静默删除", ex);
        }
    }

    private async Task<LocalNotePayloadCleanupResult?> ReconcileCleanupCoreAsync()
    {
        if (_current is null)
        {
            return null;
        }

        if (!await SavePendingCoreAsync())
        {
            throw new InvalidOperationException(
                "当前笔记未能保存；本机清理核对未开始，本机原件保留。");
        }

        var cleanup = await _cloud.ReconcileResolvedCleanupAsync(
            _current.NoteId,
            allowWhenAutomaticCleanupDisabled: true);
        CloudStatusText.Text = cleanup is null
            ? "没有待核对的本机清理项。"
            : "清理核对：" + DescribeCleanup(cleanup);
        if (cleanup is not null)
        {
            await ReloadCurrentAfterPayloadChangeAsync(cleanup);
        }

        return cleanup;
    }

    private async Task ReloadCurrentAfterPayloadChangeAsync(
        LocalNotePayloadCleanupResult cleanup)
    {
        if (_current is null
            || cleanup.Outcome is not (
                LocalNotePayloadCleanupOutcome.Cleaned
                or LocalNotePayloadCleanupOutcome.PartlyCleaned))
        {
            return;
        }

        var noteId = _current.NoteId;
        _saveTimer.Stop();
        var wasLoading = _loading;
        _loading = true;
        try
        {
            var reloaded = await _store.LoadAsync(noteId);
            if (_current?.NoteId != noteId)
            {
                return;
            }

            _current = reloaded;
            TitleBox.Text = reloaded.Title;
            SetDocumentFlow(reloaded.Markdown);
            RestoreSelectedNote(reloaded.NoteId);
            UpdateMaterials(rebuildFlow: false);
            ShowDocument();
        }
        finally
        {
            _loading = wasLoading;
        }

        ApplyEditorInteractionState();
        SaveStateText.Text = cleanup.IndexRepairPending
            ? "本机材料副本已按实际结果清理；清理索引待修复，重开或重试核对可继续"
            : cleanup.Outcome == LocalNotePayloadCleanupOutcome.Cleaned
                ? "本机材料副本已清理；同步索引保留"
                : "部分本机材料副本已清理；保留项仍可查看";
    }

    private static string DescribeCleanup(LocalNotePayloadCleanupResult cleanup)
    {
        return cleanup.Outcome switch
        {
            LocalNotePayloadCleanupOutcome.Cleaned =>
                cleanup.IndexRepairPending
                    ? $"本机对应材料副本已按实际结果清理（释放 {cleanup.ReleasedBytes:N0} 字节），但清理索引待修复；重开或重试核对可继续。"
                    : $"本机对应材料副本已清理（释放 {cleanup.ReleasedBytes:N0} 字节），同步索引保留。",
            LocalNotePayloadCleanupOutcome.PartlyCleaned =>
                $"部分本机材料副本已清理（释放 {cleanup.ReleasedBytes:N0} 字节）：{cleanup.Reason}",
            LocalNotePayloadCleanupOutcome.AlreadyCleaned =>
                "该内容的本机材料副本此前已清理。",
            LocalNotePayloadCleanupOutcome.Retained =>
                cleanup.Reason,
            _ => "该内容没有本机材料文件需要清理。",
        };
    }

    private async void OnRefreshCloudResults(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            return;
        }

        try
        {
            await TryRunNoteOperationAsync(
                () => RefreshCloudResultsAsync(showErrors: true),
                "正在结束并保存当前笔记，云端结果未刷新。");
        }
        catch (Exception ex)
        {
            ShowFailure("读取云端结果失败", ex);
        }
    }

    private async Task RefreshCloudResultsAsync(bool showErrors, long? expectedSelectionGeneration = null)
    {
        if (_current is null)
        {
            ClearCloudResultSelection();
            return;
        }

        if (_cloudUi.IsDraftDirty && !ConfirmDiscardCloudDraft("刷新云端结果"))
        {
            return;
        }

        var noteId = _current.NoteId;
        var accountScope = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        var draftGeneration = _cloudUi.DraftGeneration;
        try
        {
            var artifacts = await _cloud.GetDerivedArtifactsAsync(noteId);
            if (!IsCurrentCloudRequest(
                    expectedSelectionGeneration,
                    noteId,
                    accountScope,
                    accountGeneration)
                || !_cloudUi.IsDraftCurrent(draftGeneration))
            {
                return;
            }

            var row = artifacts
                .SelectMany(artifact => artifact.Versions.Select(version =>
                    new CloudArtifactRow(
                        artifact,
                        version,
                        $"{ArtifactLabel(artifact.Kind)} · {version.Author} · "
                        + $"{version.CreatedAt.ToLocalTime():MM-dd HH:mm}")))
                .Where(candidate => candidate.Version.IsHead)
                .OrderByDescending(candidate => candidate.Version.CreatedAt)
                .FirstOrDefault();
            _cloudUi.ClearDraft();
            if (row is null)
            {
                ClearCloudResultSelection();
                CloudResultStateText.Text = "服务器暂无最新整理结果。";
                return;
            }

            await LoadCloudArtifactAsync(row, expectedSelectionGeneration);
        }
        catch (Exception ex)
        {
            if (!IsCurrentCloudRequest(
                    expectedSelectionGeneration,
                    noteId,
                    accountScope,
                    accountGeneration))
            {
                return;
            }

            ClearCloudResultSelection();
            CloudResultStateText.Text = "云端结果暂不可用。";
            if (showErrors)
            {
                ShowFailure("读取云端结果失败", ex);
            }
        }
    }

    private async Task LoadCloudArtifactAsync(
        CloudArtifactRow row,
        long? expectedSelectionGeneration)
    {
        var artifactGeneration = _cloudUi.BeginArtifactSelection();
        var selectionGeneration = _cloudUi.NoteGeneration;
        var sourceSelectionGeneration = Interlocked.Increment(ref _taskSourceSelectionGeneration);
        _loadedTaskSourceFence = null;
        var noteId = _current?.NoteId;
        var accountScope = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        var draftGeneration = _cloudUi.DraftGeneration;
        CloudResultBox.IsEnabled = false;
        try
        {
            CloudResultStateText.Text = "正在读取最新整理结果…";
            var version = await _cloud.GetDerivedVersionAsync(
                Guid.Parse(row.Artifact.ArtifactId),
                Guid.Parse(row.Version.VersionId));
            if (!IsCurrentCloudRequest(
                    selectionGeneration,
                    noteId,
                    accountScope,
                    accountGeneration)
                || !_cloudUi.IsArtifactCurrent(artifactGeneration)
                || !_cloudUi.IsDraftCurrent(draftGeneration)
                || (expectedSelectionGeneration is not null
                    && expectedSelectionGeneration.Value != _cloudUi.NoteGeneration))
            {
                return;
            }

            _selectedArtifact = row.Artifact;
            _selectedDerivedVersion = version;
            _selectedDerivedVersionSummary = row.Version;
            _loadedTaskSourceFence = new LoadedCloudArtifactFence(
                sourceSelectionGeneration,
                selectionGeneration,
                noteId!.Value,
                Guid.Parse(row.Artifact.ArtifactId),
                Guid.Parse(row.Version.VersionId),
                accountScope!,
                accountGeneration);
            _loadingCloudResult = true;
            _cloudUi.ClearDraft();
            CloudResultBox.Text = version.ContentMarkdown;
            _loadingCloudResult = false;
            CloudResultStateText.Text =
                $"{ArtifactLabel(version.Kind)} · {version.Author} · {version.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}"
                + (version.HasConflict ? " · 有冲突待确认" : string.Empty);
        }
        catch (Exception ex)
        {
            if (!_cloudUi.IsArtifactCurrent(artifactGeneration)
                || !IsCurrentCloudRequest(
                    selectionGeneration,
                    _current?.NoteId,
                    accountScope,
                    accountGeneration)
                || !_cloudUi.IsDraftCurrent(draftGeneration))
            {
                return;
            }

            CloudResultStateText.Text = "读取最新整理结果失败；当前编辑内容未覆盖。";
            ShowFailure("读取云端结果失败", ex);
        }
        finally
        {
            if (_cloudUi.IsResultEditorCurrent(selectionGeneration, artifactGeneration))
            {
                CloudResultBox.IsEnabled = true;
            }
        }
    }

    private void ClearCloudResultSelection()
    {
        Interlocked.Increment(ref _taskSourceSelectionGeneration);
        _loadedTaskSourceFence = null;
        _selectedArtifact = null;
        _selectedDerivedVersion = null;
        _selectedDerivedVersionSummary = null;
        _loadingCloudResult = true;
        CloudResultBox.Text = string.Empty;
        _loadingCloudResult = false;
    }

    private async void OnSaveCloudRevision(object sender, RoutedEventArgs e)
    {
        if (_current is null || _finishing)
        {
            return;
        }

        if (_selectedArtifact is null || _selectedDerivedVersion is null)
        {
            MessageBox.Show(this, "请先加载最新云端结果。", "PIM 云端结果", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(
                this,
                "把编辑框内容保存为新的人工修订？\n\n不会启动 ASR 或模型，也不会覆盖原结果。",
                "保存人工修订",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        var artifact = _selectedArtifact;
        var markdown = CloudResultBox.Text;
        var selectionGeneration = _cloudUi.NoteGeneration;
        var artifactGeneration = _cloudUi.ArtifactGeneration;
        var noteId = _current?.NoteId;
        var accountScope = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        var draftGeneration = _cloudUi.DraftGeneration;
        var expectedHeadVersionId = string.IsNullOrWhiteSpace(artifact.HeadVersionId)
            ? (Guid?)null
            : Guid.Parse(artifact.HeadVersionId);
        var expectedHeadRevision = artifact.Revision;
        try
        {
            await TryRunNoteOperationAsync(
                async () =>
                {
                    var saved = await _cloud.SaveManualRevisionAsync(
                        Guid.Parse(artifact.ArtifactId),
                        expectedHeadVersionId,
                        expectedHeadRevision,
                        markdown);
                    if (!IsCurrentCloudRequest(
                            selectionGeneration,
                            noteId,
                            accountScope,
                            accountGeneration)
                        || !_cloudUi.IsArtifactCurrent(artifactGeneration))
                    {
                        return;
                    }

                    var stillShowsSavedText = _cloudUi.IsDraftCurrent(draftGeneration)
                        && string.Equals(CloudResultBox.Text, markdown, StringComparison.Ordinal);
                    if (stillShowsSavedText)
                    {
                        _cloudUi.ClearDraft();
                    }

                    CloudResultStateText.Text = saved.HasConflict
                        ? "人工修订已保存，但另一端同时有改动，双方内容均已保留。"
                        : "人工修订已保存为新的结果。";
                    if (stillShowsSavedText)
                    {
                        await RefreshCloudResultsAsync(showErrors: false, selectionGeneration);
                    }
                    else
                    {
                        CloudResultStateText.Text += " 保存期间的新编辑仍是未保存草稿。";
                    }
                },
                "正在结束并保存当前笔记，人工修订未保存。");
        }
        catch (Exception ex)
        {
            if (IsCurrentCloudRequest(
                    selectionGeneration,
                    noteId,
                    accountScope,
                    accountGeneration)
                && _cloudUi.IsArtifactCurrent(artifactGeneration))
            {
                ShowFailure("保存人工修订失败；草稿仍保留在编辑框中，旧结果未覆盖", ex);
            }
        }
    }

    private void OnOpenTaskSuggestions(object sender, RoutedEventArgs e)
    {
        if (_current is null
            || _selectedArtifact is null
            || _selectedDerivedVersion is null
            || _selectedDerivedVersionSummary is null)
        {
            MessageBox.Show(
                this,
                "请先加载最新云端结果。",
                "从笔记提取任务与日程",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (!Guid.TryParse(_selectedArtifact.ArtifactId, out _)
            || !Guid.TryParse(_selectedDerivedVersion.VersionId, out var versionId)
            || !Guid.TryParse(_selectedDerivedVersionSummary.VersionId, out var summaryVersionId)
            || versionId != summaryVersionId
            || _selectedDerivedVersion.Kind != _selectedArtifact.Kind)
        {
            CloudResultStateText.Text = "所选结果身份不完整或不匹配；未打开任务与日程提取。";
            return;
        }

        if (_cloud.CurrentAccountScope is null)
        {
            CloudResultStateText.Text = "请先登录云端账号，再从当前结果提取任务与日程。";
            return;
        }

        if (_loadedTaskSourceFence is not { } loadedSource
            || !Guid.TryParse(_selectedArtifact.ArtifactId, out var loadedArtifactId)
            || !Guid.TryParse(_selectedDerivedVersion.VersionId, out var loadedVersionId)
            || !CloudNotesUiState.IsLoadedCloudArtifactCurrent(
                loadedSource,
                Interlocked.Read(ref _taskSourceSelectionGeneration),
                _cloudUi.NoteGeneration,
                _current.NoteId,
                loadedArtifactId,
                loadedVersionId,
                _cloud.CurrentAccountScope,
                _cloud.AccountGeneration))
        {
            CloudResultStateText.Text = "当前来源回执已过期或与账号/笔记内容不匹配；请刷新并重新读取后再打开。";
            return;
        }

        try
        {
            var operationFence = App.Services
                .GetRequiredService<NoteTaskSuggestionService>()
                .CaptureFence();
            if (operationFence.Account != loadedSource.Account
                || operationFence.AccountGeneration != loadedSource.AccountGeneration
                || !CloudNotesUiState.IsLoadedCloudArtifactCurrent(
                    loadedSource,
                    Interlocked.Read(ref _taskSourceSelectionGeneration),
                    _cloudUi.NoteGeneration,
                    _current.NoteId,
                    loadedArtifactId,
                    loadedVersionId,
                    _cloud.CurrentAccountScope,
                    _cloud.AccountGeneration))
            {
                CloudResultStateText.Text = "账号或当前来源在打开前已变化；请刷新并重新读取来源。";
                return;
            }

            var window = new NoteTaskSuggestionsWindow(
                _current.NoteId,
                _selectedArtifact,
                _selectedDerivedVersionSummary,
                _selectedDerivedVersion,
                operationFence)
            {
                Owner = this,
            };
            window.ShowDialog();
        }
        catch (InvalidOperationException)
        {
            CloudResultStateText.Text = "账号或服务器刚刚切换；请刷新登录状态后重新打开任务与日程提取。";
        }
    }

    private void OnCloudResultEdited(object sender, TextChangedEventArgs e)
    {
        if (!_loadingCloudResult && _selectedDerivedVersion is not null)
        {
            _cloudUi.MarkDraftDirty();
            CloudResultStateText.Text = "人工修订草稿尚未保存；切换或刷新前会先询问。";
        }
    }

    private bool ConfirmDiscardCloudDraft(string action)
    {
        if (!_cloudUi.IsDraftDirty)
        {
            return true;
        }

        var answer = MessageBox.Show(
            this,
            $"当前云端结果有未保存的人工修订草稿。继续{action}并放弃草稿吗？",
            "未保存的云端修订",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        return answer == MessageBoxResult.Yes;
    }

    private void RestoreCloudResultEditor(long noteTicket, long artifactTicket)
    {
        if (_cloudUi.IsResultEditorCurrent(noteTicket, artifactTicket))
        {
            CloudResultBox.IsEnabled = true;
        }
    }

    private bool IsCurrentNoteSelection(long generation, Guid noteId)
        => _cloudUi.IsNoteCurrent(
            generation,
            noteId,
            _current?.NoteId,
            (NotesList.SelectedItem as NativeNoteListRow)?.Note.NoteId);

    private bool IsCurrentCloudRequest(
        long? expectedGeneration,
        Guid? noteId,
        CloudNoteAccountScope? expectedAccount = null,
        long? expectedAccountGeneration = null)
        => (expectedGeneration is null
            || expectedGeneration.Value == _cloudUi.NoteGeneration)
           && noteId is not null
           && _current?.NoteId == noteId
           && _cloud.CurrentAccountScope is not null
           && (expectedAccount is null || expectedAccount == _cloud.CurrentAccountScope)
           && (expectedAccountGeneration is null
               || expectedAccountGeneration.Value == _cloud.AccountGeneration);

    private sealed record ServerSearchResultRow(SearchResult Item, string Label);

    private sealed record SearchOpenTarget(
        Guid ServerNoteId,
        string Query,
        string Field,
        int? Index,
        string? Snippet = null,
        bool ExistingLocalCopy = false,
        Guid? LocalNoteId = null,
        bool OpenConflict = false,
        SearchFieldLocation? Source = null,
        SearchMaterialSnapshot? MaterialSnapshot = null);

    private sealed record SearchMaterialSnapshot(
        Guid VersionId,
        IReadOnlyDictionary<string, Guid> Materials)
    {
        public static SearchMaterialSnapshot Create(LocalNoteDocument note)
        {
            static IEnumerable<LocalNoteMaterial> Ordered(
                IEnumerable<LocalNoteMaterial> materials)
                => materials
                    .OrderBy(material => material.AddedAt)
                    .ThenBy(material => material.MaterialId);

            var map = new Dictionary<string, Guid>(StringComparer.Ordinal);
            var photos = Ordered(note.Materials.Where(material =>
                material.Kind == LocalNoteMaterialKind.Photo)).ToArray();
            for (var index = 0; index < photos.Length; index++)
            {
                map[$"image:{index}"] = photos[index].MaterialId;
                map[$"photo:{index}"] = photos[index].MaterialId;
            }

            var handwriting = Ordered(note.Materials.Where(material =>
                material.Kind is LocalNoteMaterialKind.Handwriting
                    or LocalNoteMaterialKind.HandwritingSource)).ToArray();
            for (var index = 0; index < handwriting.Length; index++)
            {
                map[$"handwriting:{index}"] = handwriting[index].MaterialId;
            }

            return new SearchMaterialSnapshot(note.CurrentVersionId, map);
        }

        public bool TryResolve(string field, int index, out Guid materialId)
            => Materials.TryGetValue($"{field}:{index}", out materialId);
    }

    private sealed record SearchReturnView(
        SearchOpenTarget Target,
        string[] ResultIds,
        double ResultsOffset,
        double NotesOffset,
        bool StaleTarget = false);

    private sealed record CloudArtifactRow(
        NoteDerivedArtifactDto Artifact,
        NoteDerivedVersionSummaryDto Version,
        string Label);

    private static string ArtifactLabel(NoteDerivedArtifactKind kind) => kind switch
    {
        NoteDerivedArtifactKind.CompleteRecord => "完整记录",
        NoteDerivedArtifactKind.IndependentAnalysis => "独立分析",
        _ => kind.ToString(),
    };

    private static string InferMediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".wav" => "audio/wav",
        ".ogg" or ".opus" => "audio/ogg",
        _ => "application/octet-stream",
    };

    private static string MakeExportName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(title.Select(character => invalid.Contains(character) ? '_' : character).ToArray());
        return (string.IsNullOrWhiteSpace(safe) ? "笔记" : safe) + ".pimnote.zip";
    }

    private void ShowFailure(
        string operation,
        Exception exception,
        Func<Task>? retry = null)
    {
        SaveStateText.Text = operation;
        var summary = NativeNoteFailure.Describe(operation, exception, _current?.NoteId);
        Services.Logger.Error(
            $"Native notes failure: {summary}",
            exception);
        ShowNotice(summary, retry, NativeNoteFailure.Details(
            operation,
            exception,
            _current?.NoteId));
    }

    private void ShowNotice(
        string message,
        Func<Task>? retry = null,
        string? details = null)
    {
        _noticeRetry = retry;
        EditorNoticeText.Text = message;
        RetryNoticeButton.Visibility = retry is null ? Visibility.Collapsed : Visibility.Visible;
        NoticeDetailsText.Text = IsAdministrator ? details ?? string.Empty : string.Empty;
        NoticeDetailsExpander.Visibility = IsAdministrator && !string.IsNullOrWhiteSpace(details)
            ? Visibility.Visible
            : Visibility.Collapsed;
        NoticeDetailsExpander.IsExpanded = false;
        EditorNoticePanel.Visibility = Visibility.Visible;
    }

    private void OnAuthSessionChanged()
    {
        if (_closed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            UpdateRoleRestrictedVisibility();
            _ = RefreshAutomaticUploadAuthorizationUiAsync();
            ApplyNotesPresentation();
            if (NoteUploadHistoryPanel.Visibility == Visibility.Visible)
            {
                RefreshOpenUploadHistory();
            }

            return;
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closed)
            {
                return;
            }

            UpdateRoleRestrictedVisibility();
            _ = RefreshAutomaticUploadAuthorizationUiAsync();
            ApplyNotesPresentation();
            if (NoteUploadHistoryPanel.Visibility == Visibility.Visible)
            {
                RefreshOpenUploadHistory();
            }
        }));
    }

    private bool IsAdministrator => _auth?.IsAdministrator == true;

    private void UpdateRoleRestrictedVisibility()
    {
        var isAdministrator = _auth?.IsAdministrator == true;
        ServerDirectoryButton.Visibility = isAdministrator
            ? Visibility.Visible
            : Visibility.Collapsed;
        CloudDiagnosticsExpander.Visibility = isAdministrator
            && !string.IsNullOrWhiteSpace(CloudDiagnosticsText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        NoticeDetailsExpander.Visibility = isAdministrator
            && !string.IsNullOrWhiteSpace(NoticeDetailsText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!isAdministrator)
        {
            CloudDiagnosticsExpander.IsExpanded = false;
            NoticeDetailsExpander.IsExpanded = false;
            CloudDiagnosticsText.Text = string.Empty;
            NoticeDetailsText.Text = string.Empty;
        }

        RenderSearchErrorDetails();
    }
}
