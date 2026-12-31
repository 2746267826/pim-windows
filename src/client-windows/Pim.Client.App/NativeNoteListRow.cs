using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services.Notes;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;

namespace Pim.Client.App;

internal sealed class NativeNoteListRow : INotifyPropertyChanged
{
    private static readonly MediaBrush NormalBrush = CreateBrush(100, 116, 139);
    private static readonly MediaBrush ActivityBrush = CreateBrush(20, 184, 166);
    private static readonly MediaBrush WarningBrush = CreateBrush(245, 158, 11);
    private static readonly MediaBrush ErrorBrush = CreateBrush(239, 68, 68);
    private static readonly MediaBrush NormalSummaryBackgroundBrush = CreateBrush(237, 247, 240);
    private static readonly MediaBrush NormalSummaryForegroundBrush = CreateBrush(37, 114, 78);
    private static readonly MediaBrush ActivitySummaryBackgroundBrush = CreateBrush(237, 244, 255);
    private static readonly MediaBrush WarningSummaryBackgroundBrush = CreateBrush(255, 245, 223);
    private static readonly MediaBrush ErrorSummaryBackgroundBrush = CreateBrush(255, 240, 238);
    private static readonly MediaBrush NormalSummaryBorderBrush = CreateBrush(183, 220, 196);
    private static readonly MediaBrush ActivitySummaryBorderBrush = CreateBrush(184, 208, 245);
    private static readonly MediaBrush WarningSummaryBorderBrush = CreateBrush(230, 211, 160);
    private static readonly MediaBrush ErrorSummaryBorderBrush = CreateBrush(232, 183, 178);
    private LocalNoteCloudBinding? _binding;
    private readonly bool _isAuthenticated;
    private readonly bool _bindingDataAvailable;
    private NoteProcessingStatusDto? _processingStatus;
    private NativeNoteStatusLoadState _statusLoadState;
    private string? _statusError;
    private bool _isRecording;
    private bool _isRecordingPaused;
    private TimeSpan _recordingElapsed;
    private bool _isUploadActive;
    private readonly bool _isOrganizationDirectoryOnly;
    private bool _isStatusExpanded;
    private NativeNoteDirectoryItemDto? _organizationItem;
    private bool _organizationSelectionVisible;
    private bool _organizationSelected;
    private bool _organizationSelectionEnabled;
    private bool _organizationActionsEnabled;

