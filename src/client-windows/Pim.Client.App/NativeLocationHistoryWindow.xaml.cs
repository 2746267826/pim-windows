using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;

namespace Pim.Client.App;

public partial class NativeLocationHistoryWindow : Window
{
    private readonly AuthService _auth;
    private readonly ApiClient _api;
    private readonly DispatcherTimer _networkTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly List<string?> _pageCursors = [];
    private (long Client, long Credential) _scope;
    private CancellationTokenSource? _refresh;
    private CancellationTokenSource? _points;
    private LocationHistoryRange? _range;
    private string? _nextCursor;
    private bool _changing = true;
    private bool _closed;
    private bool _offline;

    internal NativeLocationHistoryWindow(AuthService auth, ApiClient api)
    {
        _auth = auth;
        _api = api;
        _scope = api.CurrentScopeGeneration;
        InitializeComponent();
        ResetFilters();
        TrackMap.SegmentClicked += SelectSegment;
        _api.ExternalScopeChanged += OnScopeChanged;
        _auth.SessionChanged += OnSessionChanged;
        _networkTimer.Tick += OnNetworkSettled;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    private static readonly DeviceChoice AllDevices = new(null, "全部设备");

    private void ResetFilters()
    {
        _changing = true;
        var today = DateTimeOffset.UtcNow.ToOffset(LocationHistoryRange.BeijingOffset).Date;
        StartDate.SelectedDate = today.AddDays(-6);
        EndDate.SelectedDate = today;
        DeviceBox.ItemsSource = new[] { AllDevices };
        DeviceBox.SelectedIndex = 0;
        _changing = false;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await RefreshAsync(force: false);
    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_changing && IsLoaded) await RefreshAsync(force: false);
    }

    private void OnInvalidDate(object sender, DatePickerDateValidationErrorEventArgs e)
    {
        e.ThrowException = false;
        ((DatePicker)sender).SelectedDate = null;
        ClearResults();
        StatusText.Text = "日期格式无效，请重新选择。";
    }

    // ApiClient renews an expired access token before sending the first read.
    private bool HasReadableSession => _auth.IsAuthenticated || _auth.IsAccessTokenRenewalDue;

    internal async Task RefreshAsync(bool force = true)
    {
        if (_closed || _changing || _scope != _api.CurrentScopeGeneration) return;
        _networkTimer.Stop();
        ClearResults();
        if (!HasReadableSession)
        {
            StatusText.Text = "请先登录，再刷新历史位置。";
            return;
        }
        if (_offline && !force)
        {
            StatusText.Text = "网络已断开，恢复连接后将重新读取。";
            return;
        }
        if (StartDate.SelectedDate is not { } start || EndDate.SelectedDate is not { } end
            || start > end || start == DateTime.MinValue || end == DateTime.MaxValue.Date)
        {
            StatusText.Text = "请选择有效的起止日期，结束日期不能早于开始日期。";
            return;
        }

        var range = new LocationHistoryRange(DateOnly.FromDateTime(start), DateOnly.FromDateTime(end),
            (DeviceBox.SelectedItem as DeviceChoice)?.Id);
        _range = range;
        using var request = new CancellationTokenSource();
        _refresh = request;
        var token = request.Token;
        StatusText.Text = "正在读取历史位置…";
        try
        {
            // A temporarily unavailable analytics endpoint must not hide the usable sections.
            var devices = ReadAsync(StatusText, token, () => _api.GetMobileDevicesAsync(token),
                reply => ShowDevices(Require(reply?.Code, reply?.Data), range.DeviceId));
            var sections = await Task.WhenAll(
                devices,
                ReadAsync(OverviewText, token, () => _api.GetLocationOverviewAsync(range, force, token),
                    reply => ShowOverview(Require(reply?.Code, reply?.Data), range)),
                ReadAsync(TrackSummary, token, () => _api.GetLocationTracksAsync(range, force, token),
                    reply => ShowTracks(Require(reply?.Code, reply?.Data), range)),
                ReadAsync(PlacesStatus, token, () => _api.GetFrequentPlacesAsync(range, force, token),
                    reply => ShowPlaces(Require(reply?.Code, reply?.Data))),
                ReadAsync(MovementText, token, () => _api.GetMovementStatsAsync(range, force, token),
                    reply => ShowMovement(Require(reply?.Code, reply?.Data))),
                ReadPointsAsync(0));
            if (!CanApply(token)) return;
            if (sections.Any(success => success)) _offline = false;
            if (!sections[0]) StatusText.Text = "设备列表读取失败。" + StatusText.Text;
            else if (sections.Any(success => !success)) StatusText.Text = "部分数据未能读取，请查看各项提示或刷新重试。";
            else StatusText.Text = "已读取当前范围的服务器记录。";
        }
        finally
        {
            if (ReferenceEquals(request, _refresh)) _refresh = null;
        }
    }

