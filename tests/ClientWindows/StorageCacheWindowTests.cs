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

        var row = StorageCacheWindow.DescribeRetainedItemForTest(item);

        Assert.Contains("课堂录音.wav", row.UserText, StringComparison.Ordinal);
        Assert.Contains("录音正在播放", row.UserText, StringComparison.Ordinal);
        Assert.Contains("可重试", row.UserText, StringComparison.Ordinal);
        Assert.DoesNotContain(versionId.ToString("D"), row.UserText, StringComparison.Ordinal);
        Assert.DoesNotContain("notes/relative/recording.wav", row.UserText, StringComparison.Ordinal);
        Assert.Contains(versionId.ToString("D"), row.DiagnosticText, StringComparison.Ordinal);
        Assert.Contains("notes/relative/recording.wav", row.DiagnosticText, StringComparison.Ordinal);
    }
}
