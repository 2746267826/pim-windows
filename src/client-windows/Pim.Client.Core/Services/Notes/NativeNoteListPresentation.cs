using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services.Notes;

public enum NativeNoteStatusLoadState
{
    NotRequested,
    Loading,
    Succeeded,
    Failed,
}

public enum NativeNoteAttentionLevel
{
    Normal,
    Activity,
    Warning,
    Error,
}

public sealed record NativeNoteListStateView(
    string Text,
    bool Show,
    bool ShowRetry)
{
    public static NativeNoteListStateView Build(
        bool busy,
        bool hasLoaded,
        int noteCount,
        string? query,
        string? readError,
        IReadOnlyList<LocalNoteReadFailure>? unreadableNotes,
        int statusFailureCount)
    {
        if (busy)
        {
            var text = !string.IsNullOrWhiteSpace(query)
                ? "正在搜索本机笔记…"
                : noteCount == 0
                    ? "正在读取本机笔记…"
                    : "正在刷新本机笔记…";
            return new NativeNoteListStateView(text, Show: true, ShowRetry: false);
        }

        if (!string.IsNullOrWhiteSpace(readError))
        {
            return new NativeNoteListStateView(readError, Show: true, ShowRetry: true);
        }

        var unreadable = unreadableNotes ?? [];
        if (unreadable.Count > 0)
        {
            return new NativeNoteListStateView(
                $"{unreadable.Count} 篇本机笔记读取失败；已跳过坏文件但保留可见提示，可重试。",
                Show: true,
                ShowRetry: true);
        }

        if (statusFailureCount > 0)
        {
            return new NativeNoteListStateView(
                statusFailureCount == 1
                    ? "1 篇笔记的云端状态未读取；本机列表仍可离线使用。"
                    : $"{statusFailureCount} 篇笔记的云端状态未读取；本机列表仍可离线使用。",
                Show: true,
                ShowRetry: true);
        }

        if (hasLoaded && noteCount == 0)
        {
            return new NativeNoteListStateView(
                string.IsNullOrWhiteSpace(query)
                    ? "还没有笔记。"
                    : "没有匹配的笔记。",
                Show: true,
                ShowRetry: false);
        }

        if (!hasLoaded)
        {
            return new NativeNoteListStateView("尚未读取本机笔记。", Show: true, ShowRetry: true);
        }

        return new NativeNoteListStateView(string.Empty, Show: false, ShowRetry: false);
    }
}

/// <summary>Computes recording totals without treating a partial duration as complete.</summary>
public static class NoteRecordingMetrics
{
    // Server-restored recording chunks carry samples but no duration. The
    // server contract and the material validator both use 16 kHz PCM.
    private const int ServerPcmSampleRate = 16_000;

    public static int CountRecordings(IReadOnlyList<LocalNoteMaterial> materials)
    {
        ArgumentNullException.ThrowIfNull(materials);
        return GroupRecordings(materials).Count;
    }

    public static long? GetTotalDurationMilliseconds(IReadOnlyList<LocalNoteMaterial> materials)
    {
        var groups = GroupRecordings(materials);
        if (groups.Count == 0)
        {
            return null;
        }

        long total = 0;
        foreach (var group in groups)
        {
            var segmentChunks = group.Value
                .Where(material => material.Kind == LocalNoteMaterialKind.RecordingSegment)
                .ToArray();
            var recordingHeads = group.Value
                .Where(IsDataBearingRecordingHead)
                .ToArray();
            var chunks = (segmentChunks.Length > 0
                    ? recordingHeads.Concat(segmentChunks)
                    : group.Value.Where(material =>
                        material.Kind == LocalNoteMaterialKind.Recording))
                .GroupBy(material => (
                    Segment: material.RecordingSegment ?? 1,
                    Chunk: material.RecordingChunkIndex ?? 1))
                .Select(chunk => chunk.First())
                .ToArray();

            if (chunks.Length == 0)
            {
                return null;
            }

            if (chunks.All(material => material.RecordingSamples is { } samples && samples >= 0))
            {
                var samples = chunks.Sum(material => material.RecordingSamples!.Value);
                total = checked(total + (long)Math.Round(
                    samples * 1000d / ServerPcmSampleRate,
                    MidpointRounding.AwayFromZero));
                continue;
            }

            if (chunks.Any(material => ResolveDurationMilliseconds(material) is null))
            {
                return null;
            }

            total = checked(total + chunks.Sum(material => ResolveDurationMilliseconds(material)!.Value));
        }

        return total;
    }

    private static bool IsDataBearingRecordingHead(LocalNoteMaterial material)
        => material.Kind == LocalNoteMaterialKind.Recording
            && (material.DurationMilliseconds is not null
                || material.RecordingSamples is not null
                || material.RecordingSegment is not null
                || material.RecordingChunkIndex is not null);