    private bool CanApply(CancellationToken token) => !_closed && !token.IsCancellationRequested
        && _scope == _api.CurrentScopeGeneration && HasReadableSession;

    private async Task<bool> ReadAsync<T>(TextBlock status, CancellationToken token, Func<Task<T>> fetch, Action<T> show)
    {
        if (!CanApply(token)) return false;
        try
        {
            using var scope = _api.BeginOperationScope();
            if (scope.Generation != _scope) return false;
            status.Text = "正在读取…";
            var response = await fetch();
            if (!CanApply(token)) return false;
            status.Text = "";
            show(response);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
            or JsonException or OperationCanceledException or ArgumentException or InvalidOperationException
            or NotSupportedException)
        {
            if (!CanApply(token)) return false;
            status.Text = ex switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => "登录已失效，请重新登录。",
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => "当前账号没有读取权限。",
                HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "服务器未提供此数据，请刷新重试。",
                HttpRequestException { StatusCode: { } code } => $"服务器返回 HTTP {(int)code}，请刷新重试。",
                OperationCanceledException => "读取超时，请刷新重试。",
                InvalidDataException or JsonException or ArgumentException => "服务器返回的数据无效，请刷新重试。",
                _ => "读取失败，请检查网络后刷新重试。",
            };
            return false;
        }
    }

    private static T Require<T>(int? code, T? data) where T : class
        => code == 0 && data is not null ? data : throw new InvalidDataException();

    private void ShowDevices(List<MobileDeviceDto> devices, string? selected)
    {
        if (devices.Any(d => d is null || string.IsNullOrWhiteSpace(d.DeviceId))) throw new InvalidDataException();
        var choices = new List<DeviceChoice> { AllDevices };
        foreach (var device in devices.DistinctBy(d => d.DeviceId))
        {
            var label = string.IsNullOrWhiteSpace(device.DisplayName) || device.DisplayName == device.DeviceId
                ? device.DeviceId : $"{device.DisplayName}（{device.DeviceId}）";
            choices.Add(new DeviceChoice(device.DeviceId, label));
        }
        // Keep a removed device's filter explicit, never silently widen it to all devices.
        if (selected is not null && choices.All(choice => choice.Id != selected))
            choices.Add(new DeviceChoice(selected, $"{selected}（已不在设备列表中）"));
        _changing = true;
        DeviceBox.ItemsSource = choices;
        DeviceBox.SelectedItem = choices.First(choice => choice.Id == selected);
        _changing = false;
    }

    private void ShowTracks(List<MobileLocationTrackDto> tracks, LocationHistoryRange range)
    {
        foreach (var track in tracks)
        {
            if (track is null || string.IsNullOrWhiteSpace(track.DeviceId) || string.IsNullOrWhiteSpace(track.Id)
                || (range.DeviceId is not null && track.DeviceId != range.DeviceId)
                || track.StartUtc < range.StartUtc || track.EndUtc >= range.EndUtc || track.StartUtc > track.EndUtc
                || track.QualityFlags is null || track.Segments is null || track.Segments.Any(segment =>
                    segment is null || segment.DeviceId != track.DeviceId || segment.TrackId != track.Id
                    || string.IsNullOrWhiteSpace(segment.Id) || segment.QualityFlags is null || segment.Path is null
                    || segment.StartUtc < track.StartUtc || segment.EndUtc > track.EndUtc || segment.StartUtc > segment.EndUtc
                    || segment.Path.Any(p => p is null || string.IsNullOrWhiteSpace(p.Id)
                        || !ValidCoordinates(p.Latitude, p.Longitude))))
                throw new InvalidDataException();
        }
        TrackBox.ItemsSource = tracks.Select(track => new TrackRow(track)).ToArray();
        if (tracks.Count == 0) TrackSummary.Text = "当前范围暂无可用轨迹。";
        else TrackBox.SelectedIndex = 0;
    }

    private void OnTrackChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changing || TrackBox.SelectedItem is not TrackRow row) return;
        TrackSummary.Text = row.Summary;
        _changing = true;
        try
        {
            SegmentList.ItemsSource = row.Track.Segments.Select(segment => new SegmentRow(segment)).ToArray();
            SegmentList.SelectedIndex = row.Track.Segments.Count > 0 ? 0 : -1;
            SegmentOnly.IsEnabled = SegmentList.SelectedIndex >= 0;
            TrackMap.ShowTrack(_api, _scope, row.Track);
            TrackMap.MarkPoint((PointList.SelectedItem as PointRow)?.Point);
        }
        finally
        {
            _changing = false;
        }
        UpdateSegment();
    }

    private void SelectSegment(MobileLocationSegmentDto segment)
    {
        var row = SegmentList.Items.Cast<SegmentRow>().FirstOrDefault(item => item.Segment == segment);
        if (row is null) return;
        SegmentList.SelectedItem = row;
        SegmentList.ScrollIntoView(row);
    }

    private void OnSegmentChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_changing) UpdateSegment();
    }

    private void UpdateSegment()
    {
        var row = SegmentList.SelectedItem as SegmentRow;
        SegmentDetail.Text = row?.Detail ?? "暂无分段。";
        TrackMap.Highlight(row?.Segment);
        if (SegmentOnly.IsChecked != true) return;
        if (row is null) SegmentOnly.IsChecked = false;
        else _ = ReadPointsAsync(0);
    }

    private async void OnPointScopeChanged(object sender, RoutedEventArgs e)
    {
        if (!_changing) await ReadPointsAsync(0);
    }

    private async void OnNextPage(object sender, RoutedEventArgs e) => await ReadPointsAsync(1);
    private async void OnPreviousPage(object sender, RoutedEventArgs e) => await ReadPointsAsync(-1);

    private async Task<bool> ReadPointsAsync(int direction)
    {
        if (_range is not { } range || _closed) return false;
        if (direction == 0) ClearPoints();
        else if (_points is not null || (direction > 0 ? _nextCursor is null : _pageCursors.Count <= 1)) return false;
        var segment = SegmentOnly.IsChecked == true ? (SegmentList.SelectedItem as SegmentRow)?.Segment : null;
        if (segment is not null) range = range with { DeviceId = segment.DeviceId };
        var cursor = direction switch { 1 => _nextCursor, -1 => _pageCursors[^2], _ => null };
        using var request = new CancellationTokenSource();
        _points = request;
        NextButton.IsEnabled = PreviousButton.IsEnabled = false;
        try
        {
            var loaded = await ReadAsync(PointStatus, request.Token,
                () => _api.GetLocationPointsAsync(range, segment?.Id, cursor, request.Token),
                reply =>
                {
                    var page = Require(reply?.Code, reply?.Data);
                    if (page.Items is null || page.Items.Count > 100 || page.Items.Any(p => p is null
                        || string.IsNullOrWhiteSpace(p.Id) || string.IsNullOrWhiteSpace(p.DeviceId)
                        || (range.DeviceId is not null && p.DeviceId != range.DeviceId)
                        || p.RecordedAtUtc < range.StartUtc || p.RecordedAtUtc >= range.EndUtc
                        || !ValidCoordinates(p.Latitude, p.Longitude) || (segment is not null && p.IsExcluded)
                        || p.OriginalLatitude.HasValue != p.OriginalLongitude.HasValue
                        || (p.OriginalLatitude is { } lat && p.OriginalLongitude is { } lon && !ValidCoordinates(lat, lon)))
                        || (page.HasMore && (string.IsNullOrWhiteSpace(page.NextCursor) || page.NextCursor == cursor
                            || (direction > 0 && _pageCursors.Contains(page.NextCursor)))))
                        throw new InvalidDataException();
                    if (direction < 0) _pageCursors.RemoveAt(_pageCursors.Count - 1);
                    else _pageCursors.Add(cursor);
                    _nextCursor = page.HasMore ? page.NextCursor : null;
                    var rows = page.Items.Where(p => p.DeletedAtUtc is null).Select(p => new PointRow(p)).ToArray();
                    PointList.ItemsSource = rows;
                    PointList.SelectedIndex = rows.Length > 0 ? 0 : -1;
                    PointStatus.Text = rows.Length == 0 ? "本页暂无定位点。"
                        : $"第 {_pageCursors.Count} 页 · 本页 {rows.Length} 个点 · "
                          + (segment is null ? "全部定位点（含已排除）" : "所选分段");
                });
            // Selecting a segment can supersede the initial page before the other panels
            // finish. Only the active page may contribute an error to the refresh status.
            return loaded || request.IsCancellationRequested;
        }
        finally
        {
            if (ReferenceEquals(request, _points))
            {
                _points = null;
                PreviousButton.IsEnabled = _pageCursors.Count > 1;
                NextButton.IsEnabled = _nextCursor is not null;
            }
        }
    }

    private void OnPointChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = PointList.SelectedItem as PointRow;
        PointDetail.Text = row?.Detail ?? "";
        TrackMap.MarkPoint(row?.Point);
    }

    private void ClearPoints()
    {
        _points?.Cancel();
        _points = null;
        _pageCursors.Clear();
        _nextCursor = null;
        PreviousButton.IsEnabled = NextButton.IsEnabled = false;
        PointList.ItemsSource = null;
        PointStatus.Text = PointDetail.Text = "";
    }

    private void ClearResults()
    {
        _refresh?.Cancel();
        _refresh = null;
        _range = null;
        _changing = true;
        TrackMap.Clear();
        TrackBox.ItemsSource = SegmentList.ItemsSource = null;
        SegmentOnly.IsChecked = SegmentOnly.IsEnabled = false;
        ClearPoints();
        PlaceList.ItemsSource = DayList.ItemsSource = null;
        OverviewText.Text = QualityText.Text = TrackSummary.Text = SegmentDetail.Text = "";
        PlacesStatus.Text = MovementText.Text = "";
        _changing = false;
    }

    private void OnSessionChanged()
    {
        // Natural renewal keeps the operation scope. An unsuccessful renewal may log out
        // from inside the auth retry, where no ExternalScopeChanged event is raised.
        if (!_auth.IsAuthenticated) OnScopeChanged();
    }

    private void OnScopeChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(OnScopeChanged));
            return;
        }
        if (_closed) return;
        _networkTimer.Stop();
        ClearResults();
        ResetFilters();
        _scope = _api.CurrentScopeGeneration;
        StatusText.Text = _auth.IsAuthenticated ? "账号或服务器已更换，请刷新历史位置。" : "请先登录，再刷新历史位置。";
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        => Dispatcher.BeginInvoke(new Action(() => NetworkChanged(e.IsAvailable)));

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
        => Dispatcher.BeginInvoke(new Action(() => NetworkChanged(NetworkInterface.GetIsNetworkAvailable())));

    internal void NetworkChanged(bool available)
    {
        if (_closed) return;
        _networkTimer.Stop();
        _offline = !available;
        if (!HasReadableSession || _scope != _api.CurrentScopeGeneration) return;
        ClearResults();
        StatusText.Text = available ? "网络已变化，正在重新连接…" : "网络已断开，恢复连接后将重新读取。";
        if (available) _networkTimer.Start();
    }

    private async void OnNetworkSettled(object? sender, EventArgs e)
    {
        _networkTimer.Stop();
        await RefreshAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _networkTimer.Stop();
        _networkTimer.Tick -= OnNetworkSettled;
        _api.ExternalScopeChanged -= OnScopeChanged;
        _auth.SessionChanged -= OnSessionChanged;
        TrackMap.SegmentClicked -= SelectSegment;
        ClearResults();
        DeviceBox.ItemsSource = null;
    }
}
