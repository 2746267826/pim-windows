using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

internal sealed class HandwritingResizePreviewEventArgs(
    NativeNoteBlockSize size) : EventArgs
{
    public NativeNoteBlockSize Size { get; } = size;
}

internal sealed class HandwritingResizeCommitEventArgs(
    NativeNoteBlockSize size) : EventArgs
{
    public NativeNoteBlockSize Size { get; } = size;
}

/// <summary>
/// Real lower-right drag handle. Drag deltas only change a local preview; one
/// completed gesture raises exactly one commit request. A canceled gesture
/// restores the starting authored size without committing.
/// </summary>
internal sealed class HandwritingResizeHandle : Thumb
{
    public const double HandleSize = 28;
    private NativeNoteBlockSize _start;
    private double _horizontal;
    private double _vertical;
    private double _displayScale = 1;
    private bool _dragging;
    private bool _usesAbsolutePointer;
    private Window? _pointerWindow;
    private System.Windows.Point _pointerStart;

    public HandwritingResizeHandle()
    {
        Width = HandleSize;
        Height = HandleSize;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(0, 0, 4, 4);
        Background = System.Windows.Media.Brushes.Transparent;
        Cursor = Cursors.SizeNWSE;
        Focusable = false;
        ToolTip = "拖动右下角调整手写卡片宽高";
        DragStarted += OnDragStarted;
        DragDelta += OnDragDelta;
        DragCompleted += OnDragCompleted;
    }

    public NativeNoteBlockSize CurrentSize { get; private set; }

    public NativeNoteBlockSize MinimumSize { get; private set; }

    /// <summary>
    /// Identifies the handle owned by the open inline editor. The window's
    /// interaction-state pass must not disable this handle when it disables
    /// the passive card previews behind the editor.
    /// </summary>
    public bool IsInlineEditorHandle { get; init; }

    public Func<double>? AvailableWidthProvider { get; set; }

    /// <summary>
    /// Ratio between the rendered preview and the authored canvas. A card
    /// scaled down by a narrow body column must map screen pixels back to
    /// authored units, otherwise the first drag would jump.
    /// </summary>
    public Func<double>? DisplayScaleProvider { get; set; }

    public event EventHandler<HandwritingResizePreviewEventArgs>? PreviewChanged;

    public event EventHandler<HandwritingResizeCommitEventArgs>? CommitRequested;

    public event EventHandler? Canceled;

    public void Initialize(
        NativeNoteBlockSize size,
        NativeNoteBlockSize minimum)
    {
        CurrentSize = size;
        MinimumSize = minimum;
        _start = size;
        _horizontal = 0;
        _vertical = 0;
        _dragging = false;
    }

    public void Reset(NativeNoteBlockSize size)
    {
        CurrentSize = size;
        _horizontal = 0;
        _vertical = 0;
        _dragging = false;
        PreviewChanged?.Invoke(
            this,
            new HandwritingResizePreviewEventArgs(size));
    }

    private void OnDragStarted(object sender, DragStartedEventArgs e)
    {
        _start = CurrentSize;
        _horizontal = 0;
        _vertical = 0;
        _displayScale = NormalizeScale(DisplayScaleProvider?.Invoke() ?? 1);
        _pointerWindow = Window.GetWindow(this);
        _usesAbsolutePointer = IsMouseCaptured && _pointerWindow is not null;
        _pointerStart = _usesAbsolutePointer
            ? Mouse.GetPosition(_pointerWindow)
            : default;
        _dragging = true;
    }

    private void OnDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        if (_usesAbsolutePointer && _pointerWindow is not null)
        {
            // WPF Thumb reports DragDelta in the Thumb's current local
            // coordinates. Once the preview resizes, that origin is stale and
            // a pointer return to the press point looks like a net movement.
            // Track the real pointer in the stable window coordinate space.
            var pointer = Mouse.GetPosition(_pointerWindow);
            _horizontal = (pointer.X - _pointerStart.X) / _displayScale;
            _vertical = (pointer.Y - _pointerStart.Y) / _displayScale;
        }
        else
        {
            _horizontal += e.HorizontalChange / _displayScale;
            _vertical += e.VerticalChange / _displayScale;
        }

        CurrentSize = NativeNoteBlockLayout.ResizeFromDrag(
            _start,
            MinimumSize,
            _horizontal,
            _vertical,
            AvailableWidthProvider?.Invoke() ?? NativeNoteBlockLayout.MaxWidth);
        PreviewChanged?.Invoke(
            this,
            new HandwritingResizePreviewEventArgs(CurrentSize));
    }

    private void OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        if (_usesAbsolutePointer && _pointerWindow is not null)
        {
            var pointer = Mouse.GetPosition(_pointerWindow);
            _horizontal = (pointer.X - _pointerStart.X) / _displayScale;
            _vertical = (pointer.Y - _pointerStart.Y) / _displayScale;
        }

        _usesAbsolutePointer = false;
        _pointerWindow = null;
        if (e.Canceled)
        {
            Reset(_start);
            Canceled?.Invoke(this, EventArgs.Empty);
            return;
        }

        CurrentSize = NativeNoteBlockLayout.ResizeFromDrag(
            _start,
            MinimumSize,
            _horizontal,
            _vertical,
            AvailableWidthProvider?.Invoke() ?? NativeNoteBlockLayout.MaxWidth);
        PreviewChanged?.Invoke(
            this,
            new HandwritingResizePreviewEventArgs(CurrentSize));
        CommitRequested?.Invoke(
            this,
            new HandwritingResizeCommitEventArgs(CurrentSize));
    }

    private static double NormalizeScale(double scale)
        => double.IsFinite(scale) && scale > 0.01 ? scale : 1;
}