    private static long? ResolveDurationMilliseconds(LocalNoteMaterial material)
    {
        if (material.DurationMilliseconds is { } duration)
        {
            return duration >= 0 ? duration : null;
        }

        if (material.RecordingSamples is not { } samples || samples < 0)
        {
            return null;
        }

        return (long)Math.Round(
            samples * 1000d / ServerPcmSampleRate,
            MidpointRounding.AwayFromZero);
    }

    private static IReadOnlyDictionary<Guid, IReadOnlyList<LocalNoteMaterial>> GroupRecordings(
        IReadOnlyList<LocalNoteMaterial> materials)
    {
        ArgumentNullException.ThrowIfNull(materials);
        return materials
            .Where(material => material.Kind is LocalNoteMaterialKind.Recording or LocalNoteMaterialKind.RecordingSegment)
            .GroupBy(material => material.RecordingId ?? material.MaterialId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<LocalNoteMaterial>)group.ToArray());
    }

}

/// <summary>
/// Captures the exact local note version, server target and account used for one
/// list status read. A late response cannot repaint another note, source or account.
/// </summary>
public sealed record NativeNoteListStatusRequest(
    long ListGeneration,
    Guid LocalNoteId,
    Guid LocalVersionId,
    NoteProcessingStatusTarget Target,
    CloudNoteAccountScope Account,
    long AccountGeneration)
{
    public bool IsCurrent(
        long listGeneration,
        Guid localNoteId,
        Guid localVersionId,
        NoteProcessingStatusTarget? target,
        CloudNoteAccountScope? account,
        long accountGeneration,
        bool isClosed)
        => !isClosed
           && ListGeneration == listGeneration
           && LocalNoteId == localNoteId
           && LocalVersionId == localVersionId
           && Equals(Target, target)
           && Account == account
           && AccountGeneration == accountGeneration;
}

