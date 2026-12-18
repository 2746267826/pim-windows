using Pim.Client.Core.Models;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

public class BrowserBridgeServiceTests
{
    private static BrowserHeartbeat Heartbeat(string instanceId, string browser = "chrome", string url = "https://example.com")
        => new()
        {
            Url = url,
            Title = "Title",
            Audible = false,
            Incognito = false,
            TabCount = 3,
            Timestamp = System.DateTimeOffset.UtcNow.ToString("O"),
            Browser = browser,
            InstanceId = instanceId,
        };

    [Fact]
    public void OnHeartbeat_DifferentInstanceIds_CreateSeparateConnections()
    {
        using var bridge = new BrowserBridgeService();

        bridge.OnHeartbeat(Heartbeat("ext_a"));
        bridge.OnHeartbeat(Heartbeat("ext_b"));

        Assert.Equal(2, bridge.Connections.Count);
        Assert.True(bridge.Connections["ext_a"].IsConnected);
        Assert.True(bridge.Connections["ext_b"].IsConnected);
        Assert.Equal(1, bridge.Connections["ext_a"].HeartbeatCount);
        Assert.Equal(1, bridge.Connections["ext_b"].HeartbeatCount);
    }

    [Fact]
    public void OnHeartbeat_SameInstanceId_UpdatesSameConnection()
    {
        using var bridge = new BrowserBridgeService();

        bridge.OnHeartbeat(Heartbeat("ext_a", url: "https://first.example"));
        bridge.OnHeartbeat(Heartbeat("ext_a", url: "https://second.example"));

        Assert.Single(bridge.Connections);
        var conn = bridge.Connections["ext_a"];
        Assert.Equal(2, conn.HeartbeatCount);
        Assert.Equal("https://second.example", conn.LastUrl);
    }

    [Fact]
    public void OnHeartbeat_NormalizesBrowserType()
    {
        using var bridge = new BrowserBridgeService();

        bridge.OnHeartbeat(Heartbeat("ext_a", browser: "  EDGE  "));
        bridge.OnHeartbeat(Heartbeat("ext_b", browser: "vivaldi"));

        Assert.Equal("edge", bridge.Connections["ext_a"].BrowserType);
        Assert.Equal("other", bridge.Connections["ext_b"].BrowserType);
    }

    [Fact]
    public void OnHeartbeat_EmptyInstanceId_MapsToUnknown()
    {
        using var bridge = new BrowserBridgeService();

        bridge.OnHeartbeat(Heartbeat(""));

        Assert.True(bridge.Connections.ContainsKey("unknown"));
    }

    [Fact]
    public void OnHeartbeat_NormalizesHeartbeatFields()
    {
        using var bridge = new BrowserBridgeService();

        bridge.OnHeartbeat(Heartbeat("ext_a", browser: "Chrome"));

        var last = bridge.LastHeartbeat;
        Assert.NotNull(last);
        Assert.Equal("chrome", last!.Browser);
        Assert.Equal("ext_a", last.InstanceId);
    }

    [Fact]
    public void CheckConnections_MarksSilentConnectionDisconnected()
    {
        using var bridge = new BrowserBridgeService();

        bridge.OnHeartbeat(Heartbeat("ext_a"));
        var conn = bridge.Connections["ext_a"];
        // Simulate a heartbeat older than the 120s timeout.
        conn.LastHeartbeat = System.DateTimeOffset.UtcNow.AddSeconds(-121);
        conn.IsConnected = true;

        bridge.CheckConnections();

        Assert.False(conn.IsConnected);
        Assert.False(bridge.IsConnected);
    }

    [Fact]
    public void CheckConnections_KeepsRecentConnectionConnected()
    {
        using var bridge = new BrowserBridgeService();

        bridge.OnHeartbeat(Heartbeat("ext_a"));
        bridge.CheckConnections();

        Assert.True(bridge.Connections["ext_a"].IsConnected);
    }

    // WO-P03-EXTENSION-E2E 浏览器连接状态（只读展示，纯格式化）四态：
    // 无连接无心跳 / 无连接有陈旧心跳 / 单连接已连 / 多连接含已断开。
    [Fact]
    public void Format_NoConnectionsNoHeartbeat_ShowsNeverConnected()
    {
        using var bridge = new BrowserBridgeService();

        var view = BrowserConnectionStatusFormatter.Format(
            bridge.GetConnectionsSnapshot(), bridge.LastHeartbeat, DateTimeOffset.UtcNow);

        Assert.Equal(BrowserConnectionStatusKind.NeverHeartbeat, view.Kind);
        Assert.Contains("尚未收到任何浏览器心跳", view.SummaryText);
        Assert.Empty(view.Rows);
    }

