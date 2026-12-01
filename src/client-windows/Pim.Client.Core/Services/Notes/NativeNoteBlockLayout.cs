namespace Pim.Client.Core.Services.Notes;

public readonly record struct NativeNoteBlockSize(int Width, int Height);

/// <summary>
/// Persisted card geometry for handwriting and photo blocks. For handwriting
/// the same dimensions are also the ink document canvas, so growing adds blank
/// space and shrinking must stop at the full stroke extent plus padding.
/// </summary>
public static class NativeNoteBlockLayout
{
    public const int MinWidth = 80;
    public const int MaxWidth = 2_048;
    public const int MinHeight = 80;
    public const int MaxHeight = 4_096;
    public const int DefaultWidth = 320;
    public const int DefaultHeight = 240;
    public const int ResizePadding = 12;

    public static bool TryNormalizeMarkerSize(
        int? width,
        int? height,
        out NativeNoteBlockSize size)
    {
        size = default;
        if (width is not { } markerWidth
            || height is not { } markerHeight
            || markerWidth is < MinWidth or > MaxWidth
            || markerHeight is < MinHeight or > MaxHeight)
        {
            return false;
        }

        size = new NativeNoteBlockSize(markerWidth, markerHeight);
        return true;
    }

    public static NativeNoteBlockSize ResolveDisplaySize(
        int? markerWidth,
        int? markerHeight,
        int? sourceWidth,
        int? sourceHeight)
    {
        if (TryNormalizeMarkerSize(markerWidth, markerHeight, out var markerSize))
        {
            return markerSize;
        }

        var source = ResolveSourceSize(sourceWidth, sourceHeight);
        return new NativeNoteBlockSize(
            Math.Clamp(source.Width, MinWidth, MaxWidth),
            Math.Clamp(source.Height, MinHeight, MaxHeight));
    }

    public static NativeNoteBlockSize OriginalSize(int? sourceWidth, int? sourceHeight)
    {
        var source = ResolveSourceSize(sourceWidth, sourceHeight);
        return new NativeNoteBlockSize(
            Math.Clamp(source.Width, MinWidth, MaxWidth),
            Math.Clamp(source.Height, MinHeight, MaxHeight));
    }

