using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteListRowTests(WpfApplicationFixture wpf)
{
    private const string AccountId = "11111111-1111-1111-1111-111111111111";
    private static readonly Guid NoteId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid VersionId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset CreatedAt =
        new(2026, 11, 28, 8, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateTimeOffset UpdatedAt =
        new(2026, 11, 29, 9, 30, 0, TimeSpan.FromHours(8));

    [Fact]
    public void RowMapsPerNoteStatusAndRecoversAfterRetry()
    {
        wpf.Run(() =>
        {
            var row = new NativeNoteListRow(
                Summary(),
                Binding("Uploaded"),
                isAuthenticated: true,
                bindingDataAvailable: true,
                isRecording: false,
                recordingElapsed: default);
            var propertyChanges = 0;
            row.PropertyChanged += (_, _) => propertyChanges++;

            Assert.Equal("上传：已上传", row.UploadStatusText);
            Assert.Equal("转写：待读取", row.AsrStatusText);
            Assert.Equal("整理：待读取", row.DerivedStatusText);
            Assert.Equal("待读取状态", row.StatusSummaryText);
            Assert.True(row.NeedsProcessingStatusLoad);
            Assert.NotNull(row.CreateStatusRequest(
                1,
                new CloudNoteAccountScope("https://pim.example.test", AccountId),
                2));

            row.SetProcessingStatusLoading();
            Assert.Equal("转写：读取中", row.AsrStatusText);
            Assert.Equal("读取状态…", row.StatusSummaryText);
            Assert.Equal(NativeNoteAttentionLevel.Activity, row.Presentation.Attention);

            row.SetProcessingStatusFailure("网络不可用");
            Assert.True(row.StatusLoadFailed);
            Assert.Equal("转写：状态未读取", row.AsrStatusText);
            Assert.Equal("状态读取失败", row.StatusSummaryText);
            Assert.Equal(NativeNoteAttentionLevel.Error, row.Presentation.Attention);

            row.SetProcessingStatus(Status());
            Assert.False(row.StatusLoadFailed);
            Assert.Equal("转写：已完成", row.AsrStatusText);
            Assert.Equal("整理：已完成", row.DerivedStatusText);
            Assert.Equal("已整理", row.StatusSummaryText);
            Assert.Equal(NativeNoteAttentionLevel.Normal, row.Presentation.Attention);
            Assert.True(propertyChanges >= 3);
        });
    }

    [Fact]
    public void RowExposesTheExistingConciseBodyPreview()
    {
        wpf.Run(() =>
        {
            var row = new NativeNoteListRow(
                Summary() with { Preview = "正文摘要片段" },
                binding: null,
                isAuthenticated: false,
                bindingDataAvailable: true,
                isRecording: false,
                recordingElapsed: default);

            Assert.Equal("正文摘要片段", row.PreviewText);
        });
    }

    [Fact]
    public void ActiveRecordingAndDurationStayBoundToTheirOwnRow()
    {
        wpf.Run(() =>
        {
            var recording = new NativeNoteListRow(
                Summary(NoteId, recordingCount: 2, recordingDurationMilliseconds: 125_000),
                binding: null,
                isAuthenticated: false,
                bindingDataAvailable: true,
                isRecording: true,
                recordingElapsed: TimeSpan.FromSeconds(5));
            var other = new NativeNoteListRow(
                Summary(Guid.NewGuid(), recordingCount: 1, recordingDurationMilliseconds: 30_000),
                binding: null,
                isAuthenticated: false,
                bindingDataAvailable: true,
                isRecording: false,
                recordingElapsed: default);

            Assert.Contains("累计录音 02:10", recording.RecordingText, StringComparison.Ordinal);
            Assert.Contains("录音中 00:05", recording.RecordingText, StringComparison.Ordinal);
            Assert.Contains("2 条录音", recording.RecordingText, StringComparison.Ordinal);
            Assert.Equal("累计录音 00:30 · 1 条录音", other.RecordingText);
            Assert.DoesNotContain("录音中", other.RecordingText, StringComparison.Ordinal);

            recording.SetRecording(false, default);
            Assert.Equal("累计录音 02:05 · 2 条录音", recording.RecordingText);
            Assert.DoesNotContain("录音中", recording.RecordingText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void StatusPillExpandsAndCollapsesItsOwnDetails()
    {
        wpf.Run(() =>
        {
            var first = new NativeNoteListRow(
                Summary(),
                Binding("Uploaded"),
                isAuthenticated: true,
                bindingDataAvailable: true,
                isRecording: false,
                recordingElapsed: default);
            var second = new NativeNoteListRow(
                Summary(Guid.NewGuid()),
                Binding("Uploaded"),
                isAuthenticated: true,
                bindingDataAvailable: true,
                isRecording: false,
                recordingElapsed: default);

            Assert.False(first.IsStatusExpanded);
            Assert.Equal(System.Windows.Visibility.Collapsed, first.StatusDetailsVisibility);
            Assert.Equal("▾", first.StatusChevronText);

            first.SetStatusExpanded(true);
            Assert.True(first.IsStatusExpanded);
            Assert.Equal(System.Windows.Visibility.Visible, first.StatusDetailsVisibility);
            Assert.Equal("▴", first.StatusChevronText);

            second.SetStatusExpanded(true);
            first.SetStatusExpanded(false);
            Assert.False(first.IsStatusExpanded);
            Assert.True(second.IsStatusExpanded);
        });
    }

    [Fact]
    public void FirstRecordingSessionShowsElapsedFromZero()
    {
        wpf.Run(() =>
        {
            var row = new NativeNoteListRow(
                Summary(recordingCount: 0, recordingDurationMilliseconds: null),
                binding: null,
                isAuthenticated: false,
                bindingDataAvailable: true,
                isRecording: true,
                recordingElapsed: TimeSpan.FromSeconds(5));

            Assert.Equal("累计录音 00:05 · 录音中 00:05", row.RecordingText);
            Assert.Equal("正在录音", row.StatusSummaryText);
        });
    }

    [Fact]
    public void ZeroRecordingsWithNullDurationShowsNoRecording()
    {
        wpf.Run(() =>
        {
            var row = new NativeNoteListRow(
                Summary(recordingCount: 0, recordingDurationMilliseconds: null),
                binding: null,
                isAuthenticated: false,
                bindingDataAvailable: true,
                isRecording: false,
                recordingElapsed: default);

            Assert.Equal("无录音", row.RecordingText);
        });
    }

    [Fact]
    public void KnownCumulativeDurationShowsTotalAndSegmentCount()
    {
        wpf.Run(() =>
        {
            var row = new NativeNoteListRow(
                Summary(recordingCount: 2, recordingDurationMilliseconds: 125_000),
                binding: null,
                isAuthenticated: false,
                bindingDataAvailable: true,
                isRecording: false,
                recordingElapsed: default);

            Assert.Equal("累计录音 02:05 · 2 条录音", row.RecordingText);
        });
    }

    [Fact]
    public void PositiveCountWithNullDurationShowsUnknownDuration()
    {
        wpf.Run(() =>
        {
            var row = new NativeNoteListRow(
                Summary(recordingCount: 1, recordingDurationMilliseconds: null),
                binding: null,
                isAuthenticated: false,
                bindingDataAvailable: true,
                isRecording: false,
                recordingElapsed: default);

            Assert.Equal("录音时长未知", row.RecordingText);
        });
    }

    [Fact]
    public void UnknownDurationWhileRecordingShowsUnknownWithElapsed()
    {
        wpf.Run(() =>
        {
            var row = new NativeNoteListRow(
                Summary(recordingCount: 1, recordingDurationMilliseconds: null),
                binding: null,
                isAuthenticated: false,
                bindingDataAvailable: true,
                isRecording: true,
                recordingElapsed: TimeSpan.FromSeconds(5));

            Assert.Equal("录音时长未知 · 录音中 00:05", row.RecordingText);
            Assert.DoesNotContain("累计录音", row.RecordingText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void UnknownDurationWhilePausedShowsUnknownWithPausedElapsed()
    {
        wpf.Run(() =>
        {
            var row = new NativeNoteListRow(
                Summary(recordingCount: 1, recordingDurationMilliseconds: null),
                binding: null,
                isAuthenticated: false,
                bindingDataAvailable: true,
                isRecording: true,
                recordingElapsed: TimeSpan.FromSeconds(5),
                isRecordingPaused: true);

            Assert.Equal("录音时长未知 · 录音已暂停 00:05", row.RecordingText);
        });
    }

    [Fact]
    public void UploadFailureRetryAndCancellationStatesUpdateInPlace()
    {
        wpf.Run(() =>
        {
            var failedVersionId = Guid.NewGuid();
            var row = new NativeNoteListRow(
                Summary(),
                Binding("Failed") with
                {
                    LastVersionId = failedVersionId,
                    UploadError = "登录状态已失效，请重新登录后重试。",
                },
                isAuthenticated: true,
                bindingDataAvailable: true,
                isRecording: false,
                recordingElapsed: default);

            Assert.Equal("上传：上传失败", row.UploadStatusText);
            Assert.Equal(System.Windows.Visibility.Visible, row.UploadRetryVisibility);
            Assert.Equal(System.Windows.Visibility.Collapsed, row.UploadCancelVisibility);
            Assert.Equal(failedVersionId, row.RetryUploadVersionId);
            Assert.Equal("上次上传失败，可重试。", row.UploadErrorText);
            Assert.DoesNotContain("登录状态已失效", row.UploadErrorText, StringComparison.Ordinal);

            row.SetUploadActive(true);
            Assert.Equal("上传：上传中", row.UploadStatusText);
            Assert.Equal(System.Windows.Visibility.Collapsed, row.UploadRetryVisibility);
            Assert.Equal(System.Windows.Visibility.Visible, row.UploadCancelVisibility);

            row.SetCloudBinding(Binding("Uploading") with
            {
                LastVersionId = failedVersionId,
                UploadAttemptId = Guid.NewGuid(),
            });
            Assert.Equal("上传：上传中", row.UploadStatusText);

            row.SetUploadActive(false);
            Assert.Equal("上传：上次上传中断", row.UploadStatusText);
            Assert.Equal(System.Windows.Visibility.Visible, row.UploadRetryVisibility);
            Assert.Equal(failedVersionId, row.RetryUploadVersionId);
        });
    }

    [Fact]
    public void ReadFailureRowExposesRetryAndNoFakeProcessingTarget()
    {
        wpf.Run(() =>
        {
            var row = new NativeNoteListRow(
                Summary() with { ReadError = "笔记文件损坏或无法读取。" },
                binding: null,
                isAuthenticated: true,
                bindingDataAvailable: true,
                isRecording: false,
                recordingElapsed: default);

            Assert.Equal(System.Windows.Visibility.Visible, row.ReadRetryVisibility);
            Assert.Equal("上传：不可用", row.UploadStatusText);
            Assert.Contains("损坏", row.ReadErrorText, StringComparison.Ordinal);
            Assert.Null(row.CreateStatusRequest(
                1,
                new CloudNoteAccountScope("https://pim.example.test", AccountId),
                1));
        });
    }

    private static LocalNoteSummary Summary(
        Guid? noteId = null,
        int recordingCount = 1,
        long? recordingDurationMilliseconds = 1_000)
        => new(
            noteId ?? NoteId,
            "测试笔记",
            "预览",
            CreatedAt,
            UpdatedAt,
            0,
            recordingCount,
            VersionId,
            recordingDurationMilliseconds);

    private static LocalNoteCloudBinding Binding(string phase)
        => new()
        {
            NoteId = NoteId,
            ServerUrl = "https://pim.example.test",
            AccountId = AccountId,
            LastVersionId = VersionId,
            Phase = phase,
            UpdatedAt = UpdatedAt,
        };

    private static NoteProcessingStatusDto Status()
        => new()
        {
            ProcessingId = Guid.NewGuid().ToString("D"),
            NoteId = NoteId.ToString("D"),
            VersionId = VersionId.ToString("D"),
            State = NoteProcessingState.Completed,
            AutoProcessingEnabled = true,
            AutoStarted = true,
            ManualStartAvailable = false,
            Scope = "FullVersion",
            IncrementalScopeSupported = false,
            Asr = Chain(NoteProcessingTaskKind.Asr, NoteProcessingChainState.Succeeded),
            Derived = Chain(NoteProcessingTaskKind.Derived, NoteProcessingChainState.Succeeded),
            Artifacts = [],
            Issues = [],
            CreatedAt = CreatedAt,
            UpdatedAt = UpdatedAt,
            PendingReason = null,
        };

    private static NoteProcessingChainDto Chain(
        NoteProcessingTaskKind kind,
        NoteProcessingChainState state)
        => new()
        {
            Kind = kind,
            State = state,
            TaskCreated = true,
            TotalItems = 1,
            CompletedItems = 1,
            FailedItems = 0,
            HasResult = true,
            Items = [],
            Errors = [],
            Phase = null,
            Revision = null,
            TaskId = null,
            WaitingReason = null,
        };
}
