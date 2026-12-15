using System.Globalization;
using Pim.Client.Core.Models;

namespace Pim.Client.Core.Services;

/// <summary>浏览器连接状态的判定种类：没有连接时区分「从未收到心跳」与「只剩陈旧心跳」。 </summary>
public enum BrowserConnectionStatusKind
{
    /// <summary>没有任何连接记录，且从未收到过心跳（桥未启动或扩展从未连上）。</summary>
    NeverHeartbeat,
    /// <summary>没有当前连接记录，但最近一次心跳已过期（曾经连过、现已断开很久）。</summary>
    StaleHeartbeat,
    /// <summary>当前快照里有连接记录（逐条展示，含已断开的）。</summary>
    HasConnections,
}

/// <summary>一条浏览器连接的只读展示行。 </summary>
/// <param name="DisplayName">识别名（桥生成的 DisplayName）。</param>
/// <param name="BrowserType">浏览器类型（chrome/edge/firefox/safari/other）。</param>
/// <param name="IsConnected">展示口径是否仍算连接中（已断开含心跳过期）。</param>
/// <param name="StatusText">连接中 / 已断开（含距最近心跳多久的说明）。</param>
/// <param name="LastHeartbeatLocalText">最近心跳时刻的本地时间文本。</param>
/// <param name="HeartbeatCount">累计心跳次数。</param>
/// <param name="LastUrl">连接级最近 URL（仅文本展示，不打开）。</param>
/// <param name="LastTitle">连接级最近标题（仅文本展示）。</param>
/// <param name="Label">整行文本（识别名 · 类型 · 状态 · 心跳时刻 · 心跳次数 · URL · 标题）。</param>
public sealed record BrowserConnectionStatusRow(
    string DisplayName,
    string BrowserType,
    bool IsConnected,
    string StatusText,
    string LastHeartbeatLocalText,
    long HeartbeatCount,
    string? LastUrl,
    string? LastTitle,
    string Label);

/// <summary>桥接连接状态的整体只读视图：判定种类 + 概要文案 + 逐条行 + 详情文本。 </summary>
/// <param name="Kind">判定种类。</param>
/// <param name="SummaryText">概要文案（无连接时给出可判定原因，有连接时给出计数）。</param>
/// <param name="Rows">逐条连接行（无连接时为空）。</param>
/// <param name="DetailText">可直接贴到窗口的整段文本（概要 + 逐条行）。</param>
public sealed record BrowserConnectionStatusView(
    BrowserConnectionStatusKind Kind,
    string SummaryText,
    IReadOnlyList<BrowserConnectionStatusRow> Rows,
    string DetailText);

/// <summary>
/// 浏览器连接状态纯格式化（WO-P03-EXTENSION-E2E）：只吃
/// <c>BrowserBridgeService.GetConnectionsSnapshot()</c> 与最近一次心跳的公开面，
/// 不读服务内部状态、不写回任何模型。窗口只读展示，URL/标题只作文本。
/// 判定窗口与桥自身一致（120 秒，见 <c>BrowserBridgeService.DisconnectAfterSeconds</c>），
/// 避免窗口展示与桥的断开判定互相矛盾。
/// </summary>
public static class BrowserConnectionStatusFormatter
{
    public const int DisconnectAfterSeconds = 120;

    public static BrowserConnectionStatusView Format(
        IReadOnlyList<BrowserConnection> connections,
        BrowserHeartbeat? lastHeartbeat,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(connections);
        if (lastHeartbeat is null && connections.Count == 0)
        {
            var never = "浏览器连接: 未连接 · 尚未收到任何浏览器心跳（桥未启动，或浏览器扩展未连接）";
            return new BrowserConnectionStatusView(
                BrowserConnectionStatusKind.NeverHeartbeat, never, [], never);
        }

        if (connections.Count == 0)
        {
            // 只剩陈旧心跳：明确区别于「从未连上」。
            var stale = "浏览器连接: 未连接 · 最近一次心跳已过期（之前的连接已断开，当前无浏览器在线）";
            return new BrowserConnectionStatusView(
                BrowserConnectionStatusKind.StaleHeartbeat, stale, [], stale);
        }

        var rows = connections
            .Select(connection => DescribeRow(connection, now))
            .ToList();
        var connected = rows.Count(r => r.IsConnected);
        var summary = connected > 0
            ? $"浏览器连接: {connected} 个连接中 · 共 {rows.Count} 个实例"
            : $"浏览器连接: 未连接 · {rows.Count} 个实例均已断开";
        var detail = string.Join("\n", new[] { summary }.Concat(rows.Select(r => r.Label)));
        return new BrowserConnectionStatusView(
            BrowserConnectionStatusKind.HasConnections, summary, rows, detail);
    }

    private static BrowserConnectionStatusRow DescribeRow(BrowserConnection connection, DateTimeOffset now)
    {
        // 展示口径与桥自身对齐：静默超过判定窗口即视为已断开，
        // 即使桥的定时检查还没来得及把 IsConnected 置 false。
        var silentSeconds = (now - connection.LastHeartbeat).TotalSeconds;
        var connected = connection.IsConnected && silentSeconds <= DisconnectAfterSeconds;
        var ageText = silentSeconds < 0
            ? "刚刚"
            : silentSeconds < 60
                ? $"{(int)silentSeconds} 秒前"
                : silentSeconds < 3600
                    ? $"{(int)(silentSeconds / 60)} 分钟前"
                    : $"{silentSeconds / 3600:F1} 小时前";
        var statusText = connected
            ? $"连接中（最近心跳 {ageText}）"
            : $"已断开（最近心跳 {ageText}）";
        var displayName = string.IsNullOrWhiteSpace(connection.DisplayName)
            ? connection.BrowserType
            : connection.DisplayName;
        var lastHeartbeatLocalText = connection.LastHeartbeat.ToLocalTime()
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var urlText = string.IsNullOrWhiteSpace(connection.LastUrl) ? "无" : connection.LastUrl;
        var titleText = string.IsNullOrWhiteSpace(connection.LastTitle) ? "无" : connection.LastTitle;
        var label = $"{displayName} · {connection.BrowserType} · {statusText}"
            + $" · 最近心跳 {lastHeartbeatLocalText} · 心跳次数 {connection.HeartbeatCount}"
            + $" · URL {urlText} · 标题 {titleText}";
        return new BrowserConnectionStatusRow(
            displayName,
            connection.BrowserType,
            connected,
            statusText,
            lastHeartbeatLocalText,
            connection.HeartbeatCount,
            connection.LastUrl,
            connection.LastTitle,
            label);
    }
}
