using Xunit;
using Pim.Client.Core.Services;
using System.IO;

namespace Pim.UnitTests.ClientWindows;

public class WindowsStatusCenterTests
{
    [Fact]
    public void StatusWindow_LocalRuntimeAsyncUpdates_AreGuardedAfterClose()
    {
        var backlog = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "StatusWindow.LocalAsrBacklog.cs"));
        var models = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "StatusWindow.LocalModels.cs"));

        Assert.Contains("_localAsrBacklogViewClosed = true;", backlog);
        Assert.Contains(
            "await _localAsrBacklog.InitializeAsync();",
            backlog);
        Assert.Contains(
            "if (_localAsrBacklogViewClosed)",
            backlog);
        Assert.Contains(
            "if (_localAsrBacklog is not null && !_localAsrBacklogViewClosed)",
            models);
        Assert.Contains(
            "await selection.SelectAsync(scope, runtime.RuntimeId, model.ModelId);",
            models);
    }

    [Fact]
    public void StatusWindow_DeclaresFourSectionsAndKeyStatsActions()
    {
        var xaml = File.ReadAllText(RepoPath("src", "client-windows", "Pim.Client.App", "StatusWindow.xaml"));
        var code = File.ReadAllText(RepoPath("src", "client-windows", "Pim.Client.App", "StatusWindow.xaml.cs"));

        Assert.Contains("概览", xaml);
        Assert.Contains("数据源", xaml);
        Assert.Contains("上传", xaml);
        Assert.Contains("设置", xaml);
        Assert.Contains("重启 KeyStats", xaml);
        Assert.Contains("复制诊断", xaml);
        Assert.Contains("在浏览器打开 Web", xaml);
        Assert.Contains("KeyStatsProcessManager", code);
        Assert.Contains("一键修复", xaml);
        Assert.Contains("修复建议", xaml);
        Assert.Contains("修复结果", xaml);
        Assert.Contains("退出登录", xaml);
        Assert.Contains("LogoutButton", xaml);
        Assert.Contains("ServerUrlPolicy.Validate", code);
        Assert.DoesNotContain("ServerTargetUrl", code);
        Assert.Contains("SyncLocalAsrBacklogScopeAsync", code);
        Assert.Contains("SessionChanged", code);
        Assert.Contains("KeyStatsOneClickFixButton", xaml);
        Assert.Contains("KeyStatsRestartButton", xaml);
        Assert.Contains("KeyStatsFixSuggestionText", xaml);
        Assert.Contains("KeyStatsFixResultText", xaml);
        Assert.Contains("OnOneClickFixKeyStats", code);
        Assert.Contains("KeyStatsRestartButton.IsEnabled", code);
        Assert.Contains("SyncNowAsync", code);
        Assert.Contains("fix-keystats-session.ps1", code);

        // 工单 06 / G1.3：端点心跳必须在状态窗口里可见 —— 上报失败不许静默。
        Assert.Contains("端点心跳", xaml);
        Assert.Contains("EndpointHeartbeatText", xaml);
        Assert.Contains("EndpointHeartbeatReporter", code);
    }

    [Theory]
    [InlineData(true, "Available", "Available", null, 0, "正常")]
    [InlineData(true, "Available", "Unavailable", "stale-zero", 0, "部分异常")]
    [InlineData(false, "Unavailable", "Unavailable", "missing-process", 0, "不可用")]
    public void RateOverall_MatchesExpected(
        bool authenticated,
        string awState,
        string ksState,
        string? ksSkip,
        int queue,
        string expected)
    {
        var rating = StatusCenterEvaluator.Rate(authenticated, awState, ksState, ksSkip, queue);
        Assert.Equal(expected, rating);
    }

    private static string RepoPath(params string[] parts)
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var candidate = Path.Combine(new[] { current }.Concat(parts).ToArray());
            if (File.Exists(candidate)) return candidate;
            current = Directory.GetParent(current)?.FullName;
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }
}
