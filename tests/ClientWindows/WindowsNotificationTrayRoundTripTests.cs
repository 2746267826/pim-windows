using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

/// <summary>
/// Behavior round-trip tests for the Q06 tray notification click consumer.
/// These cases need the net8.0-windows App assembly (TrayIcon / App router),
/// so they run under test-client-app, not the cross-platform test project.
/// Real toast presentation/click remains NOT-VERIFIED on device.
/// </summary>
public class WindowsNotificationTrayRoundTripTests
{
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
        Assert.Equal(
            "Dismissed | 详情：（无详情链接） | 已由服务端处理。",
            presented);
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
