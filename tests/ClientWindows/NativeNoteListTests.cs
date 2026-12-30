using System.Text;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.Tests;

public sealed class NativeNoteListTests : IDisposable
{
    private const string AccountId = "11111111-1111-1111-1111-111111111111";
    private static readonly Guid NoteId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid VersionId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset CreatedAt =
        new(2026, 11, 28, 8, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateTimeOffset UpdatedAt =
        new(2026, 11, 29, 9, 30, 0, TimeSpan.FromHours(8));
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-note-list-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void RecordingTotalsUseSegmentsAndNeverPretendPartialDataIsComplete()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var twoRecordings = new[]
        {
            Material(LocalNoteMaterialKind.Recording, 1_200, first),
            Material(LocalNoteMaterialKind.Recording, 800, second),
        };

        Assert.Equal(2, NoteRecordingMetrics.CountRecordings(twoRecordings));
        Assert.Equal(2_000L, NoteRecordingMetrics.GetTotalDurationMilliseconds(twoRecordings));

        var duplicatedManifestAndChunks = new[]
        {
            Material(LocalNoteMaterialKind.Recording, null, first),
            Material(LocalNoteMaterialKind.RecordingSegment, 700, first, segment: 1, chunk: 1),
            Material(LocalNoteMaterialKind.RecordingSegment, 300, first, segment: 1, chunk: 2),
        };

        Assert.Equal(1, NoteRecordingMetrics.CountRecordings(duplicatedManifestAndChunks));
        Assert.Equal(
            1_000L,
            NoteRecordingMetrics.GetTotalDurationMilliseconds(duplicatedManifestAndChunks));

        var twoSegmentsInOneRecording = new[]
        {
            Material(LocalNoteMaterialKind.RecordingSegment, 400, first, segment: 1, chunk: 1),
            Material(LocalNoteMaterialKind.RecordingSegment, 600, first, segment: 2, chunk: 1),
        };
        Assert.Equal(1, NoteRecordingMetrics.CountRecordings(twoSegmentsInOneRecording));
        Assert.Equal(
            1_000L,
            NoteRecordingMetrics.GetTotalDurationMilliseconds(twoSegmentsInOneRecording));

        var incomplete = new[]
        {
            Material(LocalNoteMaterialKind.RecordingSegment, 700, first, segment: 1, chunk: 1),
            Material(LocalNoteMaterialKind.RecordingSegment, null, first, segment: 1, chunk: 2),
        };

        Assert.Equal(1, NoteRecordingMetrics.CountRecordings(incomplete));
        Assert.Null(NoteRecordingMetrics.GetTotalDurationMilliseconds(incomplete));

        var serverRestored = new[]
        {
            Material(
                LocalNoteMaterialKind.RecordingSegment,
                null,
                first,
                segment: 1,
                chunk: 1,
                samples: 16_000),
            Material(
                LocalNoteMaterialKind.RecordingSegment,
                null,
                first,
                segment: 1,
                chunk: 2,
                samples: 8_000),
        };

        Assert.Equal(1, NoteRecordingMetrics.CountRecordings(serverRestored));
        Assert.Equal(1_500L, NoteRecordingMetrics.GetTotalDurationMilliseconds(serverRestored));

        var recordingHeadAndSegments = new[]
        {
            Material(LocalNoteMaterialKind.Recording, 400, first, segment: 1, chunk: 1),
            Material(LocalNoteMaterialKind.RecordingSegment, 600, first, segment: 2, chunk: 1),
        };
        Assert.Equal(1_000L, NoteRecordingMetrics.GetTotalDurationMilliseconds(recordingHeadAndSegments));

        var incompleteWithoutSamples = new[]
        {
            Material(LocalNoteMaterialKind.RecordingSegment, null, first, segment: 1, chunk: 1),
        };
        Assert.Null(NoteRecordingMetrics.GetTotalDurationMilliseconds(incompleteWithoutSamples));
    }

