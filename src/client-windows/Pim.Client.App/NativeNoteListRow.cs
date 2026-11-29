using System.ComponentModel;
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
    private readonly LocalNoteCloudBinding? _binding;
    private readonly bool _isAuthenticated;
    private readonly bool _bindingDataAvailable;
    private NoteProcessingStatusDto? _processingStatus;
    private NativeNoteStatusLoadState _statusLoadState;
    private string? _statusError;
    private bool _isRecording;
    private TimeSpan _recordingElapsed;

    public NativeNoteListRow(
        LocalNoteSummary note,
        LocalNoteCloudBinding? binding,
        bool isAuthenticated,
        bool bindingDataAvailable,
        bool isRecording,
        TimeSpan recordingElapsed)
    {
        Note = note;
        _binding = binding;
        _isAuthenticated = isAuthenticated;
        _bindingDataAvailable = bindingDataAvailable;
        _isRecording = isRecording;
        _recordingElapsed = recordingElapsed;
        Presentation = BuildPresentation();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public LocalNoteSummary Note { get; }

    public NativeNoteListPresentation Presentation { get; private set; }

    public string Title => Presentation.Title;

    public string CreatedText => Presentation.CreatedText;

    public string UpdatedText => Presentation.UpdatedText;

    public string RecordingText => Presentation.RecordingText;

    public string SyncStatusText => Presentation.SyncStatusText;

    public string UploadStatusText => Presentation.UploadStatusText;

    public string AsrStatusText => Presentation.AsrStatusText;

    public string DerivedStatusText => Presentation.DerivedStatusText;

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

    public void SetRecording(bool isRecording, TimeSpan elapsed)
    {
        if (_isRecording == isRecording && _recordingElapsed == elapsed)
        {
            return;
        }

        _isRecording = isRecording;
        _recordingElapsed = elapsed;
        RebuildPresentation();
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
            _bindingDataAvailable);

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
