using Microsoft.Extensions.DependencyInjection;
using Pim.Client.Core.Services;

namespace Pim.Client.App;

internal readonly record struct TrayHealthSnapshot(
    bool Authenticated,
    bool TrackerRunning,
    bool BrowserConnected,
    int PendingUploadCount,
    string? KeyStatsState,
    string? KeyStatsSkipReason,
    bool HasUploadIssue,
    bool HeartbeatFailed)
{
    // 菜单在 UI 线程同步展开，只读本机采集和上报结果，不触发探测或同步。
    internal static TrayHealthSnapshot Read()
    {
        var services = App.Services;
        if (services?.GetService<AuthService>()?.IsAuthenticated != true)
            return default;

        var tracker = services.GetService<NativeTrackerService>();
        var keyStats = services.GetService<KeyStatsCollectorService>();
        var health = keyStats?.LastHealth;
        var heartbeat = services.GetService<EndpointHeartbeatReporter>();
        return new TrayHealthSnapshot(
            Authenticated: true,
            TrackerRunning: tracker?.IsRunning == true,
            BrowserConnected: tracker?.BrowserConnected == true,
            PendingUploadCount: tracker?.PendingUploadCount ?? 0,
            KeyStatsState: health?.DaemonSourceState,
            KeyStatsSkipReason: keyStats?.LastSkipReason ?? health?.SkipReason,
            HasUploadIssue: tracker?.LastError is not null || tracker?.SiteLastError is not null
                || keyStats is { LastUploadError: not null, LastUploadOutcome: not KeyStatsUploadOutcome.Skipped },
            HeartbeatFailed: heartbeat is null || heartbeat.ConsecutiveFailures > 0);
    }

    internal string Label => StatusCenterEvaluator.Rate(
        Authenticated,
        TrackerRunning ? "Available" : "Unavailable",
        KeyStatsState ?? "Unknown",
        KeyStatsSkipReason,
        PendingUploadCount) switch
    {
        "不可用" => "异常",
        "正常" when BrowserConnected && !HasUploadIssue && !HeartbeatFailed => "正常",
        _ => "需注意",
    };
}