    [Fact]
    public async Task LocalListComputesRecordingTotalsAndSupportsBothSortOrders()
    {
        var store = new LocalNoteStore(_root);
        var first = await store.CreateAsync("第一篇");
        await Task.Delay(20);
        var second = await store.CreateAsync("第二篇");
        await Task.Delay(20);
        await store.SaveAsync(first.NoteId, "第一篇", "后来编辑");
        await store.AddMaterialsAsync(first.NoteId,
        [
            new LocalNoteMaterialInput(
                new MemoryStream(CreateSyntheticWave(160)),
                "录音一.wav",
                LocalNoteMaterialKind.Recording,
                "audio/wav",
                DurationMilliseconds: 1_250),
            new LocalNoteMaterialInput(
                new MemoryStream(CreateSyntheticWave(320)),
                "录音二.wav",
                LocalNoteMaterialKind.Recording,
                "audio/wav",
                DurationMilliseconds: 2_750),
        ]);

        var byUpdated = await store.ListAsync(null, LocalNoteSort.UpdatedAtDescending);
        var byCreated = await store.ListAsync(null, LocalNoteSort.CreatedAtDescending);

        Assert.Equal(first.NoteId, byUpdated[0].NoteId);
        Assert.Equal(second.NoteId, byCreated[0].NoteId);
        var edited = byUpdated.Single(note => note.NoteId == first.NoteId);
        Assert.Equal(2, edited.RecordingCount);
        Assert.Equal(4_000L, edited.RecordingDurationMilliseconds);
        var untouched = byUpdated.Single(note => note.NoteId == second.NoteId);
        Assert.Equal(0, untouched.RecordingCount);
        Assert.Null(untouched.RecordingDurationMilliseconds);

        var searched = await store.ListAsync("第二", LocalNoteSort.CreatedAtDescending);
        Assert.Single(searched);
        Assert.Equal(second.NoteId, searched[0].NoteId);
        Assert.Empty(await store.ListAsync("不存在的关键词", LocalNoteSort.UpdatedAtDescending));
    }

    [Fact]
    public async Task BindingListCannotLeakAcrossServerOrAccount()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("绑定作用域");
        await store.SaveCloudBindingAsync(Binding("Uploaded") with
        {
            NoteId = note.NoteId,
            LastVersionId = note.CurrentVersionId,
            CurrentVersionId = note.CurrentVersionId,
        });

