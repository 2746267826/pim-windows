using System.Globalization;
using System.IO;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;

namespace Pim.Client.App;

public partial class NativeLocationHistoryWindow
{
    private sealed record DeviceChoice(string? Id, string Label);

    private sealed record TrackRow(MobileLocationTrackDto Track)
    {
        public string Label => $"{Interval(Track.StartUtc, Track.EndUtc)} · {Track.DeviceId}";
        public string Summary => $"{Track.SegmentCount} 段 · {Track.PointCount} 点 · {Distance(Track.DistanceMeters)}"
            + $" · {Duration(Track.DurationSeconds)}{Flags(Track.QualityFlags)}";
    }

    private sealed record SegmentRow(MobileLocationSegmentDto Segment)
    {
        private string Kind => Segment.Kind switch
        {
            "move" => "移动",
            "stay" => "停留",
            "gap" => "定位缺失",
            _ => Segment.Kind,
        };

        public string Label => $"{Kind} · {Interval(Segment.StartUtc, Segment.EndUtc)}";
        public string Summary => $"{Distance(Segment.DistanceMeters)} · {Duration(Segment.DurationSeconds)}"
            + $" · {Segment.PointCount} 点{Flags(Segment.QualityFlags)}";
        public string Detail => $"均速 {Speed(Segment.AverageSpeedMetersPerSecond)}"
            + $" · 平均精度 {Segment.AverageAccuracyMeters:0.#} 米 · {Quality(Segment.Quality)}";
    }

    private sealed record PointRow(MobileManagedLocationPointDto Point)
    {
        public string Time => Timestamp(Point.RecordedAtUtc);
        public string Device => Point.DeviceId;
        public string Current => Coordinates(Point.Latitude, Point.Longitude);
        public string Original => (Point.OriginalLatitude, Point.OriginalLongitude) switch
        {
            (double lat, double lon) => Coordinates(lat, lon),
            _ when Point.SourceKind == "manual-fill" => "手动补点，无采集值",
            _ when Point.IsCorrected => "未提供",
            _ => Current,
        };
        public string Accuracy => $"{Point.HorizontalAccuracyMeters:0.#} 米";
        public string State => (Point.IsExcluded ? "已排除 · " : "")
            + (Point.IsCorrected ? "已修正 · " : "")
            + (Point.SourceKind == "manual-fill" ? "手动补点 · " : "") + Quality(Point.Quality);
        public string Detail => $"{Time} · {Device} · 当前坐标 {Current} · 原始坐标 {Original} · {State}"
            + $"\n精度 {Accuracy} · 提供方 {Point.Provider} · 来源 {Point.SourceKind} · 修订 {Point.Revision}"
            + (Point.UpdatedAtUtc is { } updated ? $" · 更新时间 {Timestamp(updated)}" : "")
            + (Point.IsExcluded ? " · 不计入轨迹和统计" : "");
    }

    private static string Timestamp(DateTimeOffset value)
        => value.ToOffset(LocationHistoryRange.BeijingOffset).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Interval(DateTimeOffset from, DateTimeOffset to)
    {
        var start = from.ToOffset(LocationHistoryRange.BeijingOffset);
        var end = to.ToOffset(LocationHistoryRange.BeijingOffset);
        return start.Date == end.Date
            ? $"{start:MM-dd HH:mm} – {end:HH:mm}"
            : $"{start:MM-dd HH:mm} – {end:MM-dd HH:mm}";
    }

    private static string Duration(long seconds) => seconds switch
    {
        >= 3600 => $"{seconds / 3600} 小时 {seconds % 3600 / 60} 分",
        >= 60 => $"{seconds / 60} 分 {seconds % 60} 秒",
        _ => $"{seconds} 秒",
    };

    private static string Distance(double meters)
        => meters >= 1000 ? $"{meters / 1000:0.##} 公里" : $"{meters:0.#} 米";

    private static string Speed(double? metersPerSecond)
        => metersPerSecond is { } value ? $"{value * 3.6:0.#} 公里/小时" : "暂无数据";

