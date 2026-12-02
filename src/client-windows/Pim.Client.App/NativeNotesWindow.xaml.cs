using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Pim.Client.App.Services;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services.Notes;
using Point = System.Windows.Point;

namespace Pim.Client.App;

public partial class NativeNotesWindow : Window
{
    private static readonly ConditionalWeakTable<LocalNoteStore, PendingNoteCreation> NoteCreations = new();

    private readonly LocalNoteStore _store;
    private readonly PendingNoteCreation _noteCreation;
    private readonly WindowsRecordingService _recording;
    private readonly CloudNoteMaterialService _cloud;
    private readonly ObservableCollection<LocalNoteSummary> _notes = [];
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
    private HashSet<Guid> _recordingBaselineMaterialIds = [];
    private PendingRecordingCommit? _pendingRecordingCommit;
    private Func<Task>? _noticeRetry;
    private Func<Task>? _editorStateRetry;
    private bool _loadingCloudResult;
    private bool _restoringCloudSelection;
    private bool _refreshingCloudResults;
    private int _payloadReceiptFreezeDepth;
    private bool _refreshingCloudVersions;
    private bool _materialImportInFlight;
    private int _inlineHandwritingOpenInFlight;
    private NoteDerivedArtifactDto? _selectedArtifact;
    private NoteDerivedVersionDto? _selectedDerivedVersion;
    private NoteDerivedVersionSummaryDto? _selectedDerivedVersionSummary;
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
        bool BoundToAnotherNote);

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
        : this(store, recording, cloud, null)
    {
    }

    private NativeNotesWindow(
        LocalNoteStore store,
        WindowsRecordingService recording,
        CloudNoteMaterialService cloud,
        Func<string, string, MessageBoxImage, bool>? confirm)
    {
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
        NotesList.ItemsSource = _notes;
        _saveTimer.Tick += OnSaveTimer;
        _recording.StateChanged += OnRecordingStateChanged;
        DocumentFlowPanel.SizeChanged += (_, _) => ApplyInlineHandwritingPreviewSizes();
        DocumentFlowPanel.AddHandler(
            Mouse.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnDocumentFlowPreviewMouseLeftButtonDown),
            handledEventsToo: true);
        ApplyResponsiveLayout();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyResponsiveLayout();
        await EnsureInitialLibraryLoadAsync();
    }

    private Task EnsureInitialLibraryLoadAsync()
        => _initialLibraryLoad ??= InitializeLibraryAsync();

    private async Task InitializeLibraryAsync()
    {
        var initialRequest = _library.BeginRefresh(SearchBox.Text);
        ApplyNotesPresentation();
        if (_current is null)
        {
            ShowEditorLoading("正在准备笔记库…", "正文、照片、手写和录音先保存在本机。");
        }

        try
        {
            await _store.EnsureInitializedAsync();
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
            }
        }
        catch (Exception ex)
        {
            if (!_library.IsCurrent(initialRequest))
            {
                return;
            }

            if (_library.TryFail(initialRequest, ex.Message))
            {
                ApplyNotesPresentation();
            }

            ShowEmptyEditor();
            ShowEditorError(
                "本机笔记库暂时打不开",
                "原有笔记没有被改动。检查磁盘权限后可以重试。",
                InitializeLibraryAsync,
                ex.Message);
            ShowFailure("打开本机笔记库失败", ex, InitializeLibraryAsync);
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

    private async void OnNoteSelected(object sender, SelectionChangedEventArgs e)
    {
        if (NotesList.SelectedItem is not LocalNoteSummary summary)
        {
            return;
        }

        if (_current is { } current
            && summary.NoteId != current.NoteId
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

        if (_finishing)
        {
            RestoreSelectedNote(_current?.NoteId);
            return;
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
        Guid? previousNoteId)
    {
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
            if (!IsCurrentNoteOpen(choice, selectionGeneration))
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
                if (IsCurrentNoteOpen(choice, selectionGeneration))
                {
                    RestoreSelectedNote(previousNoteId);
                    RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
                }
                return false;
            }

            if (!IsCurrentNoteOpen(choice, selectionGeneration))
            {
                return false;
            }

            RestoreSelectedNote(summary.NoteId);
            return await LoadNoteAsync(summary, choice, selectionGeneration, artifactGeneration);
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
        if (NotesList.SelectedItem is not LocalNoteSummary selected
            || selected.NoteId != noteId)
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
            LocalNoteSummary? target = null;
            if (noteId is { } id)
            {
                foreach (var item in NotesList.Items)
                {
                    if (item is LocalNoteSummary summary
                        && summary.NoteId == id)
                    {
                        target = summary;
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
                : $"{target.NoteId}@{index}";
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
        Func<Task>? retry = null)
    {
        var previousNoteId = _current?.NoteId;
        var retryOpen = retry ?? (() => RetryOpenNoteAsync(summary.NoteId));
        ShowEditorLoading("正在打开笔记…", "正在读取正文、固定版本和本机材料。");
        LocalNoteDocument note;
        try
        {
            note = await _store.LoadAsync(summary.NoteId);
        }
        catch (Exception ex)
        {
            if (IsCurrentNoteOpen(choice, selectionGeneration))
            {
                RestoreSelectedNote(previousNoteId);
                if (previousNoteId is null)
                {
                    ShowEditorError(
                        "无法打开这篇笔记",
                        "原笔记没有被改动。可以重试读取。",
                        retryOpen,
                        ex.Message);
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

        while (IsCurrentNoteOpen(choice, selectionGeneration))
        {
            var title = TitleBox.Text;
            var markdown = GetDocumentMarkdown();
            if (!await SavePendingCoreAsync(retryOpen))
            {
                if (IsCurrentNoteOpen(choice, selectionGeneration))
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

        if (!IsCurrentNoteOpen(choice, selectionGeneration))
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
            SaveStateText.Text = "正在读取固定版本…";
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
            if (IsCurrentNoteOpen(choice, selectionGeneration))
            {
                ShowFailure(
                    "笔记已打开，但固定版本信息暂未刷新",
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
        await RefreshVersionsAsync(note.NoteId, note.CurrentVersionId);
        if (IsCurrentNoteSelection(selectionGeneration, note.NoteId))
        {
            await RefreshCloudVersionsAsync(showErrors: false, selectionGeneration);
            await RefreshProcessingStatusAsync(showErrors: false, selectionGeneration);
            await RefreshCloudResultsAsync(showErrors: false, selectionGeneration);
        }

        if (!_closed && !_closing && IsCurrentNoteSelection(selectionGeneration, note.NoteId))
        {
            SaveStateText.Text = note.IsLocalPayloadCleaned
                ? "本机材料副本已清理；索引与云端版本身份保留，可从服务器目录恢复副本"
                : "已加载固定版本";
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
                    "笔记已打开，但固定版本信息仍未能刷新",
                    ex,
                    () => RetryRefreshLoadedNoteAsync(noteId, versionId, selectionGeneration));
            }
        }
    }

    private async Task RetryOpenNoteAsync(Guid noteId)
    {
        var summary = _notes.FirstOrDefault(note => note.NoteId == noteId);
        if (summary is null)
        {
            await RefreshNotesAsync(SearchBox.Text);
            return;
        }

        var choice = ++_noteChoiceGeneration;
        var selectionGeneration = _cloudUi.BeginNoteSelection();
        var artifactGeneration = _cloudUi.BeginArtifactSelection();
        var previousNoteId = _current?.NoteId;
        RestoreSelectedNote(summary.NoteId);
        await LoadNoteThroughBarrierAsync(
            summary,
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
            Filter = "WAV 音频|*.wav|所有音频/文件|*.*",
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
                    NotesList.SelectedItem = _notes.FirstOrDefault(
                        summary => summary.NoteId == imported.NoteId);
                    SaveStateText.Text =
                        $"已导入固定版本，{imported.Materials.Count} 项材料已校验 SHA-256";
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
            editor.SetBusy(true, "正在把正文内手写写入本机固定版本…");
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
                ShowFailure("正文内手写未能保存；原固定版本未修改", ex);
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

                    await RefreshVersionsAsync(
                        _current.NoteId,
                        _current.CurrentVersionId,
                        () => IsHandwritingFenceCurrent(savedFence));
                    if (!IsHandwritingFenceCurrent(savedFence))
                    {
                        return;
                    }

                    SaveStateText.Text = "正文内手写墨迹与 PNG 已保存为新的固定版本";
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

    internal Task ImportFilesForTestAsync(
        IReadOnlyList<string> paths,
        LocalNoteMaterialKind kind)
        => ImportFilesAsync(paths, kind);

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
                $"所选手写预览没有唯一配对的笔迹源，已拒绝删除。\n\n{ex.Message}",
                "删除手写",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show(
                this,
                $"从当前固定版本移除手写「{selected.DisplayName}」及其笔迹源？\n\n"
                + "这会创建新的固定版本；历史版本、照片、录音和其他手写仍会保留。",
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
            ShowFailure("手写材料未能删除；当前固定版本仍保留该材料", ex);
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
                    "删除未执行：保存正文后，所选手写预览或笔迹源已不在当前固定版本；请重新选择后再试。");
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
                        "手写材料已从当前固定版本移除，但刷新过程中窗口状态已变化；请重新加载笔记确认。");
                }

                return;
            }

            await RefreshVersionsAsync(
                saved.NoteId,
                saved.CurrentVersionId,
                () => IsHandwritingFenceCurrent(savedFence));
            if (!IsHandwritingFenceCurrent(savedFence))
            {
                if (!_closed)
                {
                    ShowHandwritingDeleteNotApplied(
                        "手写材料已从当前固定版本移除，但刷新过程中窗口状态已变化；请重新加载笔记确认。");
                }

                return;
            }

            SaveStateText.Text = "已从当前固定版本移除所选手写材料；历史版本仍保留";
        }
        catch (Exception ex)
        {
            if (deleteCommitted)
            {
                if (!_closed)
                {
                    ShowFailure(
                        "手写材料已从当前固定版本移除，但刷新笔记或版本列表失败；请重新加载笔记确认",
                        ex);
                }
            }
            else if (IsHandwritingSourceCurrent(noteId, selectionGeneration, account, accountGeneration))
            {
                ShowFailure("手写材料未能删除；当前固定版本仍保留该材料", ex);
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
                + "会先停止当前录音，并把最新正文和材料保存为本机固定版本。"
                + "本次不会自动上传，也不会启动转写或模型任务。",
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
                var finishedNote = await _store.FinalizeAsync(noteId, finishedTitle, finishedMarkdown);
                _current = finishedNote;
                UpdateMaterials();
                UpdateWindowChrome();
                ShowDocument();
                RecordingStatusText.Text = "本次记录已结束；可继续补录，或稍后手动上传。";
                ClearNotice();

                var finishedVersionId = finishedNote.CurrentVersionId;
                await RefreshNotesAsync(SearchBox.Text);
                try
                {
                    await RefreshVersionsAsync(noteId, finishedVersionId);
                }
                catch (Exception refreshException)
                {
                    ShowFailure(
                        "已结束并保存本机固定版本，但版本列表暂未刷新",
                        refreshException,
                        () => RefreshFinishedVersionsAsync(noteId, finishedVersionId));
                }

                SaveStateText.Text = NativeNotePresentation.SessionFinished(finishedVersionId);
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

    private async Task RefreshFinishedVersionsAsync(Guid noteId, Guid versionId)
    {
        try
        {
            await RefreshVersionsAsync(noteId, versionId);
            if (_current?.NoteId == noteId)
            {
                SaveStateText.Text = NativeNotePresentation.SessionFinished(versionId);
                ClearNotice();
            }
        }
        catch (Exception ex)
        {
            ShowFailure(
                "已结束并保存本机固定版本，但版本列表仍未能刷新",
                ex,
                () => RefreshFinishedVersionsAsync(noteId, versionId));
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
            Title = "导出固定笔记版本",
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
                        $"已导出固定版本，包含 {result.Materials.Count} 项材料。\nSHA-256：{result.Sha256}",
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
        => await ToggleRecordingAsync();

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
        => OpenNoteAsync(noteId);

    internal Task<bool> SavePendingForTestAsync()
        => SavePendingAsync();

    internal Guid? CurrentNoteIdForTest => _current?.NoteId;

    internal async Task<bool> OpenNoteAsync(Guid noteId)
    {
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

                    if (_current?.NoteId == noteId)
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
                        || !await SavePendingCoreAsync(() => OpenNoteAsync(noteId)))
                    {
                        return;
                    }

                    opened = await OpenNoteFromEntryCoreAsync(
                        noteId,
                        choice,
                        () => OpenNoteAsync(noteId));
                },
                "正在结束并保存当前笔记，本次切换未生效。");
        }
        catch (Exception ex)
        {
            if (IsCurrentNoteChoice(choice))
            {
                ShowFailure("打开笔记失败", ex, () => OpenNoteAsync(noteId));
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

        var summary = _notes.FirstOrDefault(note => note.NoteId == noteId);
        if (summary is null)
        {
            ShowFailure("暂时无法打开目标笔记", new IOException("本机列表中没有目标笔记。"), retry);
            return false;
        }

        var selectionGeneration = _cloudUi.BeginNoteSelection();
        var artifactGeneration = _cloudUi.BeginArtifactSelection();
        RestoreSelectedNote(noteId);
        if (!await LoadNoteAsync(
                summary,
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
            ?? throw new InvalidOperationException("上传没有返回固定版本回执。");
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

    private bool IsCurrentNoteChoice(long choice)
        => !_closed && !_closing && choice == _noteChoiceGeneration;

    private bool IsCurrentNoteOpen(long choice, long selectionGeneration)
        => IsCurrentNoteChoice(choice)
           && selectionGeneration == _cloudUi.NoteGeneration;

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
                "该云端混排版本在当前编辑器中只读。请导出完整原件后，在本机笔记中开始录音。",
                "笔记版本只读",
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
            RecordButton.Content = "■ 停止本次录音";
        }
        catch (Exception ex)
        {
            RecordingStatusText.Text = "录音操作未完成；正文仍保留";
            ShowFailure("主动录音失败", ex);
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
            _recordingBaselineMaterialIds = [];
            SaveStateText.Text = "本次录音没有产生可用音频；正文仍保留在窗口中";
            RecordingStatusText.Text = "本次录音未生成音频，可以继续记录或结束整篇。";
            return;
        }

        var commit = new PendingRecordingCommit(
            recording.NoteId,
            recording.RecordingId ?? Guid.Empty,
            recordingNumber,
            recording.Wave.Duration,
            NewRecordingMaterialIds(recording.Note, baselineIds, recording.RecordingId),
            boundToAnotherNote);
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
                RecordingStatusText.Text = commit.RecordingNumber > 0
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
            RecordingStatusText.Text = commit.RecordingNumber > 0
                ? $"录音 {commit.RecordingNumber} · {NativeNotePresentation.RecordingClock(commit.Duration)} 已保存；可继续写或补录。"
                : $"本次录音 {NativeNotePresentation.RecordingClock(commit.Duration)} 已保存；可继续写或补录。";
            SaveStateText.Text = "本次录音已保存到本机笔记草稿；整篇结束才统一固定材料版本";
            if (_current.EffectiveInterruptedRecordings.Count > 0)
            {
                ApplyRecoveredRecordingPresentation();
            }

            try
            {
                await RefreshNotesAsync(SearchBox.Text);
                await RefreshVersionsAsync(_current.NoteId, _current.CurrentVersionId);
            }
            catch (Exception refreshException)
            {
                ShowFailure(
                    "录音草稿已保存，但列表或版本暂未刷新",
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
        if (!string.IsNullOrWhiteSpace(state.Notice))
        {
            RecordingStatusText.Text = state.Notice;
        }

        var otherNote = _current is not null
            && state.NoteId is { } recordingNoteId
            && recordingNoteId != _current.NoteId;
        var clock = NativeNotePresentation.RecordingClock(state.Elapsed);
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
                    : $"{DescribeRecordingState(state)} {clock}"
                        + (state.Phase is WindowsRecordingPhase.Recording
                            or WindowsRecordingPhase.Resumed
                                ? $" · 实际输入峰值 {state.PeakLevel:P0}"
                                : string.Empty);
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

        ApplyEditorInteractionState();
        UpdateWindowChrome();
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
                RecordingStatusText.Text = "录音未能继续；已采集的音频仍会保留。";
            }
            else if (_recording.CurrentNoteId != _current.NoteId)
            {
                RecordingStatusText.Text =
                    $"已继续录音 {_recording.CurrentState.SegmentNumber}；录音仍保存在开始时绑定的笔记。";
            }
            else
            {
                ApplyRecordingState(_recording.CurrentState);
            }
        }
        catch
        {
            RecordingStatusText.Text = "录音未能继续；已采集的音频仍会保留。";
        }
    }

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
                SetMarkdownWithInsertedMarkers(newMaterialIds);
                if (!await SavePendingCoreAsync())
                {
                    var bodyAfterMarkerFailure = RemoveMaterialMarkers(
                        GetDocumentMarkdown(),
                        newMaterialIds);
                    _current = await _store.LoadAsync(_current.NoteId);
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
                    await RefreshVersionsAsync(
                        _current.NoteId,
                        _current.CurrentVersionId);
                    return;
                }

                await RefreshNotesAsync(SearchBox.Text);
                await RefreshVersionsAsync(_current.NoteId, _current.CurrentVersionId);
                SaveStateText.Text = "材料已保存为新的固定版本";
            }
            catch (Exception ex)
            {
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

    private async Task<bool> SavePendingCoreAsync(Func<Task>? retry = null)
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
            _current = await _store.SaveAsync(_current.NoteId, title, markdown);
            UpdateMaterials(rebuildFlow: false);
            UpdateWindowChrome();
            SaveStateText.Text = "已保存为新的本机固定版本";
            ClearNotice();
            await RefreshNotesAsync(SearchBox.Text);
            await RefreshVersionsAsync(_current.NoteId, _current.CurrentVersionId);
            return true;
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
                        "部分录音恢复失败；原始 WAV 与恢复清单已保留，可在原笔记中查看。";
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

        var cancellation = new CancellationTokenSource();
        var previousCancellation = Interlocked.Exchange(
            ref _notesRefreshCancellation,
            cancellation);
        previousCancellation?.Cancel();
        ApplyNotesPresentation();
        try
        {
            var rows = await _store.ListAsync(querySnapshot, cancellation.Token);
            if (_closed)
            {
                _library.TryAbandon(generation);
                return false;
            }

            if (applyGuard is not null && !applyGuard())
            {
                _library.TryAbandon(generation);
                return false;
            }

            if (!_library.TryApply(generation, rows))
            {
                return false;
            }

            var selectedAtApply = _current?.NoteId
                ?? (NotesList.SelectedItem as LocalNoteSummary)?.NoteId;
            var viewport = CaptureNotesViewport(selectedAtApply);
            _libraryView.Capture(
                _notes.Select(note => note.NoteId).ToArray(),
                selectedAtApply,
                viewport.AnchorNoteId,
                viewport.AnchorOffsetPixels,
                viewport.SelectedVisible);
            _notes.Clear();
            foreach (var row in rows)
            {
                _notes.Add(row);
            }

            RestoreSelectedNote(selectedAtApply);

            if (_libraryView.CreateRestorePlan(
                    rows.Select(note => note.NoteId).ToArray(),
                    selectedAtApply) is { } restorePlan)
            {
                await RestoreNotesViewportAsync(restorePlan, generation);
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
            if (!_library.TryFail(generation, ex.Message))
            {
                return false;
            }

            ShowFailure(
                "读取本机笔记库失败；原有笔记没有被改动",
                ex,
                async () => await RefreshNotesAsync(querySnapshot));
            return false;
        }
        finally
        {
            Interlocked.CompareExchange(
                ref _notesRefreshCancellation,
                null,
                cancellation);
            cancellation.Dispose();

            if (!_closed && _library.IsCurrent(generation))
            {
                ApplyNotesPresentation();
            }
        }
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
                anchorNoteId = _notes[index].NoteId;
                anchorOffset = top;
            }

            if (_notes[index].NoteId == selectedNoteId)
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
                    && _notes.FirstOrDefault(note => note.NoteId == targetId) is { } target)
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
                    && _notes.FirstOrDefault(note => note.NoteId == selectedId) is { } selected)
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

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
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
        var dangerBrush = (System.Windows.Media.Brush)FindResource("PimDangerBrush");
        var primaryBrush = (System.Windows.Media.Brush)FindResource("PimPrimaryBrush");
        var textBrush = (System.Windows.Media.Brush)FindResource("PimTextBrush");
        var borderBrush = (System.Windows.Media.Brush)FindResource("PimBorderBrush");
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
        NotesStatePanel.BorderBrush = isError ? dangerBrush : borderBrush;
        NotesStateTitleText.Foreground = isError ? dangerBrush : textBrush;
        NotesStateIconText.Foreground = isError ? dangerBrush : primaryBrush;
        NotesLoadingBar.Visibility = presentation.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
        NotesStateCreateButton.Visibility =
            presentation.ShowCreateAction ? Visibility.Visible : Visibility.Collapsed;
        NotesStateClearSearchButton.Visibility =
            presentation.ShowClearSearchAction ? Visibility.Visible : Visibility.Collapsed;
        NotesStateRetryButton.Visibility =
            presentation.ShowRetryAction ? Visibility.Visible : Visibility.Collapsed;
        NotesStateTitleText.Text = presentation.Title;
        NotesStateDetailText.Text = presentation.Detail;
        NotesInlineErrorText.Text = _library.Error ?? presentation.Detail;
        NotesStateIconText.Text = presentation.State switch
        {
            NativeNoteLibraryState.Loading => "…",
            NativeNoteLibraryState.EmptySearch => "⌕",
            NativeNoteLibraryState.Error => "!",
            _ => "✎",
        };
    }

    private void UpdateMaterials(bool rebuildFlow = true)
    {
        if (_current is null)
        {
            MaterialsText.Text = "固定材料版本 · 尚无材料";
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

        var recordings = _current.Materials
            .Where(item => item.Kind is LocalNoteMaterialKind.Recording or LocalNoteMaterialKind.RecordingSegment)
            .Select(item => item.RecordingId ?? item.MaterialId)
            .Distinct()
            .Count();
        var photos = _current.Materials.Count(item => item.Kind == LocalNoteMaterialKind.Photo);
        var handwriting = _current.Materials.Count(item => item.Kind == LocalNoteMaterialKind.Handwriting);
        MaterialsText.Text = $"固定版本 {_current.CurrentVersionId.ToString("N")[..8]} · 照片 {photos} · 手写 {handwriting} · 音频 {recordings}";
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
            var recordingTitle = _notes.FirstOrDefault(note => note.NoteId == recordingNoteId)?.Title;
            ReturnToRecordingButton.Content = recordingTitle is { Length: > 0 }
                ? $"返回录音：{recordingTitle}"
                : "返回正在录音的笔记";
        }
        FinishButton.IsEnabled = canEdit && !readOnly;
        CloudPanelToggleButton.IsEnabled = canEdit;
        NotesList.IsEnabled = canInteract;
        SearchBox.IsEnabled = canInteract;
        NewNoteButton.IsEnabled = canInteract;
        LibraryToggleButton.IsEnabled = canInteract;
        DocumentFlowPanel.IsEnabled = canInteract;
        MaterialsList.IsEnabled = canInteract;
        CloudPanel.IsEnabled = canInteract && !PayloadReceiptInFlight;
        UpdateDeleteHandwritingButtonState();
    }

    private void SetDocumentFlow(string markdown)
    {
        if (_current is null)
        {
            _flow = null;
            _flowTexts.Clear();
            _flowEditors.Clear();
            _inlineHandwritingSessions.Clear();
            _inlineHandwritingSessionNoteId = null;
            _selectedInlineHandwritingMaterialId = null;
            DocumentFlowPanel.Children.Clear();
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
                    ? $"无法定位材料标记 {id.ToString("N")[..8]}；材料可能已被旧版本移除。"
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
            Margin = new Thickness(0, 6, 0, 12),
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = (System.Windows.Media.Brush)FindResource("PimBorderBrush"),
            Background = (System.Windows.Media.Brush)FindResource("PimMutedSurfaceBrush"),
            Tag = material,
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
                Text = $"手写预览暂不可用：{ex.Message}。原稿与材料索引仍保留。",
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
                        "手写预览已不在当前固定版本中；尺寸未写入。");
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

                await RefreshVersionsAsync(
                    _current.NoteId,
                    _current.CurrentVersionId,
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
                    "手写尺寸撤销未保存；当前固定版本未修改",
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

            ShowFailure("手写尺寸撤销未保存；当前固定版本未修改", ex);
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
            ShowFailure("无法在正文中打开手写笔迹；原版本未修改", ex);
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
            + $"listSelected={(NotesList.SelectedItem as LocalNoteSummary)?.NoteId}; "
            + $"restores={_selectionRestoreAttempts}; restoreIndex={_lastSelectionRestoreIndex}; "
            + $"restoreTarget={_lastSelectionRestoreTarget}; "
            + $"noteIds={string.Join(",", _notes.Select(note => note.NoteId))}; "
            + $"itemIds={string.Join(",", NotesList.Items.Cast<object>()
                .OfType<LocalNoteSummary>()
                .Select(note => note.NoteId))}; "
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
                ShowFailure("正文内手写保存失败；原固定版本未修改", ex);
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
                "当前笔记、固定版本或账号已变化；未写入手写，请重新打开后再编辑。");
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

                await RefreshVersionsAsync(
                    _current.NoteId,
                    _current.CurrentVersionId,
                    () => IsHandwritingFenceCurrent(savedFence));
                if (!IsHandwritingFenceCurrent(savedFence))
                {
                    return;
                }

                SaveStateText.Text = "手写已作为正文内材料保存为新的固定版本";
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

            SetMarkdownWithInsertedMarkers([material.MaterialId]);
            await SavePendingCoreAsync();
        }
        finally
        {
            lease.ExitSerialized();
            lease.Dispose();
        }
    }

    private void SetMarkdownWithInsertedMarkers(IEnumerable<Guid> materialIds)
    {
        var markdown = GetDocumentMarkdown();
        var caret = GetActiveDocumentOffset();
        var insertion = _current is { } current
            ? NativeNoteDocumentLayout.InsertMarkers(
                markdown,
                caret,
                current.Materials,
                materialIds)
            : NativeNoteDocumentLayout.InsertMarkers(
                markdown,
                caret,
                materialIds);
        if (string.Equals(insertion.Markdown, markdown, StringComparison.Ordinal))
        {
            return;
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
        EditorStatePanel.Visibility = Visibility.Visible;
        EditorStateProgress.Visibility = Visibility.Collapsed;
        EditorStateTitleText.Text = "从一页空白开始";
        EditorStateTitleText.Foreground =
            (System.Windows.Media.Brush)FindResource("PimTextBrush");
        EditorStateDetailText.Text = "新建一篇笔记，正文、照片、手写和录音都会先保存在本机。";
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
        EditorStatePanel.Visibility = Visibility.Collapsed;
        ApplyEditorInteractionState();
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
        => ApplyResponsiveLayout();

    private void OnToggleLibrary(object sender, RoutedEventArgs e)
    {
        if (_finishing)
        {
            return;
        }

        _layout.ToggleLibrary();
        ApplyResponsiveLayout();
    }

    private void OnToggleCloudPanel(object sender, RoutedEventArgs e)
    {
        if (_current is null || _finishing)
        {
            return;
        }

        _layout.ToggleCloud(noteAvailable: true);
        ApplyResponsiveLayout();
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
        CloudPanelToggleButton.Content = layout.CloudVisible ? "隐藏版本与云端" : "版本与云端";
    }

    private void ShowEmptyEditor()
    {
        _cloudUi.BeginNoteSelection();
        _cloudUi.BeginArtifactSelection();
        Interlocked.Increment(ref _taskSourceSelectionGeneration);
        _loadedTaskSourceFence = null;
        _loading = true;
        _current = null;
        _flow = null;
        _flowTexts.Clear();
        _flowEditors.Clear();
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
        CloudPanelToggleButton.Content = "版本与云端";
        _loading = false;
        MaterialsText.Text = "选择或新建笔记以开始";
        _materialBinding.Bind([]);
        VersionsBox.ItemsSource = null;
        CloudVersionsList.ItemsSource = null;
        CloudArtifactsList.ItemsSource = null;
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
            ShowNotice("正在结束并保存本机固定版本，请稍候再关闭窗口。");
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
        Interlocked.Increment(ref _processingStatusGeneration);
        _saveTimer.Stop();
        _notesRefreshCancellation?.Cancel();
        _recording.StateChanged -= OnRecordingStateChanged;
    }

    private async void OnRestoreVersion(object sender, RoutedEventArgs e)
    {
        if (_current is null || VersionsBox.SelectedItem is not LocalNoteVersionRow selected)
        {
            MessageBox.Show(this, "请先选择要恢复的固定版本。", "PIM 笔记", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (selected.VersionId == _current.CurrentVersionId)
        {
            MessageBox.Show(this, "所选版本已经是当前固定版本。", "PIM 笔记", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(
                this,
                $"恢复固定版本 {selected.VersionId.ToString("N")[..8]}？\n\n这会新建一个固定版本，不会删除后续版本。",
                "恢复历史版本",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            var noteId = _current.NoteId;
            var versionId = selected.VersionId;
            await TryRunNoteOperationAsync(
                async () =>
                {
                    if (!await SavePendingCoreAsync()
                        || _current?.NoteId != noteId)
                    {
                        return;
                    }

                    _current = await _store.RestoreVersionAsync(noteId, versionId);
                    _loading = true;
                    TitleBox.Text = _current.Title;
                    SetDocumentFlow(_current.Markdown);
                    _loading = false;
                    UpdateMaterials();
                    await RefreshNotesAsync(SearchBox.Text);
                    await RefreshVersionsAsync(_current.NoteId, _current.CurrentVersionId);
                    SaveStateText.Text = "历史正文与材料引用已恢复为一个新的固定版本";
                },
                "正在结束并保存当前笔记，历史版本未恢复。");
        }
        catch (Exception ex)
        {
            ShowFailure("恢复固定版本失败；当前版本未切换", ex);
        }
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

    private async Task RefreshVersionsAsync(Guid noteId, Guid currentVersionId, Func<bool>? applyGuard = null)
    {
        var versions = await _store.ListVersionsAsync(noteId);
        if (applyGuard is not null && !applyGuard())
        {
            return;
        }

        var rows = versions
            .Select(version => new LocalNoteVersionRow(
                version.VersionId,
                $"{version.CreatedAt.ToLocalTime():MM-dd HH:mm} · {ReasonLabel(version.Reason)} · {version.VersionId.ToString("N")[..8]}"))
            .ToArray();
        VersionsBox.ItemsSource = rows;
        VersionsBox.SelectedItem = rows.FirstOrDefault(row => row.VersionId == currentVersionId);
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
                $"仅将当前固定版本 {_current.CurrentVersionId.ToString("N")[..8]} 上传到已登录服务器？\n\n"
                + "包含当前正文、照片、手写预览与可编辑笔迹、WAV 录音；不会启动付费模型。",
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
            CloudStatusText.Text = "云端上传未完成；本机固定版本未修改。";
            ShowFailure("上传当前固定版本失败", ex);
        }
    }

    private async Task<CloudNoteMaterialSyncResult> UploadCurrentVersionCoreAsync()
    {
        if (!await SavePendingCoreAsync() || _current is null)
        {
            throw new InvalidOperationException("当前笔记没有可上传的固定版本。");
        }

        CloudStatusText.Text = "正在校验并上传当前固定版本…";
        var result = await _cloud.UploadVersionAsync(
            _current.NoteId,
            _current.CurrentVersionId,
            userConfirmedStorage: true);
        CloudStatusText.Text = (result.Upload.HasConflict
            ? $"已上传 {result.Upload.VersionId[..8]}，但服务器当前版本已被另一端更新；双方版本均保留。"
            : $"已上传并完成固定版本 {result.Upload.VersionId[..8]}。")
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
                "正在结束并保存当前笔记，云端版本未刷新。");
        }
        catch (Exception ex)
        {
            ShowFailure("读取云端固定版本失败", ex);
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
                    NotesList.SelectedItem = _notes.FirstOrDefault(
                        item => item.NoteId == noteId);
                },
                "正在结束并保存当前笔记，云端来源切换未生效。");
        }
        catch (Exception ex)
        {
            ShowFailure("打开云端来源失败", ex);
        }
    }

    private async Task RefreshCloudVersionsAsync(bool showErrors, long? expectedSelectionGeneration = null)
    {
        if (_current is null)
        {
            CloudVersionsList.ItemsSource = null;
            return;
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
                return;
            }

            var rows = versions
                .Select(version => new CloudVersionRow(
                    version,
                    $"{VersionFlags(version)} {version.Phase} · {version.VersionId[..8]} · "
                    + $"{version.CreatedAt.ToLocalTime():MM-dd HH:mm}"))
                .ToArray();
            CloudVersionsList.ItemsSource = rows;
            _refreshingCloudVersions = true;
            try
            {
                CloudVersionsList.SelectedItem = rows.FirstOrDefault(row => row.Version.IsCurrent)
                    ?? rows.FirstOrDefault();
            }
            finally
            {
                _refreshingCloudVersions = false;
            }
            CloudStatusText.Text = _cloud.IsAvailable
                ? $"服务器共有 {rows.Length} 个固定材料版本。上传不会自动启动模型。"
                : "当前未登录；本机笔记仍可离线编辑和录音。";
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
                    return;
                }

                if (cleanup is not null
                    && cleanup.Outcome is LocalNotePayloadCleanupOutcome.Cleaned
                        or LocalNotePayloadCleanupOutcome.PartlyCleaned)
                {
                    await ReloadCurrentAfterPayloadChangeAsync(cleanup);
                    CloudStatusText.Text += " " + DescribeCleanup(cleanup);
                }
            }
            catch (Exception)
            {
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
                return;
            }

            CloudVersionsList.ItemsSource = null;
            CloudStatusText.Text = "云端版本暂不可用；本机固定版本不受影响。";
            if (showErrors)
            {
                ShowFailure("读取云端固定版本失败", ex);
            }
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
                    : "当前笔记尚无已上传固定材料版本；上传后可读取服务端处理状态。");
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
                            : "账号、笔记或版本已切换；请重新选择笔记后再刷新。");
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

        if (CloudVersionsList.SelectedItem is not CloudVersionRow row
            || !Guid.TryParse(row.Version.NoteId, out var noteId)
            || !Guid.TryParse(row.Version.VersionId, out var versionId))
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

    private async void OnCloudVersionSelected(object sender, SelectionChangedEventArgs e)
    {
        if (CloudVersionsList.SelectedItem is not CloudVersionRow row)
        {
            PromoteCloudVersionButton.IsEnabled = false;
            if (!_refreshingCloudVersions)
            {
                await RefreshProcessingStatusAsync(showErrors: false);
            }
            return;
        }

        PromoteCloudVersionButton.IsEnabled = !row.Version.IsCurrent;
        CloudStatusText.Text = row.Version.HasConflict
            ? $"版本 {row.Version.VersionId[..8]} 与当前 Head 分叉；服务器保留双方内容。"
            : row.Version.IsCurrent
                ? $"版本 {row.Version.VersionId[..8]} 是服务器当前固定版本。"
                : $"版本 {row.Version.VersionId[..8]} 是历史固定版本。";
        if (!_refreshingCloudVersions)
        {
            await RefreshProcessingStatusAsync(showErrors: false);
        }
    }

    private async void OnPromoteCloudVersion(object sender, RoutedEventArgs e)
    {
        if (_current is null
            || CloudVersionsList.SelectedItem is not CloudVersionRow selected
            || selected.Version.IsCurrent)
        {
            return;
        }

        var current = (CloudVersionsList.ItemsSource as IEnumerable<CloudVersionRow>)?
            .FirstOrDefault(row => row.Version.IsCurrent);
        if (MessageBox.Show(
                this,
                $"把服务器版本 {selected.Version.VersionId[..8]} 设为该笔记当前版本？\n\n"
                + "不会删除冲突版本或本机固定版本。",
                "解决云端版本冲突",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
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

                    var promoted = await _cloud.PromoteVersionAsync(
                        _current.NoteId,
                        Guid.Parse(selected.Version.VersionId),
                        current is null ? null : Guid.Parse(current.Version.VersionId));
                    var cleanupText = string.Empty;
                    try
                    {
                        var cleanup = await _cloud.ReconfirmResolvedVersionAsync(
                            _current.NoteId,
                            Guid.Parse(selected.Version.VersionId));
                        cleanupText = " " + DescribeCleanup(cleanup);
                        await ReloadCurrentAfterPayloadChangeAsync(cleanup);
                    }
                    catch (Exception ex)
                    {
                        cleanupText = " 本机清理核对失败，本机原件保留：" + ex.Message;
                    }

                    CloudStatusText.Text = $"服务器当前版本已切换为 {promoted.VersionId[..8]}。"
                        + cleanupText;
                    await RefreshCloudVersionsAsync(showErrors: false);
                    await RefreshProcessingStatusAsync(showErrors: false);
                }),
                "正在结束并保存当前笔记，云端当前版本未切换。");
        }
        catch (Exception ex)
        {
            ShowFailure("切换云端当前版本失败；服务器版本未删除", ex);
        }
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

        var cleanup = await _cloud.ReconcileResolvedCleanupAsync(_current.NoteId);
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

        _current = await _store.LoadAsync(_current.NoteId);
        ApplyEditorInteractionState();
        SaveStateText.Text = cleanup.IndexRepairPending
            ? "本机材料副本已按实际结果清理；清理索引待修复，重开或重试核对可继续"
            : cleanup.Outcome == LocalNotePayloadCleanupOutcome.Cleaned
                ? "本机材料副本已清理；索引与云端版本身份保留"
                : "部分本机材料副本已清理；保留项仍可查看";
    }

    private static string DescribeCleanup(LocalNotePayloadCleanupResult cleanup)
    {
        return cleanup.Outcome switch
        {
            LocalNotePayloadCleanupOutcome.Cleaned =>
                cleanup.IndexRepairPending
                    ? $"本机对应材料副本已按实际结果清理（释放 {cleanup.ReleasedBytes:N0} 字节），但清理索引待修复；重开或重试核对可继续。"
                    : $"本机对应材料副本已清理（释放 {cleanup.ReleasedBytes:N0} 字节），索引与云端版本身份保留。",
            LocalNotePayloadCleanupOutcome.PartlyCleaned =>
                $"部分本机材料副本已清理（释放 {cleanup.ReleasedBytes:N0} 字节）：{cleanup.Reason}",
            LocalNotePayloadCleanupOutcome.AlreadyCleaned =>
                "该版本的本机材料副本此前已清理。",
            LocalNotePayloadCleanupOutcome.Retained =>
                cleanup.Reason,
            _ => "该版本没有本机材料文件需要清理。",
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
            CloudArtifactsList.ItemsSource = null;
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

            var rows = artifacts
                .SelectMany(artifact => artifact.Versions.Select(version =>
                    new CloudArtifactRow(
                        artifact,
                        version,
                        $"{ArtifactLabel(artifact.Kind)} · {ResultFlags(version)} · "
                        + $"{version.Author} · {version.CreatedAt.ToLocalTime():MM-dd HH:mm} · "
                        + version.ContentSha256[..8])))
                .OrderByDescending(row => row.Version.CreatedAt)
                .ToArray();
            _cloudUi.ClearDraft();
            _refreshingCloudResults = true;
            try
            {
                CloudArtifactsList.ItemsSource = rows;
                CloudArtifactsList.SelectedItem = rows.FirstOrDefault(row => row.Version.IsHead)
                    ?? rows.FirstOrDefault();
            }
            finally
            {
                _refreshingCloudResults = false;
            }

            if (rows.Length == 0)
            {
                Interlocked.Increment(ref _taskSourceSelectionGeneration);
                _loadedTaskSourceFence = null;
                _selectedArtifact = null;
                _selectedDerivedVersion = null;
                _selectedDerivedVersionSummary = null;
                _loadingCloudResult = true;
                CloudResultBox.Text = string.Empty;
                _loadingCloudResult = false;
                _cloudUi.ClearDraft();
            }

            CloudResultStateText.Text = rows.Length == 0
                ? "服务器暂无记录或分析结果；只读页不会启动 ASR/模型。"
                : $"共 {rows.Length} 个结果版本；可查看历史、保存人工修订或切回历史版本。";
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

            CloudArtifactsList.ItemsSource = null;
            CloudResultStateText.Text = "云端结果暂不可用。";
            if (showErrors)
            {
                ShowFailure("读取云端结果失败", ex);
            }
        }
    }

    private async void OnCloudArtifactSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_restoringCloudSelection)
        {
            _restoringCloudSelection = false;
            return;
        }

        var artifactGeneration = _cloudUi.BeginArtifactSelection();
        var selectionGeneration = _cloudUi.NoteGeneration;
        if (CloudArtifactsList.SelectedItem is not CloudArtifactRow row)
        {
            Interlocked.Increment(ref _taskSourceSelectionGeneration);
            _loadedTaskSourceFence = null;
            _selectedArtifact = null;
            _selectedDerivedVersion = null;
            _selectedDerivedVersionSummary = null;
            return;
        }

        if (_cloudUi.IsDraftDirty
            && !_refreshingCloudResults
            && !ConfirmDiscardCloudDraft("切换云端结果版本"))
        {
            var priorSelection = (CloudArtifactsList.ItemsSource as IEnumerable<CloudArtifactRow>)?
                .FirstOrDefault(candidate =>
                    candidate.Artifact.ArtifactId == _selectedArtifact?.ArtifactId
                    && candidate.Version.VersionId == _selectedDerivedVersion?.VersionId);
            RestoreCloudSelection(priorSelection);
            return;
        }

        var sourceSelectionGeneration = Interlocked.Increment(ref _taskSourceSelectionGeneration);
        _loadedTaskSourceFence = null;
        var previousSelection = (CloudArtifactsList.ItemsSource as IEnumerable<CloudArtifactRow>)?
            .FirstOrDefault(candidate =>
                candidate.Artifact.ArtifactId == _selectedArtifact?.ArtifactId
                && candidate.Version.VersionId == _selectedDerivedVersion?.VersionId);
        var noteId = _current?.NoteId;
        var accountScope = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        var draftGeneration = _cloudUi.DraftGeneration;
        CloudResultBox.IsEnabled = false;
        try
        {
            CloudResultStateText.Text = "正在读取结果版本…";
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
                || !ReferenceEquals(CloudArtifactsList.SelectedItem, row))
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
                $"{ArtifactLabel(version.Kind)} · {version.Author} · {version.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} · "
                + (version.IsHead ? "当前 Head" : "历史版本")
                + (version.HasConflict ? " · 有冲突" : string.Empty);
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

            RestoreCloudSelection(previousSelection);
            CloudResultStateText.Text = "读取所选结果失败；当前编辑内容未覆盖。";
            ShowFailure("读取云端结果版本失败", ex);
        }
        finally
        {
            if (_cloudUi.IsResultEditorCurrent(selectionGeneration, artifactGeneration))
            {
                CloudResultBox.IsEnabled = true;
            }
        }
    }

    private async void OnSaveCloudRevision(object sender, RoutedEventArgs e)
    {
        if (_current is null || _finishing)
        {
            return;
        }

        if (_selectedArtifact is null || _selectedDerivedVersion is null)
        {
            MessageBox.Show(this, "请先选择一个云端结果版本。", "PIM 云端结果", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(
                this,
                "把编辑框内容保存为新的 USER 人工修订？\n\n不会启动 ASR 或模型，也不会覆盖旧版本。",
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
                        ? "人工修订已保存为新版本，但当前 Head 已被另一端更新；双方版本均保留。"
                        : "人工修订已保存为新的不可变结果版本。";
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

    private async void OnSelectCloudResultVersion(object sender, RoutedEventArgs e)
    {
        if (_current is null || _finishing)
        {
            return;
        }

        if (_selectedArtifact is null
            || _selectedDerivedVersion is null
            || _selectedDerivedVersionSummary is null)
        {
            MessageBox.Show(this, "请先选择一个云端结果版本。", "PIM 云端结果", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_selectedDerivedVersionSummary.IsHead)
        {
            MessageBox.Show(this, "所选版本已经是结果当前版本。", "PIM 云端结果", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(
                this,
                $"把结果版本 {_selectedDerivedVersion.VersionId[..8]} 设为当前版本？\n\n旧版本仍保留。",
                "选择结果当前版本",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        var artifact = _selectedArtifact;
        var version = _selectedDerivedVersion;
        var selectionGeneration = _cloudUi.NoteGeneration;
        var artifactGeneration = _cloudUi.ArtifactGeneration;
        var noteId = _current?.NoteId;
        var accountScope = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        try
        {
            await TryRunNoteOperationAsync(
                async () =>
                {
                    _ = await _cloud.SelectDerivedVersionAsync(
                        Guid.Parse(artifact.ArtifactId),
                        Guid.Parse(version.VersionId),
                        artifact.Revision);
                    if (!IsCurrentCloudRequest(
                            selectionGeneration,
                            noteId,
                            accountScope,
                            accountGeneration)
                        || !_cloudUi.IsArtifactCurrent(artifactGeneration))
                    {
                        return;
                    }

                    CloudResultStateText.Text = "结果当前版本已切换。";
                    await RefreshCloudResultsAsync(showErrors: false, selectionGeneration);
                },
                "正在结束并保存当前笔记，结果当前版本未切换。");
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
                ShowFailure("切换结果当前版本失败；旧版本未删除", ex);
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
                "请先选择一个已加载的云端结果固定版本。",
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
            CloudResultStateText.Text = "请先登录云端账号，再从固定结果提取任务与日程。";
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
            CloudResultStateText.Text = "固定来源回执已过期或与当前账号/笔记/版本不匹配；请刷新并重新读取后再打开。";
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
                CloudResultStateText.Text = "账号或固定来源在打开前已变化；请刷新并重新读取来源。";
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

    private void RestoreCloudSelection(CloudArtifactRow? selection)
    {
        if (ReferenceEquals(CloudArtifactsList.SelectedItem, selection))
        {
            return;
        }

        _restoringCloudSelection = true;
        CloudArtifactsList.SelectedItem = selection;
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
            (NotesList.SelectedItem as LocalNoteSummary)?.NoteId);

    private bool IsSelectedNoteRequest(long generation, Guid noteId)
        => generation == _cloudUi.NoteGeneration
           && NotesList.SelectedItem is LocalNoteSummary selected
           && selected.NoteId == noteId;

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

    private static string ReasonLabel(LocalNoteCheckpointReason reason) => reason switch
    {
        LocalNoteCheckpointReason.Initial => "创建",
        LocalNoteCheckpointReason.ManualSave => "正文保存",
        LocalNoteCheckpointReason.Finished => "结束记录",
        LocalNoteCheckpointReason.MaterialAdded => "材料",
        LocalNoteCheckpointReason.RecordingAdded => "录音",
        LocalNoteCheckpointReason.ImportedPackage => "导入",
        _ => reason.ToString(),
    };

    private sealed record LocalNoteVersionRow(Guid VersionId, string Label);

    private sealed record CloudVersionRow(NoteMaterialUploadDto Version, string Label);

    private sealed record CloudArtifactRow(
        NoteDerivedArtifactDto Artifact,
        NoteDerivedVersionSummaryDto Version,
        string Label);

    private static string VersionFlags(NoteMaterialUploadDto version)
        => version.IsCurrent ? "[当前]" : version.HasConflict ? "[冲突]" : "[历史]";

    private static string ResultFlags(NoteDerivedVersionSummaryDto version)
        => version.IsHead ? "[当前]" : version.HasConflict ? "[冲突]" : "[历史]";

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
        NoticeDetailsText.Text = details ?? string.Empty;
        NoticeDetailsExpander.Visibility = string.IsNullOrWhiteSpace(details)
            ? Visibility.Collapsed
            : Visibility.Visible;
        NoticeDetailsExpander.IsExpanded = false;
        EditorNoticePanel.Visibility = Visibility.Visible;
    }
}
