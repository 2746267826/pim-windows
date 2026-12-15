using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows.Controls;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Models;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class RemoteComputerHistoryWindowTests(WpfApplicationFixture wpf)
{
    [Fact]
    public void ServerHistoryShowsFiniteDateAndRowBudgetsAndEmptyResultCaveat()
    {
        var service = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.Core", "Services", "RemoteComputerHistoryService.cs"));
        var window = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "ComputerHistoryWindow.xaml.cs"));

        Assert.Contains("MaximumDateRangeDays = 31", service);
        Assert.Contains("PageSize = 200", service);
        Assert.Contains("MaximumPages = 25", service);
        Assert.Contains("MaximumRows = PageSize * MaximumPages", service);
        Assert.Contains("一次最多 31 天", window);
        Assert.Contains("最多 {RemoteComputerHistoryService.MaximumPages} 页 × ", window);
        Assert.Contains("每页 {RemoteComputerHistoryService.PageSize} 条（{RemoteComputerHistoryService.MaximumRows:N0} 条）", window);
        Assert.Contains("空结果仅表示本次筛选未返回数据，不证明设备采集或上传完整。", window);
    }

    [Fact]
    public void InvalidDatesInvalidateOlderQueriesAndPagingStopsAtBusyOrBudgetBoundary()
    {
        var window = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "ComputerHistoryWindow.xaml.cs"));
        var queryStart = window.IndexOf("private async Task QueryRemoteAsync()", StringComparison.Ordinal);
        var queryEnd = window.IndexOf("private void OnRemoteHistorySelected", queryStart, StringComparison.Ordinal);
        Assert.True(queryStart >= 0 && queryEnd > queryStart);
        var query = window[queryStart..queryEnd];
        var generationStart = query.IndexOf("var generation = Interlocked.Increment(ref _remoteQueryGeneration);", StringComparison.Ordinal);
        var missingDateGuard = query.IndexOf("if (RemoteFromBox.SelectedDate is not { } fromDate", StringComparison.Ordinal);
        Assert.True(generationStart >= 0 && missingDateGuard > generationStart);

        Assert.Contains("if (_remoteQueryInProgress || _remotePage <= 1)", window);
        Assert.Contains("if (_remoteQueryInProgress || _remotePage >= _remoteAvailablePage)", window);
        Assert.Contains("_remoteAvailablePage = Math.Min(result.TotalPages, RemoteComputerHistoryService.MaximumPages);", window);
        Assert.Contains("NextPageButton.IsEnabled = result.Page < _remoteAvailablePage;", window);
    }

    [Fact]
    public void LocalHistoryAndInertUrlDisplayRemainAvailable()
    {
        var xaml = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "ComputerHistoryWindow.xaml"));
        var window = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "ComputerHistoryWindow.xaml.cs"));

        Assert.Contains("本机历史", xaml);
        Assert.Contains("HistoryList", xaml);
        Assert.Contains("_store.QueryAsync(", window);
        Assert.Contains("_localQueryGeneration", window);
        Assert.Contains("URL 仅作为历史文本展示，不会打开。", window);
        Assert.DoesNotContain("Process.Start(", window);
    }

    [Fact]
    public async Task SelectionAndTabChangesKeepSharedDetailsScopedToActiveMode()
    {
        var root = Path.Combine(Path.GetTempPath(), "pim-history-window-" + Guid.NewGuid().ToString("N"));
        var store = new TrackerHistoryStore(root);
        var now = DateTimeOffset.Now;
        try
        {
            await store.AppendAsync(new TrackerSession
            {
                Id = 1,
                DeviceId = "synthetic-local-device",
                AppName = "synthetic-local-app",
                WindowTitle = "LOCAL-DETAIL-SENTINEL",
                StartedAt = now.AddMinutes(-2),
                EndedAt = now.AddMinutes(-1),
                DurationSecs = 60,
            });
            var entry = Assert.Single(await store.QueryAsync(now.AddHours(-1), now.AddMinutes(1)));

            wpf.Run(() =>
            {
                var handler = new NoNetworkHandler();
                var api = new ApiClient(() => handler);
                var window = new ComputerHistoryWindow(store, new RemoteComputerHistoryService(api), api);
                try
                {
                    var localRow = CreateRow("ComputerHistoryRow", entry, "synthetic local");
                    var remoteRecord = new PcDetailRecord
                    {
                        DeviceId = "synthetic-remote-device",
                        RecordType = "window",
                        Start = now.AddMinutes(-1).ToString("O"),
                        Title = "REMOTE-DETAIL-SENTINEL",
                    };
                    var remoteRow = CreateRow("RemoteComputerHistoryRow", remoteRecord, "synthetic remote");
                    window.HistoryList.ItemsSource = new[] { localRow };
                    window.RemoteHistoryList.ItemsSource = new[] { remoteRow };

                    window.HistoryModeTabs.SelectedIndex = 1;
                    window.RemoteHistoryList.SelectedItem = remoteRow;
                    var remoteDetails = window.DetailText.Text;
                    Assert.Contains("REMOTE-DETAIL-SENTINEL", remoteDetails);

                    window.HistoryList.SelectedItem = null;
                    Assert.Equal(remoteDetails, window.DetailText.Text);
                    window.HistoryList.SelectedItem = localRow;
                    Assert.Equal(remoteDetails, window.DetailText.Text);

                    window.HistoryModeTabs.SelectedIndex = 0;
                    var localDetails = window.DetailText.Text;
                    Assert.Contains("LOCAL-DETAIL-SENTINEL", localDetails);
                    window.RemoteHistoryList.SelectedItem = null;
                    Assert.Equal(localDetails, window.DetailText.Text);

                    window.RemoteHistoryList.SelectedItem = remoteRow;
                    window.HistoryModeTabs.SelectedIndex = 1;
                    Assert.Equal(remoteDetails, window.DetailText.Text);
                    Assert.Equal(0, handler.RequestCount);
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

[Fact]
    public void BrowserConnectionStatusAreaIsReadOnlySnapshotFedAndRefreshedOnTick()
    {
        var xaml = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "ComputerHistoryWindow.xaml"));
        var window = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "ComputerHistoryWindow.xaml.cs"));

        Assert.Contains("BrowserConnectionSummaryText", xaml);
        Assert.Contains("BrowserConnectionList", xaml);
        Assert.Contains("浏览器连接状态", xaml);
        Assert.Contains("BrowserBridgeService", window);
        Assert.Contains("_bridge.GetConnectionsSnapshot()", window);
        Assert.Contains("_bridge.LastHeartbeat", window);
        Assert.Contains("BrowserConnectionStatusFormatter.Format(", window);
        Assert.Contains("BrowserConnectionSummaryText.Text =", window);
        Assert.Contains("BrowserConnectionList.ItemsSource =", window);
        // 只读：不得打开 URL、不得写回服务端模型。
        Assert.DoesNotContain("Process.Start(", window);
        Assert.DoesNotContain("Process.Start(", xaml);
        Assert.DoesNotContain("Hyperlink", xaml);
        Assert.DoesNotContain(".Upload", window);
        // 复用现有 30 秒 DispatcherTimer 节拍。
        var refreshStart = window.IndexOf("private async Task RefreshAsync()", StringComparison.Ordinal);
        Assert.True(refreshStart >= 0);
        var refresh = window[refreshStart..];
        Assert.Contains("RefreshBrowserConnectionStatus()", refresh);
    }

    [Fact]
    public void BrowserConnectionStatusDefaultsToNotStartedWhenBridgeMissing()
    {
        var window = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "ComputerHistoryWindow.xaml.cs"));

        Assert.Contains("GetService<BrowserBridgeService>()", window);
        Assert.Contains("BrowserConnectionStatusFormatter.Format(", window);
    }

    private static object CreateRow(string name, object value, string label)
    {
        var type = typeof(ComputerHistoryWindow).GetNestedType(name, BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing history row type {name}.");
        return Activator.CreateInstance(
                   type,
                   BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                   binder: null,
                   args: [value, label],
                   culture: null)
               ?? throw new InvalidOperationException($"Could not create history row {name}.");
    }

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            throw new InvalidOperationException("The UI behavior test must not send HTTP requests.");
        }
    }

    private static string RepoPath(params string[] parts)
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var candidate = Path.Combine(new[] { current }.Concat(parts).ToArray());
            if (File.Exists(candidate))
                return candidate;
            current = Directory.GetParent(current)?.FullName;
        }

        throw new FileNotFoundException(Path.Combine(parts));
    }
}