/// <summary>User-facing projection for one row in the native note list.</summary>
public sealed record NativeNoteListPresentation(
    string Title,
    string CreatedText,
    string UpdatedText,
    string RecordingText,
    string SyncStatusText,
    string StatusSummaryText,
    NativeNoteAttentionLevel StatusSummaryAttention,
    string UploadStatusText,
    string AsrStatusText,
    string DerivedStatusText,
    NativeNoteAttentionLevel Attention,
    NoteProcessingStatusTarget? ProcessingTarget,
    bool CanRetryUpload,
    Guid? RetryUploadVersionId,
    bool CanCancelUpload,
    string UploadErrorText,
    bool IsReadFailure,
    string ReadErrorText)
{
    public static NativeNoteListPresentation Build(
        LocalNoteSummary note,
        LocalNoteCloudBinding? binding,
        NoteProcessingStatusDto? processingStatus,
        NativeNoteStatusLoadState statusLoadState,
        string? statusError,
        bool isAuthenticated,
        bool isRecording = false,
        TimeSpan recordingElapsed = default,
        bool bindingDataAvailable = true,
        bool isUploadActive = false,
        bool isRecordingPaused = false)
    {
        ArgumentNullException.ThrowIfNull(note);
        var readError = NoteProcessingStatusView.SanitizeUserVisibleText(note.ReadError);
        if (!string.IsNullOrWhiteSpace(readError))
        {
            return new NativeNoteListPresentation(
                note.Title,
                $"创建 {FormatTimestamp(note.CreatedAt)}",
                FormatUpdatedText(note.UpdatedAt),
                "读取失败",
                "本机笔记读取失败，可重试。",
                "读取失败",
                NativeNoteAttentionLevel.Error,
                "上传：不可用",
                "转写：不可用",
                "整理：不可用",
                NativeNoteAttentionLevel.Error,
                null,
                CanRetryUpload: false,
                RetryUploadVersionId: null,
                CanCancelUpload: false,
                UploadErrorText: string.Empty,
                IsReadFailure: true,
                ReadErrorText: $"本机读取失败：{readError}");
        }

        var target = ResolveTarget(note, binding, isAuthenticated, bindingDataAvailable);
        var statusMatchesTarget = IsMatchingStatus(target, processingStatus);
        var hasStatus = statusLoadState == NativeNoteStatusLoadState.Succeeded && statusMatchesTarget;
        var uploadText = BuildUploadText(
            note,
            binding,
            isAuthenticated,
            bindingDataAvailable,
            isUploadActive);
        var (asrText, derivedText) = BuildProcessingTexts(
            note,
            binding,
            processingStatus,
            statusLoadState,
            statusMatchesTarget,
            hasStatus,
            target,
            isAuthenticated,
            bindingDataAvailable,
            isUploadActive);
        var (syncText, attention) = BuildSyncText(
            note,
            binding,
            processingStatus,
            statusLoadState,
            statusMatchesTarget,
            hasStatus,
            target,
            statusError,
            isAuthenticated,
            isRecording,
            bindingDataAvailable,
            isUploadActive);
        var (statusSummaryText, statusSummaryAttention) = BuildStatusSummary(
            note,
            binding,
            processingStatus,
            statusLoadState,
            statusMatchesTarget,
            hasStatus,
            target,
            isAuthenticated,
            isRecording,
            bindingDataAvailable,
            statusError,
            isUploadActive);
        if (isRecording && isRecordingPaused)
        {
            statusSummaryText = "录音已暂停";
        }
        var canRetryUpload = isAuthenticated
            && !isUploadActive
            && binding is not null
            && (string.Equals(binding.Phase, "Failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(binding.Phase, "Cancelled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(binding.Phase, "PausedForExit", StringComparison.OrdinalIgnoreCase)
                || string.Equals(binding.Phase, "Uploading", StringComparison.OrdinalIgnoreCase)
                    && !binding.IsAutomatic
                || binding.Phase is "AuthenticationRequired" or "PermissionRequired" or "QuotaExceeded"
                    or "ChecksumFailed" or "ValidationFailed");
        Guid? retryUploadVersionId = canRetryUpload ? binding!.LastVersionId : null;
        var canCancelUpload = isUploadActive;
        var uploadError = DescribeUploadError(binding, isUploadActive);

        return new NativeNoteListPresentation(
            note.Title,
            $"创建 {FormatTimestamp(note.CreatedAt)}",
            FormatUpdatedText(note.UpdatedAt),
            BuildRecordingText(note, isRecording, recordingElapsed, isRecordingPaused),
            syncText,
            statusSummaryText,
            statusSummaryAttention,
            $"上传：{uploadText}",
            $"转写：{asrText}",
            $"整理：{derivedText}",
            attention,
            target,
            canRetryUpload,
            retryUploadVersionId,
            canCancelUpload,
            uploadError,
            IsReadFailure: false,
            ReadErrorText: string.Empty);
    }

    public static string FormatDuration(long milliseconds)
    {
        var duration = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Minutes:00}:{duration.Seconds:00}";
    }

    private static NoteProcessingStatusTarget? ResolveTarget(
        LocalNoteSummary note,
        LocalNoteCloudBinding? binding,
        bool isAuthenticated,
        bool bindingDataAvailable)
    {
        if (!isAuthenticated)
        {
            return null;
        }

        if (note.IsServerSource)
        {
            return note.ServerSourceNoteId is { } sourceNoteId
                   && note.ServerSourceVersionId is { } sourceVersionId
                   && sourceNoteId != Guid.Empty
                   && sourceVersionId != Guid.Empty
                ? new NoteProcessingStatusTarget(
                    sourceNoteId,
                    sourceVersionId,
                    IsServerSource: true)
                : null;
        }

        if (!bindingDataAvailable
            || binding is null
            || binding.LastVersionId != note.CurrentVersionId
            || binding.HasConflict
            || !string.Equals(binding.Phase, "Uploaded", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return NoteProcessingStatusTarget.ForUploadedVersion(
            note.NoteId,
            note.NoteId,
            binding.LastVersionId);
    }

    private static string BuildUploadText(
        LocalNoteSummary note,
        LocalNoteCloudBinding? binding,
        bool isAuthenticated,
        bool bindingDataAvailable,
        bool isUploadActive)
    {
        if (isUploadActive)
        {
            return "上传中";
        }
        if (!isAuthenticated)
        {
            return "未登录";
        }
        if (note.IsServerSource)
        {
            return "服务器来源";
        }
        if (!bindingDataAvailable)
        {
            return "同步状态未知";
        }
        if (binding is null)
        {
            return "未上传";
        }
        var status = DescribeUploadRecordStatus(binding, isUploadActive: false);
        return status == "已上传" && binding.LastVersionId != note.CurrentVersionId
            ? "有未上传修改"
            : status;
    }

    public static string DescribeUploadRecordStatus(LocalNoteCloudBinding binding, bool isUploadActive)
    {
        if (isUploadActive)
        {
            return "上传中";
        }
        if (binding.HasConflict
            || string.Equals(binding.Phase, "Conflict", StringComparison.OrdinalIgnoreCase))
        {
            return "版本冲突";
        }
        if (string.Equals(binding.Phase, "Failed", StringComparison.OrdinalIgnoreCase))
        {
            return "上传失败";
        }
        if (binding.Phase == "Queued") return "等待后台上传";
        if (binding.Phase == "WaitingForNetwork") return "等待网络";
        if (binding.Phase == "RetryScheduled") return "等待自动重试";
        if (binding.Phase == "RateLimited") return "服务器限流，稍后继续";
        if (binding.Phase == "AuthenticationRequired") return "需要重新登录";
        if (binding.Phase == "PermissionRequired") return "缺少上传权限";
        if (binding.Phase == "QuotaExceeded") return "服务器容量或账号限额不足";
        if (binding.Phase is "ChecksumFailed" or "ValidationFailed") return "本机材料校验失败";
        if (string.Equals(binding.Phase, "Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            return "已取消";
        }
        if (string.Equals(binding.Phase, "PausedForExit", StringComparison.OrdinalIgnoreCase))
        {
            return "退出时已暂停";
        }
        if (string.Equals(binding.Phase, "Uploading", StringComparison.OrdinalIgnoreCase))
        {
            return "上次上传中断";
        }
        if (string.Equals(binding.Phase, "Uploaded", StringComparison.OrdinalIgnoreCase))
        {
            return "已上传";
        }

        return "上传状态未知";
    }

    private static (string Asr, string Derived) BuildProcessingTexts(
        LocalNoteSummary note,
        LocalNoteCloudBinding? binding,
        NoteProcessingStatusDto? status,
        NativeNoteStatusLoadState statusLoadState,
        bool statusMatchesTarget,
        bool hasStatus,
        NoteProcessingStatusTarget? target,
        bool isAuthenticated,
        bool bindingDataAvailable,
        bool isUploadActive)
    {
        if (isUploadActive)
        {
            return ("待上传完成", "待上传完成");
        }

        if (!isAuthenticated)
        {
            return ("登录后读取", "登录后读取");
        }

        if (!note.IsServerSource)
        {
            if (!bindingDataAvailable)
            {
                return ("同步状态未知", "同步状态未知");
            }
            if (binding is null)
            {
                return note.RecordingCount == 0
                    ? ("无录音", "待上传")
                    : ("待上传", "待上传");
            }
            if (binding.HasConflict
                || string.Equals(binding.Phase, "Conflict", StringComparison.OrdinalIgnoreCase))
            {
                return ("待核对版本", "待核对版本");
            }
            if (binding is { IsAutomatic: true, AutomaticRetryCount: >= 9 }
                && binding.UploadFailureKind is "TemporaryNetwork" or "RateLimited"
                && string.Equals(binding.Phase, "Failed", StringComparison.OrdinalIgnoreCase))
            {
                return ("自动上传已暂停", "自动上传已暂停");
            }
            if (string.Equals(binding.Phase, "Failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(binding.Phase, "Cancelled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(binding.Phase, "PausedForExit", StringComparison.OrdinalIgnoreCase))
            {
                return ("上传未完成", "上传未完成");
            }
            if (string.Equals(binding.Phase, "Uploading", StringComparison.OrdinalIgnoreCase))
            {
                return binding.IsAutomatic
                    ? ("录音自动上传进行中", "录音自动上传进行中")
                    : ("上次上传中断", "上次上传中断");
            }
            if (binding.Phase is "Queued" or "WaitingForNetwork" or "RetryScheduled"
                or "RateLimited" or "AuthenticationRequired")
            {
                return ("录音自动上传排队中", "录音自动上传排队中");
            }
            if (binding.Phase is "PermissionRequired" or "QuotaExceeded"
                or "ChecksumFailed" or "ValidationFailed")
            {
                return ("上传需要处理", "上传需要处理");
            }
            if (binding.LastVersionId != note.CurrentVersionId)
            {
                return ("待上传当前版本", "待上传当前版本");
            }
        }

        if (target is null)
        {
            return ("状态未读取", "状态未读取");
        }

        return statusLoadState switch
        {
            NativeNoteStatusLoadState.Loading => ("读取中", "读取中"),
            NativeNoteStatusLoadState.Failed => ("状态未读取", "状态未读取"),
            NativeNoteStatusLoadState.Succeeded when !statusMatchesTarget => ("状态未读取", "状态未读取"),
            NativeNoteStatusLoadState.Succeeded when hasStatus && status is not null => (
                ChainLabel(status.Asr, note.RecordingCount),
                NoteProcessingStatusView.ChainStateLabel(status.Derived.State)),
            _ => ("待读取", "待读取"),
        };
    }

    private static (string Text, NativeNoteAttentionLevel Attention) BuildSyncText(
        LocalNoteSummary note,
        LocalNoteCloudBinding? binding,
        NoteProcessingStatusDto? status,
        NativeNoteStatusLoadState statusLoadState,
        bool statusMatchesTarget,
        bool hasStatus,
        NoteProcessingStatusTarget? target,
        string? statusError,
        bool isAuthenticated,
        bool isRecording,
        bool bindingDataAvailable,
        bool isUploadActive)
    {
        if (isUploadActive)
        {
            return ("正在上传当前固定版本…", NativeNoteAttentionLevel.Activity);
        }

        if (target is not null
            && (statusLoadState == NativeNoteStatusLoadState.Failed
                || !string.IsNullOrWhiteSpace(statusError)))
        {
            var reason = NoteProcessingStatusView.SanitizeUserVisibleText(statusError);
            return (
                string.IsNullOrWhiteSpace(reason)
                    ? "云端状态未读取，可重试。"
                    : $"云端状态未读取：{reason}",
                NativeNoteAttentionLevel.Error);
        }

        if (!note.IsServerSource && !bindingDataAvailable)
        {
            return ("本机同步绑定读取失败，可重试。", NativeNoteAttentionLevel.Error);
        }

        if (!note.IsServerSource
            && binding is not null
            && (binding.HasConflict
                || string.Equals(binding.Phase, "Conflict", StringComparison.OrdinalIgnoreCase)))
        {
            return ("同步异常：服务器固定版本存在冲突。", NativeNoteAttentionLevel.Error);
        }

        if (!note.IsServerSource
            && binding is not null
            && string.Equals(binding.Phase, "Uploaded", StringComparison.OrdinalIgnoreCase)
            && binding.LastVersionId != note.CurrentVersionId)
        {
            return ("本机有未上传修改。", NativeNoteAttentionLevel.Warning);
        }

        if (hasStatus && status is not null)
        {
            var unresolved = UnresolvedChainText(status);
            if (!string.IsNullOrWhiteSpace(unresolved))
            {
                return ($"处理未解决：{unresolved}。", NativeNoteAttentionLevel.Error);
            }
        }

        if (isRecording)
        {
            return ("录音中 · 停止后保存为固定版本。", NativeNoteAttentionLevel.Activity);
        }

        if (statusLoadState == NativeNoteStatusLoadState.Loading && target is not null)
        {
            return ("正在读取云端状态…", NativeNoteAttentionLevel.Activity);
        }

        if (!note.IsServerSource
            && binding is { IsAutomatic: true, AutomaticRetryCount: >= 9 }
            && binding.UploadFailureKind is "TemporaryNetwork" or "RateLimited"
            && string.Equals(binding.Phase, "Failed", StringComparison.OrdinalIgnoreCase))
        {
            return ("网络或服务连续失败九次；自动上传已暂停，本机原件已保留，可在本篇重试上传。",
                NativeNoteAttentionLevel.Error);
        }

        if (!note.IsServerSource
            && binding is not null
            && (string.Equals(binding.Phase, "Failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(binding.Phase, "Cancelled", StringComparison.OrdinalIgnoreCase)))
        {
            return ("上次上传未完成，可在本篇重试。", NativeNoteAttentionLevel.Error);
        }

        if (!note.IsServerSource && binding is not null)
        {
            if (binding.Phase is "Queued" or "RetryScheduled")
            {
                return ("录音已封口，正在后台排队上传。", NativeNoteAttentionLevel.Activity);
            }
            if (binding.Phase == "WaitingForNetwork")
            {
                return ("等待网络恢复，录音会自动继续上传。", NativeNoteAttentionLevel.Warning);
            }
            if (binding.Phase == "RateLimited")
            {
                return ("服务器要求稍后重试，录音会自动继续上传。", NativeNoteAttentionLevel.Warning);
            }
            if (binding.Phase == "AuthenticationRequired")
            {
                return ("请重新登录，自动上传任务会继续保留。", NativeNoteAttentionLevel.Warning);
            }
            if (binding.Phase is "PermissionRequired" or "QuotaExceeded"
                or "ChecksumFailed" or "ValidationFailed")
            {
                return ("自动上传未完成；本机原件已保留。", NativeNoteAttentionLevel.Error);
            }
        }

        if (!note.IsServerSource
            && binding is not null
            && string.Equals(binding.Phase, "Uploading", StringComparison.OrdinalIgnoreCase))
        {
            return ("上次上传中断，可在本篇重试。", NativeNoteAttentionLevel.Warning);
        }

        if (hasStatus && status is not null)
        {
            if (status.Asr.State == NoteProcessingChainState.Running
                || status.Derived.State == NoteProcessingChainState.Running)
            {
                return ("云端正在处理。", NativeNoteAttentionLevel.Activity);
            }
            if (status.Asr.State == NoteProcessingChainState.Queued
                || status.Derived.State == NoteProcessingChainState.Queued)
            {
                return ("云端任务排队中。", NativeNoteAttentionLevel.Activity);
            }
            if (status.Asr.State == NoteProcessingChainState.PendingStart
                || status.Derived.State == NoteProcessingChainState.PendingStart)
            {
                return ("云端任务待发起。", NativeNoteAttentionLevel.Activity);
            }
            if (status.Asr.State == NoteProcessingChainState.WaitingForMaterial)
            {
                return ("云端等待材料。", NativeNoteAttentionLevel.Activity);
            }
            if (status.Derived.State == NoteProcessingChainState.WaitingForAsr)
            {
                return ("云端等待转写。", NativeNoteAttentionLevel.Activity);
            }
            if (status.State == NoteProcessingState.Completed)
            {
                return ("云端处理已完成，未发现异常。", NativeNoteAttentionLevel.Normal);
            }
        }

        if (!isAuthenticated)
        {
            return ("未登录云端 · 本机可离线使用。", NativeNoteAttentionLevel.Normal);
        }
        if (note.IsServerSource)
        {
            return ("服务器来源 · 本机只读。", NativeNoteAttentionLevel.Normal);
        }
        if (!bindingDataAvailable)
        {
            return ("同步状态未知。", NativeNoteAttentionLevel.Warning);
        }
        if (binding is null)
        {
            return ("仅本机 · 尚未上传。", NativeNoteAttentionLevel.Normal);
        }
        if (string.Equals(binding.Phase, "Uploaded", StringComparison.OrdinalIgnoreCase)
            && binding.LastVersionId == note.CurrentVersionId
            && target is not null
            && statusLoadState == NativeNoteStatusLoadState.NotRequested)
        {
            return ("云端状态待读取。", NativeNoteAttentionLevel.Normal);
        }
        if (binding is not null
            && !string.Equals(binding.Phase, "Uploaded", StringComparison.OrdinalIgnoreCase))
        {
            return ("上传状态未知，暂不读取处理状态。", NativeNoteAttentionLevel.Warning);
        }

        return ("云端状态待读取。", NativeNoteAttentionLevel.Normal);
    }

    private static string UnresolvedChainText(NoteProcessingStatusDto status)
    {
        var unresolved = new List<string>();
        AddUnresolved(unresolved, "转写", status.Asr.State);
        AddUnresolved(unresolved, "整理", status.Derived.State);
        return string.Join("；", unresolved);
    }

    private static void AddUnresolved(
        List<string> unresolved,
        string task,
        NoteProcessingChainState state)
    {
        if (state == NoteProcessingChainState.NeedsAttention)
        {
            unresolved.Add($"{task}需核对");
        }
        else if (state == NoteProcessingChainState.Stopped)
        {
            unresolved.Add($"{task}已停止");
        }
    }

    private static string ChainLabel(NoteProcessingChainDto chain, int recordingCount)
        => chain.State == NoteProcessingChainState.NotApplicable && recordingCount == 0
            ? "无录音"
            : NoteProcessingStatusView.ChainStateLabel(chain.State);

    private static bool IsMatchingStatus(
        NoteProcessingStatusTarget? target,
        NoteProcessingStatusDto? status)
        => target is not null
           && status is not null
           && Guid.TryParse(status.NoteId, out var noteId)
           && Guid.TryParse(status.VersionId, out var versionId)
           && noteId == target.NoteId
           && versionId == target.VersionId;

    private static string BuildRecordingText(
        LocalNoteSummary note,
        bool isRecording,
        TimeSpan recordingElapsed,
        bool isPaused)
    {
        if (note.RecordingCount == 0 && !isRecording)
        {
            return "无录音";
        }

        var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, (long)recordingElapsed.TotalMilliseconds));
        var activity = isPaused ? "录音已暂停" : "录音中";
        var baseDuration = note.RecordingCount == 0
            ? (long?)0
            : note.RecordingDurationMilliseconds;
        if (baseDuration is not { } known)
        {
            return isRecording
                ? $"录音时长未知 · {activity} {FormatDuration((long)elapsed.TotalMilliseconds)}"
                : "录音时长未知";
        }

        var total = known;
        if (isRecording)
        {
            total = checked(total + (long)elapsed.TotalMilliseconds);
        }

        var countText = note.RecordingCount > 0 ? $" · {note.RecordingCount} 条录音" : string.Empty;
        return isRecording
            ? $"累计录音 {FormatDuration(total)} · {activity} {FormatDuration((long)elapsed.TotalMilliseconds)}{countText}"
            : $"累计录音 {FormatDuration(total)}{countText}";
    }

    private static (string Text, NativeNoteAttentionLevel Attention) BuildStatusSummary(
        LocalNoteSummary note,
        LocalNoteCloudBinding? binding,
        NoteProcessingStatusDto? status,
        NativeNoteStatusLoadState statusLoadState,
        bool statusMatchesTarget,
        bool hasStatus,
        NoteProcessingStatusTarget? target,
        bool isAuthenticated,
        bool isRecording,
        bool bindingDataAvailable,
        string? statusError,
        bool isUploadActive)
    {
        if (isRecording)
        {
            return ("正在录音", NativeNoteAttentionLevel.Activity);
        }

        if (isUploadActive)
        {
            return ("上传中", NativeNoteAttentionLevel.Activity);
        }

        if (target is not null
            && (statusLoadState == NativeNoteStatusLoadState.Failed
                || !string.IsNullOrWhiteSpace(statusError)))
        {
            return ("状态读取失败", NativeNoteAttentionLevel.Error);
        }

        if (!note.IsServerSource && !bindingDataAvailable)
        {
            return ("同步状态未知", NativeNoteAttentionLevel.Error);
        }

        if (!note.IsServerSource
            && binding is not null
            && (binding.HasConflict
                || string.Equals(binding.Phase, "Conflict", StringComparison.OrdinalIgnoreCase)))
        {
            return ("版本冲突", NativeNoteAttentionLevel.Error);
        }

        if (!note.IsServerSource && binding is not null)
        {
            if (binding.Phase is "Queued" or "RetryScheduled")
            {
                return ("自动上传排队中", NativeNoteAttentionLevel.Activity);
            }
            if (binding.Phase == "WaitingForNetwork")
            {
                return ("等待网络恢复", NativeNoteAttentionLevel.Warning);
            }
            if (binding.Phase == "RateLimited")
            {
                return ("服务器限流，等待重试", NativeNoteAttentionLevel.Warning);
            }
            if (binding.Phase == "AuthenticationRequired")
            {
                return ("需要重新登录", NativeNoteAttentionLevel.Warning);
            }
            if (binding.Phase is "PermissionRequired" or "QuotaExceeded"
                or "ChecksumFailed" or "ValidationFailed")
            {
                return ("自动上传需要处理", NativeNoteAttentionLevel.Error);
            }
        }

        if (hasStatus && status is not null)
        {
            if (IsUnresolved(status.Asr.State) || IsUnresolved(status.Derived.State))
            {
                return ("处理需核对", NativeNoteAttentionLevel.Error);
            }
            if (status.Asr.State == NoteProcessingChainState.Running)
            {
                return ("正在转写", NativeNoteAttentionLevel.Activity);
            }
            if (status.Derived.State == NoteProcessingChainState.Running)
            {
                return ("正在整理", NativeNoteAttentionLevel.Activity);
            }
            if (status.Asr.State is NoteProcessingChainState.Queued
                or NoteProcessingChainState.PendingStart
                or NoteProcessingChainState.WaitingForMaterial)
            {
                return ("转写排队中", NativeNoteAttentionLevel.Activity);
            }
            if (status.Derived.State is NoteProcessingChainState.Queued
                or NoteProcessingChainState.PendingStart
                or NoteProcessingChainState.WaitingForAsr)
            {
                return ("整理排队中", NativeNoteAttentionLevel.Activity);
            }
            if (status.State == NoteProcessingState.Completed)
            {
                if (status.Derived.State == NoteProcessingChainState.Succeeded)
                {
                    return ("已整理", NativeNoteAttentionLevel.Normal);
                }
                if (status.Asr.State == NoteProcessingChainState.Succeeded)
                {
                    return ("转写完成", NativeNoteAttentionLevel.Normal);
                }

                return ("处理完成", NativeNoteAttentionLevel.Normal);
            }
        }

        if (!note.IsServerSource
            && binding is not null
            && (string.Equals(binding.Phase, "Failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(binding.Phase, "Cancelled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(binding.Phase, "PausedForExit", StringComparison.OrdinalIgnoreCase)))
        {
            return (
                binding.Phase switch
                {
                    "Cancelled" => "上传已取消",
                    "PausedForExit" => "退出时已暂停，可重试续传",
                    _ => "上传失败",
                },
                string.Equals(binding.Phase, "PausedForExit", StringComparison.OrdinalIgnoreCase)
                    ? NativeNoteAttentionLevel.Warning
                    : NativeNoteAttentionLevel.Error);
        }

        if (!note.IsServerSource
            && binding is not null
            && string.Equals(binding.Phase, "Uploading", StringComparison.OrdinalIgnoreCase))
        {
            return ("上次上传中断", NativeNoteAttentionLevel.Warning);
        }

        if (statusLoadState == NativeNoteStatusLoadState.Loading && target is not null)
        {
            return ("读取状态…", NativeNoteAttentionLevel.Activity);
        }

        if (!note.IsServerSource
            && binding is not null
            && binding.LastVersionId != note.CurrentVersionId)
        {
            return ("有未上传修改", NativeNoteAttentionLevel.Warning);
        }

        if (!isAuthenticated)
        {
            return ("仅本机", NativeNoteAttentionLevel.Normal);
        }

        if (!note.IsServerSource && binding is null)
        {
            return ("未上传", NativeNoteAttentionLevel.Normal);
        }

        if (note.IsServerSource)
        {
            return ("服务器来源", NativeNoteAttentionLevel.Normal);
        }

        if (statusLoadState == NativeNoteStatusLoadState.Succeeded && !statusMatchesTarget)
        {
            return ("状态未读取", NativeNoteAttentionLevel.Warning);
        }

        if (target is not null && statusLoadState == NativeNoteStatusLoadState.NotRequested)
        {
            return ("待读取状态", NativeNoteAttentionLevel.Normal);
        }

        return ("状态未知", NativeNoteAttentionLevel.Warning);
    }

    public static string DescribeUploadError(
        LocalNoteCloudBinding? binding,
        bool isUploadActive)
    {
        if (isUploadActive)
        {
            return "正在上传；可取消本次上传，已上传分片会保留供重试。";
        }

        if (binding is null)
        {
            return string.Empty;
        }

        if (binding is { IsAutomatic: true, AutomaticRetryCount: >= 9 }
            && binding.UploadFailureKind is "TemporaryNetwork" or "RateLimited"
            && string.Equals(binding.Phase, "Failed", StringComparison.OrdinalIgnoreCase))
        {
            return "网络或服务连续失败九次；自动上传已暂停，本机原件已保留，可在本篇重试上传。";
        }

        var text = binding.Phase switch
        {
            "Queued" => "录音已封口并排入自动上传队列。",
            "WaitingForNetwork" => "网络不可达；联网后会自动继续。",
            "RetryScheduled" => "网络请求未完成；已安排自动重试。",
            "RateLimited" => "服务器要求稍后重试；任务和本机原件均已保留。",
            "AuthenticationRequired" => "登录状态失效；重新登录后自动继续。",
            "PermissionRequired" => "当前账号没有上传权限；本机原件已保留。",
            "QuotaExceeded" => "服务器容量或账号限额不足；本机原件已保留。",
            "ChecksumFailed" => "材料摘要校验失败；本机原件已保留。",
            "ValidationFailed" => "材料未通过校验；本机原件已保留。",
            "Failed" => "上次上传失败，可重试。",
            "Cancelled" => "上次上传已取消，可重试。",
            "PausedForExit" => "退出时已暂停；重开会检查服务端已确认分片，也可在原篇重试续传。",
            "Uploading" => "上次上传在完成前中断，可重试续传。",
            _ => string.Empty,
        };
        return text;
    }

    public static string DescribeUploadDiagnostics(LocalNoteCloudBinding? binding)
    {
        if (binding is null)
        {
            return string.Empty;
        }

        List<string> details = [];
        var taskId = binding.UploadTaskId ?? binding.UploadAttemptId;
        if (taskId is { } taskIdentifier && taskIdentifier != Guid.Empty)
        {
            details.Add($"上传任务编号：{taskIdentifier:D}");
        }
        if (binding.UpdatedAt != default)
        {
            details.Add($"更新时间：{FormatTimestamp(binding.UpdatedAt)}");
        }
        if (!string.IsNullOrWhiteSpace(binding.UploadFailureKind))
        {
            details.Add($"错误类别：{binding.UploadFailureKind}");
        }
        if (binding.UploadFailureCode is { } code)
        {
            details.Add($"服务器错误码：{code}");
        }
        if (binding.AutomaticRetryCount > 0)
        {
            details.Add($"自动失败次数：{binding.AutomaticRetryCount}/9");
        }
        if (binding.UploadCorrelationId is { Length: > 0 } correlationId)
        {
            details.Add($"上传关联编号：{correlationId}");
        }

        return string.Join(" · ", details);
    }

    private static bool IsUnresolved(NoteProcessingChainState state)
        => state is NoteProcessingChainState.NeedsAttention
            or NoteProcessingChainState.Stopped;

    private static string FormatTimestamp(DateTimeOffset value)
        => value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private static string FormatUpdatedText(DateTimeOffset? updatedAt)
        => updatedAt is { } value
            ? $"最后编辑 {FormatTimestamp(value)}"
            : "编辑时间未知";
}
