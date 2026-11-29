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

/// <summary>Computes recording totals without treating a partial duration as complete.</summary>
public static class NoteRecordingMetrics
{
    // Server-restored recording chunks carry samples but no duration. The
    // server contract and the material validator both use 16 kHz PCM.
    private const int ServerPcmSampleRate = 16_000;

    public static int CountRecordings(IReadOnlyList<LocalNoteMaterial> materials)
        => GroupRecordings(materials).Count;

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
            var chunks = group.Value
                .Where(material => material.Kind == LocalNoteMaterialKind.RecordingSegment)
                .ToArray();
            if (chunks.Length == 0)
            {
                chunks = group.Value
                    .Where(material => material.Kind == LocalNoteMaterialKind.Recording)
                    .ToArray();
            }

            if (chunks.Length == 0
                || chunks.Any(material => ResolveDurationMilliseconds(material) is null))
            {
                return null;
            }

            total = checked(total + chunks.Sum(material => ResolveDurationMilliseconds(material)!.Value));
        }

        return total;
    }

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
    NoteProcessingStatusTarget? ProcessingTarget)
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
        bool bindingDataAvailable = true)
    {
        ArgumentNullException.ThrowIfNull(note);
        var target = ResolveTarget(note, binding, isAuthenticated, bindingDataAvailable);
        var statusMatchesTarget = IsMatchingStatus(target, processingStatus);
        var hasStatus = statusLoadState == NativeNoteStatusLoadState.Succeeded && statusMatchesTarget;
        var uploadText = BuildUploadText(
            note,
            binding,
            isAuthenticated,
            bindingDataAvailable);
        var (asrText, derivedText) = BuildProcessingTexts(
            note,
            binding,
            processingStatus,
            statusLoadState,
            statusMatchesTarget,
            hasStatus,
            target,
            isAuthenticated,
            bindingDataAvailable);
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
            bindingDataAvailable);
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
            statusError);

        return new NativeNoteListPresentation(
            note.Title,
            $"创建 {FormatTimestamp(note.CreatedAt)}",
            $"最后编辑 {FormatTimestamp(note.UpdatedAt)}",
            BuildRecordingText(note, isRecording, recordingElapsed),
            syncText,
            statusSummaryText,
            statusSummaryAttention,
            $"上传：{uploadText}",
            $"转写：{asrText}",
            $"整理：{derivedText}",
            attention,
            target);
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
        bool bindingDataAvailable)
    {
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
        if (binding.HasConflict
            || string.Equals(binding.Phase, "Conflict", StringComparison.OrdinalIgnoreCase))
        {
            return "版本冲突";
        }
        if (string.Equals(binding.Phase, "Uploading", StringComparison.OrdinalIgnoreCase))
        {
            return "上传中";
        }
        if (string.Equals(binding.Phase, "Uploaded", StringComparison.OrdinalIgnoreCase))
        {
            return binding.LastVersionId == note.CurrentVersionId
                ? "已上传"
                : "有未上传修改";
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
        bool bindingDataAvailable)
    {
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
            if (string.Equals(binding.Phase, "Uploading", StringComparison.OrdinalIgnoreCase))
            {
                return ("待上传完成", "待上传完成");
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
        bool bindingDataAvailable)
    {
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
            && binding is not null
            && string.Equals(binding.Phase, "Uploading", StringComparison.OrdinalIgnoreCase))
        {
            return ("正在同步固定版本…", NativeNoteAttentionLevel.Activity);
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
        TimeSpan recordingElapsed)
    {
        if (note.RecordingCount == 0 && !isRecording)
        {
            return "无录音";
        }

        var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, (long)recordingElapsed.TotalMilliseconds));
        var baseDuration = note.RecordingCount == 0
            ? (long?)0
            : note.RecordingDurationMilliseconds;
        if (baseDuration is not { } known)
        {
            return isRecording
                ? $"录音时长未知 · 录音中 {FormatDuration((long)elapsed.TotalMilliseconds)}"
                : "录音时长未知";
        }

        var total = known;
        if (isRecording)
        {
            total = checked(total + (long)elapsed.TotalMilliseconds);
        }

        var countText = note.RecordingCount > 0 ? $" · {note.RecordingCount} 段" : string.Empty;
        return isRecording
            ? $"累计录音 {FormatDuration(total)} · 录音中 {FormatDuration((long)elapsed.TotalMilliseconds)}{countText}"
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
        string? statusError)
    {
        if (isRecording)
        {
            return ("正在录音", NativeNoteAttentionLevel.Activity);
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
            && string.Equals(binding.Phase, "Uploading", StringComparison.OrdinalIgnoreCase))
        {
            return ("上传中", NativeNoteAttentionLevel.Activity);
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

    private static bool IsUnresolved(NoteProcessingChainState state)
        => state is NoteProcessingChainState.NeedsAttention
            or NoteProcessingChainState.Stopped;

    private static string FormatTimestamp(DateTimeOffset value)
        => value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}