        var current = await store.ListCloudBindingsAsync(
            "https://pim.example.test",
            AccountId);
        Assert.Single(current);
        Assert.Equal(note.NoteId, current[0].NoteId);
        Assert.Empty(await store.ListCloudBindingsAsync(
            "https://pim.example.test",
            Guid.NewGuid().ToString("D")));
        Assert.Empty(await store.ListCloudBindingsAsync(
            "https://other.example.test",
            AccountId));
    }

    [Fact]
    public void UploadLabelsCoverKnownPhasesAndUnknownBindingData()
    {
        var note = Summary(recordingCount: 1, recordingDurationMilliseconds: 1_000);

        var loggedOut = Build(note, null, isAuthenticated: false);
        Assert.Equal("上传：未登录", loggedOut.UploadStatusText);
        Assert.Contains("未登录云端", loggedOut.SyncStatusText);

        var localOnly = Build(note, null);
        Assert.Equal("上传：未上传", localOnly.UploadStatusText);
        Assert.Equal("转写：待上传", localOnly.AsrStatusText);

        var interrupted = Build(note, Binding("Uploading"));
        Assert.Equal("上传：上次上传中断", interrupted.UploadStatusText);
        Assert.Equal("转写：上次上传中断", interrupted.AsrStatusText);
        Assert.True(interrupted.CanRetryUpload);
        Assert.Null(interrupted.ProcessingTarget);

        var activeUpload = Build(note, Binding("Uploading"), isUploadActive: true);
        Assert.Equal("上传：上传中", activeUpload.UploadStatusText);
        Assert.Equal("转写：待上传完成", activeUpload.AsrStatusText);
        Assert.True(activeUpload.CanCancelUpload);
        Assert.False(activeUpload.CanRetryUpload);
        Assert.Null(activeUpload.ProcessingTarget);

        var conflict = Build(note, Binding("Conflict", hasConflict: false));
        Assert.Equal("上传：版本冲突", conflict.UploadStatusText);
        Assert.Equal("转写：待核对版本", conflict.AsrStatusText);
        Assert.Null(conflict.ProcessingTarget);

        var uploaded = Build(note, Binding("Uploaded"));
        Assert.Equal("上传：已上传", uploaded.UploadStatusText);
        Assert.Equal("转写：待读取", uploaded.AsrStatusText);
        Assert.NotNull(uploaded.ProcessingTarget);

        var oldVersion = Build(note, Binding("Uploaded", lastVersionId: Guid.NewGuid()));
        Assert.Equal("上传：有未上传修改", oldVersion.UploadStatusText);
        Assert.Equal("转写：待上传当前版本", oldVersion.AsrStatusText);
        Assert.Null(oldVersion.ProcessingTarget);

        var unknownPhase = Build(note, Binding("UnexpectedPhase"));
        Assert.Equal("上传：上传状态未知", unknownPhase.UploadStatusText);
        Assert.Null(unknownPhase.ProcessingTarget);

        var bindingsUnavailable = NativeNoteListPresentation.Build(
            note,
            null,
            null,
            NativeNoteStatusLoadState.NotRequested,
            null,
            isAuthenticated: true,
            bindingDataAvailable: false);
        Assert.Equal("上传：同步状态未知", bindingsUnavailable.UploadStatusText);
        Assert.Contains("同步绑定读取失败", bindingsUnavailable.SyncStatusText);
    }

    [Fact]
    public void FailedAndCancelledUploadsExposeThePinnedVersionAndPersistedError()
    {
        var note = Summary(recordingCount: 1, recordingDurationMilliseconds: 1_000);
        var failedVersionId = Guid.NewGuid();
        var failed = Build(
            note,
            Binding("Failed", lastVersionId: failedVersionId) with
            {
                UploadError = "upstream secret exception payload and server token",
            });

        Assert.Equal("上传：上传失败", failed.UploadStatusText);
        Assert.Equal("转写：上传未完成", failed.AsrStatusText);
        Assert.True(failed.CanRetryUpload);
        Assert.Equal(failedVersionId, failed.RetryUploadVersionId);
        Assert.False(failed.CanCancelUpload);
        Assert.Equal("上次上传失败，可重试。", failed.UploadErrorText);
        Assert.DoesNotContain("upstream secret exception payload", failed.UploadErrorText, StringComparison.Ordinal);

        var cancelled = Build(
            note,
            Binding("Cancelled", lastVersionId: failedVersionId) with
            {
                UploadError = "上传已取消；服务器可能保留已上传分片。",
            });

        Assert.Equal("上传：已取消", cancelled.UploadStatusText);
        Assert.Equal("转写：上传未完成", cancelled.AsrStatusText);
        Assert.True(cancelled.CanRetryUpload);
        Assert.Equal(failedVersionId, cancelled.RetryUploadVersionId);
        Assert.Contains("取消", cancelled.UploadErrorText, StringComparison.Ordinal);

        var paused = Build(
            note,
            Binding("PausedForExit", lastVersionId: failedVersionId));

        Assert.Equal("上传：退出时已暂停", paused.UploadStatusText);
        Assert.Equal("转写：上传未完成", paused.AsrStatusText);
        Assert.True(paused.CanRetryUpload);
        Assert.Equal(failedVersionId, paused.RetryUploadVersionId);
        Assert.Contains("退出时已暂停", paused.UploadErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadFailureAndListStateViewsStayVisibleAndRetryable()
    {
        var broken = Summary() with { ReadError = "笔记文件损坏或无法读取。" };
        var presentation = Build(broken, null);

        Assert.True(presentation.IsReadFailure);
        Assert.Contains("损坏", presentation.ReadErrorText, StringComparison.Ordinal);
        Assert.Equal("上传：不可用", presentation.UploadStatusText);
        Assert.Null(presentation.ProcessingTarget);

        var unreadable = new[]
        {
            new LocalNoteReadFailure(NoteId, "笔记文件损坏或无法读取。"),
        };
        var initial = NativeNoteListStateView.Build(
            busy: true,
            hasLoaded: false,
            noteCount: 0,
            query: null,
            readError: null,
            unreadableNotes: unreadable,
            statusFailureCount: 0);
        Assert.Equal("正在读取本机笔记…", initial.Text);
        Assert.False(initial.ShowRetry);

        var searching = NativeNoteListStateView.Build(
            busy: true,
            hasLoaded: true,
            noteCount: 4,
            query: "课堂",
            readError: null,
            unreadableNotes: unreadable,
            statusFailureCount: 0);
        Assert.Equal("正在搜索本机笔记…", searching.Text);

        var failed = NativeNoteListStateView.Build(
            busy: false,
            hasLoaded: true,
            noteCount: 1,
            query: null,
            readError: null,
            unreadableNotes: unreadable,
            statusFailureCount: 0);
        Assert.Contains("1 篇本机笔记读取失败", failed.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(NoteId.ToString("N")[..8], failed.Text, StringComparison.Ordinal);
        Assert.True(failed.Show);
        Assert.True(failed.ShowRetry);

        var noResults = NativeNoteListStateView.Build(
            busy: false,
            hasLoaded: true,
            noteCount: 0,
            query: "不存在",
            readError: null,
            unreadableNotes: [],
            statusFailureCount: 0);
        Assert.Equal("没有匹配的笔记。", noResults.Text);
        Assert.False(noResults.ShowRetry);

        var emptyLibrary = NativeNoteListStateView.Build(
            busy: false,
            hasLoaded: true,
            noteCount: 0,
            query: null,
            readError: null,
            unreadableNotes: [],
            statusFailureCount: 0);
        Assert.Equal("还没有笔记。", emptyLibrary.Text);
    }

    [Fact]
    public void EveryProcessingChainStateHasAUserVisibleLabel()
    {
        var note = Summary(recordingCount: 1, recordingDurationMilliseconds: 2_000);
        var binding = Binding("Uploaded");

        foreach (var state in Enum.GetValues<NoteProcessingChainState>())
        {
            var presentation = Build(
                note,
                binding,
                Status(asrState: state, derivedState: NoteProcessingChainState.Succeeded),
                NativeNoteStatusLoadState.Succeeded);
            Assert.Equal(
                "转写：" + NoteProcessingStatusView.ChainStateLabel(state),
                presentation.AsrStatusText);
        }

        var noRecording = Summary();
        var notApplicable = Build(
            noRecording,
            Binding("Uploaded"),
            Status(asrState: NoteProcessingChainState.NotApplicable),
            NativeNoteStatusLoadState.Succeeded);
        Assert.Equal("转写：无录音", notApplicable.AsrStatusText);
    }

    [Fact]
    public void StatusSummaryPrioritizesUnresolvedFailureProgressAndCompletion()
    {
        var note = Summary(recordingCount: 1, recordingDurationMilliseconds: 1_000);
        var binding = Binding("Uploaded");

        var localOnly = Build(note, null);
        Assert.Equal("未上传", localOnly.StatusSummaryText);

        var uploading = Build(note, Binding("Uploading"), isUploadActive: true);
        Assert.Equal("上传中", uploading.StatusSummaryText);
        Assert.Equal(
            NativeNoteAttentionLevel.Activity,
            uploading.StatusSummaryAttention);

        var interrupted = Build(note, Binding("Uploading"));
        Assert.Equal("上次上传中断", interrupted.StatusSummaryText);
        Assert.Equal(
            NativeNoteAttentionLevel.Warning,
            interrupted.StatusSummaryAttention);

        var conflict = Build(note, Binding("Conflict", hasConflict: true));
        Assert.Equal("版本冲突", conflict.StatusSummaryText);
        Assert.Equal(
            NativeNoteAttentionLevel.Error,
            conflict.StatusSummaryAttention);

        var failed = Build(
            note,
            binding,
            null,
            NativeNoteStatusLoadState.Failed,
            "网络不可用");
        Assert.Equal("状态读取失败", failed.StatusSummaryText);
        Assert.Equal(
            NativeNoteAttentionLevel.Error,
            failed.StatusSummaryAttention);

        var unresolved = Build(
            note,
            binding,
            Status(asrState: NoteProcessingChainState.NeedsAttention),
            NativeNoteStatusLoadState.Succeeded);
        Assert.Equal("处理需核对", unresolved.StatusSummaryText);
        Assert.Equal(
            NativeNoteAttentionLevel.Error,
            unresolved.StatusSummaryAttention);

        var running = Build(
            note,
            binding,
            Status(
                asrState: NoteProcessingChainState.Running,
                derivedState: NoteProcessingChainState.PendingStart,
                state: NoteProcessingState.Processing),
            NativeNoteStatusLoadState.Succeeded);
        Assert.Equal("正在转写", running.StatusSummaryText);
        Assert.Equal(
            NativeNoteAttentionLevel.Activity,
            running.StatusSummaryAttention);

        var completed = Build(
            note,
            binding,
            Status(),
            NativeNoteStatusLoadState.Succeeded);
        Assert.Equal("已整理", completed.StatusSummaryText);
        Assert.Equal(
            NativeNoteAttentionLevel.Normal,
            completed.StatusSummaryAttention);

        var activeRecording = Build(
            note,
            binding,
            Status(asrState: NoteProcessingChainState.Stopped),
            NativeNoteStatusLoadState.Succeeded,
            isRecording: true,
            recordingElapsed: TimeSpan.FromSeconds(5));
        Assert.Equal("正在录音", activeRecording.StatusSummaryText);
        Assert.Equal(
            NativeNoteAttentionLevel.Activity,
            activeRecording.StatusSummaryAttention);
        Assert.Contains("处理未解决", activeRecording.SyncStatusText);
    }

    [Fact]
    public void OldVersionSuccessCannotPretendTheCurrentLocalVersionIsProcessed()
    {
        var oldVersionId = Guid.NewGuid();
        var note = Summary(
            currentVersionId: VersionId,
            recordingCount: 1,
            recordingDurationMilliseconds: 1_000);
        var binding = Binding("Uploaded", lastVersionId: oldVersionId);
        var oldStatus = Status(
            noteId: NoteId,
            versionId: oldVersionId,
            asrState: NoteProcessingChainState.Succeeded,
            derivedState: NoteProcessingChainState.Succeeded,
            state: NoteProcessingState.Completed);

        var presentation = Build(
            note,
            binding,
            oldStatus,
            NativeNoteStatusLoadState.Succeeded);

        Assert.Null(presentation.ProcessingTarget);
        Assert.Equal("转写：待上传当前版本", presentation.AsrStatusText);
        Assert.Contains("未上传修改", presentation.SyncStatusText);
        Assert.DoesNotContain("已完成", presentation.AsrStatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void ProcessingFailuresAndUnresolvedStatesWinOverProgressAndRecording()
    {
        var note = Summary(recordingCount: 1, recordingDurationMilliseconds: 1_000);
        var binding = Binding("Uploaded");
        var completed = Status();
        var failed = Build(
            note,
            binding,
            completed,
            NativeNoteStatusLoadState.Failed,
            "连接超时 TaskId=77777777-7777-7777-7777-777777777777");

        Assert.Equal(NativeNoteAttentionLevel.Error, failed.Attention);
        Assert.Equal("转写：状态未读取", failed.AsrStatusText);
        Assert.Contains("云端状态未读取", failed.SyncStatusText);
        Assert.DoesNotContain("77777777", failed.SyncStatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("TaskId", failed.SyncStatusText, StringComparison.Ordinal);

        var stopped = Build(
            note,
            binding,
            Status(asrState: NoteProcessingChainState.Stopped),
            NativeNoteStatusLoadState.Succeeded,
            isRecording: true,
            recordingElapsed: TimeSpan.FromSeconds(5));

        Assert.Equal(NativeNoteAttentionLevel.Error, stopped.Attention);
        Assert.Contains("处理未解决", stopped.SyncStatusText);
        Assert.Contains("转写已停止", stopped.SyncStatusText);
        Assert.Contains("录音中", stopped.RecordingText);
    }

    [Fact]
    public void FailedStatusCanRecoverAfterAnExplicitRetry()
    {
        var note = Summary(recordingCount: 1, recordingDurationMilliseconds: 1_000);
        var binding = Binding("Uploaded");

        var failed = Build(
            note,
            binding,
            null,
            NativeNoteStatusLoadState.Failed,
            "网络不可用");
        Assert.Equal(NativeNoteAttentionLevel.Error, failed.Attention);
        Assert.Equal("转写：状态未读取", failed.AsrStatusText);
        Assert.Equal("整理：状态未读取", failed.DerivedStatusText);

        var retried = Build(
            note,
            binding,
            Status(),
            NativeNoteStatusLoadState.Succeeded);
        Assert.Equal(NativeNoteAttentionLevel.Normal, retried.Attention);
        Assert.Equal("转写：已完成", retried.AsrStatusText);
        Assert.Equal("整理：已完成", retried.DerivedStatusText);
    }

    [Fact]
    public void ServerSourceUsesItsImmutableSourceIdentityInsteadOfTheLocalVersion()
    {
        var sourceNoteId = Guid.NewGuid();
        var sourceVersionId = Guid.NewGuid();
        var note = Summary(
            serverSource: true,
            sourceNoteId: sourceNoteId,
            sourceVersionId: sourceVersionId);
        var sourceStatus = Status(
            noteId: sourceNoteId,
            versionId: sourceVersionId,
            asrState: NoteProcessingChainState.Succeeded,
            derivedState: NoteProcessingChainState.Succeeded,
            state: NoteProcessingState.Completed);

        var presentation = Build(
            note,
            null,
            sourceStatus,
            NativeNoteStatusLoadState.Succeeded);

        Assert.Equal("上传：服务器来源", presentation.UploadStatusText);
        Assert.Equal("转写：已完成", presentation.AsrStatusText);
        Assert.True(presentation.ProcessingTarget is { IsServerSource: true });
        Assert.Equal(sourceNoteId, presentation.ProcessingTarget!.NoteId);
        Assert.Equal(sourceVersionId, presentation.ProcessingTarget.VersionId);
    }

    [Fact]
    public void RecordingTextDistinguishesNoneUnknownActiveAndAccumulatedDurations()
    {
        var none = Build(
            Summary(),
            null,
            isAuthenticated: false);
        Assert.Equal("无录音", none.RecordingText);

        var unknown = Build(
            Summary(recordingCount: 1, recordingDurationMilliseconds: null),
            null,
            isAuthenticated: false);
        Assert.Equal("录音时长未知", unknown.RecordingText);

        var firstActive = Build(
            Summary(recordingCount: 0, recordingDurationMilliseconds: null),
            null,
            isAuthenticated: false,
            isRecording: true,
            recordingElapsed: TimeSpan.FromSeconds(5));
        Assert.Equal(
            "累计录音 00:05 · 录音中 00:05",
            firstActive.RecordingText);

        var active = Build(
            Summary(recordingCount: 2, recordingDurationMilliseconds: 125_000),
            null,
            isAuthenticated: false,
            isRecording: true,
            recordingElapsed: TimeSpan.FromSeconds(5));
        Assert.Equal("累计录音 02:10 · 录音中 00:05 · 2 条录音", active.RecordingText);
        Assert.Equal("录音中 · 停止后保存为固定版本。", active.SyncStatusText);
    }

    [Fact]
    public void LateStatusResponseIsFencedByListNoteVersionSourceAccountAndGeneration()
    {
        var account = new CloudNoteAccountScope("https://pim.example.test", AccountId);
        var otherAccount = new CloudNoteAccountScope("https://pim.example.test", Guid.NewGuid().ToString("D"));
        var target = new NoteProcessingStatusTarget(NoteId, VersionId, IsServerSource: false);
        var otherTarget = target with { VersionId = Guid.NewGuid() };
        var request = new NativeNoteListStatusRequest(
            ListGeneration: 8,
            LocalNoteId: NoteId,
            LocalVersionId: VersionId,
            Target: target,
            Account: account,
            AccountGeneration: 3);

        Assert.True(request.IsCurrent(8, NoteId, VersionId, target, account, 3, isClosed: false));
        Assert.False(request.IsCurrent(9, NoteId, VersionId, target, account, 3, isClosed: false));
        Assert.False(request.IsCurrent(8, Guid.NewGuid(), VersionId, target, account, 3, isClosed: false));
        Assert.False(request.IsCurrent(8, NoteId, Guid.NewGuid(), target, account, 3, isClosed: false));
        Assert.False(request.IsCurrent(8, NoteId, VersionId, otherTarget, account, 3, isClosed: false));
        Assert.False(request.IsCurrent(8, NoteId, VersionId, target, otherAccount, 3, isClosed: false));
        Assert.False(request.IsCurrent(8, NoteId, VersionId, target, account, 4, isClosed: false));
        Assert.False(request.IsCurrent(8, NoteId, VersionId, target, account, 3, isClosed: true));
    }

    [Fact]
    public void WindowTemplateShowsSummarySortStatusesAndInlineRecoveryStates()
    {
        var xaml = ReadRepoFile(
            "src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml");
        var code = ReadRepoFile(
            "src", "client-windows", "Pim.Client.App", "NativeNotesWindow.xaml.cs");
        var presentationCode = ReadRepoFile(
            "src", "client-windows", "Pim.Client.Core", "Services", "Notes",
            "NativeNoteListPresentation.cs");
        var notesListStart = xaml.IndexOf("<ListBox x:Name=\"NotesList\"", StringComparison.Ordinal);
        Assert.True(notesListStart >= 0);
        var notesListEnd = xaml.IndexOf("</ListBox>", notesListStart, StringComparison.Ordinal);
        Assert.True(notesListEnd > notesListStart);
        var notesList = xaml[notesListStart..notesListEnd];

        Assert.Contains("NotesSortBox", xaml, StringComparison.Ordinal);
        Assert.Contains("最近编辑在前", xaml, StringComparison.Ordinal);
        Assert.Contains("最近创建在前", xaml, StringComparison.Ordinal);
        Assert.Contains("NotesStatePanel", xaml, StringComparison.Ordinal);
        Assert.Contains("NotesListStatePanel", xaml, StringComparison.Ordinal);
        Assert.Contains("ActionRequested=\"OnRetryNotes\"", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding Title}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding PreviewText}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding CreatedText}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding UpdatedText}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding RecordingText}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding SyncStatusText}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding StatusSummaryText}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding StatusSummaryBackgroundBrush}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding StatusDetailsVisibility}", notesList, StringComparison.Ordinal);
        Assert.Contains("TextAlignment=\"Right\"", notesList, StringComparison.Ordinal);
        Assert.Contains("OnToggleNoteStatusDetails", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding UploadStatusText}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding AsrStatusText}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding DerivedStatusText}", notesList, StringComparison.Ordinal);
        var syncIndex = notesList.IndexOf("{Binding SyncStatusText}", StringComparison.Ordinal);
        var summaryIndex = notesList.IndexOf("{Binding StatusSummaryText}", StringComparison.Ordinal);
        var detailsIndex = notesList.IndexOf("{Binding UploadStatusText}", StringComparison.Ordinal);
        Assert.True(syncIndex < summaryIndex);
        Assert.True(summaryIndex < detailsIndex);
        Assert.DoesNotContain("DisplayMemberPath=\"Title\"", notesList, StringComparison.Ordinal);
        Assert.Contains("ListCloudBindingsAsync", code, StringComparison.Ordinal);
        Assert.Contains("ListWithFailuresAsync", code, StringComparison.Ordinal);
        Assert.Contains("NativeNoteListStateView", code, StringComparison.Ordinal);
        Assert.Contains("RefreshNoteStatusSummariesAsync", code, StringComparison.Ordinal);
        Assert.Contains("NativeNoteListStatusRequest", code, StringComparison.Ordinal);
        Assert.Contains("正在读取本机笔记", presentationCode, StringComparison.Ordinal);
        Assert.Contains("没有匹配的笔记", presentationCode, StringComparison.Ordinal);
        Assert.Contains("OnExternalScopeChanged", code, StringComparison.Ordinal);
        Assert.Contains("_cloud.UploadStateChanged +=", code, StringComparison.Ordinal);
        Assert.Contains("_cloud.UploadStateChanged -=", code, StringComparison.Ordinal);
        Assert.Contains("OnRetryNoteRead", notesList, StringComparison.Ordinal);
        Assert.Contains("OnRetryNoteUpload", notesList, StringComparison.Ordinal);
        Assert.Contains("OnCancelNoteUpload", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding ReadErrorText}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding UploadRetryVisibility}", notesList, StringComparison.Ordinal);
        Assert.Contains("{Binding UploadCancelVisibility}", notesList, StringComparison.Ordinal);
        Assert.Contains(
            "NoteRecordingMetrics.CountRecordings(_current.Materials)",
            code,
            StringComparison.Ordinal);
        Assert.DoesNotContain("WebView", code, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static NativeNoteListPresentation Build(
        LocalNoteSummary note,
        LocalNoteCloudBinding? binding,
        NoteProcessingStatusDto? status = null,
        NativeNoteStatusLoadState statusLoadState = NativeNoteStatusLoadState.NotRequested,
        string? statusError = null,
        bool isAuthenticated = true,
        bool isRecording = false,
        TimeSpan recordingElapsed = default,
        bool isUploadActive = false)
        => NativeNoteListPresentation.Build(
            note,
            binding,
            status,
            statusLoadState,
            statusError,
            isAuthenticated,
            isRecording,
            recordingElapsed,
            isUploadActive: isUploadActive);

    private static LocalNoteSummary Summary(
        Guid? currentVersionId = null,
        int recordingCount = 0,
        long? recordingDurationMilliseconds = null,
        bool serverSource = false,
        Guid? sourceNoteId = null,
        Guid? sourceVersionId = null)
        => new(
            NoteId,
            "测试笔记",
            "预览",
            CreatedAt,
            UpdatedAt,
            0,
            recordingCount,
            currentVersionId ?? VersionId,
            recordingDurationMilliseconds,
            serverSource,
            sourceNoteId,
            sourceVersionId);

    private static LocalNoteCloudBinding Binding(
        string phase,
        bool hasConflict = false,
        Guid? lastVersionId = null)
        => new()
        {
            NoteId = NoteId,
            ServerUrl = "https://pim.example.test",
            AccountId = AccountId,
            BaseVersionId = null,
            CurrentVersionId = lastVersionId ?? VersionId,
            LastVersionId = lastVersionId ?? VersionId,
            Phase = phase,
            HasConflict = hasConflict,
            UpdatedAt = UpdatedAt,
        };

    private static NoteProcessingStatusDto Status(
        Guid? noteId = null,
        Guid? versionId = null,
        NoteProcessingChainState asrState = NoteProcessingChainState.Succeeded,
        NoteProcessingChainState derivedState = NoteProcessingChainState.Succeeded,
        NoteProcessingState state = NoteProcessingState.Completed)
        => new()
        {
            ProcessingId = Guid.NewGuid().ToString("D"),
            NoteId = (noteId ?? NoteId).ToString("D"),
            VersionId = (versionId ?? VersionId).ToString("D"),
            State = state,
            AutoProcessingEnabled = true,
            AutoStarted = true,
            ManualStartAvailable = false,
            Scope = "FullVersion",
            IncrementalScopeSupported = false,
            Asr = Chain(NoteProcessingTaskKind.Asr, asrState),
            Derived = Chain(NoteProcessingTaskKind.Derived, derivedState),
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
            TaskCreated = state != NoteProcessingChainState.NotApplicable,
            TotalItems = state == NoteProcessingChainState.NotApplicable ? 0 : 1,
            CompletedItems = state == NoteProcessingChainState.Succeeded ? 1 : 0,
            FailedItems = 0,
            HasResult = state == NoteProcessingChainState.Succeeded,
            Items = [],
            Errors = [],
            Phase = null,
            Revision = null,
            TaskId = null,
            WaitingReason = null,
        };

    private static LocalNoteMaterial Material(
        LocalNoteMaterialKind kind,
        long? durationMilliseconds,
        Guid? recordingId = null,
        int? segment = null,
        int? chunk = null,
        long? samples = null)
        => new()
        {
            MaterialId = Guid.NewGuid(),
            Kind = kind,
            DisplayName = kind + ".wav",
            ContentSha256 = new string('a', 64),
            RelativePath = "materials/" + Guid.NewGuid().ToString("N") + ".wav",
            MediaType = "audio/wav",
            Length = 1,
            AddedAt = CreatedAt,
            DurationMilliseconds = durationMilliseconds,
            RecordingId = recordingId,
            RecordingSegment = segment,
            RecordingChunkIndex = chunk,
            RecordingSamples = samples,
        };

    private static byte[] CreateSyntheticWave(int sampleCount)
    {
        const int sampleRate = 16_000;
        const short channels = 1;
        const short bits = 16;
        var dataLength = sampleCount * channels * bits / 8;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataLength);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * bits / 8);
        writer.Write((short)(channels * bits / 8));
        writer.Write(bits);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataLength);
        for (var index = 0; index < sampleCount; index++)
        {
            writer.Write((short)(Math.Sin(index * 2 * Math.PI * 440 / sampleRate) * 8_000));
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static string ReadRepoFile(params string[] parts)
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var candidate = Path.Combine(new[] { current }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = Directory.GetParent(current)?.FullName;
        }

        throw new FileNotFoundException($"Could not find repository file {Path.Combine(parts)}.");
    }
}