    public NativeNoteListRow(
        LocalNoteSummary note,
        LocalNoteCloudBinding? binding,
        bool isAuthenticated,
        bool bindingDataAvailable,
        bool isRecording,
        TimeSpan recordingElapsed,
        bool isUploadActive = false,
        bool isRecordingPaused = false,
        bool isOrganizationDirectoryOnly = false)
    {
        Note = note;
        _binding = binding;
        _isAuthenticated = isAuthenticated;
        _bindingDataAvailable = bindingDataAvailable;
        _isRecording = isRecording;
        _isRecordingPaused = isRecordingPaused;
        _recordingElapsed = recordingElapsed;
        _isUploadActive = isUploadActive;
        _isOrganizationDirectoryOnly = isOrganizationDirectoryOnly;
        Presentation = BuildPresentation();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public LocalNoteSummary Note { get; }

    public NativeNoteListPresentation Presentation { get; private set; }

    public LocalNoteCloudBinding? Binding => _binding;

    public Guid? RetryUploadVersionId => Presentation.RetryUploadVersionId;

    public bool IsOrganizationDirectoryOnly => _isOrganizationDirectoryOnly;

    public string Title => Note.ListDisplayTitle;

    public string PreviewText => Note.Preview;

    public string CreatedText => Presentation.CreatedText;

    public string UpdatedText => Presentation.UpdatedText;

    public string RecordingText => Presentation.RecordingText;

    public string SyncStatusText => Presentation.SyncStatusText;

    public string StatusSummaryText => Presentation.StatusSummaryText;

    public string UploadStatusText => Presentation.UploadStatusText;

    public string AsrStatusText => Presentation.AsrStatusText;

    public string DerivedStatusText => Presentation.DerivedStatusText;

    public string UploadErrorText => Presentation.UploadErrorText;

    public string ReadErrorText => Presentation.ReadErrorText;

    public string OrganizationPathText
    {
        get
        {
            if (_organizationItem is null)
            {
                return string.Empty;
            }

            var path = _organizationItem.FolderPath ?? [];
            return path.Count == 0
                ? "归档：根目录"
                : $"归档：{string.Join(" / ", path.Select(segment => segment.Name))}";
        }
    }

    public string OrganizationTagsText
        => _organizationItem?.Tags is { Count: > 0 } tags
            ? $"标签：{string.Join("、", tags.Select(tag => tag.Name))}"
            : string.Empty;

    public Visibility OrganizationSelectionVisibility
        => _organizationSelectionVisible ? Visibility.Visible : Visibility.Collapsed;

    public bool IsOrganizationSelected => _organizationSelected;

    public bool OrganizationSelectionEnabled => _organizationSelectionEnabled;

    public bool OrganizationActionsEnabled => _organizationActionsEnabled;

    public Visibility UploadRetryVisibility
        => Presentation.CanRetryUpload ? Visibility.Visible : Visibility.Collapsed;

    public Visibility UploadCancelVisibility
        => Presentation.CanCancelUpload ? Visibility.Visible : Visibility.Collapsed;

    public Visibility UploadHistoryLinkVisibility
        => _binding is not null && (Presentation.CanRetryUpload
            || _binding.HasConflict
            || string.Equals(_binding.Phase, "Conflict", StringComparison.OrdinalIgnoreCase))
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Visibility ReadRetryVisibility
        => Presentation.IsReadFailure ? Visibility.Visible : Visibility.Collapsed;

    public bool IsStatusExpanded => _isStatusExpanded;

    public Visibility StatusDetailsVisibility
        => _isStatusExpanded ? Visibility.Visible : Visibility.Collapsed;

    public string StatusChevronText => _isStatusExpanded ? "▴" : "▾";

    public bool StatusLoadFailed
        => _statusLoadState == NativeNoteStatusLoadState.Failed;

    public bool NeedsProcessingStatusLoad
        => Presentation.ProcessingTarget is not null
           && _statusLoadState == NativeNoteStatusLoadState.NotRequested;

    public MediaBrush SyncStatusBrush => Presentation.Attention switch
    {
        NativeNoteAttentionLevel.Activity => ActivityBrush,
        NativeNoteAttentionLevel.Warning => WarningBrush,
        NativeNoteAttentionLevel.Error => ErrorBrush,
        _ => NormalBrush,
    };

    public MediaBrush StatusSummaryBackgroundBrush => Presentation.StatusSummaryAttention switch
    {
        NativeNoteAttentionLevel.Activity => ActivitySummaryBackgroundBrush,
        NativeNoteAttentionLevel.Warning => WarningSummaryBackgroundBrush,
        NativeNoteAttentionLevel.Error => ErrorSummaryBackgroundBrush,
        _ => NormalSummaryBackgroundBrush,
    };

    public MediaBrush StatusSummaryBorderBrush => Presentation.StatusSummaryAttention switch
    {
        NativeNoteAttentionLevel.Activity => ActivitySummaryBorderBrush,
        NativeNoteAttentionLevel.Warning => WarningSummaryBorderBrush,
        NativeNoteAttentionLevel.Error => ErrorSummaryBorderBrush,
        _ => NormalSummaryBorderBrush,
    };

    public MediaBrush StatusSummaryForegroundBrush => Presentation.StatusSummaryAttention switch
    {
        NativeNoteAttentionLevel.Activity => ActivityBrush,
        NativeNoteAttentionLevel.Warning => WarningBrush,
        NativeNoteAttentionLevel.Error => ErrorBrush,
        _ => NormalSummaryForegroundBrush,
    };

    public NativeNoteListStatusRequest? CreateStatusRequest(
        long listGeneration,
        CloudNoteAccountScope account,
        long accountGeneration)
        => Presentation.ProcessingTarget is { } target
            ? new NativeNoteListStatusRequest(
                listGeneration,
                Note.NoteId,
                Note.CurrentVersionId,
                target,
                account,
                accountGeneration)
            : null;

    public void SetProcessingStatusLoading()
    {
        _statusLoadState = NativeNoteStatusLoadState.Loading;
        _statusError = null;
        RebuildPresentation();
    }

    public void SetProcessingStatus(NoteProcessingStatusDto status)
    {
        _processingStatus = status;
        _statusLoadState = NativeNoteStatusLoadState.Succeeded;
        _statusError = null;
        RebuildPresentation();
    }

    public void SetProcessingStatusFailure(string error)
    {
        _processingStatus = null;
        _statusLoadState = NativeNoteStatusLoadState.Failed;
        _statusError = error;
        RebuildPresentation();
    }

    public void SetRecording(bool isRecording, TimeSpan elapsed, bool isPaused = false)
    {
        if (_isRecording == isRecording && _recordingElapsed == elapsed && _isRecordingPaused == isPaused)
        {
            return;
        }

        _isRecording = isRecording;
        _isRecordingPaused = isPaused;
        _recordingElapsed = elapsed;
        RebuildPresentation();
    }

    public void SetCloudBinding(LocalNoteCloudBinding? binding)
    {
        if (_binding == binding)
        {
            return;
        }

        _binding = binding;
        RebuildPresentation();
    }

    public void SetUploadActive(bool isUploadActive)
    {
        if (_isUploadActive == isUploadActive)
        {
            return;
        }

        _isUploadActive = isUploadActive;
        RebuildPresentation();
    }

    public void SetOrganizationMetadata(
        NativeNoteDirectoryItemDto? item,
        bool selectionVisible,
        bool selected,
        bool selectionEnabled,
        bool actionsEnabled)
    {
        _organizationItem = item;
        _organizationSelectionVisible = selectionVisible;
        _organizationSelected = selected;
        _organizationSelectionEnabled = selectionEnabled;
        _organizationActionsEnabled = actionsEnabled;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public void SetOrganizationSelected(bool selected)
    {
        if (_organizationSelected == selected)
        {
            return;
        }

        _organizationSelected = selected;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOrganizationSelected)));
    }

    public void SetStatusExpanded(bool expanded)
    {
        if (_isStatusExpanded == expanded)
        {
            return;
        }

        _isStatusExpanded = expanded;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private NativeNoteListPresentation BuildPresentation()
        => NativeNoteListPresentation.Build(
            Note,
            _binding,
            _processingStatus,
            _statusLoadState,
            _statusError,
            _isAuthenticated,
            _isRecording,
            _recordingElapsed,
            _bindingDataAvailable,
            _isUploadActive,
            _isRecordingPaused);

    private void RebuildPresentation()
    {
        Presentation = BuildPresentation();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private static MediaBrush CreateBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(MediaColor.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
