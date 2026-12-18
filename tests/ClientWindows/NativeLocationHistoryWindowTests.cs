using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Web;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;
using Button = System.Windows.Controls.Button;
using Ellipse = System.Windows.Shapes.Ellipse;
using Image = System.Windows.Controls.Image;
using ListView = System.Windows.Controls.ListView;
using Polyline = System.Windows.Shapes.Polyline;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeLocationHistoryWindowTests(WpfApplicationFixture wpf)
{
    [Fact]
    public Task WorkbenchOpensOneOwnedReadOnlyWindowAndLoggedOutRefreshSendsNothing()
        => wpf.RunAsync(async () =>
        {
            using var session = new Session();
            var workbench = new NativeWorkbenchWindow(session.Auth, session.Api);
            try
            {
                workbench.Show();
                Click(workbench.LocationHistoryButton);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var history = Assert.Single(workbench.OwnedWindows.OfType<NativeLocationHistoryWindow>());
                Assert.True(history.IsVisible);
                Assert.Contains("只读", history.Title);
                Click(workbench.LocationHistoryButton);
                Assert.Same(history, Assert.Single(workbench.OwnedWindows.OfType<NativeLocationHistoryWindow>()));
                Click(history.RefreshButton);
                Assert.Contains("请先登录", history.StatusText.Text);
                Assert.Empty(session.Calls);
            }
            finally
            {
                workbench.Close();
            }
        });

    [Fact]
    public Task WorkbenchFiltersServerResultsAndLinksMapSegmentsAndPointPages()
        => wpf.RunAsync(async () =>
        {
            using var session = new Session();
            await session.LoginAsync();
            var workbench = new NativeWorkbenchWindow(session.Auth, session.Api);
            try
            {
                workbench.Show();
                Click(workbench.LocationHistoryButton);
                var window = Assert.Single(workbench.OwnedWindows.OfType<NativeLocationHistoryWindow>());
                await UntilAsync(() => window.StatusText.Text.StartsWith("已读取"));
                Assert.Equal(2, window.DeviceBox.Items.Count);
                Assert.Single(window.TrackBox.Items);
                Assert.Equal(2, window.SegmentList.Items.Count);
                Assert.Contains("里程 24 公里", window.OverviewText.Text);
                Assert.Contains("停留 1 次", window.OverviewText.Text);
                Assert.Contains("定位缺失", window.QualityText.Text);
                Assert.Contains("最高速度 36 公里/小时", window.MovementText.Text);
                Assert.Contains("1 小时", window.MovementText.Text);
                Assert.Equal("合成地点甲", Cell(window.PlaceList, 0));
                Assert.Equal("3", Cell(window.PlaceList, 4));
                Assert.Equal("24 公里", Cell(window.DayList, 1));
                Assert.Equal(2, window.PointList.Items.Count);
                Assert.Contains("当前坐标 0.120000, 0.200000", window.PointDetail.Text);
                Assert.Contains("原始坐标 0.100000, 0.200000", window.PointDetail.Text);
                Assert.Contains("已修正", window.PointDetail.Text);
                Assert.Contains("09:00:00", window.PointDetail.Text);

                var map = window.TrackMap;
                await UntilAsync(() => map.TileLayer.Children.OfType<Image>().Any(tile => tile.Source is not null));
                Assert.Equal(2, map.PathLayer.Children.Count);
                var move = Assert.IsType<Polyline>(map.PathLayer.Children[0]);
                Assert.Equal(2, move.Points.Count);
                var stay = Assert.IsType<Ellipse>(map.PathLayer.Children[1]);
                Assert.True(move.StrokeThickness > stay.StrokeThickness);
                Assert.Single(map.MarkerLayer.Children);
                window.PointList.SelectedIndex = 1;
                Assert.Contains("已排除", window.PointDetail.Text);
                Assert.Contains("不计入轨迹和统计", window.PointDetail.Text);
                Assert.Empty(map.MarkerLayer.Children);
                Assert.Equal(2, map.PathLayer.Children.Count);

                Click(window.NextButton);
                await UntilAsync(() => window.PreviousButton.IsEnabled);
                Assert.Contains("第 2 页", window.PointStatus.Text);
                Assert.Contains("手动补点，无采集值", window.PointDetail.Text);
                Assert.False(window.NextButton.IsEnabled);
                Assert.Equal("page+/=", session.LastPointQuery["Cursor"]);
                Click(window.PreviousButton);
                await UntilAsync(() => window.NextButton.IsEnabled);
                Assert.Contains("第 1 页", window.PointStatus.Text);
                Assert.Null(session.LastPointQuery["Cursor"]);

                stay.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                });
                Assert.Equal(1, window.SegmentList.SelectedIndex);
                Assert.True(stay.StrokeThickness > move.StrokeThickness);
                window.SegmentOnly.IsChecked = true;
                await UntilAsync(() => window.PointStatus.Text.Contains("所选分段"));
                Assert.Equal("false", session.LastPointQuery["IncludeExcluded"]);
                Assert.Equal("stay-segment", session.LastPointQuery["SegmentId"]);
                Assert.Equal(session.Device, session.LastPointQuery["DeviceId"]);
                Assert.Single(window.PointList.Items);
                Assert.Contains("手动补点", window.PointDetail.Text);
                window.SegmentList.SelectedIndex = 0;
                await UntilAsync(() => window.PointDetail.Text.Contains("已修正"));
                Assert.Equal("move-segment", session.LastPointQuery["SegmentId"]);
                Assert.True(move.StrokeThickness > stay.StrokeThickness);
                window.SegmentOnly.IsChecked = false;
                await UntilAsync(() => window.NextButton.IsEnabled);
                Assert.Equal("true", session.LastPointQuery["IncludeExcluded"]);
                Assert.Null(session.LastPointQuery["SegmentId"]);
                Assert.Null(session.LastPointQuery["DeviceId"]);

                window.StartDate.SelectedDate = null;
                Assert.Contains("有效的起止日期", window.StatusText.Text);
                Assert.Empty(window.PointList.Items);
                Assert.Empty(map.PathLayer.Children);
                var day = new DateTime(2026, 11, 22);
                window.EndDate.SelectedDate = day;
                window.StartDate.SelectedDate = day.AddDays(1);
                Assert.Contains("结束日期不能早于开始日期", window.StatusText.Text);
                window.StartDate.SelectedDate = day;
                await UntilAsync(() => window.StatusText.Text.StartsWith("已读取"));
                window.DeviceBox.SelectedIndex = 1;
                await UntilAsync(() => window.StatusText.Text.StartsWith("已读取"));
                Assert.Equal(session.Device, window.DeviceBox.SelectedValue);
                Assert.Equal(session.Device, session.LastPointQuery["DeviceId"]);
                Assert.Equal("2026-11-21T16:00:00.0000000Z", session.LastPointQuery["RangeStartUtc"]);
                Assert.Equal("2026-11-22T16:00:00.0000000Z", session.LastPointQuery["RangeEndUtc"]);
                Assert.Equal("2026-11-22", Cell(window.DayList, 0));

                session.Latitude = 0.125;
                session.PlaceName = "合成地点乙";
                Click(window.RefreshButton);
                await UntilAsync(() => window.StatusText.Text.StartsWith("已读取"));
                Assert.Contains("当前坐标 0.125000", window.PointDetail.Text);
                Assert.Equal("合成地点乙", Cell(window.PlaceList, 0));
                var analytics = session.Calls.Where(uri => uri.AbsolutePath.Contains("/analytics/")).TakeLast(4).ToList();
                Assert.Equal(4, analytics.Count);
                Assert.All(analytics, uri =>
                {
                    var query = HttpUtility.ParseQueryString(uri.Query);
                    Assert.Equal("true", query["force"]);
                    Assert.Equal(session.Device, query["DeviceId"]);
                    Assert.Equal("Asia/Shanghai", query["Timezone"]);
                });
            }
            finally
            {
                workbench.Close();
            }
        });

    [Fact]
    public Task IsolatesPartialFailuresKeepsPageForRetryAndClearsOnEmptyResult()
        => wpf.RunAsync(async () =>
        {
            using var session = new Session { FailPlaces = true, FailTiles = true };
            await session.LoginAsync();
            var window = new NativeLocationHistoryWindow(session.Auth, session.Api);
            try
            {
                window.Show();
                await UntilAsync(() => window.StatusText.Text.Contains("部分数据"));
                await UntilAsync(() => window.TrackMap.TileStatus.Text.Contains("底图未完整加载"));
                Assert.Contains("HTTP 503", window.PlacesStatus.Text);
                Assert.Empty(window.PlaceList.Items);
                Assert.Equal(2, window.TrackMap.PathLayer.Children.Count);
                Assert.Equal(2, window.PointList.Items.Count);
                session.FailNextPage = true;
                Click(window.NextButton);
                await UntilAsync(() => window.PointStatus.Text.Contains("HTTP 503"));
                Assert.Contains("已修正", window.PointDetail.Text);
                Assert.True(window.NextButton.IsEnabled);
                Assert.False(window.PreviousButton.IsEnabled);
                session.FailNextPage = false;
                Click(window.NextButton);
                await UntilAsync(() => window.PointStatus.Text.Contains("第 2 页"));
                Assert.Contains("手动补点", window.PointDetail.Text);

                session.FailPlaces = false;
                session.MalformedTracks = true;
                await window.RefreshAsync();
                Assert.Contains("数据无效", window.TrackSummary.Text);
                Assert.Empty(window.TrackMap.PathLayer.Children);
                Assert.Equal("合成地点甲", Cell(window.PlaceList, 0));
                session.MalformedTracks = false;
                session.Empty = true;
                await window.RefreshAsync();
                Assert.Contains("没有参与分析", window.OverviewText.Text);
                Assert.Contains("暂无可用轨迹", window.TrackSummary.Text);
                Assert.Contains("暂无定位点", window.PointStatus.Text);
                Assert.Contains("暂无常去地点", window.PlacesStatus.Text);
                Assert.Contains("暂无每日移动记录", window.MovementText.Text);
                Assert.Empty(window.PointDetail.Text);
                Assert.Empty(window.SegmentList.Items);
                Assert.Empty(window.TrackMap.TileLayer.Children);
                Assert.False(window.NextButton.IsEnabled);
                Assert.False(window.PreviousButton.IsEnabled);
                session.Empty = false;
                await window.RefreshAsync();
                Assert.Contains("已修正", window.PointDetail.Text);
                Assert.True(window.NextButton.IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task LatestRefreshWinsAndNetworkReconnectReloadsTheCurrentDevice()
        => wpf.RunAsync(async () =>
        {
            using var session = new Session();
            await session.LoginAsync();
            var window = new NativeLocationHistoryWindow(session.Auth, session.Api);
            try
            {
                await window.RefreshAsync();
                window.DeviceBox.SelectedIndex = 1;
                var delayed = session.HoldNextPoints();
                var older = window.RefreshAsync();
                Assert.False(older.IsCompleted);
                session.Latitude = 0.145;
                await window.RefreshAsync();
                Assert.Contains("当前坐标 0.145000", window.PointDetail.Text);
                delayed.SetResult();
                await older;
                Assert.Contains("当前坐标 0.145000", window.PointDetail.Text);

                var pending = session.HoldNextPoints();
                var interrupted = window.RefreshAsync();
                window.NetworkChanged(false);
                Assert.Contains("网络已断开", window.StatusText.Text);
                Assert.Empty(window.PointList.Items);
                Assert.Empty(window.PlaceList.Items);
                pending.SetResult();
                await interrupted;
                Assert.Empty(window.PointDetail.Text);
                Assert.Contains("网络已断开", window.StatusText.Text);
                var count = session.Calls.Count(uri => uri.AbsolutePath.StartsWith("/api/v1/mobile/"));
                session.Latitude = 0.155;
                window.NetworkChanged(true);
                window.NetworkChanged(true);
                await UntilAsync(() => window.StatusText.Text.StartsWith("已读取"));
                Assert.Equal(count + 6, session.Calls.Count(uri => uri.AbsolutePath.StartsWith("/api/v1/mobile/")));
                Assert.Equal(session.Device, session.LastPointQuery["DeviceId"]);
                Assert.Contains("当前坐标 0.155000", window.PointDetail.Text);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ReconnectRenewsExpiredAccessTokenAndReadsCurrentFilters()
        => wpf.RunAsync(async () =>
        {
            using var session = new Session();
            await session.LoginAsync();
            var window = new NativeLocationHistoryWindow(session.Auth, session.Api);
            try
            {
                window.Show();
                await UntilAsync(() => window.StatusText.Text.StartsWith("已读取"));
                var generation = session.Api.CurrentScopeGeneration;
                window.NetworkChanged(false);
                session.Calls.Clear();
                session.Clock.Advance(TimeSpan.FromMinutes(16));
                Assert.False(session.Auth.IsAuthenticated);
                Assert.True(session.Auth.IsAccessTokenRenewalDue);

                window.StartDate.SelectedDate = new DateTime(2026, 11, 22);
                window.EndDate.SelectedDate = new DateTime(2026, 11, 23);
                window.DeviceBox.SelectedIndex = 1;
                Assert.Contains("网络已断开", window.StatusText.Text);
                Assert.Equal(0, session.RefreshCalls);
                Assert.DoesNotContain(session.Calls, uri => uri.AbsolutePath.StartsWith("/api/v1/mobile/"));

                session.Latitude = 0.175;
                window.NetworkChanged(true);
                Assert.Contains("正在重新连接", window.StatusText.Text);
                await UntilAsync(() => window.StatusText.Text.StartsWith("已读取"));
                Assert.Equal(1, session.RefreshCalls);
                Assert.True(session.Auth.IsAuthenticated);
                Assert.Equal(generation, session.Api.CurrentScopeGeneration);
                Assert.Equal(session.Device, window.DeviceBox.SelectedValue);
                var reads = session.Calls.Where(uri => uri.AbsolutePath.StartsWith("/api/v1/mobile/location/")).ToList();
                Assert.Equal(5, reads.Count);
                Assert.All(reads, uri =>
                {
                    var query = HttpUtility.ParseQueryString(uri.Query);
                    Assert.Equal(session.Device, query["DeviceId"]);
                    Assert.Equal("2026-11-21T16:00:00.0000000Z", query["RangeStartUtc"]);
                    Assert.Equal("2026-11-23T16:00:00.0000000Z", query["RangeEndUtc"]);
                });
                Assert.Contains("当前坐标 0.175000", window.PointDetail.Text);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task FailedTokenRenewalWhilePagingClearsHistoryWithoutAnExternalScopeEvent()
        => wpf.RunAsync(async () =>
        {
            using var session = new Session();
            await session.LoginAsync();
            var window = new NativeLocationHistoryWindow(session.Auth, session.Api);
            try
            {
                await window.RefreshAsync();
                Assert.Contains("当前坐标", window.PointDetail.Text);
                var generation = session.Api.CurrentScopeGeneration;
                session.ExpireSession = true;
                Click(window.NextButton);
                await UntilAsync(() => window.StatusText.Text.Contains("请先登录"));
                Assert.False(session.Auth.IsAuthenticated);
                Assert.Equal(generation, session.Api.CurrentScopeGeneration);
                Assert.Empty(window.PointDetail.Text);
                Assert.Empty(window.TrackBox.Items);
                Assert.Empty(window.PlaceList.Items);
                Assert.Empty(window.DayList.Items);
                Assert.Single(window.DeviceBox.Items);
                Assert.False(window.PreviousButton.IsEnabled);
                Assert.False(window.NextButton.IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task LogoutNewAccountServerSwitchAndCloseInvalidatePendingReads()
        => wpf.RunAsync(async () =>
        {
            using var session = new Session();
            await session.LoginAsync();
            var window = new NativeLocationHistoryWindow(session.Auth, session.Api);
            try
            {
                window.Show();
                await UntilAsync(() => window.StatusText.Text.StartsWith("已读取"));
                window.DeviceBox.SelectedIndex = 1;
                await UntilAsync(() => window.StatusText.Text.StartsWith("已读取"));
                var release = session.HoldNextPoints();
                var oldAccount = window.RefreshAsync();
                Assert.False(oldAccount.IsCompleted);
                session.Auth.Logout();
                Assert.Contains("请先登录", window.StatusText.Text);
                Assert.Single(window.DeviceBox.Items);
                Assert.Null(window.DeviceBox.SelectedValue);
                Assert.Empty(window.TrackBox.Items);
                Assert.Empty(window.TrackMap.PathLayer.Children);
                Assert.Empty(window.TrackMap.TileLayer.Children);
                Assert.Empty(window.TrackMap.MarkerLayer.Children);
                Assert.Empty(window.PlaceList.Items);
                Assert.Empty(window.DayList.Items);
                Assert.Empty(window.OverviewText.Text);

                session.Device = "synthetic-B";
                session.PlaceName = "合成地点乙";
                session.Latitude = 0.165;
                await session.LoginAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await window.RefreshAsync();
                release.SetResult();
                await oldAccount;
                Assert.Null(session.LastPointQuery["DeviceId"]);
                Assert.Contains("synthetic-B", window.PointDetail.Text);
                Assert.Contains("0.165000", window.PointDetail.Text);
                Assert.DoesNotContain("synthetic-A", window.PointDetail.Text);
                Assert.Equal("合成地点乙", Cell(window.PlaceList, 0));
                session.Auth.ServerUrl = "https://other.example.test";
                Assert.Empty(window.PointList.Items);
                Assert.Single(window.DeviceBox.Items);
                Assert.Null(window.DeviceBox.SelectedValue);
                Assert.Empty(window.TrackMap.PathLayer.Children);
                Assert.Empty(window.MovementText.Text);
                await session.LoginAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var finish = session.HoldNextPoints();
                var closing = window.RefreshAsync();
                window.Close();
                finish.SetResult();
                await closing;
                Assert.Empty(window.PointList.Items);
                Assert.Empty(window.TrackMap.TileLayer.Children);
                Assert.Empty(window.DeviceBox.Items);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });

    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static string Cell(ListView list, int column)
    {
        var cell = new TextBlock { DataContext = Assert.Single(list.Items.Cast<object>()) };
        var view = Assert.IsType<GridView>(list.View);
        BindingOperations.SetBinding(cell, TextBlock.TextProperty, view.Columns[column].DisplayMemberBinding);
        return cell.Text;
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        var elapsed = Stopwatch.StartNew();
        while (!ready() && elapsed.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(15);
        Assert.True(ready());
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    // Use the production AuthService, HTTP client and WPF dispatcher with a controllable
    // clock and synthetic responses, including late replies after cancellation or identity change.
    private sealed class Session : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pim-history-");
        private TaskCompletionSource? _heldPoints;
        private const string PointsPath = "/api/v1/mobile/location/points";
        private const string Analytics = "/api/v1/mobile/location/analytics/";
        private static readonly DateTimeOffset Timestamp = new(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);

        public Session()
        {
            Api = new ApiClient(() => new Transport(this));
            Api.SetBaseUrl("https://history.example.test");
            Auth = new AuthService(Api, Path.Combine(_root.FullName, "session.bin"), Clock);
        }

        public ApiClient Api { get; }
        public AuthService Auth { get; }
        public MutableTimeProvider Clock { get; } = new(Timestamp);
        public int RefreshCalls { get; private set; }
        private string AccessToken => $"fixture-{Device}-{RefreshCalls}";
        private string RefreshToken => $"renew-{Device}-{RefreshCalls}";
        public ConcurrentQueue<Uri> Calls { get; } = new();
        public string Device { get; set; } = "synthetic-A";
        public string PlaceName { get; set; } = "合成地点甲";
        public double Latitude { get; set; } = 0.12;
        public bool FailNextPage { get; set; }
        public bool FailPlaces { get; set; }
        public bool FailTiles { get; set; }
        public bool ExpireSession { get; set; }
        public bool MalformedTracks { get; set; }
        public bool Empty { get; set; }
        public System.Collections.Specialized.NameValueCollection LastPointQuery
            => HttpUtility.ParseQueryString(Calls.Last(uri => uri.AbsolutePath == PointsPath).Query);

        public async Task LoginAsync() => Assert.True(await Auth.LoginAsync(Device, "synthetic-only"));

        public TaskCompletionSource HoldNextPoints()
            => _heldPoints = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose() => _root.Delete(recursive: true);

        private sealed class Transport(Session session) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
                => session.SendAsync(request);
        }

        private HttpResponseMessage IssueTokens() => Ok(new
        {
            accessToken = AccessToken, refreshToken = RefreshToken, expiresAt = Clock.GetUtcNow().AddMinutes(15),
            user = new { id = Device, username = Device, role = "user" },
        });

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            Assert.Contains(uri.Host, new[] { "history.example.test", "other.example.test" });
            var path = uri.AbsolutePath;
            if (path == "/api/v1/auth/login") return IssueTokens();
            if (path == "/api/v1/auth/refresh")
            {
                if (ExpireSession) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                Assert.Equal(HttpMethod.Post, request.Method);
                var refresh = await request.Content!.ReadFromJsonAsync<RefreshRequest>();
                Assert.Equal(RefreshToken, refresh?.RefreshToken);
                RefreshCalls++;
                return IssueTokens();
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            Calls.Enqueue(uri);
            if (path.StartsWith("/api/v1/tiles/", StringComparison.Ordinal))
            {
                if (FailTiles) return new HttpResponseMessage(HttpStatusCode.BadGateway);
                return new HttpResponseMessage
                {
                    Content = new ByteArrayContent(Convert.FromBase64String(
                        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="))
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") },
                    },
                };
            }

            Assert.Equal(AccessToken, request.Headers.Authorization?.Parameter);
            if (ExpireSession) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (path == "/api/v1/mobile/devices")
                return Ok(new[] { new
                {
                    id = "00000000-0000-0000-0000-000000000001", deviceId = Device, displayName = "测试手机",
                    manufacturer = "sample", brand = "sample", model = "sample", androidVersion = "14", sdkInt = 34,
                    appVersion = "1", metadataJson = "{}", firstSeenAt = Timestamp, lastSeenAt = Timestamp, isActive = true,
                } });

            var query = HttpUtility.ParseQueryString(uri.Query);
            var start = DateTimeOffset.Parse(query["RangeStartUtc"]!, CultureInfo.InvariantCulture);
            var end = DateTimeOffset.Parse(query["RangeEndUtc"]!, CultureInfo.InvariantCulture);
            var time = start.AddHours(9);
            var date = time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            switch (path)
            {
                case Analytics + "overview":
                    return Ok(new
                    {
                        range = new { rangeStartUtc = start, rangeEndUtc = end, timezone = "Asia/Shanghai",
                            localStartDate = date, localEndDate = date },
                        generatedAt = Timestamp, pointCount = Empty ? 0 : 3, usablePointCount = Empty ? 0 : 3,
                        rejectedPointCount = 0, activeSpanSeconds = 2100, distanceMeters = 24000,
                        stayCount = 1, longestStaySeconds = 300, averageAccuracyMeters = 4,
                        qualityIssueCount = 1, qualityFlags = new[] { "large-gap" },
                    });
                case Analytics + "tracks":
                    if (MalformedTracks) return Ok(new[] { new { badResponse = true } });
                    return Ok(Empty ? Array.Empty<object>() : new[] { Track(time) });
                case Analytics + "frequent-places":
                    if (FailPlaces) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    return Ok(new
                    {
                        places = Empty ? Array.Empty<object>() : new object[] { new
                        {
                            name = PlaceName, type = "office", centerLatitude = Latitude, centerLongitude = 0.2,
                            radiusMeters = 100, pointCount = 60, visitDayCount = 3, isHome = false,
                        } },
                    });
                case Analytics + "movement-stats":
                    return Ok(new
                    {
                        distanceMeters = 24000, maxSpeedMetersPerSecond = 10, outingCount = 1, outingSeconds = 3600,
                        outings = Array.Empty<object>(), perDay = Empty ? Array.Empty<object>() : new object[]
                        {
                            new { date, distanceMeters = 24000, outingCount = 1, outingSeconds = 3600 },
                        },
                    });
                case PointsPath:
                    if (FailNextPage && query["Cursor"] is not null)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    var response = Points(time, query["SegmentId"], query["Cursor"]);
                    if (Interlocked.Exchange(ref _heldPoints, null) is { } held) await held.Task;
                    return response;
                default:
                    throw new InvalidOperationException("Unexpected route in history fixture.");
            }
        }

        private object Track(DateTimeOffset start)
        {
            object PathPoint(string id, int minute, double latitude) => new
            {
                id, recordedAtUtc = start.AddMinutes(minute), latitude, longitude = 0.2,
                horizontalAccuracyMeters = 4, quality = "usable", qualityFlags = Array.Empty<string>(),
            };
            object Segment(string kind, int first, int last, params object[] path) => new
            {
                id = kind + "-segment", trackId = "track", deviceId = Device, kind, path,
                startUtc = start.AddMinutes(first), endUtc = start.AddMinutes(last), localStart = "09:00", localEnd = "09:35",
                durationSeconds = (last - first) * 60, distanceMeters = kind == "move" ? 24000 : 0,
                pointCount = path.Length, averageSpeedMetersPerSecond = 2, averageAccuracyMeters = 4, maxAccuracyMeters = 5,
                quality = "review", qualityFlags = new[] { "large-gap", "large-gap:1800" },
            };
            return new
            {
                id = "track", deviceId = Device, startUtc = start, endUtc = start.AddMinutes(35),
                distanceMeters = 24000, durationSeconds = 2100, pointCount = 3, segmentCount = 2,
                qualityFlags = new[] { "large-gap" }, segments = new[]
                {
                    Segment("move", 0, 5, PathPoint("first", 0, Latitude), PathPoint("middle", 5, 0.18)),
                    Segment("stay", 35, 35, PathPoint("fill", 35, 0.19)),
                },
            };
        }

        private HttpResponseMessage Points(DateTimeOffset start, string? segmentId, string? cursor)
        {
            object Point(string id, int minute, double latitude) => new
            {
                id, deviceId = Device, recordedAtUtc = start.AddMinutes(minute), latitude, longitude = 0.2,
                originalLatitude = id == "first" ? (double?)0.1 : null,
                originalLongitude = id == "first" ? (double?)0.2 : null,
                horizontalAccuracyMeters = 4, provider = "test", sourceKind = id == "fill" ? "manual-fill" : "auto",
                quality = "usable", isExcluded = id == "excluded", isCorrected = id == "first", revision = 2,
                deletedAtUtc = id == "deleted" ? (DateTimeOffset?)Timestamp : null,
            };
            var first = Point("first", 0, Latitude);
            var fill = Point("fill", 35, 0.19);
            object[] items = (Empty, segmentId, cursor) switch
            {
                (true, _, _) => [],
                (_, "stay-segment", _) => [fill],
                (_, "move-segment", _) => [first],
                (_, null, "page+/=") => [fill],
                _ => [first, Point("excluded", 15, 0.14), Point("deleted", 20, 0.15)],
            };
            var hasMore = !Empty && segmentId is null && cursor is null;
            return Ok(new { items, hasMore, nextCursor = hasMore ? "page+/=" : null });
        }

        private static HttpResponseMessage Ok(object data) => new()
        {
            Content = JsonContent.Create(new { code = 0, message = "ok", timestamp = Timestamp, data }),
        };
    }
}
