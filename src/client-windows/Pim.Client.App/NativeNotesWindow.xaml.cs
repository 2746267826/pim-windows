using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

public partial class NativeNotesWindow : Window
{
    private readonly LocalNoteStore _store;
    private readonly WindowsRecordingService _recording;
    private readonly CloudNoteMaterialService _cloud;
    private readonly ApiClient _api;
    private readonly ObservableCollection<NativeNoteListRow> _notes = [];
    private readonly Dictionary<NativeNoteStatusCacheKey, NoteProcessingStatusDto> _noteStatusCache = [];
    private readonly Dictionary<Guid, UploadOperation> _uploadOperations = [];
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly CloudNotesUiState _cloudUi = new();
    private readonly HandwritingMaterialSelectionState _materialSelection = new();
    private readonly MaterialSelectionBinding _materialBinding;
    private LocalNoteDocument? _current;
    private bool _loading;
    private bool _closing;
    private bool _allowClose;
    private bool _closed;
    private bool _loadingCloudResult;
    private bool _restoringCloudSelection;
    private bool _refreshingCloudResults;
    private bool _refreshingCloudVersions;
    private NoteDerivedArtifactDto? _selectedArtifact;
    private NoteDerivedVersionDto? _selectedDerivedVersion;
    private NoteDerivedVersionSummaryDto? _selectedDerivedVersionSummary;
    private LoadedCloudArtifactFence? _loadedTaskSourceFence;
    private long _taskSourceSelectionGeneration;
    private long _processingStatusGeneration;
    private long _notesLoadGeneration;
    private NoteProcessingStatusTarget? _processingStatusTarget;
    private CancellationTokenSource? _noteStatusCts;
    private bool _notesBusy;
    private bool _hasLoadedNotes;
    private string? _notesReadError;
    private IReadOnlyList<LocalNoteReadFailure> _notesReadFailures = [];
    private string _lastNotesQuery = string.Empty;
    private int _notesStatusFailureCount;
    private Guid? _activeRecordingNoteId;
    private TimeSpan _activeRecordingElapsed;
    private Guid? _expandedNoteStatusId;

