namespace Pim.Client.Core.Services.Notes;

public readonly record struct NativeNoteBlockSize(int Width, int Height);

/// <summary>
/// Display-only sizing for handwriting and photo blocks. The persisted size is
/// stored on the Markdown anchor; a narrow window can clamp the rendered width
/// without rewriting that saved size.
/// </summary>
public static class NativeNoteBlockLayout
{
    public const int MinWidth = 160;
    public const int MaxWidth = 960;
    public const int MinHeight = 120;
    public const int MaxHeight = 2_400;
    public const int DefaultWidth = 560;
    public const double ShrinkFactor = 0.8;
    public const double GrowFactor = 1.25;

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
        var width = Math.Clamp(
            Math.Min(source.Width, DefaultWidth),
            MinWidth,
            MaxWidth);
        return new NativeNoteBlockSize(
            width,
            ScaleHeight(source.Width, source.Height, width));
    }

    public static NativeNoteBlockSize OriginalSize(int? sourceWidth, int? sourceHeight)
    {
        var source = ResolveSourceSize(sourceWidth, sourceHeight);
        var width = Math.Clamp(source.Width, MinWidth, MaxWidth);
        return new NativeNoteBlockSize(
            width,
            ScaleHeight(source.Width, source.Height, width));
    }

    public static NativeNoteBlockSize Scale(
        int persistedWidth,
        int persistedHeight,
        double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(factor),
                "缩放比例必须为正数。");
        }

        var width = Math.Clamp(
            (int)Math.Round(
                persistedWidth * factor,
                MidpointRounding.AwayFromZero),
            MinWidth,
            MaxWidth);
        var height = persistedWidth > 0
            ? ScaleHeight(persistedWidth, persistedHeight, width)
            : Math.Clamp(persistedHeight, MinHeight, MaxHeight);
        return new NativeNoteBlockSize(width, height);
    }

    public static int FitWidth(int persistedWidth, double availableWidth)
    {
        var width = Math.Max(1, persistedWidth);
        if (availableWidth <= 0 || double.IsNaN(availableWidth))
        {
            return width;
        }

        return Math.Max(1, Math.Min(width, (int)Math.Floor(availableWidth)));
    }

    public static int FitHeight(
        int persistedWidth,
        int persistedHeight,
        int displayWidth)
        => persistedWidth > 0
            ? ScaleHeight(persistedWidth, persistedHeight, Math.Max(1, displayWidth))
            : Math.Max(1, persistedHeight);

    public static bool CanShrink(int width) => width > MinWidth;

    public static bool CanGrow(int width) => width < MaxWidth;

    private static NativeNoteBlockSize ResolveSourceSize(
        int? width,
        int? height)
    {
        var sourceWidth = width is > 0 ? width.Value : DefaultWidth;
        var sourceHeight = height is > 0
            ? height.Value
            : (int)Math.Round(sourceWidth * 3d / 4d);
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