    /// <summary>
    /// Smallest card that still shows every existing point, the complete
    /// stroke width beyond that point, and a deliberate white margin.
    /// </summary>
    public static NativeNoteBlockSize MinimumContentSize(
        IEnumerable<LocalInkStroke> strokes)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        return MinimumInkSize(strokes, ResizePadding);
    }

    /// <summary>
    /// Smallest canvas that still contains every point and its complete stroke
    /// width, without the drag-only white margin. Restoring a previously
    /// authored size must pass this stricter data-loss check while a normal
    /// shrink gesture keeps <see cref="ResizePadding"/>.
    /// </summary>
    public static NativeNoteBlockSize MinimumPaintableSize(
        IEnumerable<LocalInkStroke> strokes)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        return MinimumInkSize(strokes, 0);
    }

    private static NativeNoteBlockSize MinimumInkSize(
        IEnumerable<LocalInkStroke> strokes,
        double padding)
    {
        var width = (double)MinWidth;
        var height = (double)MinHeight;
        foreach (var stroke in strokes)
        {
            var radius = Math.Max(0, stroke.Width) / 2d;
            foreach (var point in stroke.Points)
            {
                width = Math.Max(
                    width,
                    point.X + radius + padding);
                height = Math.Max(
                    height,
                    point.Y + radius + padding);
            }
        }

        return new NativeNoteBlockSize(
            (int)Math.Ceiling(width),
            (int)Math.Ceiling(height));
    }

    /// <summary>
    /// Applies one independent-axis drag delta. The width follows the current
    /// body column while never exceeding the model's authored width bound
    /// (2048); the height may go to 4096. Both axes stop at the saved stroke
    /// extent, so an existing stroke is never clipped by a resize.
    /// </summary>
    public static NativeNoteBlockSize ResizeFromDrag(
        NativeNoteBlockSize start,
        NativeNoteBlockSize minimum,
        double horizontalChange,
        double verticalChange,
        double availableWidth)
    {
        if (!double.IsFinite(horizontalChange)
            || !double.IsFinite(verticalChange))
        {
            throw new ArgumentOutOfRangeException(
                nameof(horizontalChange),
                "拖拽位移必须是有限数值。");
        }

        // Do not force a dimension to grow just because an existing stroke
        // already sits inside the requested padding. The other axis must stay
        // independently adjustable.
        var minimumWidth = Math.Min(
            Math.Max(MinWidth, minimum.Width),
            Math.Max(MinWidth, start.Width));
        var minimumHeight = Math.Min(
            Math.Max(MinHeight, minimum.Height),
            Math.Max(MinHeight, start.Height));
        var columnWidth = double.IsFinite(availableWidth) && availableWidth > 0
            ? (int)Math.Floor(availableWidth)
            : MaxWidth;
        // A narrow column must not force an already-authored wider card to
        // rewrite its width, otherwise a vertical-only drag would shrink it.
        var maximumWidth = Math.Min(
            MaxWidth,
            Math.Max(columnWidth, Math.Min(start.Width, MaxWidth)));
        var width = minimumWidth > maximumWidth
            ? Math.Clamp(start.Width, MinWidth, MaxWidth)
            : Math.Clamp(
                (int)Math.Round(
                    start.Width + horizontalChange,
                    MidpointRounding.AwayFromZero),
                minimumWidth,
                maximumWidth);
        var height = Math.Clamp(
            (int)Math.Round(
                start.Height + verticalChange,
                MidpointRounding.AwayFromZero),
            minimumHeight,
            MaxHeight);
        return new NativeNoteBlockSize(width, height);
    }

    public static bool CanResizeTo(
        NativeNoteBlockSize target,
        NativeNoteBlockSize minimum,
        double availableWidth)
    {
        var columnWidth = double.IsFinite(availableWidth) && availableWidth > 0
            ? (int)Math.Floor(availableWidth)
            : MaxWidth;
        return target.Width >= Math.Max(MinWidth, minimum.Width)
            && target.Height >= Math.Max(MinHeight, minimum.Height)
            && target.Width <= Math.Min(MaxWidth, columnWidth)
            && target.Height <= MaxHeight;
    }

    public static int FitWidth(int persistedWidth, double availableWidth)
    {
        var width = Math.Max(1, persistedWidth);
        if (availableWidth <= 0
            || double.IsNaN(availableWidth)
            || double.IsInfinity(availableWidth))
        {
            return width;
        }

        return Math.Max(1, Math.Min(width, (int)Math.Floor(availableWidth)));
    }

    /// <summary>
    /// The body keeps the authored width/height, but a narrow window scales the
    /// whole preview proportionally instead of distorting or cropping it.
    /// </summary>
    public static NativeNoteBlockSize FitPreviewSize(
        NativeNoteBlockSize persisted,
        double availableWidth)
    {
        if (availableWidth <= 0 || !double.IsFinite(availableWidth))
        {
            return persisted;
        }

        var authoredWidth = Math.Max(1, persisted.Width);
        var authoredHeight = Math.Max(1, persisted.Height);
        var width = Math.Min(
            authoredWidth,
            Math.Max(1, (int)Math.Floor(availableWidth)));
        if (width >= authoredWidth)
        {
            return new NativeNoteBlockSize(width, authoredHeight);
        }

        var height = (int)Math.Round(
            authoredHeight * (width / (double)authoredWidth),
            MidpointRounding.AwayFromZero);
        return new NativeNoteBlockSize(width, Math.Max(1, height));
    }

    public static int FitHeight(
        int persistedWidth,
        int persistedHeight,
        int displayWidth)
        => persistedWidth > 0
            ? ScaleHeight(persistedWidth, persistedHeight, Math.Max(1, displayWidth))
            : Math.Max(1, persistedHeight);

    private static NativeNoteBlockSize ResolveSourceSize(
        int? width,
        int? height)
    {
        var sourceWidth = width is > 0 ? width.Value : DefaultWidth;
        var sourceHeight = height is > 0
            ? height.Value
            : DefaultHeight;
        return new NativeNoteBlockSize(sourceWidth, Math.Max(1, sourceHeight));
    }

    private static int ScaleHeight(
        int sourceWidth,
        int sourceHeight,
        int targetWidth)
    {
        if (sourceWidth <= 0 || targetWidth <= 0)
        {
            return Math.Clamp(sourceHeight, MinHeight, MaxHeight);
        }

        var height = (int)Math.Round(
            sourceHeight * (targetWidth / (double)sourceWidth),
            MidpointRounding.AwayFromZero);
        return Math.Clamp(Math.Max(1, height), MinHeight, MaxHeight);
    }
}