    public NativeNotesWindow()
    {
        InitializeComponent();
        _materialBinding = new MaterialSelectionBinding(MaterialsList, _materialSelection);
        _materialBinding.SelectionChanged += (_, _) => UpdateDeleteHandwritingButtonState();
        _store = App.Services.GetRequiredService<LocalNoteStore>();
        _recording = App.Services.GetRequiredService<WindowsRecordingService>();
        _cloud = App.Services.GetRequiredService<CloudNoteMaterialService>();
        _api = App.Services.GetRequiredService<ApiClient>();
        NotesList.ItemsSource = _notes;
        _saveTimer.Tick += OnSaveTimer;
        _recording.StateChanged += OnRecordingStateChanged;
        _api.ExternalScopeChanged += OnExternalScopeChanged;
        _cloud.UploadStateChanged += OnCloudUploadStateChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await RefreshNotesAsync();
            await RefreshCloudVersionsAsync(showErrors: false);
            if (_notes.Count > 0)
            {
                NotesList.SelectedIndex = 0;
            }
            else
            {
                ShowEmptyEditor();
            }

            if (_recording.IsRecording)
            {
                RecordButton.Content = "■ 停止并保存";
                OnRecordingStateChanged(
                    null,
                    new WindowsRecordingState(
                        true,
                        _recording.CurrentNoteId,
                        TimeSpan.Zero,
                        0,
                        null));
            }
        }
        catch (Exception ex)
        {
            ShowFailure("打开本机笔记库失败", ex);
        }
    }

    private async void OnNewNote(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!await SavePendingAsync())
            {
                return;
            }

            var note = await _store.CreateAsync();
            await RefreshNotesAsync();
            NotesList.SelectedItem = _notes.FirstOrDefault(row => row.Note.NoteId == note.NoteId);
        }
        catch (Exception ex)
        {
            ShowFailure("新建笔记失败", ex);
        }
    }

    private async void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded)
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

    private async void OnRetryNotes(object sender, RoutedEventArgs e)
    {
        _noteStatusCache.Clear();
        await RefreshNotesAsync(SearchBox.Text);
    }

    private async void OnRetryNoteRead(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NativeNoteListRow row }
            && row.Note.NoteId != Guid.Empty)
        {
            _noteStatusCache.Clear();
            var noteId = row.Note.NoteId;
            await RefreshNotesAsync(SearchBox.Text);
            if (!_closed)
            {
                NotesList.SelectedItem = FindNoteRow(noteId);
            }
        }
        else
        {
            await RefreshNotesAsync(SearchBox.Text);
        }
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

    private async void OnNoteSelected(object sender, SelectionChangedEventArgs e)
    {
        if (NotesList.SelectedItem is not NativeNoteListRow row || _loading)
        {
            return;
        }

        if (row.Presentation.IsReadFailure)
        {
            NotesStateText.Text = row.Presentation.ReadErrorText
                + " 当前版本没有切换；修复文件或重试读取后再打开。";
            NotesStatePanel.Visibility = Visibility.Visible;
            return;
        }

        var summary = row.Note;
        if (_current?.NoteId == summary.NoteId)
        {
            return;
        }

        var selectionGeneration = _cloudUi.BeginNoteSelection();
        var artifactGeneration = _cloudUi.BeginArtifactSelection();
        if (_cloudUi.IsDraftDirty && !ConfirmDiscardCloudDraft("切换笔记"))
        {
            _loading = true;
            NotesList.SelectedItem = FindNoteRow(_current?.NoteId);
            _loading = false;
            RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
            return;
        }

        try
        {
            if (!await SavePendingAsync())
            {
                _loading = true;
                NotesList.SelectedItem = FindNoteRow(_current?.NoteId);
                _loading = false;
                RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
                return;
            }

            var note = await _store.LoadAsync(summary.NoteId);
            if (!IsSelectedNoteRequest(selectionGeneration, summary.NoteId))
            {
                return;
            }

            _cloudUi.ClearDraft();
            CloudResultBox.IsEnabled = true;
            _loading = true;
            _current = note;
            TitleBox.IsEnabled = true;
            MarkdownBox.IsEnabled = true;
            TitleBox.Text = note.Title;
            MarkdownBox.Text = note.Markdown;
            UpdateMaterials();
            ResetProcessingStatus("正在读取服务端处理状态…");
            await RefreshVersionsAsync(note.NoteId, note.CurrentVersionId);
            if (IsCurrentNoteSelection(selectionGeneration, note.NoteId))
            {
                await RefreshCloudVersionsAsync(showErrors: false, selectionGeneration);
                await RefreshProcessingStatusAsync(showErrors: false, selectionGeneration);
                await RefreshCloudResultsAsync(showErrors: false, selectionGeneration);
            }
            SaveStateText.Text = "已加载固定版本";
        }
        catch (Exception ex)
        {
            if (selectionGeneration == _cloudUi.NoteGeneration)
            {
                _loading = true;
                NotesList.SelectedItem = FindNoteRow(_current?.NoteId);
                _loading = false;
                RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
                ShowFailure("打开笔记失败", ex);
            }
        }
        finally
        {
            if (selectionGeneration == _cloudUi.NoteGeneration)
            {
                _loading = false;
            }

            RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
        }
    }

    private void OnEditorChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || _current is null || _closing)
        {
            return;
        }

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
        if (_current is null)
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
        if (_current is null)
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
        if (!await SavePendingAsync())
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
            var imported = await _store.ImportAsync(dialog.FileName);
            await RefreshNotesAsync();
            NotesList.SelectedItem = FindNoteRow(imported.NoteId);
            SaveStateText.Text = $"已导入固定版本，{imported.Materials.Count} 项材料已校验 SHA-256";
        }
        catch (Exception ex)
        {
            ShowFailure("导入笔记包失败；原笔记库未切换", ex);
        }
    }

    private async void OnAddHandwriting(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            return;
        }

        var noteId = _current.NoteId;
        var noteGeneration = _cloudUi.NoteGeneration;
        var account = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        try
        {
            if (!await SavePendingAsync())
            {
                return;
            }

            if (!IsHandwritingSourceCurrent(noteId, noteGeneration, account, accountGeneration))
            {
                return;
            }

            var note = _current!;
            var fence = new HandwritingEditFence(note.NoteId, note.CurrentVersionId, noteGeneration, account, accountGeneration);

            var dialog = new HandwritingWindow { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Capture is null)
            {
                return;
            }

            if (!IsHandwritingFenceCurrent(fence))
            {
                return;
            }

            using var png = new MemoryStream(dialog.Capture.PngBytes, writable: false);
            var saved = await _store.AddHandwritingAsync(
                note.NoteId,
                png,
                dialog.Capture.VectorJson,
                $"手写 {DateTime.Now:MM-dd HHmmss}",
                dialog.Capture.Width,
                dialog.Capture.Height,
                expectedCurrentVersionId: fence.VersionId);
            if (!IsHandwritingFenceCurrent(fence))
            {
                return;
            }

            _current = saved;
            var savedFence = fence with { VersionId = saved.CurrentVersionId };
            UpdateMaterials();
            await RefreshNotesAsync(SearchBox.Text, () => IsHandwritingFenceCurrent(savedFence));
            if (!IsHandwritingFenceCurrent(savedFence))
            {
                return;
            }

            await RefreshVersionsAsync(saved.NoteId, saved.CurrentVersionId, () => IsHandwritingFenceCurrent(savedFence));
            if (!IsHandwritingFenceCurrent(savedFence))
            {
                return;
            }

            SaveStateText.Text = "手写墨迹与 PNG 已保存为新的固定版本";
        }
        catch (Exception ex)
        {
            if (IsHandwritingSourceCurrent(noteId, noteGeneration, account, accountGeneration))
            {
                ShowFailure("手写材料未能保存", ex);
            }
        }
    }

    private async void OnEditHandwriting(object sender, RoutedEventArgs e)
    {
        if (_current is null || MaterialsList.SelectedItem is not LocalNoteMaterial selected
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

        var noteId = _current.NoteId;
        var selectionGeneration = _cloudUi.NoteGeneration;
        var account = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        try
        {
            if (!await SavePendingAsync()
                || !IsHandwritingSourceCurrent(noteId, selectionGeneration, account, accountGeneration)
                || MaterialsList.SelectedItem is not LocalNoteMaterial currentSelection
                || currentSelection.MaterialId != selected.MaterialId)
            {
                return;
            }

            var note = _current!;
            var fence = new HandwritingEditFence(note.NoteId, note.CurrentVersionId, selectionGeneration, account, accountGeneration);
            var versionFiles = await _store.ResolveVersionMaterialsAsync(note.NoteId, note.CurrentVersionId);
            if (!IsHandwritingFenceCurrent(fence))
            {
                return;
            }

            var previewFile = versionFiles.SingleOrDefault(file => file.Material.MaterialId == selected.MaterialId);
            if (previewFile is null || previewFile.Material.Kind != LocalNoteMaterialKind.Handwriting)
            {
                throw new InvalidDataException("所选手写预览不属于当前固定版本。");
            }

            var sourceMaterial = LocalInkMaterialPairing.ResolveSource(
                previewFile.Material.MaterialId,
                versionFiles.Select(file => file.Material).ToArray());
            var sourceFile = versionFiles.Single(file => file.Material.MaterialId == sourceMaterial.MaterialId);
            var previewStem = RemoveMaterialExtension(previewFile.Material.DisplayName, ".png");

            await VerifyMaterialAsync(previewFile, 64L * 1024 * 1024);
            if (!IsHandwritingFenceCurrent(fence)
                || MaterialsList.SelectedItem is not LocalNoteMaterial verifiedSelection
                || verifiedSelection.MaterialId != selected.MaterialId)
            {
                return;
            }

            var vectorBytes = await ReadVerifiedMaterialAsync(sourceFile, LocalInkDocumentCodec.MaxDocumentBytes);
            var ink = LocalInkDocumentCodec.Parse(new UTF8Encoding(false, true).GetString(vectorBytes));
            if (sourceMaterial.Width != ink.Width || sourceMaterial.Height != ink.Height
                || previewFile.Material.Width != ink.Width || previewFile.Material.Height != ink.Height)
            {
                throw new InvalidDataException("手写源尺寸与材料清单不一致。");
            }

            if (!IsHandwritingFenceCurrent(fence)
                || MaterialsList.SelectedItem is not LocalNoteMaterial currentSourceSelection
                || currentSourceSelection.MaterialId != selected.MaterialId)
            {
                return;
            }

            var dialog = new HandwritingWindow(ink) { Owner = this, Title = "编辑手写材料" };
            if (dialog.ShowDialog() != true || dialog.Capture is null)
            {
                return;
            }

            if (!IsHandwritingFenceCurrent(fence)
                || MaterialsList.SelectedItem is not LocalNoteMaterial stillSelected
                || stillSelected.MaterialId != selected.MaterialId)
            {
                return;
            }

            using var png = new MemoryStream(dialog.Capture.PngBytes, writable: false);
            var saved = await _store.AddHandwritingAsync(
                note.NoteId, png, dialog.Capture.VectorJson, previewStem,
                dialog.Capture.Width, dialog.Capture.Height, expectedCurrentVersionId: fence.VersionId);
            if (!IsHandwritingFenceCurrent(fence))
            {
                return;
            }

            _current = saved;
            var savedFence = fence with { VersionId = saved.CurrentVersionId };
            UpdateMaterials();
            await RefreshNotesAsync(SearchBox.Text, () => IsHandwritingFenceCurrent(savedFence));
            if (!IsHandwritingFenceCurrent(savedFence))
            {
                return;
            }

            await RefreshVersionsAsync(saved.NoteId, saved.CurrentVersionId, () => IsHandwritingFenceCurrent(savedFence));
            if (!IsHandwritingFenceCurrent(savedFence))
            {
                return;
            }

            SaveStateText.Text = "已将编辑后的笔迹追加为新固定版本；原材料仍保留";
        }
        catch (Exception ex)
        {
            if (IsHandwritingSourceCurrent(noteId, selectionGeneration, account, accountGeneration))
            {
                ShowFailure("手写材料未能重新打开或保存；原固定版本未修改", ex);
            }
        }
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

        var noteId = _current.NoteId;
        var selectionGeneration = _cloudUi.NoteGeneration;
        var account = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        var previewMaterialId = selected.MaterialId;
        var sourceMaterialId = source.MaterialId;
        var selectionFence = _materialSelection.Capture(previewMaterialId);
        var deleteCommitted = false;
        try
        {
            if (!await SavePendingAsync())
            {
                SaveStateText.Text = "正文保存失败，手写删除未执行；当前固定版本仍保留所选材料";
                return;
            }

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

            var note = _current!;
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

            await RefreshVersionsAsync(saved.NoteId, saved.CurrentVersionId, () => IsHandwritingFenceCurrent(savedFence));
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

    private static string RemoveMaterialExtension(string value, string extension)
        => value.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? value[..^extension.Length]
            : value;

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

    private static async Task VerifyMaterialAsync(LocalNoteMaterialFile file, long maxBytes)
    {
        var material = file.Material;
        if (material.Length is <= 0 || material.Length > maxBytes)
        {
            throw new InvalidDataException($"预览材料超过安全校验上限：{material.DisplayName}");
        }

        await using var stream = new FileStream(
            file.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != material.Length)
        {
            throw new InvalidDataException($"预览长度与固定清单不一致：{material.DisplayName}");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer)) != 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"预览材料超过安全校验上限：{material.DisplayName}");
            }

            hash.AppendData(buffer, 0, read);
        }

        var digest = Convert.ToHexString(hash.GetHashAndReset());
        if (total != material.Length
            || !string.Equals(digest, material.ContentSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"预览摘要校验失败：{material.DisplayName}");
        }
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            return;
        }

        if (!await SavePendingAsync())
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
            var result = await _store.ExportAsync(_current.NoteId, _current.CurrentVersionId, dialog.FileName);
            MessageBox.Show(
                $"已导出固定版本，包含 {result.Materials.Count} 项材料。\nSHA-256：{result.Sha256}",
                "笔记包已导出",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ShowFailure("导出失败；原笔记与材料未修改", ex);
        }
    }

    private async void OnToggleRecording(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            MessageBox.Show(this, "请先选择或新建笔记。", "PIM 笔记", MessageBoxButton.OK, MessageBoxImage.Information);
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

        try
        {
            if (_recording.IsRecording)
            {
                var recording = await _recording.StopAsync();
                if (recording is null)
                {
                    SaveStateText.Text = "录音没有产生可用音频文件";
                    return;
                }

                if (_current.NoteId == recording.NoteId)
                {
                    _current = recording.Note;
                    _loading = true;
                    TitleBox.Text = _current.Title;
                    MarkdownBox.Text = _current.Markdown;
                    _loading = false;
                }
                else
                {
                    await RefreshNotesAsync();
                    var recordingNote = FindNoteRow(recording.NoteId);
                    if (recordingNote is not null)
                    {
                        _current = await _store.LoadAsync(recording.NoteId);
                        _loading = true;
                        NotesList.SelectedItem = recordingNote;
                        TitleBox.Text = _current.Title;
                        MarkdownBox.Text = _current.Markdown;
                        _loading = false;
                    }

                    MessageBox.Show(
                        this,
                        "录音已保存到开始时绑定的另一篇笔记。窗口已切换到该笔记所在列表项。",
                        "录音已保存",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }

                UpdateMaterials();
                RecordingStatusText.Text = $"已保存 {recording.Wave.Duration:mm\\:ss} 原始 WAV 到固定材料版本";
                SaveStateText.Text = "录音原始 WAV 已保存；云端尚未提交";
                await RefreshNotesAsync(SearchBox.Text);
                await RefreshVersionsAsync(_current.NoteId, _current.CurrentVersionId);
                return;
            }

            if (!await SavePendingAsync())
            {
                return;
            }

            await _recording.StartAsync(_current.NoteId);
            RecordButton.Content = "■ 停止并保存";
        }
        catch (Exception ex)
        {
            RecordingStatusText.Text = "录音未开始";
            ShowFailure("主动录音失败", ex);
        }
    }

    private void OnRecordingStateChanged(object? sender, WindowsRecordingState state)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (state.IsRecording)
            {
                _activeRecordingNoteId = state.NoteId ?? _recording.CurrentNoteId;
                _activeRecordingElapsed = state.Elapsed;
                FindNoteRow(_activeRecordingNoteId)?.SetRecording(true, state.Elapsed);
                RecordingStatusText.Text = $"录音中 {state.Elapsed:mm\\:ss} · 实际输入峰值 {state.PeakLevel:P0}";
                RecordButton.IsEnabled = true;
                return;
            }

            _activeRecordingNoteId = null;
            _activeRecordingElapsed = default;
            foreach (var row in _notes)
            {
                row.SetRecording(false, default);
            }

            if (RecordButton is not null)
            {
                RecordButton.Content = "● 开始录音";
            }

            if (state.Error is not null)
            {
                RecordingStatusText.Text = state.Error;
            }

            if (RecordButton is not null)
            {
                RecordButton.IsEnabled = _current is null || !_current.IsServerSourceReadOnly;
            }
        });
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

    private async Task ImportFilesAsync(IReadOnlyList<string> paths, LocalNoteMaterialKind kind)
    {
        try
        {
            if (!await SavePendingAsync())
            {
                return;
            }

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

            UpdateMaterials();
            await RefreshNotesAsync(SearchBox.Text);
            await RefreshVersionsAsync(_current.NoteId, _current.CurrentVersionId);
            SaveStateText.Text = "材料已保存为新的固定版本";
        }
        catch (Exception ex)
        {
            ShowFailure("材料未能完整保存", ex);
        }
    }

    private async Task<bool> SavePendingAsync()
    {
        _saveTimer.Stop();
        if (_current is null || _loading)
        {
            return true;
        }

        var title = TitleBox.Text;
        var markdown = MarkdownBox.Text;
        if (string.Equals(_current.Title, title, StringComparison.Ordinal)
            && string.Equals(_current.Markdown, markdown, StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            _current = await _store.SaveAsync(_current.NoteId, title, markdown);
            UpdateMaterials();
            SaveStateText.Text = "已保存为新的固定版本";
            await RefreshNotesAsync(SearchBox.Text);
            await RefreshVersionsAsync(_current.NoteId, _current.CurrentVersionId);
            return true;
        }
        catch (Exception ex)
        {
            SaveStateText.Text = "保存失败，当前正文仍保留在窗口中";
            ShowFailure("本机自动保存失败", ex);
            return false;
        }
    }

    private async Task RefreshNotesAsync(string? query = null, Func<bool>? applyGuard = null)
    {
        var normalizedQuery = query ?? string.Empty;
        var listGeneration = Interlocked.Increment(ref _notesLoadGeneration);
        CancelNoteStatusLoading();
        var selectedId = (NotesList.SelectedItem as NativeNoteListRow)?.Note.NoteId
            ?? _current?.NoteId;
        var account = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;
        _lastNotesQuery = normalizedQuery;
        _notesBusy = true;
        UpdateNotesState();
        try
        {
            LocalNoteListResult listResult;
            try
            {
                listResult = await _store.ListWithFailuresAsync(
                    normalizedQuery.Length == 0 ? null : normalizedQuery,
                    SelectedNoteSort);
            }
            catch (Exception ex)
            {
                if (!IsNotesListContextCurrent(listGeneration, account, accountGeneration)
                    || applyGuard is not null && !applyGuard())
                {
                    return;
                }

                _notesBusy = false;
                _notesReadError = $"读取本机笔记失败：{FriendlyStatusError(ex)}";
                _notesReadFailures = [];
                UpdateNotesState();
                return;
            }

            if (applyGuard is not null && !applyGuard()
                || !IsNotesListContextCurrent(listGeneration, account, accountGeneration))
            {
                return;
            }

            IReadOnlyList<LocalNoteCloudBinding> bindings = [];
            var bindingDataAvailable = true;
            string? bindingError = null;
            if (account is not null)
            {
                try
                {
                    bindings = await _store.ListCloudBindingsAsync(
                        account.ServerUrl,
                        account.AccountId);
                }
                catch (Exception ex)
                {
                    if (!IsNotesListContextCurrent(listGeneration, account, accountGeneration))
                    {
                        return;
                    }

                    bindingDataAvailable = false;
                    bindingError = FriendlyStatusError(ex);
                }
            }

            if (applyGuard is not null && !applyGuard()
                || !IsNotesListContextCurrent(listGeneration, account, accountGeneration))
            {
                return;
            }

            var bindingByNote = bindings
                .GroupBy(binding => binding.NoteId)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(binding => binding.UpdatedAt).First());
            var rows = listResult.Notes.Select(summary =>
            {
                LocalNoteCloudBinding? binding = null;
                if (summary.NoteId != Guid.Empty)
                {
                    bindingByNote.TryGetValue(summary.NoteId, out binding);
                }
                var isRecording = _activeRecordingNoteId == summary.NoteId;
                var isUploadActive = summary.NoteId != Guid.Empty
                    && _uploadOperations.ContainsKey(summary.NoteId);
                var row = new NativeNoteListRow(
                    summary,
                    binding,
                    account is not null,
                    bindingDataAvailable,
                    isRecording,
                    isRecording ? _activeRecordingElapsed : default,
                    isUploadActive);
                row.SetStatusExpanded(summary.NoteId == _expandedNoteStatusId);
                if (StatusCacheKeyFor(row, account, accountGeneration) is { } cacheKey
                    && _noteStatusCache.TryGetValue(cacheKey, out var cachedStatus))
                {
                    row.SetProcessingStatus(cachedStatus);
                }

                return row;
            }).ToArray();
            PruneNoteStatusCache(rows, account, accountGeneration);

            _loading = true;
            try
            {
                _notes.Clear();
                foreach (var row in rows)
                {
                    _notes.Add(row);
                }

                NotesList.SelectedItem = FindNoteRow(selectedId);
            }
            finally
            {
                _loading = false;
            }

            _hasLoadedNotes = true;
            _notesBusy = false;
            _notesStatusFailureCount = 0;
            _notesReadFailures = listResult.Failures;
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
        }
        finally
        {
            if (listGeneration == Interlocked.Read(ref _notesLoadGeneration))
            {
                _notesBusy = false;
                UpdateNotesState();
            }
        }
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

    private NativeNoteListRow? FindNoteRow(Guid? noteId)
        => noteId is { } id
            ? _notes.FirstOrDefault(row => row.Note.NoteId == id)
            : null;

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

    private void CancelNoteStatusLoading()
    {
        var cts = Interlocked.Exchange(ref _noteStatusCts, null);
        cts?.Cancel();
    }

    private void UpdateNotesState()
    {
        var state = NativeNoteListStateView.Build(
            _notesBusy,
            _hasLoadedNotes,
            _notes.Count,
            _lastNotesQuery,
            _notesReadError,
            _notesReadFailures,
            _notesStatusFailureCount);
        NotesStatePanel.Visibility = state.Show ? Visibility.Visible : Visibility.Collapsed;
        NotesStateText.Text = state.Text;
        RetryNotesButton.Visibility = state.ShowRetry ? Visibility.Visible : Visibility.Collapsed;
        RetryNotesButton.IsEnabled = !_notesBusy;
    }

    private static string FriendlyStatusError(Exception exception)
        => CloudNoteErrorMessage.Describe(exception);

    private void UpdateMaterials()
    {
        if (_current is null)
        {
            MaterialsText.Text = "固定材料版本 · 尚无材料";
            _materialBinding.Bind([]);
            DeleteHandwritingButton.IsEnabled = false;
            return;
        }

        _materialBinding.Bind(_current.Materials);
        UpdateMaterialPresentation();
    }

    private void UpdateMaterialPresentation()
    {
        if (_current is null)
        {
            return;
        }

        var recordings = NoteRecordingMetrics.CountRecordings(_current.Materials);
        var photos = _current.Materials.Count(item => item.Kind == LocalNoteMaterialKind.Photo);
        var handwriting = _current.Materials.Count(item => item.Kind == LocalNoteMaterialKind.Handwriting);
        MaterialsText.Text = $"固定版本 {_current.CurrentVersionId.ToString("N")[..8]} · 照片 {photos} · 手写 {handwriting} · 音频 {recordings}";
        TitleBox.IsReadOnly = _current.IsServerSourceReadOnly;
        MarkdownBox.IsReadOnly = _current.IsServerSourceReadOnly;
        AddPhotoButton.IsEnabled = !_current.IsServerSourceReadOnly;
        AddHandwritingButton.IsEnabled = !_current.IsServerSourceReadOnly;
        AddRecordingButton.IsEnabled = !_current.IsServerSourceReadOnly;
        RecordButton.IsEnabled = _recording.IsRecording || !_current.IsServerSourceReadOnly;
        UpdateDeleteHandwritingButtonState();
        if (_current.IsServerSourceReadOnly)
        {
            MaterialsText.Text += " · 云端混排原件只读，导出保留完整块序";
        }
    }

    private void UpdateDeleteHandwritingButtonState()
    {
        DeleteHandwritingButton.IsEnabled = _current is { IsServerSourceReadOnly: false }
            && MaterialsList.SelectedItem is LocalNoteMaterial { Kind: LocalNoteMaterialKind.Handwriting };
    }

    private void ShowEmptyEditor()
    {
        _cloudUi.BeginNoteSelection();
        _cloudUi.BeginArtifactSelection();
        Interlocked.Increment(ref _taskSourceSelectionGeneration);
        _loadedTaskSourceFence = null;
        _loading = true;
        _current = null;
        TitleBox.Text = string.Empty;
        MarkdownBox.Text = string.Empty;
        TitleBox.IsEnabled = false;
        MarkdownBox.IsEnabled = false;
        TitleBox.IsReadOnly = false;
        MarkdownBox.IsReadOnly = false;
        AddPhotoButton.IsEnabled = false;
        AddHandwritingButton.IsEnabled = false;
        AddRecordingButton.IsEnabled = false;
        RecordButton.IsEnabled = _recording.IsRecording;
        DeleteHandwritingButton.IsEnabled = false;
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
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        _saveTimer.Stop();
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

        if (_current is not null
            && (!string.Equals(_current.Title, TitleBox.Text, StringComparison.Ordinal)
                || !string.Equals(_current.Markdown, MarkdownBox.Text, StringComparison.Ordinal)))
        {
            e.Cancel = true;
            if (_closing)
            {
                return;
            }

            _closing = true;
            SaveStateText.Text = "正在保存后关闭…";
            var saved = await SavePendingAsync();
            _closing = false;
            if (saved)
            {
                _allowClose = true;
                Close();
            }
            else
            {
                SaveStateText.Text = "保存失败，窗口保持打开以保护当前正文";
            }
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        Interlocked.Increment(ref _processingStatusGeneration);
        Interlocked.Increment(ref _notesLoadGeneration);
        _noteStatusCache.Clear();
        CancelNoteStatusLoading();
        CancelAllUploads();
        _cloud.UploadStateChanged -= OnCloudUploadStateChanged;
        _api.ExternalScopeChanged -= OnExternalScopeChanged;
        _recording.StateChanged -= OnRecordingStateChanged;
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

        var row = FindNoteRow(binding.NoteId);
        if (row is null)
        {
            return;
        }

        row.SetCloudBinding(binding);
        row.SetUploadActive(_uploadOperations.ContainsKey(binding.NoteId));
        if (_current?.NoteId != binding.NoteId)
        {
            return;
        }

        if (string.Equals(binding.Phase, "Failed", StringComparison.OrdinalIgnoreCase))
        {
            var error = NoteProcessingStatusView.SanitizeUserVisibleText(binding.UploadError);
            CloudStatusText.Text = string.IsNullOrWhiteSpace(error)
                ? "上次上传失败；可在列表中的本篇重试。"
                : $"上次上传失败：{error}";
        }
        else if (string.Equals(binding.Phase, "Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            var error = NoteProcessingStatusView.SanitizeUserVisibleText(binding.UploadError);
            CloudStatusText.Text = string.IsNullOrWhiteSpace(error)
                ? "上次上传已取消；已上传分片仍保留，可在本篇重试。"
                : $"上次上传已取消：{error}";
        }
    }

    private void CancelAllUploads()
    {
        foreach (var operation in _uploadOperations.Values)
        {
            operation.Cancel();
        }
    }

    private void OnExternalScopeChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OnExternalScopeChanged));
            return;
        }

        _ = ReloadAfterExternalScopeChangeAsync();
    }

    private async Task ReloadAfterExternalScopeChangeAsync()
    {
        if (_closed)
        {
            return;
        }

        CancelAllUploads();
        _noteStatusCache.Clear();
        try
        {
            _cloudUi.BeginNoteSelection();
            _cloudUi.BeginArtifactSelection();
            Interlocked.Increment(ref _taskSourceSelectionGeneration);
            _loadedTaskSourceFence = null;
            _selectedArtifact = null;
            _selectedDerivedVersion = null;
            _selectedDerivedVersionSummary = null;
            _cloudUi.ClearDraft();
            CloudVersionsList.ItemsSource = null;
            CloudArtifactsList.ItemsSource = null;
            _loadingCloudResult = true;
            CloudResultBox.Text = string.Empty;
            _loadingCloudResult = false;
            CloudResultStateText.Text = "账号或服务器已切换；请重新读取云端结果。";
            CloudStatusText.Text = "账号或服务器已切换；正在重新读取云端固定版本…";
            ResetProcessingStatus("账号或服务器已切换；正在重新读取…");
            await RefreshNotesAsync(SearchBox.Text);
            if (_closed || _current is null)
            {
                return;
            }

            await RefreshCloudVersionsAsync(showErrors: false);
            await RefreshProcessingStatusAsync(showErrors: false);
        }
        catch (Exception ex) when (!_closed)
        {
            _notesReadError = $"账号或服务器切换后刷新失败：{FriendlyStatusError(ex)}";
            UpdateNotesState();
        }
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
            if (!await SavePendingAsync())
            {
                return;
            }

            _current = await _store.RestoreVersionAsync(_current.NoteId, selected.VersionId);
            _loading = true;
            TitleBox.Text = _current.Title;
            MarkdownBox.Text = _current.Markdown;
            _loading = false;
            UpdateMaterials();
            await RefreshNotesAsync(SearchBox.Text);
            await RefreshVersionsAsync(_current.NoteId, _current.CurrentVersionId);
            SaveStateText.Text = "历史正文与材料引用已恢复为一个新的固定版本";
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
            var resolved = await _store.ResolveMaterialFileAsync(_current.NoteId, material.MaterialId);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(resolved.AbsolutePath)
            {
                UseShellExecute = true,
            });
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

        if (!await SavePendingAsync())
        {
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

        await UploadNoteAsync(_current.NoteId, _current.CurrentVersionId);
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
                CloudStatusText.Text = "这篇笔记已有上传任务；可先取消当前任务再重试。";
            }

            return;
        }

        if (_cloud.CurrentAccountScope is null)
        {
            CloudStatusText.Text = "登录状态已失效，请重新登录后重试。";
            return;
        }

        var operation = new UploadOperation();
        _uploadOperations[noteId] = operation;
        var row = FindNoteRow(noteId);
        if (row is not null)
        {
            row.SetUploadActive(true);
            NotesList.SelectedItem = row;
        }

        CloudStatusText.Text = "已记录本地上传状态；正在校验并上传固定版本…";
        try
        {
            var result = await _cloud.UploadVersionAsync(
                noteId,
                versionId,
                userConfirmedStorage: true,
                operation.Token);
            CloudStatusText.Text = result.Upload.HasConflict
                ? $"已上传 {result.Upload.VersionId[..8]}，但服务器当前版本已被另一端更新；双方版本均保留。"
                : $"已上传并完成固定版本 {result.Upload.VersionId[..8]}。";
            if (_current?.NoteId == noteId)
            {
                await RefreshCloudVersionsAsync(showErrors: false);
                await RefreshProcessingStatusAsync(showErrors: false);
                await RefreshCloudResultsAsync(showErrors: false);
            }
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
            CloudStatusText.Text = "上传已取消；已上传分片仍保留，可在同一固定版本上重试。";
        }
        catch (Exception ex)
        {
            var message = CloudNoteErrorMessage.Describe(ex);
            CloudStatusText.Text = $"云端上传未完成；本机固定版本未修改。{message}";
            if (IsSelectedNoteRequest(
                    _cloudUi.NoteGeneration,
                    noteId))
            {
                ShowFailure("上传当前固定版本失败", ex);
            }
        }
        finally
        {
            operation.Dispose();
            if (_uploadOperations.TryGetValue(noteId, out var current)
                && ReferenceEquals(current, operation))
            {
                _uploadOperations.Remove(noteId);
            }

            if (!_closed)
            {
                await RefreshNotesAsync(SearchBox.Text);
            }
        }
    }

    private async void OnRefreshCloud(object sender, RoutedEventArgs e)
    {
        _noteStatusCache.Clear();
        await RefreshCloudVersionsAsync(showErrors: true);
        await RefreshProcessingStatusAsync(showErrors: false);
        await RefreshNotesAsync(SearchBox.Text);
    }

    private async void OnRefreshProcessingStatus(object sender, RoutedEventArgs e)
    {
        _noteStatusCache.Clear();
        await RefreshProcessingStatusAsync(showErrors: true);
        await RefreshNotesAsync(SearchBox.Text);
    }

    private async void OnOpenCloudSources(object sender, RoutedEventArgs e)
    {
        var dialog = new CloudNoteSourcesWindow { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedNoteId is not { } noteId)
        {
            return;
        }

        SearchBox.Text = string.Empty;
        await RefreshNotesAsync();
        NotesList.SelectedItem = FindNoteRow(noteId);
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
            _refreshingCloudVersions = true;
            try
            {
                CloudVersionsList.ItemsSource = rows;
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
            var promoted = await _cloud.PromoteVersionAsync(
                _current.NoteId,
                Guid.Parse(selected.Version.VersionId),
                current is null ? null : Guid.Parse(current.Version.VersionId));
            CloudStatusText.Text = $"服务器当前版本已切换为 {promoted.VersionId[..8]}。";
            await RefreshCloudVersionsAsync(showErrors: false);
            await RefreshProcessingStatusAsync(showErrors: false);
        }
        catch (Exception ex)
        {
            ShowFailure("切换云端当前版本失败；服务器版本未删除", ex);
        }
    }

    private async void OnRefreshCloudResults(object sender, RoutedEventArgs e)
        => await RefreshCloudResultsAsync(showErrors: true);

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
            (NotesList.SelectedItem as NativeNoteListRow)?.Note.NoteId);

    private bool IsSelectedNoteRequest(long generation, Guid noteId)
        => generation == _cloudUi.NoteGeneration
           && NotesList.SelectedItem is NativeNoteListRow selected
           && selected.Note.NoteId == noteId;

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

    private void ShowFailure(string operation, Exception exception)
    {
        SaveStateText.Text = operation;
        MessageBox.Show(
            this,
            $"{operation}：{CloudNoteErrorMessage.Describe(exception)}",
            "PIM 笔记",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }
}