    [Fact]
    public void Format_NoConnectionsStaleHeartbeat_ShowsStaleNotNever()
    {
        using var bridge = new BrowserBridgeService();
        bridge.OnHeartbeat(Heartbeat("ext_a"));
        // 已断开后被逐出快照的等价视图：空快照 + 仍存在的最近心跳（Connections 为只读字典，无 Clear）。
        var view = BrowserConnectionStatusFormatter.Format(
            [], bridge.LastHeartbeat, DateTimeOffset.UtcNow.AddSeconds(300));

        Assert.Equal(BrowserConnectionStatusKind.StaleHeartbeat, view.Kind);
        Assert.Contains("最近一次心跳已过期", view.SummaryText);
        Assert.DoesNotContain("尚未收到任何浏览器心跳", view.SummaryText);
        Assert.Empty(view.Rows);
    }

    [Fact]
    public void Format_SingleConnectedConnection_ShowsPerConnectionFields()
    {
        using var bridge = new BrowserBridgeService();
        var now = DateTimeOffset.UtcNow;
        bridge.OnHeartbeat(Heartbeat("ext_a"));
        bridge.OnHeartbeat(Heartbeat("ext_a"));

        var view = BrowserConnectionStatusFormatter.Format(
            bridge.GetConnectionsSnapshot(), bridge.LastHeartbeat, now);

        Assert.Equal(BrowserConnectionStatusKind.HasConnections, view.Kind);
        var row = Assert.Single(view.Rows);
        Assert.Equal("chrome", row.BrowserType);
        Assert.True(row.IsConnected);
        Assert.Equal(2, row.HeartbeatCount);
        Assert.Contains("连接中", row.StatusText);
        Assert.False(string.IsNullOrWhiteSpace(row.DisplayName));
        Assert.Contains(row.DisplayName, view.DetailText);
        Assert.Contains("心跳次数", row.Label);
    }

    [Fact]
    public void Format_MultipleConnectionsWithDisconnected_ShowsEachRowState()
    {
        using var bridge = new BrowserBridgeService();
        var now = DateTimeOffset.UtcNow;
        bridge.OnHeartbeat(Heartbeat("ext_a", browser: "chrome"));
        bridge.OnHeartbeat(Heartbeat("ext_b", browser: "edge"));
        bridge.CheckConnections();
        var disconnected = bridge.Connections["ext_b"];
        disconnected.IsConnected = false;
        disconnected.LastHeartbeat = now.AddSeconds(-900);

        var view = BrowserConnectionStatusFormatter.Format(
            bridge.GetConnectionsSnapshot(), bridge.LastHeartbeat, now);

        Assert.Equal(BrowserConnectionStatusKind.HasConnections, view.Kind);
        Assert.Equal(2, view.Rows.Count);
        Assert.Contains(view.Rows, r => r.BrowserType == "chrome" && r.IsConnected);
        Assert.Contains(view.Rows, r => r.BrowserType == "edge" && !r.IsConnected
            && r.StatusText.Contains("已断开"));
        // 概要只报连接计数，断开态在逐条行与详情文本中。
        Assert.Contains("1 个连接中", view.SummaryText);
        Assert.Contains("已断开", view.DetailText);
    }

    [Fact]
    public void Format_StaleConnectedFlagWithOldHeartbeat_ShowsDisconnected()
    {
        using var bridge = new BrowserBridgeService();
        var now = DateTimeOffset.UtcNow;
        bridge.OnHeartbeat(Heartbeat("ext_a"));
        var conn = bridge.Connections["ext_a"];
        // 心跳早已过期但近窗内未被 CheckConnections 标记：展示口径不得谎报连接中。
        conn.LastHeartbeat = now.AddSeconds(-900);

        var view = BrowserConnectionStatusFormatter.Format(
            bridge.GetConnectionsSnapshot(), bridge.LastHeartbeat, now);

        var row = Assert.Single(view.Rows);
        Assert.False(row.IsConnected);
        Assert.Contains("已断开", row.StatusText);
}
}
