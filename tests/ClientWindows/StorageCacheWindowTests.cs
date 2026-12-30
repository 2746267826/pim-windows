using Pim.Client.App;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.App.Tests;

public sealed class StorageCacheWindowTests
{
    [Fact]
    public void RetainedItemKeepsTechnicalIdentityInsideCollapsedDiagnostics()
    {
        var versionId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var item = new LocalStorageRetentionItem(
            Guid.NewGuid(),
            versionId,
            Guid.NewGuid(),
            "课堂录音.wav",
            "受保护",
            "录音正在播放",
            Retryable: true,
            SizeBytes: 2048,
            RelativePath: "notes/relative/recording.wav");

        var ordinaryRow = StorageCacheWindow.DescribeRetainedItemForTest(
            item, canViewDiagnostics: false);
        var administratorRow = StorageCacheWindow.DescribeRetainedItemForTest(
            item, canViewDiagnostics: true);

        Assert.Contains("课堂录音.wav", ordinaryRow.UserText, StringComparison.Ordinal);
        Assert.Contains("本机材料暂时保留", ordinaryRow.UserText, StringComparison.Ordinal);
        Assert.DoesNotContain("录音正在播放", ordinaryRow.UserText, StringComparison.Ordinal);
        Assert.Contains("Reason: 录音正在播放", administratorRow.DiagnosticText, StringComparison.Ordinal);
        Assert.Contains("可重试", ordinaryRow.UserText, StringComparison.Ordinal);
        Assert.DoesNotContain(versionId.ToString("D"), ordinaryRow.UserText, StringComparison.Ordinal);
        Assert.DoesNotContain("notes/relative/recording.wav", ordinaryRow.UserText, StringComparison.Ordinal);
        Assert.Empty(ordinaryRow.DiagnosticText);
        Assert.Equal(System.Windows.Visibility.Collapsed, ordinaryRow.DiagnosticVisibility);

        Assert.Contains(versionId.ToString("D"), administratorRow.DiagnosticText, StringComparison.Ordinal);
        Assert.Contains("notes/relative/recording.wav", administratorRow.DiagnosticText, StringComparison.Ordinal);
        Assert.Equal(System.Windows.Visibility.Visible, administratorRow.DiagnosticVisibility);
    }

    [Fact]
    public void RetainedItemHidesTechnicalCleanupReasonFromOrdinaryUsers()
    {
        var item = new LocalStorageRetentionItem(
            Guid.NewGuid(),
            Guid.NewGuid(),
            null,
            "正文",
            "保留",
            "固定版本正文 SHA-256 与本机正文不一致，正文继续保留。",
            Retryable: true,
            SizeBytes: 2048,
            RelativePath: "notes/private/version.json");

        var ordinaryRow = StorageCacheWindow.DescribeRetainedItemForTest(item);
        var administratorRow = StorageCacheWindow.DescribeRetainedItemForTest(
            item, canViewDiagnostics: true);

        Assert.DoesNotContain("SHA-256", ordinaryRow.UserText, StringComparison.Ordinal);
        Assert.DoesNotContain("固定版本", ordinaryRow.UserText, StringComparison.Ordinal);
        Assert.Contains("暂时保留", ordinaryRow.UserText, StringComparison.Ordinal);
        Assert.Contains(item.Reason, administratorRow.DiagnosticText, StringComparison.Ordinal);
        Assert.Contains("notes/private/version.json", administratorRow.DiagnosticText, StringComparison.Ordinal);
    }
}
