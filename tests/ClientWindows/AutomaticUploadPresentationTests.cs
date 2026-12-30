using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.Tests;

public sealed class AutomaticUploadPresentationTests
{
    [Fact]
    public void ExhaustedAutomaticUploadShowsManualRetryAndFailureDiagnostics()
    {
        var binding = new LocalNoteCloudBinding
        {
            NoteId = Guid.NewGuid(),
            ServerUrl = "http://127.0.0.1:5858",
            AccountId = Guid.NewGuid().ToString("D"),
            LastVersionId = Guid.NewGuid(),
            UploadTaskId = Guid.NewGuid(),
            Phase = "Failed",
            HasConflict = false,
            UpdatedAt = DateTimeOffset.UtcNow,
            IsAutomatic = true,
            AutomaticRetryCount = 9,
            UploadFailureKind = "TemporaryNetwork",
            UploadFailureCode = 50301,
            UploadCorrelationId = "synthetic-correlation-id",
        };

        var status = NativeNoteListPresentation.DescribeUploadError(binding, isUploadActive: false);
        var diagnostics = NativeNoteListPresentation.DescribeUploadDiagnostics(binding);

        Assert.Contains("连续失败九次", status, StringComparison.Ordinal);
        Assert.Contains("本机原件已保留", status, StringComparison.Ordinal);
        Assert.Contains("可在本篇重试上传", status, StringComparison.Ordinal);
        Assert.Contains("错误类别：TemporaryNetwork", diagnostics, StringComparison.Ordinal);
        Assert.Contains($"上传任务编号：{binding.UploadTaskId:D}", diagnostics, StringComparison.Ordinal);
        Assert.Contains("服务器错误码：50301", diagnostics, StringComparison.Ordinal);
        Assert.Contains("自动失败次数：9/9", diagnostics, StringComparison.Ordinal);
        Assert.Contains("上传关联编号：synthetic-correlation-id", diagnostics, StringComparison.Ordinal);
    }
}
