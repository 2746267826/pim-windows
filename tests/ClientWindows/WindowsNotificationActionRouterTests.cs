using System.Net;
using System.Text;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

public class WindowsNotificationActionRouterTests
{
    [Fact]
    public void HighRiskActionsOpenWebAuditDetail()
    {
        var router = new Pim.Client.Core.Services.NotificationActionRouter();

        var result = router.Route("confirm", "L3ExternalSourceOrWriteback", "confirmation-1");

        Assert.Equal("OpenDetailRequired", result.Kind);
        Assert.Equal("/confirmations/confirmation-1", result.DetailUrl);
    }

    [Fact]
    public void LowRiskActionsExecuteDirectly()
    {
        var router = new Pim.Client.Core.Services.NotificationActionRouter();

        var result = router.Route("dismiss", "L1LowRiskAction");

        Assert.Equal("Executed", result.Kind);
        Assert.Null(result.DetailUrl);
    }

    [Fact]
    public void OfflineBoundaryOnlyAllowsCollectionUploads()
    {
        var boundary = new EndpointCollectionBoundaryService();

        Assert.True(boundary.CanQueueOffline("collection-upload"));
        Assert.True(boundary.CanQueueOffline("pc-activity"));
        Assert.True(boundary.CanQueueOffline("window-context"));
        Assert.True(boundary.CanQueueOffline("upload-retry"));
        Assert.False(boundary.CanQueueOffline("task-fact-change"));
        Assert.False(boundary.CanQueueOffline("event-fact-change"));
        Assert.False(boundary.CanQueueOffline("habit-rule-change"));
        Assert.False(boundary.CanQueueOffline("confirmation-decision"));
        Assert.False(boundary.CanQueueOffline("report-edit"));
        Assert.False(boundary.CanQueueOffline("outlook-writeback"));
        Assert.False(boundary.CanQueueOffline("restore-delete-operation"));
    }