    private static string Coordinates(double latitude, double longitude)
        => FormattableString.Invariant($"{latitude:F6}, {longitude:F6}");

    private static string Quality(string quality) => quality switch
    {
        "usable" => "可用",
        "rejected" => "未通过质量筛选",
        "review" => "待核实",
        _ => quality,
    };

    private static string Flags(List<string> flags)
    {
        static string Label(string flag) => flag switch
        {
            "large-gap" => "定位缺失",
            "jump-point" => "跳点",
            "suspected-drift" => "疑似漂移",
            "single-point" => "单点",
            "low-accuracy" or "low-accuracy-cluster" => "精度较低",
            "no-usable-points" => "无可用点",
            "rejected-points" => "含未通过质量筛选的点",
            _ when flag.StartsWith("large-gap:", StringComparison.Ordinal)
                   && long.TryParse(flag.AsSpan("large-gap:".Length), out var seconds) => $"缺失 {Duration(seconds)}",
            _ => flag,
        };

        return flags.Count == 0 ? "" : " · " + string.Join("、", flags.Where(f => !string.IsNullOrEmpty(f)).Select(Label));
    }

    private static bool ValidCoordinates(double latitude, double longitude)
        => latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;

    private void ShowOverview(MobileLocationAnalyticsOverviewResponse overview, LocationHistoryRange range)
    {
        if (overview.Range is null || overview.Range.RangeStartUtc != range.StartUtc
            || overview.Range.RangeEndUtc != range.EndUtc || overview.QualityFlags is null)
            throw new InvalidDataException();
        OverviewText.Text = overview.PointCount == 0 ? "当前日期和设备没有参与分析的定位点。"
            : $"定位点 {overview.PointCount} · 可用 {overview.UsablePointCount} · 未通过筛选 {overview.RejectedPointCount}"
              + $" · 里程 {Distance(overview.DistanceMeters)} · 停留 {overview.StayCount} 次"
              + $" · 最长停留 {Duration(overview.LongestStaySeconds)} · 平均精度 {overview.AverageAccuracyMeters:0.#} 米";
        QualityText.Text = $"服务器统计时间 {Timestamp(overview.GeneratedAt)} · 质量问题 {overview.QualityIssueCount}"
            + Flags(overview.QualityFlags);
    }

    private void ShowPlaces(MobileFrequentPlacesResponse response)
    {
        if (response.Places is null || response.Places.Any(place => place is null
            || !ValidCoordinates(place.CenterLatitude, place.CenterLongitude))) throw new InvalidDataException();
        PlaceList.ItemsSource = response.Places.Select((place, index) => new
        {
            Name = string.IsNullOrWhiteSpace(place.Name) ? $"常去地点 {index + 1}" : place.Name,
            Type = place.Type switch { "home" => "家", "office" => "公司", "other" => "其他", _ => place.Type ?? "—" },
            Center = Coordinates(place.CenterLatitude, place.CenterLongitude),
            Radius = Distance(place.RadiusMeters),
            Days = place.VisitDayCount,
            Count = place.PointCount,
            Home = place.IsHome ? "是" : "否",
        }).ToArray();
        PlacesStatus.Text = response.Places.Count == 0 ? "当前范围暂无常去地点。" : "";
    }

    private void ShowMovement(MobileMovementStatsResponse stats)
    {
        if (stats.PerDay is null || stats.PerDay.Any(day => day is null)) throw new InvalidDataException();
        MovementText.Text = $"移动里程 {Distance(stats.DistanceMeters)} · 最高速度 {Speed(stats.MaxSpeedMetersPerSecond)}"
            + $" · 外出 {stats.OutingCount} 次 · 外出时长 {Duration(stats.OutingSeconds)}"
            + (stats.PerDay.Count == 0 ? " · 暂无每日移动记录" : "");
        DayList.ItemsSource = stats.PerDay.Select(day => new
        {
            day.Date,
            Distance = Distance(day.DistanceMeters),
            Count = day.OutingCount,
            Duration = Duration(day.OutingSeconds),
        }).ToArray();
    }
}
