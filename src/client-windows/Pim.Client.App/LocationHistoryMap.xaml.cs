using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Image = System.Windows.Controls.Image;
using Point = System.Windows.Point;

namespace Pim.Client.App;

public partial class LocationHistoryMap : UserControl
{
    private const int TileSize = 256;
    private const int MaxZoom = 19;
    private const string Attribution = "© OpenStreetMap 贡献者 · PIM 代理";
    private static readonly Brush StayBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(8, 121, 101));
    private static readonly Brush MoveBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(71, 85, 105));
    private readonly SemaphoreSlim _tileSlots = new(4);
    private readonly Dictionary<string, Point> _points = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int Zoom, int X, int Y), BitmapSource> _tiles = [];
    private ApiClient? _api;
    private (long Client, long Credential) _scope;
    private CancellationTokenSource? _tileRequest;
    private IReadOnlyList<MobileLocationSegmentDto> _segments = [];
    private MobileLocationSegmentDto? _selected;
    private Point? _marker;
    private Rect _bounds = Rect.Empty;
    private Point _center;
    private Point? _dragStart;
    private int _zoom;
    private double WorldSize => TileSize * (1 << _zoom);
    private Point ViewCenter => new(Viewport.ActualWidth / 2, Viewport.ActualHeight / 2);

    public LocationHistoryMap() => InitializeComponent();

    internal event Action<MobileLocationSegmentDto>? SegmentClicked;

    internal void Clear()
    {
        _tileRequest?.Cancel();
        _tileRequest = null;
        _api = null;
        _segments = [];
        _points.Clear();
        _tiles.Clear();
        _bounds = Rect.Empty;
        _center = default;
        _scope = default;
        _zoom = 0;
        _selected = null;
        _marker = null;
        ResetDrag();
        TileLayer.Children.Clear();
        PathLayer.Children.Clear();
        MarkerLayer.Children.Clear();
        TileStatus.Text = "";
        TileStatusPanel.Visibility = ZoomControls.Visibility = MapLegend.Visibility = Visibility.Collapsed;
        EmptyText.Visibility = Visibility.Visible;
    }

    internal void ShowTrack(ApiClient api, (long Client, long Credential) scope, MobileLocationTrackDto track)
    {
        Clear();
        if (api.CurrentScopeGeneration != scope) return;
        _api = api;
        _scope = scope;
        _segments = track.Segments;
        // Use the server's main path only. Raw, excluded and drift points never extend it.
        double? firstX = null;
        foreach (var point in _segments.SelectMany(segment => segment.Path))
        {
            var location = Project(point.Latitude, point.Longitude);
            firstX ??= location.X;
            // Keep a date-line crossing in the nearest copy of the world.
            location.X += Math.Round(firstX.Value - location.X);
            _points[point.Id] = location;
            _bounds.Union(location);
        }
        if (_bounds.IsEmpty) return;
        EmptyText.Visibility = Visibility.Collapsed;
        TileStatusPanel.Visibility = ZoomControls.Visibility = MapLegend.Visibility = Visibility.Visible;
        Fit();
    }

    // Normalized Web Mercator coordinates, shared by paths and the PIM tile grid.
    private static Point Project(double latitude, double longitude)
    {
        var radians = Math.Clamp(latitude, -85.05112878, 85.05112878) * Math.PI / 180;
        return new Point((longitude + 180) / 360,
            Math.Clamp((1 - Math.Asinh(Math.Tan(radians)) / Math.PI) / 2, 0, 1));
    }

    private Point ToScreen(Point position) => ViewCenter + (position - _center) * WorldSize;

    private void Fit()
    {
        if (_bounds.IsEmpty || Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0) return;
        _center = new Point(_bounds.Left + _bounds.Width / 2, _bounds.Top + _bounds.Height / 2);
        _zoom = 17;
        while (_zoom > 0 && (_bounds.Width * WorldSize > Viewport.ActualWidth - 96
            || _bounds.Height * WorldSize > Viewport.ActualHeight - 96)) _zoom--;
        Draw();
    }

    private void Draw()
    {
        if (_api is null || _scope != _api.CurrentScopeGeneration || _bounds.IsEmpty) return;
        ZoomInButton.IsEnabled = _zoom < MaxZoom;
        ZoomOutButton.IsEnabled = _zoom > 0;
        PathLayer.Children.Clear();
        foreach (var segment in _segments)
        {
            if (segment.Path.Count == 0) continue;
            var positions = new PointCollection(segment.Path.Select(point => ToScreen(_points[point.Id])));
            // Distinct segments stay separate even when the server reports a gap.
            Shape shape;
            if (positions.Count == 1 || positions.All(position => position == positions[0]))
            {
                shape = new Ellipse { Width = 12, Height = 12, Fill = Brushes.White };
                Canvas.SetLeft(shape, positions[0].X - 6);
                Canvas.SetTop(shape, positions[0].Y - 6);
            }
            else
            {
                shape = new Polyline
                {
                    Points = positions, StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                };
            }
            shape.Tag = segment;
            shape.Cursor = Cursors.Hand;
            shape.MouseLeftButtonDown += OnSegmentClick;
            PathLayer.Children.Add(shape);
        }
        Highlight(_selected);
        DrawMarker();
        _tileRequest?.Cancel();
        _ = DrawTilesAsync(_api, _scope);
    }

    private void OnSegmentClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SegmentClicked?.Invoke((MobileLocationSegmentDto)((Shape)sender).Tag);
    }

    internal void Highlight(MobileLocationSegmentDto? selected)
    {
        _selected = selected;
        foreach (Shape shape in PathLayer.Children)
        {
            var segment = (MobileLocationSegmentDto)shape.Tag;
            var active = selected == segment;
            shape.Stroke = active ? (Brush)FindResource("PimPrimaryBrush")
                : segment.Kind == "stay" ? StayBrush : MoveBrush;
            shape.StrokeThickness = active ? 5 : 3;
            Panel.SetZIndex(shape, active ? 1 : 0);
        }
    }

    internal void MarkPoint(MobileManagedLocationPointDto? point)
    {
        _marker = point is { IsExcluded: false } && _points.TryGetValue(point.Id, out var position) ? position : null;
        DrawMarker();
    }

    private void DrawMarker()
    {
        MarkerLayer.Children.Clear();
        if (_marker is not { } marker) return;
        var position = ToScreen(marker);
        var dot = new Ellipse
        {
            Width = 12, Height = 12, Fill = (Brush)FindResource("PimDangerBrush"),
            Stroke = Brushes.White, StrokeThickness = 2,
        };
        Canvas.SetLeft(dot, position.X - 6);
        Canvas.SetTop(dot, position.Y - 6);
        MarkerLayer.Children.Add(dot);
    }

    private async Task DrawTilesAsync(ApiClient api, (long Client, long Credential) scope)
    {
        using var request = new CancellationTokenSource();
        _tileRequest = request;
        var token = request.Token;
        var zoom = _zoom;
        var span = 1 << zoom;
        var origin = ToScreen(new Point(0, 0));
        var requests = new List<(Image Target, int X, int Y)>();
        var visible = new HashSet<(int, int, int)>();
        TileLayer.Children.Clear();
        var firstRow = Math.Max(0, (int)Math.Floor(-origin.Y / TileSize));
        var firstColumn = (int)Math.Floor(-origin.X / TileSize);
        for (var y = firstRow; y < span && origin.Y + y * TileSize < Viewport.ActualHeight; y++)
        {
            for (var x = firstColumn; origin.X + x * TileSize < Viewport.ActualWidth; x++)
            {
                var column = (x % span + span) % span;
                var tile = new Image { Width = TileSize, Height = TileSize, Stretch = Stretch.Fill };
                Canvas.SetLeft(tile, origin.X + x * TileSize);
                Canvas.SetTop(tile, origin.Y + y * TileSize);
                TileLayer.Children.Add(tile);
                visible.Add((zoom, column, y));
                if (_tiles.TryGetValue((zoom, column, y), out var cached)) tile.Source = cached;
                else requests.Add((tile, column, y));
            }
        }
        foreach (var key in _tiles.Keys.Except(visible).ToArray()) _tiles.Remove(key);
        TileStatus.Text = requests.Count == 0 ? Attribution : "正在读取底图… · " + Attribution;
        try
        {
            if (requests.Count == 0) return;
            await Task.Delay(150, token); // Coalesce resizing and consecutive wheel steps.
            var results = await Task.WhenAll(requests.Select(tile => LoadTileAsync(tile.Target, tile.X, tile.Y)));
            if (!token.IsCancellationRequested && api.CurrentScopeGeneration == scope)
                TileStatus.Text = results.All(success => success) ? Attribution : "底图未完整加载，仍可查看轨迹 · " + Attribution;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (_tileRequest == request) _tileRequest = null;
        }

        async Task<bool> LoadTileAsync(Image target, int x, int y)
        {
            await _tileSlots.WaitAsync(token);
            try
            {
                using var operation = api.BeginOperationScope();
                if (operation.Generation != scope || token.IsCancellationRequested) return false;
                var bytes = await api.GetMapTileAsync(zoom, x, y, token);
                if (token.IsCancellationRequested || api.CurrentScopeGeneration != scope) return false;
                using var stream = new MemoryStream(bytes, writable: false);
                var bitmap = new PngBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.OnLoad).Frames[0];
                bitmap.Freeze();
                target.Source = bitmap;
                _tiles[(zoom, x, y)] = bitmap;
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                or OperationCanceledException or FormatException or NotSupportedException or ArgumentException
                or InvalidOperationException or COMException)
            {
                return false;
            }
            finally
            {
                _tileSlots.Release();
            }
        }
    }

    private void Zoom(int change, Point anchor)
    {
        if (_bounds.IsEmpty) return;
        var previousSize = WorldSize;
        _zoom = Math.Clamp(_zoom + change, 0, MaxZoom);
        if (previousSize == WorldSize) return;
        _center += (anchor - ViewCenter) * (1 / previousSize - 1 / WorldSize);
        _center.Y = Math.Clamp(_center.Y, 0, 1);
        Draw();
    }

    private void OnViewportChanged(object sender, SizeChangedEventArgs e) => Fit();
    private void OnFit(object sender, RoutedEventArgs e) => Fit();
    private void OnZoomIn(object sender, RoutedEventArgs e) => Zoom(1, ViewCenter);
    private void OnZoomOut(object sender, RoutedEventArgs e) => Zoom(-1, ViewCenter);

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        Zoom(Math.Sign(e.Delta), e.GetPosition(Viewport));
        e.Handled = true;
    }

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        if (!_bounds.IsEmpty && Viewport.CaptureMouse()) _dragStart = e.GetPosition(Viewport);
    }

    private void OnDrag(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start) return;
        var offset = e.GetPosition(Viewport) - start;
        Pan.X = offset.X;
        Pan.Y = offset.Y;
    }

    private void OnDragEnd(object sender, MouseButtonEventArgs e)
    {
        if (_dragStart is not { } start) return;
        _center -= (e.GetPosition(Viewport) - start) / WorldSize;
        _center.Y = Math.Clamp(_center.Y, 0, 1);
        ResetDrag();
        Draw();
    }

    private void OnLostCapture(object sender, MouseEventArgs e) => ResetDrag();

    private void ResetDrag()
    {
        _dragStart = null;
        Pan.X = Pan.Y = 0;
        if (Viewport.IsMouseCaptured) Viewport.ReleaseMouseCapture();
    }
}