    [Fact]
    public void TrayIconProductionPathCallsAppNotificationActionRouter()
    {
        var tray = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "TrayIcon.cs"));

        Assert.Contains("HandleNotificationActionAsync", tray);
        Assert.Contains("GetRequiredService<NotificationActionRouter>()", tray);
        Assert.Contains("RouteToastActionAsync(", tray);
        Assert.Contains("Environment.MachineName", tray);
        Assert.Contains("BalloonTipClicked", tray);
    }

    [Fact]
    public void TrayIconDoesNotClaimProductionNotificationProducer()
    {
        var tray = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "TrayIcon.cs"));

        Assert.Contains("Q06 narrow slice", tray);
        Assert.Contains("no production producer", tray);
        Assert.Contains("NotifyWarning", tray);
    }

    [Fact]
    public void TrayIconNotificationPresentationKeepsServerReceiptKindAndDetailUrl()
    {
        var tray = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "TrayIcon.cs"));

        Assert.Contains("DescribeNotificationRouteForTray", tray);
        Assert.Contains("route.Kind", tray);
        Assert.Contains("route.DetailUrl", tray);
        Assert.Contains("route.Message", tray);
    }

    [Fact]
    public void TrayIconPendingNotificationActionIsConsumedOnceAndClearedByNewBalloon()
    {
        var tray = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "TrayIcon.cs"));

        Assert.Contains("TryConsumePendingNotificationAction", tray);
        Assert.Contains("_pendingNotificationAction = null", tray);
        Assert.Contains("BalloonTipClicked", tray);
    }

    [Fact]
    public void HighRiskToastActionOpensDetailUrlWithoutSendingActionRequest()
    {
        var tray = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "TrayIcon.cs"));
        var appRouter = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "NotificationActionRouter.cs"));

        var guardIndex = appRouter.IndexOf(
            "if (route.Kind != \"Executed\")", StringComparison.Ordinal);
        var sendIndex = appRouter.IndexOf(
            "SendEndpointNotificationActionAsync", StringComparison.Ordinal);
        Assert.True(
            guardIndex >= 0 && sendIndex > guardIndex,
            "App 路由必须先对非 Executed 结果直接返回，之后才允许发送通知动作请求。");

        Assert.Contains("\"OpenDetailRequired\"", tray);
        Assert.Contains("WebCompatibilityLinks.Open", tray);
        Assert.Contains("route.DetailUrl", tray);
        Assert.DoesNotContain("SendEndpointNotificationActionAsync", tray);
    }

    [Fact]
    public async Task ExecutedNotificationActionReceiptPreservesServerResultAndMessage()
    {
        var handler = new ReceiptRecordingHandler();
        var api = new ApiClient(() => handler);

        var response = await api.SendEndpointNotificationActionAsync(
            "PC-01",
            new EndpointNotificationActionRequest
            {
                Action = "dismiss",
                RiskLevel = "L1LowRiskAction",
            });

        var sent = Assert.Single(handler.Requests);
        Assert.Equal("POST", sent.Method);
        Assert.Equal("/api/v1/endpoints/PC-01/notification-actions", sent.Path);
        Assert.NotNull(response?.Data);
        Assert.Equal("Dismissed", response.Data.Result);
        Assert.Equal("已由服务端处理。", response.Data.Message);
        Assert.Null(response.Data.DetailUrl);
    }

    [Fact]
    public async Task TrayBalloonClickWithoutPendingActionDoesNotRoute()
    {
        using var tray = new TrayIcon();
        tray.QueuePendingNotificationActionForTests(null);
        var calls = 0;
        tray.SetNotificationRouteHandlerForTests((_, _) =>
        {
            calls++;
            return Task.FromResult(new NotificationActionRoute("Executed", null, "不应发生"));
        });

        var route = await tray.RoutePendingNotificationActionAsync();

        Assert.Null(route);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task TrayPendingNotificationActionIsConsumedExactlyOnce()
    {
        using var tray = new TrayIcon();
        var request = new EndpointNotificationActionRequest
        {
            Action = "dismiss",
            RiskLevel = "L1LowRiskAction",
        };
        tray.QueuePendingNotificationActionForTests(request);
        tray.SetNotificationRouteHandlerForTests((_, _) =>
            Task.FromResult(new NotificationActionRoute("Executed", null, "已执行。")));

        var first = await tray.RoutePendingNotificationActionAsync();
        var second = await tray.RoutePendingNotificationActionAsync();

        Assert.Equal("Executed", first?.Kind);
        Assert.Null(second);
        Assert.False(tray.TryConsumePendingNotificationActionForTests(out var leftover));
        Assert.Null(leftover);
    }

    [Fact]
    public async Task TrayHighRiskClickOpensDetailOnly()
    {
        using var tray = new TrayIcon();
        string? opened = null;
        tray.SetDetailLinkOpenerForTests(url => opened = url);
        tray.SetNotificationRouteHandlerForTests((_, _) =>
            Task.FromResult(new NotificationActionRoute(
                "OpenDetailRequired", "/confirmations/c-1", "高风险通知动作需要在 Web 审计详情中确认。")));
        tray.QueuePendingNotificationActionForTests(new EndpointNotificationActionRequest
        {
            Action = "confirm",
            RiskLevel = "L3ExternalSourceOrWriteback",
            ConfirmationId = "c-1",
        });

        var route = await tray.RoutePendingNotificationActionAsync();

        Assert.Equal("OpenDetailRequired", route?.Kind);
        Assert.Equal("/confirmations/c-1", opened);
    }

    [Fact]
    public async Task TrayLowRiskClickExecutesViaAppRouterAndPresentsReceipt()
    {
        var handler = new ReceiptRecordingHandler();
        var api = new ApiClient(() => handler);
        var appRouter = new Pim.Client.App.NotificationActionRouter(
            new Pim.Client.Core.Services.NotificationActionRouter(), api);
        using var tray = new TrayIcon();
        string? presented = null;
        tray.SetBalloonTextPresenterForTests(text => presented = text);
        tray.SetNotificationRouteHandlerForTests((request, ct) =>
            appRouter.RouteToastActionAsync("PC-01", request, ct));
        tray.QueuePendingNotificationActionForTests(new EndpointNotificationActionRequest
        {
            Action = "dismiss",
            RiskLevel = "L1LowRiskAction",
        });

        var route = await tray.RoutePendingNotificationActionAsync();

        var sent = Assert.Single(handler.Requests);
        Assert.Equal("POST", sent.Method);
        Assert.Equal("/api/v1/endpoints/PC-01/notification-actions", sent.Path);
        Assert.Equal("Dismissed", route?.Kind);
        Assert.Null(route?.DetailUrl);
        Assert.Null(presented);
        Assert.Equal(
            "Dismissed | 详情：（无详情链接） | 已由服务端处理。",
            TrayIcon.DescribeNotificationRouteForTray(route!));
    }

    [Fact]
    public void TrayNotificationPresentationPreservesKindDetailUrlAndMessage()
    {
        Assert.Equal(
            "OpenDetailRequired | 详情：/confirmations/c-1 | 高风险通知动作需要在 Web 审计详情中确认。",
            TrayIcon.DescribeNotificationRouteForTray(new NotificationActionRoute(
                "OpenDetailRequired", "/confirmations/c-1", "高风险通知动作需要在 Web 审计详情中确认。")));
        Assert.Equal(
            "Rejected | 详情：（无详情链接） | 不支持的通知动作：bogus",
            TrayIcon.DescribeNotificationRouteForTray(new NotificationActionRoute(
                "Rejected", null, "不支持的通知动作：bogus")));
    }

    [Fact]
    public async Task TrayNotificationRoutingFailurePresentsGenericWarningWithoutRequestLeak()
    {
        using var tray = new TrayIcon();
        string? presented = null;
        tray.SetBalloonTextPresenterForTests(text => presented = text);
        tray.SetNotificationRouteHandlerForTests((_, _) =>
            throw new InvalidOperationException("不应出现在界面上的请求细节"));
        tray.QueuePendingNotificationActionForTests(new EndpointNotificationActionRequest
        {
            Action = "dismiss",
            RiskLevel = "L1LowRiskAction",
            ConfirmationId = "secret-confirmation-id",
        });

        var route = await tray.RoutePendingNotificationActionAsync();

        Assert.Equal("Rejected", route?.Kind);
        Assert.Equal("通知动作处理失败，请在 Web 工作台查看。", presented);
        Assert.DoesNotContain("secret-confirmation-id", presented!, StringComparison.Ordinal);
        Assert.DoesNotContain("不应出现在界面上", presented!, StringComparison.Ordinal);
    }

    private static string RepoPath(params string[] parts)
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var candidate = Path.Combine(new[] { current }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = Directory.GetParent(current)?.FullName;
        }

        throw new FileNotFoundException($"Could not find repository file {Path.Combine(parts)}.");
    }

    private sealed class ReceiptRecordingHandler : HttpMessageHandler
    {
        public List<(string Method, string Path)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {"code":0,"message":"ok","timestamp":"2026-12-15T00:00:00Z","data":{"result":"Dismissed","detailUrl":null,"message":"已由服务端处理。"}}
                    """,
                    Encoding.UTF8,
                    "application/json"),
            });
        }
    }
}
