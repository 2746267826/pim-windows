using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

/// <summary>
/// Connects one real <see cref="HandwritingResizeHandle"/> to a card preview.
/// The visual preview follows every drag delta, but persistence is requested
/// only on DragCompleted. A canceled or rejected gesture restores the last
/// accepted authored size.
/// </summary>
internal sealed class InlineHandwritingCardResizeBinding
{
    private readonly Action<NativeNoteBlockSize> _applyPreview;
    private readonly Func<NativeNoteBlockSize, Task<bool>> _commit;
    private NativeNoteBlockSize _current;
    private bool _busy;

    public InlineHandwritingCardResizeBinding(
        NativeNoteBlockSize start,
        NativeNoteBlockSize minimum,
        Func<double> availableWidthProvider,
        Action<NativeNoteBlockSize> applyPreview,
        Func<NativeNoteBlockSize, Task<bool>> commit,
        Func<double>? displayScaleProvider = null)
    {
        ArgumentNullException.ThrowIfNull(availableWidthProvider);
        ArgumentNullException.ThrowIfNull(applyPreview);
        ArgumentNullException.ThrowIfNull(commit);
        _current = start;
        _applyPreview = applyPreview;
        _commit = commit;
        Handle = new HandwritingResizeHandle
        {
            AvailableWidthProvider = availableWidthProvider,
            DisplayScaleProvider = displayScaleProvider,
        };
        Handle.Initialize(start, minimum);
        Handle.PreviewChanged += OnPreviewChanged;
        Handle.CommitRequested += OnCommitRequested;
    }

    public HandwritingResizeHandle Handle { get; }

    public NativeNoteBlockSize Current => _current;

    public event EventHandler<NativeNoteBlockSize>? Accepted;

    private void OnPreviewChanged(object? sender, HandwritingResizePreviewEventArgs e)
        => _applyPreview(e.Size);

    private async void OnCommitRequested(
        object? sender,
        HandwritingResizeCommitEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        if (e.Size == _current)
        {
            _applyPreview(_current);
            Handle.Reset(_current);
            return;
        }

        _busy = true;
        Handle.IsEnabled = false;
        var accepted = false;
        try
        {
            accepted = await _commit(e.Size);
        }
        catch
        {
            accepted = false;
        }
        finally
        {
            _busy = false;
            Handle.IsEnabled = true;
            if (!accepted)
            {
                _applyPreview(_current);
                Handle.Reset(_current);
            }
        }

        if (accepted)
        {
            _current = e.Size;
            Accepted?.Invoke(this, e.Size);
        }
    }
}
