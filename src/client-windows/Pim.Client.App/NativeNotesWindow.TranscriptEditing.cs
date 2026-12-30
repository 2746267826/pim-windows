using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

public partial class NativeNotesWindow
{
    private static readonly JsonSerializerOptions TranscriptLocalStateJsonOptions =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly Dictionary<(Guid TaskId, int SegmentIndex), TranscriptSegmentLocalState>
        _transcriptSegmentLocalStates = [];
    private readonly HashSet<(Guid TaskId, int SegmentIndex)> _transcriptSegmentActionsInFlight = [];
    private readonly SemaphoreSlim _transcriptSegmentActionGate = new(1, 1);
    private readonly SemaphoreSlim _transcriptSegmentStateWriteGate = new(1, 1);

    private sealed class TranscriptSegmentLocalState
    {
        public TranscriptSegmentLocalState()
        {
        }

        public Guid NoteId { get; set; }
        public Guid VersionId { get; set; }
        public Guid TaskId { get; set; }
        public int SegmentIndex { get; set; }
        public string? ServerUrl { get; set; }
        public string? AccountId { get; set; }
        public string? DraftText { get; set; }
        public string? BaseTranscript { get; set; }
        public Dictionary<string, TranscriptSentenceDraftState> SentenceDrafts { get; set; } = [];
        public Guid? EditSessionId { get; set; }
        public Guid? BeginOperationId { get; set; }
        public Guid? PendingEndOperationId { get; set; }
        public Guid? PendingSaveOperationId { get; set; }
        public Guid? PendingSaveSessionId { get; set; }
        public string? PendingSaveText { get; set; }
        public bool SaveAccepted { get; set; }
        public Guid? PendingDispositionOperationId { get; set; }
        public bool PendingDispositionIsRestore { get; set; }
        public string? NoContentPreviousTranscript { get; set; }
        public Guid? PendingTranscriptResultOperationId { get; set; }
        public string? PendingTranscriptResultChoice { get; set; }
        public Guid? PendingHistoryOperationId { get; set; }
        public string? PendingHistoryRevision { get; set; }
        public bool PendingHistoryIsRedo { get; set; }
        public RetryNoteAsrRequest? PendingRetranscription { get; set; }
        public RetryNoteAsrRequest? PendingFailureRetry { get; set; }
        public int PendingFailureRetryAttemptCount { get; set; }
    }

    private sealed class TranscriptSentenceDraftState
    {
        public int Ordinal { get; set; }
        public string? BaseText { get; set; }
        public string? DraftText { get; set; }
        public Guid? PendingSaveOperationId { get; set; }
        public Guid? PendingSaveSessionId { get; set; }
        public string? PendingSaveText { get; set; }
    }

    private sealed record TranscriptRetranscriptionTargetChoice(
        string Label,
        string Route,
        string ExecutionMode,
        NoteAsrDestinationDto? Destination,
        string ConfigRevision,
        string ConsentVersion);

    private sealed record TranscriptMutationContext(
        AuthService Auth,
        CloudNoteAccountScope AccountScope,
        Guid AccountId,
        Guid LocalNoteId,
        Guid SourceVersionId,
        long Generation);

    private sealed class TranscriptEditorDialogState
    {
        public required Window Window { get; init; }
        public required TextBox Editor { get; init; }
        public Dictionary<string, TextBox> SentenceEditors { get; init; } = [];
        public required TextBlock Status { get; init; }
        public required Button SaveButton { get; init; }
        public required Button UndoButton { get; init; }
        public required Button RedoButton { get; init; }
        public required Button CancelButton { get; init; }
        public required DispatcherTimer DraftTimer { get; init; }
        public required TranscriptPlaybackTarget Target { get; init; }
        public required TranscriptMutationContext Context { get; set; }
        public required TranscriptSegmentLocalState LocalState { get; init; }
        public bool Busy { get; set; }
        public bool AllowClose { get; set; }
        public bool CloseInFlight { get; set; }
        public bool IsComposing { get; set; }
    }

    private Dictionary<(Guid TaskId, int SegmentIndex), TranscriptSegmentLocalState>
        LoadTranscriptSegmentLocalStates(
            Guid taskId,
            IReadOnlyList<NoteAsrSegmentDto> segments,
            LocalNoteServerSource source,
            CloudNoteAccountScope? accountScope)
    {
        var states = new Dictionary<(Guid TaskId, int SegmentIndex), TranscriptSegmentLocalState>();
        if (accountScope is null)
        {
            return states;
        }

        foreach (var segment in segments)
        {
            var path = TranscriptSegmentStatePath(accountScope, taskId, segment.Index);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var state = JsonSerializer.Deserialize<TranscriptSegmentLocalState>(
                    File.ReadAllText(path),
                    TranscriptLocalStateJsonOptions);
                if (state is not null
                    && state.NoteId == source.SourceNoteId
                    && state.VersionId == source.SourceVersionId
                    && state.TaskId == taskId
                    && state.SegmentIndex == segment.Index
                    && string.Equals(
                        state.ServerUrl,
                        ApiClient.NormalizeServerUrl(accountScope.ServerUrl),
                        StringComparison.OrdinalIgnoreCase)
                    && string.Equals(
                        state.AccountId,
                        accountScope.AccountId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    states[(taskId, segment.Index)] = state;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                Services.Logger.Warn(
                    $"Native ASR local draft read failed for segment {segment.Index}: {ex.GetType().Name}");
            }
        }

        return states;
    }

    private TranscriptSegmentLocalState GetTranscriptSegmentLocalState(
        TranscriptPlaybackTarget target,
        int segmentIndex)
    {
        var key = (target.TaskId, segmentIndex);
        if (_transcriptSegmentLocalStates.TryGetValue(key, out var state)
            && state.NoteId == target.SourceNoteId
            && state.VersionId == target.SourceVersionId)
        {
            return state;
        }

        state = new TranscriptSegmentLocalState
        {
            NoteId = target.SourceNoteId,
            VersionId = target.SourceVersionId,
            TaskId = target.TaskId,
            SegmentIndex = segmentIndex,
        };
        _transcriptSegmentLocalStates[key] = state;
        return state;
    }

    private string TranscriptSegmentStatePath(
        CloudNoteAccountScope accountScope,
        Guid taskId,
        int segmentIndex)
    {
        var scopeIdentity = ApiClient.NormalizeServerUrl(accountScope.ServerUrl)
            + "\n"
            + accountScope.AccountId.Trim().ToUpperInvariant();
        var scopeHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(scopeIdentity)));
        return Path.Combine(
            _store.Root,
            "asr-transcript-drafts",
            scopeHash,
            $"{taskId:N}-{segmentIndex}.json");
    }

    private async Task PersistTranscriptSegmentLocalStateAsync(
        TranscriptMutationContext context,
        TranscriptPlaybackTarget target,
        TranscriptSegmentLocalState state)
    {
        await _transcriptSegmentStateWriteGate.WaitAsync();
        try
        {
            state.NoteId = target.SourceNoteId;
            state.VersionId = target.SourceVersionId;
            state.TaskId = target.TaskId;
            state.ServerUrl = ApiClient.NormalizeServerUrl(context.AccountScope.ServerUrl);
            state.AccountId = context.AccountScope.AccountId;
            var path = TranscriptSegmentStatePath(context.AccountScope, target.TaskId, state.SegmentIndex);
            var directory = Path.GetDirectoryName(path)
                ?? throw new InvalidOperationException("本机转写草稿目录无效。");
            Directory.CreateDirectory(directory);
            var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var json = JsonSerializer.Serialize(state, TranscriptLocalStateJsonOptions);
                await File.WriteAllTextAsync(temporaryPath, json, Encoding.UTF8);
                File.Move(temporaryPath, path, overwrite: true);
                _transcriptSegmentLocalStates[(target.TaskId, state.SegmentIndex)] = state;
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }
        finally
        {
            _transcriptSegmentStateWriteGate.Release();
        }
    }

    private async Task DeleteTranscriptSegmentLocalStateAsync(
        TranscriptMutationContext context,
        TranscriptPlaybackTarget target,
        int segmentIndex)
    {
        await _transcriptSegmentStateWriteGate.WaitAsync();
        try
        {
            var path = TranscriptSegmentStatePath(context.AccountScope, target.TaskId, segmentIndex);
            if (File.Exists(path))
            {
                await Task.Run(() => File.Delete(path));
            }

            _transcriptSegmentLocalStates.Remove((target.TaskId, segmentIndex));
        }
        finally
        {
            _transcriptSegmentStateWriteGate.Release();
        }
    }

    private bool TryCaptureTranscriptMutationContext(
        TranscriptPlaybackTarget target,
        out TranscriptMutationContext? context)
    {
        context = null;
        var auth = _auth;
        var accountScope = _cloud.CurrentAccountScope;
        if (_closed
            || auth is null
            || !auth.IsAuthenticated
            || !Guid.TryParse(auth.CurrentUserId, out var accountId)
            || accountScope is null
            || !string.Equals(accountScope.AccountId, accountId.ToString("D"), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                accountScope.ServerUrl,
                ApiClient.NormalizeServerUrl(auth.ServerUrl),
                StringComparison.OrdinalIgnoreCase)
            || _current?.ServerSource is not { } source
            || source.SourceNoteId != target.SourceNoteId
            || source.SourceVersionId != target.SourceVersionId)
        {
            TranscriptStateText.Text = "登录范围或笔记内容已变化，请刷新转写后重试。";
            return false;
        }

        context = new TranscriptMutationContext(
            auth,
            accountScope,
            accountId,
            _current.NoteId,
            source.SourceVersionId,
            Interlocked.Read(ref _transcriptLoadGeneration));
        return true;
    }

    private bool IsTranscriptMutationContextCurrent(TranscriptMutationContext context)
    {
        var auth = _auth;
        var accountScope = _cloud.CurrentAccountScope;
        var current = _current;
        return !_closed
            && auth is not null
            && ReferenceEquals(auth, context.Auth)
            && auth.IsAuthenticated
            && Guid.TryParse(auth.CurrentUserId, out var accountId)
            && accountId == context.AccountId
            && accountScope is not null
            && string.Equals(
                accountScope.AccountId,
                context.AccountId.ToString("D"),
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                ApiClient.NormalizeServerUrl(accountScope.ServerUrl),
                ApiClient.NormalizeServerUrl(context.AccountScope.ServerUrl),
                StringComparison.OrdinalIgnoreCase)
            && current is { } note
            && note.NoteId == context.LocalNoteId
            && note.ServerSource?.SourceVersionId == context.SourceVersionId
            && Interlocked.Read(ref _transcriptLoadGeneration) == context.Generation;
    }

    private async Task<(NoteAsrTaskDto Task, NoteAsrSegmentDto Segment)> ReadFreshTranscriptSegmentAsync(
        TranscriptPlaybackTarget target,
        int segmentIndex,
        CancellationToken cancellationToken = default)
    {
        var taskResponse = await _api.GetNoteAsrTaskAsync(target.TaskId, cancellationToken);
        if (taskResponse is not { Code: 0, Data: { } task })
        {
            throw new InvalidDataException(taskResponse?.Message ?? "无法读取当前转写任务。");
        }

        RequireTranscriptTaskIdentity(task, target.TaskId, target.SourceNoteId, target.SourceVersionId);
        var segmentsResponse = await _api.GetNoteAsrTaskSegmentsAsync(
            target.TaskId,
            segmentIndex,
            1,
            cancellationToken);
        if (segmentsResponse is not { Code: 0, Data: { } page })
        {
            throw new InvalidDataException(segmentsResponse?.Message ?? "无法读取当前转写片段。");
        }

        var segment = page.Items.SingleOrDefault(item => item.Index == segmentIndex)
            ?? throw new InvalidDataException("当前转写片段已变化，请刷新后重试。");
        return (task, segment);
    }

    private static void RequireTranscriptTaskIdentity(
        NoteAsrTaskDto task,
        Guid expectedTaskId,
        Guid expectedNoteId,
        Guid expectedVersionId)
    {
        if (!Guid.TryParse(task.TaskId, out var taskId)
            || taskId != expectedTaskId
            || !Guid.TryParse(task.NoteId, out var noteId)
            || noteId != expectedNoteId
            || !Guid.TryParse(task.VersionId, out var versionId)
            || versionId != expectedVersionId
            || !Guid.TryParse(task.Revision, out _))
        {
            throw new InvalidDataException("服务器转写任务与当前笔记内容不一致。");
        }
    }

    private static NoteAsrTaskDto RequireTranscriptTaskResponse(
        NoteAsrTaskDtoApiResponse? response,
        Guid expectedTaskId,
        Guid expectedNoteId,
        Guid expectedVersionId)
    {
        if (response is not { Code: 0, Data: { } task })
        {
            throw new InvalidDataException(response?.Message ?? "服务器未确认转写操作。");
        }

        RequireTranscriptTaskIdentity(task, expectedTaskId, expectedNoteId, expectedVersionId);
        return task;
    }

    private void RefreshTranscriptAfterMutation(TranscriptPlaybackTarget target)
    {
        if (_closed
            || _current?.ServerSource is not { } source
            || source.SourceNoteId != target.SourceNoteId
            || source.SourceVersionId != target.SourceVersionId)
        {
            return;
        }

        _transcriptLoadedFor = null;
        StartTranscriptLoad(source, null);
    }

    private void AddTranscriptSegmentControls(
        TextBlock transcriptBody,
        TranscriptPlaybackTarget target,
        NoteAsrSegmentDto segment)
    {
        var key = (target.TaskId, segment.Index);
        var hasLocalState = _transcriptSegmentLocalStates.TryGetValue(key, out var localState);
        var hasUnsavedLocalDraft = localState is not null && HasUnsavedTranscriptDraft(localState);
        var hasPendingTranscriptSave = localState?.PendingSaveOperationId is not null
            || localState?.SaveAccepted == true;
        var hasActiveLocalEditSession = localState?.EditSessionId is not null;
        var hasPendingHistoryOperation = localState?.PendingHistoryOperationId is not null;
        var hasPendingLocalEdit = hasUnsavedLocalDraft
            || hasPendingTranscriptSave
            || hasActiveLocalEditSession
            || hasPendingHistoryOperation;
        if (segment.TranscriptManuallyModified)
        {
            transcriptBody.Inlines.Add(new Run("已手动校对 · ")
            {
                FontWeight = FontWeights.SemiBold,
            });
        }
        else if (segment.TranscriptManuallyCleared)
        {
            transcriptBody.Inlines.Add(new Run("已手动清空 · ")
            {
                FontWeight = FontWeights.SemiBold,
            });
        }

        if (segment.NoContentMarked)
        {
            if (localState?.NoContentPreviousTranscript is not null)
            {
                transcriptBody.Inlines.Add(new Run("原文字已保留，可撤销恢复 · "));
            }
            else if (segment.HasPreviousTranscript)
            {
                transcriptBody.Inlines.Add(new Run("服务器保留了原文字，撤销标记后可恢复显示 · "));
            }
        }
        else if (string.IsNullOrWhiteSpace(segment.Transcript)
            && !segment.TranscriptManuallyCleared
            && (string.Equals(segment.Status, "Succeeded", StringComparison.OrdinalIgnoreCase)
                || segment.Attempts.LastOrDefault()?.ErrorMessage?.Contains(
                    "empty",
                    StringComparison.OrdinalIgnoreCase) == true))
        {
            transcriptBody.Inlines.Add(new Run("未识别到文字，待核实 · "));
        }

        if (segment.RetranscriptionStatus is { Length: > 0 } retranscriptionStatus)
        {
            transcriptBody.Inlines.Add(new Run(
                $"单片重转{DescribeTranscriptSegmentStatus(retranscriptionStatus)}"
                + (string.IsNullOrWhiteSpace(segment.RetranscriptionError)
                    ? " · "
                    : $"：{segment.RetranscriptionError} · ")));
        }

        if (segment.PendingTranscript is { } pendingTranscript
            && !segment.NoContentMarked
            && localState?.PendingDispositionOperationId is null)
        {
            transcriptBody.Inlines.Add(new LineBreak());
            transcriptBody.Inlines.Add(new Run("新识别候选：")
            {
                FontWeight = FontWeights.SemiBold,
            });
            transcriptBody.Inlines.Add(new Run(
                string.IsNullOrWhiteSpace(pendingTranscript) ? "（空结果）" : pendingTranscript));
            transcriptBody.Inlines.Add(new Run(" "));
            var pendingChoice = localState?.PendingTranscriptResultChoice;
            AddTranscriptActionButton(
                transcriptBody,
                target,
                segment.Index,
                pendingChoice == "current" ? "核对保留操作" : "保留当前文字",
                hasPendingLocalEdit
                    ? "请先保存或核对本机文字草稿，再处理识别候选。"
                    : "忽略候选，保留当前显示文字。",
                () => ResolveTranscriptCandidateAsync(target, segment, "current"),
                !segment.TranscriptEditing
                    && !hasPendingLocalEdit
                    && (pendingChoice is null or "current"));
            AddTranscriptActionButton(
                transcriptBody,
                target,
                segment.Index,
                pendingChoice == "new" ? "核对采用操作" : "采用新结果",
                hasPendingLocalEdit
                    ? "请先保存或核对本机文字草稿，再处理识别候选。"
                    : segment.TranscriptManuallyModified || segment.TranscriptManuallyCleared
                        ? "采用候选会替换当前人工校订或手动清空决定。"
                        : "将新识别候选设为当前文字。",
                () => ResolveTranscriptCandidateAsync(target, segment, "new"),
                !segment.TranscriptEditing
                    && !hasPendingLocalEdit
                    && (pendingChoice is null or "new"));
        }

        var menu = new ContextMenu();
        if (segment.TranscriptEditing)
        {
            transcriptBody.Inlines.Add(new Run("正在其他编辑会话中修改 · "));
        }
        else if (localState?.PendingDispositionOperationId is null
            && !segment.NoContentMarked
            && (segment.Transcript is not null
                || string.Equals(segment.Status, "Succeeded", StringComparison.OrdinalIgnoreCase)))
        {
            var draftLabel = localState?.PendingHistoryOperationId is not null
                ? localState.PendingHistoryIsRedo ? "核对重做操作" : "核对撤销操作"
                : hasLocalState && hasUnsavedLocalDraft
                    ? "编辑文字 · 有待同步草稿"
                    : "修改文字";
            AddTranscriptSegmentMenuItem(
                menu,
                target,
                segment.Index,
                draftLabel,
                segment.Sentences is { Count: > 0 }
                    ? "按句编辑并保留原句身份、时间和说话人。停顿后同步，未确认内容保存在本机。"
                    : "按片段编辑文字。停顿后同步，未确认内容保存在本机。",
                () => OpenTranscriptEditorAsync(target, segment));
        }

        if (localState?.PendingDispositionOperationId is not null)
        {
            var pendingRestore = localState.PendingDispositionIsRestore;
            AddTranscriptSegmentMenuItem(
                menu,
                target,
                segment.Index,
                pendingRestore ? "核对撤销状态" : "核对无内容状态",
                pendingRestore
                    ? "使用原操作标识核对撤销结果。"
                    : "使用原操作标识核对无内容标记结果。",
                () => SetTranscriptSegmentNoContentAsync(target, segment, pendingRestore));
        }
        else if (segment.NoContentMarked)
        {
            AddTranscriptSegmentMenuItem(
                menu,
                target,
                segment.Index,
                "撤销无内容",
                "恢复服务器保留的原文字，或把该片段恢复为待处理状态。",
                () => SetTranscriptSegmentNoContentAsync(target, segment, restore: true));
        }
        else
        {
            AddTranscriptSegmentMenuItem(
                menu,
                target,
                segment.Index,
                "标记无内容",
                segment.TranscriptEditing
                    ? "请先完成当前文字编辑，再标记本片无内容。"
                    : hasPendingLocalEdit
                        ? "请先保存或核对本机文字草稿，再标记本片无内容。"
                        : "人工确认本片没有可转写内容。服务器会保留原文字，并可撤销恢复。",
                () => SetTranscriptSegmentNoContentAsync(target, segment, restore: false),
                actionAllowed: !segment.TranscriptEditing
                    && !hasPendingLocalEdit);
        }

        var hasPendingRetranscription = HasPendingTranscriptRetranscription(segment, localState);
        if (localState?.PendingDispositionOperationId is null
            && !segment.NoContentMarked
            && (hasPendingRetranscription || CanRetranscribeTranscriptSegment(segment)))
        {
            AddTranscriptSegmentMenuItem(
                menu,
                target,
                segment.Index,
                hasPendingRetranscription ? "核对重转请求" : "重新转写此段",
                hasPendingLocalEdit
                    ? "请先保存或核对本机文字草稿，再重新转写。"
                    : "只重新处理本片。完成前保留旧文字。未手改时自动采用成功结果，手动校订或清空时先比较再选择。",
                () => RetranscribeTranscriptSegmentAsync(target, segment),
                actionAllowed: !hasPendingLocalEdit);
        }

        var hasPendingFailureRetry = localState?.PendingFailureRetry is not null;
        if (localState?.PendingDispositionOperationId is null
            && !segment.NoContentMarked
            && (hasPendingFailureRetry || CanRetryTranscriptSegment(segment)))
        {
            AddTranscriptSegmentMenuItem(
                menu,
                target,
                segment.Index,
                hasPendingFailureRetry ? "核对恢复请求" : "重试失败片段",
                hasPendingFailureRetry
                    ? hasPendingLocalEdit
                        ? "请先保存或核对本机文字草稿，再核对恢复请求。"
                        : "使用原请求标识核对失败片段恢复结果。"
                    : hasPendingLocalEdit
                        ? "请先保存或核对本机文字草稿，再恢复此片。"
                        : "按原任务与固定目标重试本片，其他片段保持不变。",
                () => RetryFailedTranscriptSegmentAsync(target, segment),
                actionAllowed: !hasPendingLocalEdit);
        }

        var menuButton = new Button
        {
            Content = "…",
            Margin = new Thickness(4, 1, 0, 1),
            Padding = new Thickness(6, 1, 6, 1),
            ToolTip = "片段操作",
            ContextMenu = menu,
            IsEnabled = !IsRecordingCaptureActive(_recording.CurrentState)
                && !_transcriptSegmentActionsInFlight.Contains((target.TaskId, segment.Index)),
        };
        if (TryFindResource("PimSecondaryButton") is Style menuStyle)
        {
            menuButton.Style = menuStyle;
        }

        menuButton.Click += (_, _) =>
        {
            menu.PlacementTarget = menuButton;
            menu.IsOpen = true;
        };
        transcriptBody.Inlines.Add(new InlineUIContainer(menuButton));

        if (segment.PendingTranscript is not null
            && !segment.NoContentMarked
            && !segment.TranscriptManuallyModified
            && !segment.TranscriptManuallyCleared
            && !segment.TranscriptEditing
            && !hasPendingLocalEdit
            && localState?.PendingDispositionOperationId is null
            && localState?.PendingTranscriptResultChoice != "current")
        {
            _ = ResolveTranscriptCandidateAsync(target, segment, "new");
        }

    }

    private void AddTranscriptActionButton(
        TextBlock transcriptBody,
        TranscriptPlaybackTarget target,
        int segmentIndex,
        string content,
        string toolTip,
        Func<Task> action,
        bool actionAllowed = true)
    {
        var button = new Button
        {
            Content = content,
            Margin = new Thickness(4, 1, 0, 1),
            Padding = new Thickness(6, 1, 6, 1),
            ToolTip = toolTip,
            IsEnabled = actionAllowed
                && !IsRecordingCaptureActive(_recording.CurrentState)
                && !_transcriptSegmentActionsInFlight.Contains((target.TaskId, segmentIndex)),
        };
        if (TryFindResource("PimSecondaryButton") is Style style)
        {
            button.Style = style;
        }

        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                if (!_closed)
                {
                    TranscriptStateText.Text = "片段操作未确认，可重试核对。";
                    Services.Logger.Warn(
                        $"Native ASR segment action failed for segment {segmentIndex}: {ex.GetType().Name}");
                }
            }
            finally
            {
                if (!_closed)
                {
                    button.IsEnabled = actionAllowed
                        && !IsRecordingCaptureActive(_recording.CurrentState)
                        && !_transcriptSegmentActionsInFlight.Contains((target.TaskId, segmentIndex));
                }
            }
        };
        transcriptBody.Inlines.Add(new InlineUIContainer(button));
    }

    private void AddTranscriptSegmentMenuItem(
        ContextMenu menu,
        TranscriptPlaybackTarget target,
        int segmentIndex,
        string header,
        string toolTip,
        Func<Task> action,
        bool actionAllowed = true)
    {
        var item = new MenuItem
        {
            Header = header,
            ToolTip = toolTip,
            IsEnabled = actionAllowed
                && !IsRecordingCaptureActive(_recording.CurrentState)
                && !_transcriptSegmentActionsInFlight.Contains((target.TaskId, segmentIndex)),
        };
        item.Click += async (_, _) =>
        {
            item.IsEnabled = false;
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                if (!_closed)
                {
                    TranscriptStateText.Text = "片段操作未确认，可重试核对。";
                    Services.Logger.Warn(
                        $"Native ASR segment action failed for segment {segmentIndex}: {ex.GetType().Name}");
                }
            }
            finally
            {
                if (!_closed)
                {
                    item.IsEnabled = actionAllowed
                        && !IsRecordingCaptureActive(_recording.CurrentState)
                        && !_transcriptSegmentActionsInFlight.Contains((target.TaskId, segmentIndex));
                }
            }
        };
        menu.Items.Add(item);
    }

    private static bool CanRetranscribeTranscriptSegment(NoteAsrSegmentDto segment)
    {
        if (segment.NoContentMarked
            || segment.PendingTranscript is not null
            || string.Equals(segment.RetranscriptionStatus, "Queued", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segment.RetranscriptionStatus, "Running", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return segment.AwaitingExplicitRetranscription
            || string.Equals(segment.Status, "Succeeded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segment.RetranscriptionStatus, "Failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segment.RetranscriptionStatus, "Unknown", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segment.RetranscriptionStatus, "Cancelled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segment.RetranscriptionStatus, "Incomplete", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasPendingTranscriptRetranscription(
        NoteAsrSegmentDto segment,
        TranscriptSegmentLocalState? localState)
    {
        if (localState?.PendingRetranscription is not { } request)
        {
            return false;
        }

        return !string.Equals(
                segment.RetranscriptionTaskId,
                request.RetryId,
                StringComparison.OrdinalIgnoreCase)
            || segment.RetranscriptionStatus is null
            || string.Equals(segment.RetranscriptionStatus, "Queued", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segment.RetranscriptionStatus, "Running", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segment.RetranscriptionStatus, "Unknown", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasUnsavedTranscriptDraft(TranscriptSegmentLocalState localState)
        => localState.PendingSaveOperationId is not null
            || localState.SaveAccepted
            || localState.DraftText is { } draftText
                && !string.Equals(draftText, localState.BaseTranscript, StringComparison.Ordinal)
            || localState.SentenceDrafts.Values.Any(sentenceDraft =>
                sentenceDraft.PendingSaveOperationId is not null
                || !string.Equals(sentenceDraft.DraftText, sentenceDraft.BaseText, StringComparison.Ordinal));

    private async Task RetryFailedTranscriptSegmentAsync(
        TranscriptPlaybackTarget target,
        NoteAsrSegmentDto segment)
    {
        if (IsRecordingCaptureActive(_recording.CurrentState))
        {
            TranscriptStateText.Text = "录音过程中无法重试转写片段。";
            return;
        }

        var key = (target.TaskId, segment.Index);
        if (!_transcriptSegmentActionsInFlight.Add(key))
        {
            return;
        }

        var gateAcquired = false;
        try
        {
            TranscriptStateText.Text = "正在核对失败片段恢复状态…";
            await _transcriptSegmentActionGate.WaitAsync();
            gateAcquired = true;
            if (!TryCaptureTranscriptMutationContext(target, out var context) || context is null)
            {
                return;
            }

            var (task, freshSegment) = await ReadFreshTranscriptSegmentAsync(target, segment.Index);
            if (!IsTranscriptMutationContextCurrent(context)
                || !TranscriptSegmentSourceMatches(segment, freshSegment))
            {
                TranscriptStateText.Text = "片段来源或登录范围已变化，请刷新后重试。";
                return;
            }

            var localState = GetTranscriptSegmentLocalState(target, segment.Index);
            if (HasUnsavedTranscriptDraft(localState)
                || localState.EditSessionId is not null
                || localState.PendingHistoryOperationId is not null)
            {
                TranscriptStateText.Text = "本机文字草稿或编辑会话仍待处理，请先保存或核对后再处理片段。";
                return;
            }

            if (localState.PendingDispositionOperationId is not null)
            {
                TranscriptStateText.Text = "无内容操作待确认，请先核对原操作。";
                return;
            }

            if (localState.PendingHistoryOperationId is not null)
            {
                TranscriptStateText.Text = "编辑历史操作待确认，请先核对撤销或重做结果。";
                return;
            }

            var request = localState.PendingFailureRetry;
            if (request is not null
                && freshSegment.Attempts.Count > localState.PendingFailureRetryAttemptCount)
            {
                localState.PendingFailureRetry = null;
                localState.PendingFailureRetryAttemptCount = 0;
                await PersistOrDeleteTranscriptSegmentLocalStateAsync(context, target, localState);
                TranscriptStateText.Text = "服务器已记录本片恢复尝试，正在刷新状态…";
                RefreshTranscriptAfterMutation(target);
                return;
            }

            if (request is not null && !CanRetryTranscriptSegment(freshSegment))
            {
                localState.PendingFailureRetry = null;
                localState.PendingFailureRetryAttemptCount = 0;
                await PersistOrDeleteTranscriptSegmentLocalStateAsync(context, target, localState);
                TranscriptStateText.Text = "片段状态已变化，未再次提交恢复请求。";
                RefreshTranscriptAfterMutation(target);
                return;
            }

            var isLocal = string.Equals(task.Route, "Local", StringComparison.OrdinalIgnoreCase);
            var consent = task.Destination is null
                ? null
                : new AiAsrDestinationConsent
                {
                    Confirmed = task.Destination.Confirmed,
                    Endpoint = task.Destination.Endpoint,
                    ModelId = task.Destination.ModelId,
                    ModelRevision = task.Destination.ModelRevision,
                    PresetId = task.Destination.PresetId,
                    PresetVersion = task.Destination.PresetVersion,
                };

            if (request is null)
            {
                if (!CanRetryTranscriptSegment(freshSegment))
                {
                    TranscriptStateText.Text = "本片当前状态不支持失败恢复，请刷新后核对。";
                    return;
                }

                if (!isLocal && (consent is null || !consent.Confirmed))
                {
                    TranscriptStateText.Text = "固定云端转写目标缺少有效确认信息，未提交恢复请求。";
                    return;
                }

                if (!isLocal)
                {
                    var unknownResult = string.Equals(
                        freshSegment.Status,
                        "Unknown",
                        StringComparison.OrdinalIgnoreCase);
                    var warning = unknownResult
                        ? "上次调用结果未知，服务商可能已经处理并计费。再次提交可能重复计费。"
                        : "服务器会按原云端目标重新处理此片段，可能产生重复计费。";
                    var targetLabel = $"{consent!.Endpoint} · {consent.ModelId} {consent.ModelRevision}";
                    if (!_confirm(
                        $"只恢复片段 {segment.Index + 1}，保留已成功片段。{warning}\n\n原目标：{targetLabel}\n\n确认继续吗？",
                        "确认恢复转写片段",
                        MessageBoxImage.Warning))
                    {
                        TranscriptStateText.Text = "已取消失败片段恢复。";
                        return;
                    }
                }

                request = new RetryNoteAsrRequest
                {
                    AcknowledgePossibleDuplicateCharge = !isLocal,
                    Consent = isLocal ? null : consent,
                    ExpectedRevision = task.Revision,
                    ExpectedUserId = context.AccountId.ToString("D"),
                    RetryId = Guid.NewGuid().ToString("D"),
                    SegmentIndexes = [segment.Index],
                };
                localState.PendingFailureRetry = request;
                localState.PendingFailureRetryAttemptCount = freshSegment.Attempts.Count;
            }
            else
            {
                var requestedSegments = request.SegmentIndexes;
                var requestTargetsSegment = requestedSegments is { Count: 1 }
                    && requestedSegments[0] == segment.Index;
                if (!string.Equals(
                        request.ExpectedUserId,
                        context.AccountId.ToString("D"),
                        StringComparison.OrdinalIgnoreCase)
                    || !requestTargetsSegment
                    || !Guid.TryParse(request.RetryId, out var operationId)
                    || operationId == Guid.Empty)
                {
                    localState.PendingFailureRetry = null;
                    localState.PendingFailureRetryAttemptCount = 0;
                    await PersistOrDeleteTranscriptSegmentLocalStateAsync(context, target, localState);
                    TranscriptStateText.Text = "待恢复请求范围或账号已变化，请重新确认。";
                    return;
                }

                if (!string.Equals(request.ExpectedRevision, task.Revision, StringComparison.Ordinal))
                {
                    request = new RetryNoteAsrRequest
                    {
                        AcknowledgePossibleDuplicateCharge = request.AcknowledgePossibleDuplicateCharge,
                        Consent = request.Consent,
                        ExpectedRevision = task.Revision,
                        ExpectedUserId = request.ExpectedUserId,
                        RetryId = Guid.NewGuid().ToString("D"),
                        Route = request.Route,
                        SegmentIndexes = [segment.Index],
                    };
                    localState.PendingFailureRetry = request;
                    localState.PendingFailureRetryAttemptCount = freshSegment.Attempts.Count;
                }
            }

            await PersistTranscriptSegmentLocalStateAsync(context, target, localState);
            if (!IsTranscriptMutationContextCurrent(context))
            {
                return;
            }

            var response = await _api.RetryNoteAsrTaskAsync(target.TaskId, request);
            if (response is not { Code: 0, Data: { } updatedTask })
            {
                TranscriptStateText.Text = response?.Message
                    ?? "失败片段恢复结果未确认，可重试核对原请求。";
                return;
            }

            RequireTranscriptTaskIdentity(
                updatedTask,
                target.TaskId,
                target.SourceNoteId,
                target.SourceVersionId);
            localState.PendingFailureRetry = null;
            localState.PendingFailureRetryAttemptCount = 0;
            await PersistOrDeleteTranscriptSegmentLocalStateAsync(context, target, localState);
            TranscriptStateText.Text = $"已提交片段 {segment.Index + 1} 的失败恢复，正在刷新处理状态…";
            RefreshTranscriptAfterMutation(target);
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                TranscriptStateText.Text = "失败片段恢复结果未确认，可重试核对原请求。";
                Services.Logger.Warn(
                    $"Native ASR failed-segment retry failed for segment {segment.Index}: {ex.GetType().Name}");
            }
        }
        finally
        {
            if (gateAcquired)
            {
                _transcriptSegmentActionGate.Release();
            }

            _transcriptSegmentActionsInFlight.Remove(key);
        }
    }

    private async Task SetTranscriptSegmentNoContentAsync(
        TranscriptPlaybackTarget target,
        NoteAsrSegmentDto segment,
        bool restore)
    {
        if (IsRecordingCaptureActive(_recording.CurrentState))
        {
            TranscriptStateText.Text = "录音过程中无法修改转写片段。";
            return;
        }

        var key = (target.TaskId, segment.Index);
        if (!_transcriptSegmentActionsInFlight.Add(key))
        {
            return;
        }

        var gateAcquired = false;
        try
        {
            TranscriptStateText.Text = restore ? "正在撤销无内容标记…" : "正在提交无内容标记…";
            await _transcriptSegmentActionGate.WaitAsync();
            gateAcquired = true;
            if (!TryCaptureTranscriptMutationContext(target, out var context) || context is null)
            {
                return;
            }

            var (task, freshSegment) = await ReadFreshTranscriptSegmentAsync(target, segment.Index);
            if (!IsTranscriptMutationContextCurrent(context)
                || !TranscriptSegmentSourceMatches(segment, freshSegment))
            {
                TranscriptStateText.Text = "片段来源或登录范围已变化，请刷新后重试。";
                return;
            }

            var localState = GetTranscriptSegmentLocalState(target, segment.Index);
            var hasPendingOperation = localState.PendingDispositionOperationId is not null;
            if (!hasPendingOperation
                && (localState.EditSessionId is not null
                    || HasUnsavedTranscriptDraft(localState)
                    || localState.PendingHistoryOperationId is not null))
            {
                TranscriptStateText.Text = "本机文字草稿或编辑操作仍待处理，请先保存或核对后再更改无内容状态。";
                return;
            }

            if (hasPendingOperation && localState.PendingDispositionIsRestore != restore)
            {
                TranscriptStateText.Text = "上一次无内容操作待确认，请先重试核对该操作。";
                return;
            }

            if (!hasPendingOperation && restore && !freshSegment.NoContentMarked)
            {
                TranscriptStateText.Text = "本片当前没有无内容标记。";
                return;
            }

            if (!hasPendingOperation && !restore && freshSegment.NoContentMarked)
            {
                TranscriptStateText.Text = "本片已标记为无内容。";
                return;
            }

            if (!restore && !hasPendingOperation
                && !_confirm(
                    DescribeTranscriptNoContentConfirmation(target, freshSegment),
                    "标记片段无内容",
                    MessageBoxImage.Warning))
            {
                TranscriptStateText.Text = "已取消标记无内容。";
                return;
            }

            var operationId = localState.PendingDispositionOperationId ?? Guid.NewGuid();
            if (!restore && !hasPendingOperation)
            {
                localState.NoContentPreviousTranscript = freshSegment.Transcript;
            }

            localState.PendingDispositionOperationId = operationId;
            localState.PendingDispositionIsRestore = restore;
            await PersistTranscriptSegmentLocalStateAsync(context, target, localState);

            if (!IsTranscriptMutationContextCurrent(context))
            {
                return;
            }

            var request = new NoteAsrSegmentDispositionRequest
            {
                ExpectedRevision = task.Revision,
                ExpectedUserId = context.AccountId.ToString("D"),
                OperationId = operationId.ToString("D"),
            };
            var response = restore
                ? await _api.RestoreNoteAsrSegmentNoContentAsync(
                    target.TaskId,
                    segment.Index,
                    request)
                : await _api.MarkNoteAsrSegmentNoContentAsync(
                    target.TaskId,
                    segment.Index,
                    request);
            if (response is not { Code: 0, Data: { } updatedTask })
            {
                TranscriptStateText.Text = response?.Message
                    ?? "无内容状态未确认，可重试核对同一操作。";
                return;
            }

            RequireTranscriptTaskIdentity(
                updatedTask,
                target.TaskId,
                target.SourceNoteId,
                target.SourceVersionId);
            localState.PendingDispositionOperationId = null;
            localState.PendingDispositionIsRestore = false;
            if (restore)
            {
                localState.NoContentPreviousTranscript = null;
            }

            try
            {
                await PersistOrDeleteTranscriptSegmentLocalStateAsync(context, target, localState);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Services.Logger.Warn(
                    $"Native ASR confirmed disposition state cleanup failed: {ex.GetType().Name}");
            }
            TranscriptStateText.Text = restore
                ? $"已撤销片段 {segment.Index + 1} 的无内容标记。"
                : $"已将片段 {segment.Index + 1} 标记为无内容，原文字已保留。";
            RefreshTranscriptAfterMutation(target);
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                TranscriptStateText.Text = restore
                    ? "撤销无内容状态未确认，可重试核对。"
                    : "无内容状态未确认，可重试核对。";
                Services.Logger.Warn(
                    $"Native ASR no-content action failed for segment {segment.Index}: {ex.GetType().Name}");
            }
        }
        finally
        {
            if (gateAcquired)
            {
                _transcriptSegmentActionGate.Release();
            }

            _transcriptSegmentActionsInFlight.Remove(key);
        }
    }

    private async Task RetranscribeTranscriptSegmentAsync(
        TranscriptPlaybackTarget target,
        NoteAsrSegmentDto segment)
    {
        if (IsRecordingCaptureActive(_recording.CurrentState))
        {
            TranscriptStateText.Text = "录音过程中无法重新转写片段。";
            return;
        }

        var key = (target.TaskId, segment.Index);
        if (!_transcriptSegmentActionsInFlight.Add(key))
        {
            return;
        }

        var gateAcquired = false;
        try
        {
            TranscriptStateText.Text = "正在确认单片重新转写请求…";
            await _transcriptSegmentActionGate.WaitAsync();
            gateAcquired = true;
            if (!TryCaptureTranscriptMutationContext(target, out var context) || context is null)
            {
                return;
            }

            var (task, freshSegment) = await ReadFreshTranscriptSegmentAsync(target, segment.Index);
            if (!IsTranscriptMutationContextCurrent(context)
                || !TranscriptSegmentSourceMatches(segment, freshSegment))
            {
                TranscriptStateText.Text = "片段来源或登录范围已变化，请刷新后重试。";
                return;
            }

            var localState = GetTranscriptSegmentLocalState(target, segment.Index);
            if (HasUnsavedTranscriptDraft(localState)
                || localState.EditSessionId is not null
                || localState.PendingHistoryOperationId is not null)
            {
                TranscriptStateText.Text = "本机文字草稿或编辑会话仍待处理，请先保存或核对后再重新转写。";
                return;
            }

            if (localState.PendingDispositionOperationId is not null)
            {
                TranscriptStateText.Text = "无内容操作待确认，请先核对原操作。";
                return;
            }

            var request = localState.PendingRetranscription;
            if (request is not null
                && string.Equals(
                    freshSegment.RetranscriptionTaskId,
                    request.RetryId,
                    StringComparison.OrdinalIgnoreCase)
                && freshSegment.RetranscriptionStatus is not null
                && !string.Equals(freshSegment.RetranscriptionStatus, "Queued", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(freshSegment.RetranscriptionStatus, "Running", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(freshSegment.RetranscriptionStatus, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                localState.PendingRetranscription = null;
                request = null;
            }

            if (request is null)
            {
                if (!CanRetranscribeTranscriptSegment(freshSegment))
                {
                    TranscriptStateText.Text = "本片正在重转或当前状态不支持重新转写，请刷新后核对。";
                    return;
                }

                var choice = await SelectTranscriptRetranscriptionTargetAsync(target, task, freshSegment);
                if (choice is null)
                {
                    TranscriptStateText.Text = "已取消单片重新转写。";
                    return;
                }

                var isLocal = string.Equals(choice.Route, "local", StringComparison.OrdinalIgnoreCase);
                var consent = choice.Destination is null
                    ? null
                    : new AiAsrDestinationConsent
                    {
                        Confirmed = true,
                        Endpoint = choice.Destination.Endpoint,
                        ModelId = choice.Destination.ModelId,
                        ModelRevision = choice.Destination.ModelRevision,
                        PresetId = choice.Destination.PresetId,
                        PresetVersion = choice.Destination.PresetVersion,
                    };
                if (!isLocal && consent is null)
                {
                    TranscriptStateText.Text = "云端目标缺少可用模型信息，未提交单片重转。";
                    return;
                }

                if (!Guid.TryParse(choice.ConfigRevision, out var configRevision)
                    || configRevision == Guid.Empty)
                {
                    TranscriptStateText.Text = "转写目标配置暂不可用，请刷新设置后重试。";
                    return;
                }

                var executionMode = choice.ExecutionMode;
                var routeConsent = new NoteAsrRouteConsent
                {
                    Route = choice.Route,
                    ConfigRevision = configRevision.ToString("D"),
                    ConsentVersion = choice.ConsentVersion,
                    Confirmed = true,
                    ExecutionMode = executionMode,
                    BatchScopeConfirmed = string.Equals(executionMode, "batch", StringComparison.Ordinal),
                };

                if (!_confirm(
                    DescribeTranscriptRetranscriptionConfirmation(
                        target,
                        segment,
                        choice.Route,
                        executionMode,
                        choice.Destination),
                    "确认单片重新转写",
                    MessageBoxImage.Warning))
                {
                    TranscriptStateText.Text = "已取消单片重新转写。";
                    return;
                }

                request = new RetryNoteAsrRequest
                {
                    AcknowledgePossibleDuplicateCharge = !isLocal,
                    Consent = isLocal ? null : consent,
                    ExpectedRevision = task.Revision,
                    ExpectedUserId = context.AccountId.ToString("D"),
                    RetryId = Guid.NewGuid().ToString("D"),
                    Route = routeConsent,
                    SegmentIndexes = [segment.Index],
                };
                localState.PendingRetranscription = request;
            }
            else
            {
                request.ExpectedRevision = task.Revision;
            }

            var requestedSegments = request.SegmentIndexes;
            var requestTargetsSegment = requestedSegments is { Count: 1 }
                && requestedSegments[0] == segment.Index;
            if (!Guid.TryParse(request.RetryId, out var retryId)
                || retryId == Guid.Empty
                || !string.Equals(
                    request.ExpectedUserId,
                    context.AccountId.ToString("D"),
                    StringComparison.OrdinalIgnoreCase)
                || !requestTargetsSegment)
            {
                localState.PendingRetranscription = null;
                await PersistOrDeleteTranscriptSegmentLocalStateAsync(context, target, localState);
                TranscriptStateText.Text = "待重转请求范围已变化，旧请求已丢弃，请刷新后重新确认。";
                return;
            }

            await PersistTranscriptSegmentLocalStateAsync(context, target, localState);

            if (!IsTranscriptMutationContextCurrent(context))
            {
                return;
            }

            var response = await _api.RetranscribeNoteAsrSegmentAsync(
                target.TaskId,
                segment.Index,
                request);
            if (response is not { Code: 0, Data: { } childTask })
            {
                if (response is { Code: 40901 })
                {
                    localState.PendingRetranscription = null;
                    await PersistOrDeleteTranscriptSegmentLocalStateAsync(context, target, localState);
                }

                TranscriptStateText.Text = response?.Message
                    ?? "单片重转结果未确认，可重试核对同一请求。";
                return;
            }

            if (!Guid.TryParse(childTask.TaskId, out var childTaskId)
                || childTaskId == Guid.Empty
                || childTaskId == target.TaskId
                || !Guid.TryParse(childTask.NoteId, out var childNoteId)
                || childNoteId != target.SourceNoteId
                || !Guid.TryParse(childTask.VersionId, out var childVersionId)
                || childVersionId != target.SourceVersionId
                || childTask.SourceSegmentIndex != segment.Index)
            {
                throw new InvalidDataException("服务器单片重转响应与当前片段不一致。");
            }

            TranscriptStateText.Text = $"已提交片段 {segment.Index + 1} 的单片重转，旧文字保持显示。";
            RefreshTranscriptAfterMutation(target);
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                TranscriptStateText.Text = "单片重转结果未确认，可重试核对同一请求。";
                Services.Logger.Warn(
                    $"Native ASR segment retranscription failed for segment {segment.Index}: {ex.GetType().Name}");
            }
        }
        finally
        {
            if (gateAcquired)
            {
                _transcriptSegmentActionGate.Release();
            }

            _transcriptSegmentActionsInFlight.Remove(key);
        }
    }

    private async Task<TranscriptRetranscriptionTargetChoice?> SelectTranscriptRetranscriptionTargetAsync(
        TranscriptPlaybackTarget target,
        NoteAsrTaskDto task,
        NoteAsrSegmentDto segment)
    {
        var routeTask = _api.GetNoteAsrRouteConfigAsync();
        var destinationTask = _api.GetNoteAsrDestinationsAsync();
        await Task.WhenAll(routeTask, destinationTask);
        var routeResponse = await routeTask;
        var destinationResponse = await destinationTask;
        if (routeResponse is not { Code: 0, Data: { } config }
            || destinationResponse is not { Code: 0, Data: { } destinations }
            || !Guid.TryParse(config.Revision, out var configRevision)
            || configRevision == Guid.Empty)
        {
            TranscriptStateText.Text = routeResponse?.Message
                ?? destinationResponse?.Message
                ?? "无法读取当前转写目标，请刷新后重试。";
            return null;
        }

        var options = new List<TranscriptRetranscriptionTargetChoice>();
        if (!string.IsNullOrWhiteSpace(config.LocalModelId))
        {
            options.Add(new TranscriptRetranscriptionTargetChoice(
                $"本机 · {config.LocalModelId} {config.LocalModelRevision}",
                "local",
                "realtime",
                null,
                config.Revision,
                config.ConsentVersion));
        }

        foreach (var destination in destinations.Items)
        {
            var route = string.Equals(destination.PresetId, "mimo-multimodal", StringComparison.Ordinal)
                ? "cloud-multimodal"
                : "cloud-asr";
            options.Add(new TranscriptRetranscriptionTargetChoice(
                $"云端 · {destination.DisplayName} · {destination.Model} · {route}",
                route,
                "realtime",
                destination,
                config.Revision,
                config.ConsentVersion));
        }

        var adoptedDestination = segment.AdoptedDestination ?? task.Destination;
        if (adoptedDestination is not null
            && !options.Any(option => option.Destination is { } destination
                && string.Equals(destination.ModelId, adoptedDestination.ModelId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(destination.ModelRevision, adoptedDestination.ModelRevision, StringComparison.OrdinalIgnoreCase)))
        {
            var route = string.Equals(adoptedDestination.PresetId, "mimo-multimodal", StringComparison.Ordinal)
                ? "cloud-multimodal"
                : "cloud-asr";
            options.Add(new TranscriptRetranscriptionTargetChoice(
                $"当前目标 · {adoptedDestination.ModelId} {adoptedDestination.ModelRevision}",
                segment.AdoptedRoute ?? task.Route ?? route,
                segment.AdoptedExecutionMode ?? task.ExecutionMode ?? "realtime",
                new NoteAsrDestinationDto
                {
                    BackgroundProcessingAvailable = false,
                    DisplayName = adoptedDestination.ModelId,
                    Endpoint = adoptedDestination.Endpoint,
                    Languages = [],
                    Model = adoptedDestination.ModelId,
                    ModelId = adoptedDestination.ModelId,
                    ModelRevision = adoptedDestination.ModelRevision,
                    PresetId = adoptedDestination.PresetId,
                    PresetVersion = adoptedDestination.PresetVersion,
                },
                config.Revision,
                config.ConsentVersion));
        }

        if (options.Count == 0)
        {
            TranscriptStateText.Text = "当前账号没有已配置且可用的 ASR 目标。";
            return null;
        }

        var selectedRoute = segment.AdoptedRoute ?? task.Route ?? config.DefaultRoute;
        var selectedModelId = adoptedDestination?.ModelId ?? config.EffectiveCloudModelId;
        var selectedModelRevision = adoptedDestination?.ModelRevision;
        var selectedOption = options.FirstOrDefault(option =>
                string.Equals(option.Route, selectedRoute, StringComparison.OrdinalIgnoreCase)
                && (option.Destination is null
                    || selectedModelId is not null
                        && string.Equals(option.Destination.ModelId, selectedModelId, StringComparison.OrdinalIgnoreCase)
                        && (selectedModelRevision is null
                            || string.Equals(option.Destination.ModelRevision, selectedModelRevision, StringComparison.OrdinalIgnoreCase))))
            ?? options[0];
        var preferredMode = segment.AdoptedExecutionMode ?? task.ExecutionMode ?? "realtime";

        var chooser = new Window
        {
            Title = "选择单片转写目标",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 510,
            Height = 310,
            MinWidth = 460,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        var layout = new Grid { Margin = new Thickness(18) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var start = FormatRecordingTime(segment.RecordingOffsetSamples);
        var end = FormatRecordingTime(segment.RecordingOffsetSamples + segment.Samples);
        var instructions = new TextBlock
        {
            Text = $"录音 {target.RecordingNumber} · 片段 {segment.Index + 1} · {start}–{end}。只发送本片固定音频范围，旧文字会保留。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        };
        Grid.SetRow(instructions, 0);
        layout.Children.Add(instructions);
        var targetPicker = new ComboBox
        {
            ItemsSource = options,
            DisplayMemberPath = nameof(TranscriptRetranscriptionTargetChoice.Label),
            SelectedItem = selectedOption,
            Margin = new Thickness(0, 0, 0, 10),
            Padding = new Thickness(6),
        };
        Grid.SetRow(targetPicker, 1);
        layout.Children.Add(targetPicker);
        var modeLabel = new TextBlock { Text = "执行方式", Margin = new Thickness(0, 0, 0, 4) };
        Grid.SetRow(modeLabel, 2);
        layout.Children.Add(modeLabel);
        var modePicker = new ComboBox { Padding = new Thickness(6) };
        Grid.SetRow(modePicker, 3);
        layout.Children.Add(modePicker);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };
        var cancel = new Button { Content = "取消", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        var submit = new Button { Content = "继续", MinWidth = 100, IsDefault = true };
        if (TryFindResource("PimSecondaryButton") is Style secondaryStyle)
        {
            cancel.Style = secondaryStyle;
        }

        if (TryFindResource("PimPrimaryButton") is Style primaryStyle)
        {
            submit.Style = primaryStyle;
        }

        buttons.Children.Add(cancel);
        buttons.Children.Add(submit);
        Grid.SetRow(buttons, 4);
        layout.Children.Add(buttons);
        chooser.Content = layout;

        void RefreshModes(string? preferred)
        {
            modePicker.Items.Clear();
            modePicker.Items.Add(new ComboBoxItem { Content = "普通调用", Tag = "realtime" });
            if (targetPicker.SelectedItem is TranscriptRetranscriptionTargetChoice selectedTarget
                && string.Equals(selectedTarget.Route, "cloud-multimodal", StringComparison.Ordinal)
                && selectedTarget.Destination is { PresetId: "mimo-multimodal" } destination
                && (destination.BackgroundProcessingAvailable
                    || string.Equals(preferred, "batch", StringComparison.Ordinal)))
            {
                modePicker.Items.Add(new ComboBoxItem { Content = "Batch 延时批量", Tag = "batch" });
            }

            modePicker.SelectedItem = modePicker.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, preferred, StringComparison.Ordinal))
                ?? modePicker.Items[0];
        }

        RefreshModes(preferredMode);
        targetPicker.SelectionChanged += (_, _) => RefreshModes("realtime");
        cancel.Click += (_, _) => chooser.DialogResult = false;
        submit.Click += (_, _) => chooser.DialogResult = true;
        if (chooser.ShowDialog() != true
            || targetPicker.SelectedItem is not TranscriptRetranscriptionTargetChoice selected
            || modePicker.SelectedItem is not ComboBoxItem { Tag: string executionMode })
        {
            return null;
        }

        return selected with { ExecutionMode = executionMode };
    }

    private static string DescribeTranscriptRetranscriptionConfirmation(
        TranscriptPlaybackTarget target,
        NoteAsrSegmentDto segment,
        string selectedRoute,
        string executionMode,
        NoteAsrDestinationDto? destination)
    {
        var start = FormatRecordingTime(segment.RecordingOffsetSamples);
        var end = FormatRecordingTime(segment.RecordingOffsetSamples + segment.Samples);
        var routeLabel = destination is null
            ? $"本机 · {selectedRoute}"
            : $"{destination.DisplayName} · {destination.Model} · {destination.ModelRevision}";
        var modeLabel = string.Equals(executionMode, "batch", StringComparison.Ordinal)
            ? "Batch 延时批量"
            : "普通调用";
        var billingNote = destination is null
            ? "本次使用已配置的本机目标。"
            : "云端调用可能产生重复计费。";
        return $"仅重新转写录音 {target.RecordingNumber} 的片段 {segment.Index + 1}（{start}–{end}）。"
            + $"\n\n目标：{routeLabel}\n执行方式：{modeLabel}"
            + $"\n\n处理期间继续显示旧文字。未手改片段会自动采用成功结果，已有手动校订或清空时再由你选择。{billingNote} 确认继续吗？";
    }

    private static string DescribeTranscriptNoContentConfirmation(
        TranscriptPlaybackTarget target,
        NoteAsrSegmentDto segment)
    {
        var start = FormatRecordingTime(segment.RecordingOffsetSamples);
        var end = FormatRecordingTime(segment.RecordingOffsetSamples + segment.Samples);
        var currentText = string.IsNullOrWhiteSpace(segment.Transcript)
            ? "（当前没有转写文字）"
            : segment.Transcript.Length <= 600
                ? segment.Transcript
                : segment.Transcript[..600] + "…";
        var preservation = segment.TranscriptManuallyModified
            ? "本片已有手动校对文字。标记后会保留并收起，撤销时恢复。"
            : "标记后会收起当前文字并保留，撤销时恢复。";
        return $"录音 {target.RecordingNumber} · 片段 {segment.Index + 1} · {start}–{end}"
            + $"\n\n当前文字：\n{currentText}"
            + $"\n\n{preservation}确认将本片标记为无内容吗？";
    }

    private async Task ResolveTranscriptCandidateAsync(
        TranscriptPlaybackTarget target,
        NoteAsrSegmentDto segment,
        string choice)
    {
        if (choice is not ("current" or "new"))
        {
            return;
        }

        var key = (target.TaskId, segment.Index);
        if (!_transcriptSegmentActionsInFlight.Add(key))
        {
            return;
        }

        var gateAcquired = false;
        try
        {
            TranscriptStateText.Text = "正在提交识别候选选择…";
            await _transcriptSegmentActionGate.WaitAsync();
            gateAcquired = true;
            if (!TryCaptureTranscriptMutationContext(target, out var context) || context is null)
            {
                return;
            }

            var (task, freshSegment) = await ReadFreshTranscriptSegmentAsync(target, segment.Index);
            if (!IsTranscriptMutationContextCurrent(context)
                || !TranscriptSegmentSourceMatches(segment, freshSegment))
            {
                TranscriptStateText.Text = "片段来源或登录范围已变化，请刷新后核对。";
                return;
            }

            var localState = GetTranscriptSegmentLocalState(target, segment.Index);
            if (HasUnsavedTranscriptDraft(localState)
                || localState.EditSessionId is not null
                || localState.PendingHistoryOperationId is not null)
            {
                TranscriptStateText.Text = "本机文字草稿或编辑会话仍待处理，请先保存或核对后再选择识别候选。";
                return;
            }

            if (localState.PendingDispositionOperationId is not null)
            {
                TranscriptStateText.Text = "无内容操作待确认，请先核对原操作。";
                return;
            }

            var hasPendingChoice = localState.PendingTranscriptResultOperationId is not null;
            if ((freshSegment.NoContentMarked || freshSegment.PendingTranscript is null)
                && !hasPendingChoice)
            {
                TranscriptStateText.Text = "新识别候选已变化或本片已标记无内容，请刷新后核对。";
                return;
            }

            if (localState.PendingTranscriptResultChoice is { } pendingChoice
                && !string.Equals(pendingChoice, choice, StringComparison.Ordinal))
            {
                TranscriptStateText.Text = "上一次候选选择待确认，请先核对该选择。";
                return;
            }

            if (choice == "new"
                && (freshSegment.TranscriptManuallyModified || freshSegment.TranscriptManuallyCleared)
                && !hasPendingChoice
                && !_confirm(
                    "采用新识别结果会替换本片当前人工校订或手动清空决定。确认采用候选吗？",
                    "采用新识别结果",
                    MessageBoxImage.Warning))
            {
                TranscriptStateText.Text = "已取消采用新识别结果。";
                return;
            }

            var operationId = localState.PendingTranscriptResultOperationId ?? Guid.NewGuid();
            localState.PendingTranscriptResultOperationId = operationId;
            localState.PendingTranscriptResultChoice = choice;
            await PersistTranscriptSegmentLocalStateAsync(context, target, localState);

            if (!IsTranscriptMutationContextCurrent(context))
            {
                return;
            }

            var request = new NoteAsrSegmentResultRequest
            {
                ExpectedRevision = task.Revision,
                ExpectedUserId = context.AccountId.ToString("D"),
                OperationId = operationId.ToString("D"),
                Choice = choice == "new"
                    ? NoteAsrSegmentResultRequestChoice.@new
                    : NoteAsrSegmentResultRequestChoice.current,
            };
            var response = await _api.SaveNoteAsrSegmentTranscriptResultAsync(
                target.TaskId,
                segment.Index,
                request);
            if (response is not { Code: 0, Data: { } updatedTask })
            {
                TranscriptStateText.Text = response?.Message
                    ?? "候选选择未确认，可重试核对同一操作。";
                return;
            }

            RequireTranscriptTaskIdentity(
                updatedTask,
                target.TaskId,
                target.SourceNoteId,
                target.SourceVersionId);
            localState.PendingTranscriptResultOperationId = null;
            localState.PendingTranscriptResultChoice = null;
            try
            {
                await PersistOrDeleteTranscriptSegmentLocalStateAsync(context, target, localState);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Services.Logger.Warn(
                    $"Native ASR confirmed transcript result state cleanup failed: {ex.GetType().Name}");
            }
            TranscriptStateText.Text = choice == "new"
                ? $"已采用片段 {segment.Index + 1} 的新识别结果。"
                : $"已保留片段 {segment.Index + 1} 的当前文字。";
            RefreshTranscriptAfterMutation(target);
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                TranscriptStateText.Text = "候选选择未确认，可重试核对同一操作。";
                Services.Logger.Warn(
                    $"Native ASR transcript result selection failed for segment {segment.Index}: {ex.GetType().Name}");
            }
        }
        finally
        {
            if (gateAcquired)
            {
                _transcriptSegmentActionGate.Release();
            }

            _transcriptSegmentActionsInFlight.Remove(key);
        }
    }

    private async Task PersistOrDeleteTranscriptSegmentLocalStateAsync(
        TranscriptMutationContext context,
        TranscriptPlaybackTarget target,
        TranscriptSegmentLocalState state)
    {
        var hasState = state.DraftText is not null
            || state.SentenceDrafts.Count != 0
            || state.EditSessionId is not null
            || state.PendingEndOperationId is not null
            || state.PendingSaveOperationId is not null
            || state.PendingHistoryOperationId is not null
            || state.PendingDispositionOperationId is not null
            || state.NoContentPreviousTranscript is not null
            || state.PendingTranscriptResultOperationId is not null
            || state.PendingRetranscription is not null
            || state.PendingFailureRetry is not null;
        if (hasState)
        {
            await PersistTranscriptSegmentLocalStateAsync(context, target, state);
            return;
        }

        await DeleteTranscriptSegmentLocalStateAsync(context, target, state.SegmentIndex);
    }

    private static bool TranscriptSegmentSourceMatches(
        NoteAsrSegmentDto expected,
        NoteAsrSegmentDto current)
        => expected.Index == current.Index
            && string.Equals(expected.RecordingId, current.RecordingId, StringComparison.OrdinalIgnoreCase)
            && expected.RecordingSegment == current.RecordingSegment
            && expected.ChunkIndex == current.ChunkIndex
            && expected.SourceFileIndex == current.SourceFileIndex
            && string.Equals(expected.SourcePath, current.SourcePath, StringComparison.Ordinal)
            && string.Equals(expected.SourceSha256, current.SourceSha256, StringComparison.OrdinalIgnoreCase)
            && expected.SourceOffsetSamples == current.SourceOffsetSamples
            && expected.RecordingOffsetSamples == current.RecordingOffsetSamples
            && expected.TimelineOffsetSamples == current.TimelineOffsetSamples
            && expected.Samples == current.Samples;

    private async Task OpenTranscriptEditorAsync(
        TranscriptPlaybackTarget target,
        NoteAsrSegmentDto segment)
    {
        if (IsRecordingCaptureActive(_recording.CurrentState))
        {
            TranscriptStateText.Text = "录音过程中无法编辑转写文字。";
            return;
        }

        var key = (target.TaskId, segment.Index);
        if (!_transcriptSegmentActionsInFlight.Add(key))
        {
            return;
        }

        var gateAcquired = false;
        TranscriptEditorDialogState? dialogState = null;
        try
        {
            TranscriptStateText.Text = "正在准备片段编辑会话…";
            await _transcriptSegmentActionGate.WaitAsync();
            gateAcquired = true;
            if (!TryCaptureTranscriptMutationContext(target, out var context) || context is null)
            {
                return;
            }

            var (task, freshSegment) = await ReadFreshTranscriptSegmentAsync(target, segment.Index);
            if (!IsTranscriptMutationContextCurrent(context)
                || !TranscriptSegmentSourceMatches(segment, freshSegment))
            {
                TranscriptStateText.Text = "片段来源或登录范围已变化，请刷新后重新编辑。";
                return;
            }

            if (freshSegment.NoContentMarked)
            {
                TranscriptStateText.Text = "本片已标记为无内容，请先撤销标记再编辑原文字。";
                return;
            }

            var currentSource = _current?.ServerSource;
            if (currentSource is null)
            {
                TranscriptStateText.Text = "当前笔记来源已变化，请刷新转写后重新编辑。";
                return;
            }

            if (!_transcriptSegmentLocalStates.TryGetValue(key, out var localState))
            {
                localState = LoadTranscriptSegmentLocalStates(
                        target.TaskId,
                        [freshSegment],
                        currentSource,
                        context.AccountScope)
                    .GetValueOrDefault(key)
                    ?? new TranscriptSegmentLocalState
                    {
                        NoteId = target.SourceNoteId,
                        VersionId = target.SourceVersionId,
                        TaskId = target.TaskId,
                        SegmentIndex = segment.Index,
                    };
                _transcriptSegmentLocalStates[key] = localState;
            }

            var hasLocalTranscriptDraft = localState.DraftText is not null
                || localState.SentenceDrafts.Count != 0
                || localState.PendingSaveOperationId is not null
                || localState.SaveAccepted;
            if (freshSegment.Transcript is null
                && !freshSegment.TranscriptManuallyCleared
                && !string.Equals(freshSegment.Status, "Succeeded", StringComparison.OrdinalIgnoreCase)
                && !hasLocalTranscriptDraft)
            {
                TranscriptStateText.Text = "当前片段没有可编辑的转写文字。";
                return;
            }

            if (localState.PendingDispositionOperationId is not null)
            {
                TranscriptStateText.Text = "无内容操作待确认，请先核对原操作。";
                return;
            }

            if (localState.SaveAccepted
                && localState.PendingSaveText is { } acceptedText
                && string.Equals(freshSegment.Transcript, acceptedText, StringComparison.Ordinal))
            {
                var endedTask = await TryEndTranscriptEditSessionAsync(
                    target,
                    context,
                    task,
                    localState);
                if (endedTask is null)
                {
                    TranscriptStateText.Text = "文字已保存，结束编辑会话待确认。重试打开可继续核对。";
                    return;
                }

                await DeleteTranscriptSegmentLocalStateAsync(context, target, segment.Index);
                (task, freshSegment) = await ReadFreshTranscriptSegmentAsync(target, segment.Index);
                localState = new TranscriptSegmentLocalState
                {
                    NoteId = target.SourceNoteId,
                    VersionId = target.SourceVersionId,
                    TaskId = target.TaskId,
                    SegmentIndex = segment.Index,
                    BaseTranscript = freshSegment.Transcript ?? string.Empty,
                    DraftText = freshSegment.Transcript ?? string.Empty,
                };
            }
            else if (localState.SaveAccepted)
            {
                localState.SaveAccepted = false;
            }

            if (localState.BaseTranscript is null)
            {
                localState.BaseTranscript = freshSegment.Transcript ?? string.Empty;
            }

            if (localState.DraftText is null)
            {
                localState.DraftText = freshSegment.Transcript ?? string.Empty;
            }

            var convertedSentenceDraftsToSegmentText = false;
            if (localState.SentenceDrafts.Count != 0)
            {
                var currentSentenceIds = freshSegment.Sentences is { } currentSentences
                    ? currentSentences.Select(sentence => sentence.Id).ToHashSet(StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                var hasMissingSentenceIdentity = localState.SentenceDrafts.Keys
                    .Any(sentenceId => !currentSentenceIds.Contains(sentenceId));
                if (hasMissingSentenceIdentity)
                {
                    var hasUnsavedSentenceDraft = localState.SentenceDrafts.Values.Any(sentenceDraft =>
                        sentenceDraft.PendingSaveOperationId is not null
                        || !string.Equals(sentenceDraft.DraftText, sentenceDraft.BaseText, StringComparison.Ordinal));
                    if (hasUnsavedSentenceDraft)
                    {
                        localState.DraftText = string.Join(
                            "\n",
                            localState.SentenceDrafts.Values
                                .OrderBy(sentenceDraft => sentenceDraft.Ordinal)
                                .Select(sentenceDraft => sentenceDraft.DraftText ?? sentenceDraft.BaseText ?? string.Empty));
                        convertedSentenceDraftsToSegmentText = true;
                    }
                    else
                    {
                        localState.BaseTranscript = freshSegment.Transcript ?? string.Empty;
                        localState.DraftText = freshSegment.Transcript ?? string.Empty;
                    }

                    localState.SentenceDrafts.Clear();
                }
            }

            if (freshSegment.Sentences is { Count: > 0 } sentences
                && localState.DraftText == (freshSegment.Transcript ?? string.Empty))
            {
                foreach (var sentence in sentences)
                {
                    if (!localState.SentenceDrafts.TryGetValue(sentence.Id, out var sentenceDraft))
                    {
                        sentenceDraft = new TranscriptSentenceDraftState();
                        localState.SentenceDrafts[sentence.Id] = sentenceDraft;
                    }

                    sentenceDraft.Ordinal = sentence.Ordinal;
                    sentenceDraft.BaseText ??= sentence.Text;
                    sentenceDraft.DraftText ??= sentence.Text;
                }
            }

            var sessionTask = await EnsureTranscriptEditSessionAsync(
                target,
                context,
                task,
                freshSegment,
                localState);
            if (sessionTask is null)
            {
                return;
            }

            if (!IsTranscriptMutationContextCurrent(context))
            {
                TranscriptStateText.Text = "登录范围或笔记内容已变化，草稿已保留。";
                return;
            }

            await PersistTranscriptSegmentLocalStateAsync(context, target, localState);
            dialogState = CreateTranscriptEditorDialog(target, context, localState, freshSegment);
            if (convertedSentenceDraftsToSegmentText)
            {
                dialogState.Status.Text = "服务器句级结构已变化。原句草稿已合并为整片文字，请核对后同步。";
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                TranscriptStateText.Text = "编辑会话未建立，草稿仍保留，可重试打开。";
                Services.Logger.Warn(
                    $"Native ASR transcript editor open failed for segment {segment.Index}: {ex.GetType().Name}");
            }
        }
        finally
        {
            if (gateAcquired)
            {
                _transcriptSegmentActionGate.Release();
            }

            _transcriptSegmentActionsInFlight.Remove(key);
        }

        if (dialogState is null)
        {
            return;
        }

        await RefreshTranscriptHistoryButtonsAsync(dialogState);
        dialogState.Window.ShowDialog();
    }

    private async Task<NoteAsrTaskDto?> EnsureTranscriptEditSessionAsync(
        TranscriptPlaybackTarget target,
        TranscriptMutationContext context,
        NoteAsrTaskDto task,
        NoteAsrSegmentDto segment,
        TranscriptSegmentLocalState localState)
    {
        if (localState.PendingEndOperationId is not null && localState.EditSessionId is not null)
        {
            var ended = await TryEndTranscriptEditSessionAsync(target, context, task, localState);
            if (ended is null)
            {
                TranscriptStateText.Text = "上一次编辑会话结束待确认，请稍后重试。";
                return null;
            }

            task = ended;
        }

        if (localState.EditSessionId is { } existingSessionId)
        {
            var renewedTask = await TryRenewTranscriptEditSessionAsync(
                target,
                context,
                localState.SegmentIndex,
                existingSessionId);
            if (renewedTask is not null)
            {
                return renewedTask;
            }

            if (localState.BeginOperationId is { } existingBeginOperationId)
            {
                var replayedBeginTask = await TryBeginTranscriptEditSessionAsync(
                    target,
                    context,
                    task,
                    existingSessionId,
                    existingBeginOperationId,
                    localState);
                if (replayedBeginTask is not null)
                {
                    renewedTask = await TryRenewTranscriptEditSessionAsync(
                        target,
                        context,
                        localState.SegmentIndex,
                        existingSessionId);
                    if (renewedTask is not null)
                    {
                        return renewedTask;
                    }

                    task = replayedBeginTask;
                }
            }
        }
        else if (segment.TranscriptEditing)
        {
            TranscriptStateText.Text = "本片正在其他编辑会话中修改，请稍后重试。";
            return null;
        }

        var sessionId = Guid.NewGuid();
        var beginOperationId = Guid.NewGuid();
        localState.EditSessionId = sessionId;
        localState.BeginOperationId = beginOperationId;
        localState.PendingEndOperationId = null;
        if (localState.PendingSaveOperationId is not null
            && localState.PendingSaveSessionId != sessionId)
        {
            localState.PendingSaveOperationId = null;
            localState.PendingSaveSessionId = null;
            localState.PendingSaveText = null;
            localState.SaveAccepted = false;
        }

        var beginTask = await TryBeginTranscriptEditSessionAsync(
            target,
            context,
            task,
            sessionId,
            beginOperationId,
            localState);
        if (beginTask is null)
        {
            TranscriptStateText.Text = "编辑会话暂不可用，草稿已保留，可重试打开。";
        }

        return beginTask;
    }

    private async Task<NoteAsrTaskDto?> TryRenewTranscriptEditSessionAsync(
        TranscriptPlaybackTarget target,
        TranscriptMutationContext context,
        int segmentIndex,
        Guid sessionId)
    {
        if (!IsTranscriptMutationContextCurrent(context))
        {
            return null;
        }

        try
        {
            var response = await _api.RenewNoteAsrTranscriptEditAsync(
                target.TaskId,
                segmentIndex,
                sessionId);
            if (response is not { Code: 0, Data: { } task })
            {
                return null;
            }

            RequireTranscriptTaskIdentity(task, target.TaskId, target.SourceNoteId, target.SourceVersionId);
            return task;
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                Services.Logger.Warn(
                    $"Native ASR transcript session renewal failed: {ex.GetType().Name}");
            }

            return null;
        }
    }

    private async Task<NoteAsrTaskDto?> TryBeginTranscriptEditSessionAsync(
        TranscriptPlaybackTarget target,
        TranscriptMutationContext context,
        NoteAsrTaskDto task,
        Guid sessionId,
        Guid operationId,
        TranscriptSegmentLocalState localState)
    {
        if (!IsTranscriptMutationContextCurrent(context))
        {
            return null;
        }

        localState.EditSessionId = sessionId;
        localState.BeginOperationId = operationId;
        await PersistTranscriptSegmentLocalStateAsync(context, target, localState);
        var request = new NoteAsrTranscriptEditSessionRequest
        {
            ExpectedRevision = task.Revision,
            ExpectedUserId = context.AccountId.ToString("D"),
            OperationId = operationId.ToString("D"),
            SessionId = sessionId.ToString("D"),
        };
        var response = await _api.BeginNoteAsrTranscriptEditAsync(
            target.TaskId,
            localState.SegmentIndex,
            request);
        if (response is not { Code: 0, Data: { } updatedTask })
        {
            TranscriptStateText.Text = response?.Message ?? "服务器未确认编辑会话。";
            return null;
        }

        RequireTranscriptTaskIdentity(
            updatedTask,
            target.TaskId,
            target.SourceNoteId,
            target.SourceVersionId);
        return updatedTask;
    }

    private async Task<NoteAsrTaskDto?> TryEndTranscriptEditSessionAsync(
        TranscriptPlaybackTarget target,
        TranscriptMutationContext context,
        NoteAsrTaskDto task,
        TranscriptSegmentLocalState localState)
    {
        if (localState.EditSessionId is not { } sessionId
            || !IsTranscriptMutationContextCurrent(context))
        {
            return null;
        }

        localState.PendingEndOperationId ??= Guid.NewGuid();
        await PersistTranscriptSegmentLocalStateAsync(context, target, localState);
        var request = new NoteAsrTranscriptEditSessionRequest
        {
            ExpectedRevision = task.Revision,
            ExpectedUserId = context.AccountId.ToString("D"),
            OperationId = localState.PendingEndOperationId.Value.ToString("D"),
            SessionId = sessionId.ToString("D"),
        };
        try
        {
            var response = await _api.EndNoteAsrTranscriptEditAsync(
                target.TaskId,
                localState.SegmentIndex,
                request);
            if (response is not { Code: 0, Data: { } updatedTask })
            {
                return null;
            }

            RequireTranscriptTaskIdentity(
                updatedTask,
                target.TaskId,
                target.SourceNoteId,
                target.SourceVersionId);
            var beginOperationId = localState.BeginOperationId;
            var endOperationId = localState.PendingEndOperationId;
            localState.EditSessionId = null;
            localState.BeginOperationId = null;
            localState.PendingEndOperationId = null;
            try
            {
                await PersistOrDeleteTranscriptSegmentLocalStateAsync(context, target, localState);
            }
            catch
            {
                localState.EditSessionId = sessionId;
                localState.BeginOperationId = beginOperationId;
                localState.PendingEndOperationId = endOperationId;
                throw;
            }
            return updatedTask;
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                Services.Logger.Warn(
                    $"Native ASR transcript session end failed: {ex.GetType().Name}");
            }

            return null;
        }
    }

    private TranscriptEditorDialogState CreateTranscriptEditorDialog(
        TranscriptPlaybackTarget target,
        TranscriptMutationContext context,
        TranscriptSegmentLocalState localState,
        NoteAsrSegmentDto segment)
    {
        var editorWindow = new Window
        {
            Title = $"编辑转写片段 {localState.SegmentIndex + 1}",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 720,
            Height = 500,
            MinWidth = 520,
            MinHeight = 360,
            ResizeMode = ResizeMode.CanResize,
            ShowInTaskbar = false,
        };
        var layout = new Grid { Margin = new Thickness(16) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var instructions = new TextBlock
        {
            Text = "文字编辑只作用于当前录音片段，服务器当前文字会保留为编辑前版本。撤销和重做按同篇笔记的编辑历史执行，可能影响其他转写片段或笔记材料。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        Grid.SetRow(instructions, 0);
        layout.Children.Add(instructions);

        var editor = new TextBox
        {
            Text = localState.DraftText ?? string.Empty,
            IsReadOnly = localState.SaveAccepted || localState.PendingSaveOperationId is not null,
            MaxLength = 2_000_000,
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(9),
            BorderBrush = TryFindResource("PimBorderBrush") as Brush,
            Background = TryFindResource("PimSurfaceBrush") as Brush,
            Foreground = TryFindResource("PimTextBrush") as Brush,
        };
        var sentenceEditors = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        var usesSentenceEditors = segment.Sentences is { Count: > 0 }
            && localState.DraftText == (segment.Transcript ?? string.Empty);
        if (usesSentenceEditors)
        {
            editor.Visibility = Visibility.Collapsed;
            var sentenceRows = new StackPanel { Margin = new Thickness(0, 2, 8, 2) };
            foreach (var sentence in segment.Sentences!)
            {
                var sentenceDraft = localState.SentenceDrafts[sentence.Id];
                var speaker = string.IsNullOrWhiteSpace(sentence.SpeakerName)
                    ? "未标记说话人"
                    : sentence.SpeakerName;
                var timeLabel = $"{TimeSpan.FromSeconds(sentence.StartSeconds):mm\\:ss}–"
                    + $"{TimeSpan.FromSeconds(sentence.EndSeconds):mm\\:ss} · {speaker}";
                sentenceRows.Children.Add(new TextBlock
                {
                    Text = timeLabel,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 4, 0, 3),
                });
                var sentenceEditor = new TextBox
                {
                    Text = sentenceDraft.DraftText ?? sentence.Text,
                    MaxLength = 500_000,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    MinHeight = 54,
                    Padding = new Thickness(8),
                    Margin = new Thickness(0, 0, 0, 8),
                    BorderBrush = TryFindResource("PimBorderBrush") as Brush,
                    Background = TryFindResource("PimSurfaceBrush") as Brush,
                    Foreground = TryFindResource("PimTextBrush") as Brush,
                };
                sentenceEditors[sentence.Id] = sentenceEditor;
                sentenceRows.Children.Add(sentenceEditor);
            }

            var sentenceScroll = new ScrollViewer
            {
                Content = sentenceRows,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            Grid.SetRow(sentenceScroll, 1);
            layout.Children.Add(sentenceScroll);
            layout.Children.Add(editor);
        }
        else
        {
            Grid.SetRow(editor, 1);
            layout.Children.Add(editor);
        }

        var status = new TextBlock
        {
            Text = localState.PendingSaveOperationId is null
                ? "输入停顿后自动同步。未确认内容保存在本机，可重试。"
                : "上次保存未确认，重试会核对同一请求。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 8),
        };
        Grid.SetRow(status, 2);
        layout.Children.Add(status);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var undoButton = new Button
        {
            Content = "撤销笔记修改",
            MinWidth = 74,
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(10, 4, 10, 4),
            ToolTip = "撤销同篇笔记的上一项编辑，可能影响其他转写片段或笔记材料。",
            IsEnabled = false,
        };
        var redoButton = new Button
        {
            Content = "重做笔记修改",
            MinWidth = 74,
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(10, 4, 10, 4),
            ToolTip = "重做同篇笔记的下一项编辑，可能影响其他转写片段或笔记材料。",
            IsEnabled = false,
        };
        var cancelButton = new Button
        {
            Content = "关闭并保留草稿",
            MinWidth = 130,
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(10, 4, 10, 4),
        };
        var saveButton = new Button
        {
            Content = localState.PendingSaveOperationId is null ? "立即同步" : "核对上次保存",
            MinWidth = 120,
            Padding = new Thickness(10, 4, 10, 4),
        };
        if (TryFindResource("PimSecondaryButton") is Style secondaryStyle)
        {
            cancelButton.Style = secondaryStyle;
        }

        if (TryFindResource("PimPrimaryButton") is Style primaryStyle)
        {
            saveButton.Style = primaryStyle;
        }

        buttons.Children.Add(undoButton);
        buttons.Children.Add(redoButton);
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(saveButton);
        Grid.SetRow(buttons, 3);
        layout.Children.Add(buttons);
        editorWindow.Content = layout;

        var draftTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        var dialogState = new TranscriptEditorDialogState
        {
            Window = editorWindow,
            Editor = editor,
            Status = status,
            SaveButton = saveButton,
            UndoButton = undoButton,
            RedoButton = redoButton,
            CancelButton = cancelButton,
            DraftTimer = draftTimer,
            Target = target,
            Context = context,
            LocalState = localState,
            SentenceEditors = sentenceEditors,
        };
        void StartDraftTimer()
        {
            draftTimer.Stop();
            draftTimer.Start();
        }

        editor.TextChanged += (_, _) =>
        {
            if (sentenceEditors.Count != 0)
            {
                return;
            }

            localState.DraftText = editor.Text;
            StartDraftTimer();
        };
        foreach (var (sentenceId, sentenceEditor) in sentenceEditors)
        {
            sentenceEditor.TextChanged += (_, _) =>
            {
                localState.SentenceDrafts[sentenceId].DraftText = sentenceEditor.Text;
                StartDraftTimer();
            };
        }

        foreach (var inputEditor in sentenceEditors.Values.Append(editor))
        {
            System.Windows.Input.TextCompositionManager.AddTextInputStartHandler(
                inputEditor,
                (_, _) => dialogState.IsComposing = true);
            System.Windows.Input.TextCompositionManager.AddTextInputHandler(
                inputEditor,
                (_, _) =>
                {
                    dialogState.IsComposing = false;
                    StartDraftTimer();
                });
        }

        draftTimer.Tick += async (_, _) =>
        {
            draftTimer.Stop();
            if (!editorWindow.IsVisible)
            {
                return;
            }

            if (dialogState.IsComposing || dialogState.Busy)
            {
                StartDraftTimer();
                return;
            }

            try
            {
                await PersistTranscriptSegmentLocalStateAsync(
                    dialogState.Context,
                    target,
                    localState);
                if (sentenceEditors.Count == 0)
                {
                    await SaveTranscriptEditorAsync(dialogState, closeAfterSave: false);
                }
                else
                {
                    await SaveTranscriptSentenceDraftsAsync(dialogState, closeAfterSave: false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                status.Text = "本机草稿或服务器同步暂未完成，内容已留在编辑框，可重试。";
            }
        };
        saveButton.Click += async (_, _) => await SaveTranscriptEditorAsync(dialogState);
        undoButton.Click += async (_, _) => await ApplyTranscriptHistoryAsync(dialogState, redo: false);
        redoButton.Click += async (_, _) => await ApplyTranscriptHistoryAsync(dialogState, redo: true);
        cancelButton.Click += async (_, _) => await CloseTranscriptEditorAsync(dialogState);
        editorWindow.Closing += (_, args) =>
        {
            if (dialogState.AllowClose)
            {
                return;
            }

            args.Cancel = true;
            if (!dialogState.Busy && !dialogState.CloseInFlight)
            {
                _ = CloseTranscriptEditorAsync(dialogState);
            }
        };
        return dialogState;
    }

    private async Task SaveTranscriptSentenceDraftsAsync(
        TranscriptEditorDialogState dialogState,
        bool closeAfterSave)
    {
        if (dialogState.Busy)
        {
            return;
        }

        if (dialogState.LocalState.PendingHistoryOperationId is not null)
        {
            dialogState.Status.Text = "编辑历史操作待确认，请先核对撤销或重做结果。";
            return;
        }

        dialogState.Busy = true;
        dialogState.DraftTimer.Stop();
        dialogState.SaveButton.IsEnabled = false;
        dialogState.CancelButton.IsEnabled = false;
        dialogState.Status.Text = "正在同步句子修改，所有句子身份、时间和说话人保持不变。";
        try
        {
            if (!TryCaptureTranscriptMutationContext(dialogState.Target, out var context) || context is null)
            {
                dialogState.Status.Text = "登录范围或笔记内容已变化，句子草稿已保留。";
                return;
            }

            dialogState.Context = context;
            var (task, segment) = await ReadFreshTranscriptSegmentAsync(
                dialogState.Target,
                dialogState.LocalState.SegmentIndex);
            if (!IsTranscriptMutationContextCurrent(context) || segment.NoContentMarked)
            {
                dialogState.Status.Text = "本片状态或登录范围已变化，句子草稿已保留。";
                return;
            }

            if (segment.Sentences is not { Count: > 0 } serverSentences)
            {
                dialogState.Status.Text = "服务器句级结构已变化。草稿仍保留，请刷新后按整片方式核对。";
                return;
            }

            foreach (var (sentenceId, sentenceEditor) in dialogState.SentenceEditors)
            {
                if (dialogState.LocalState.SentenceDrafts.TryGetValue(sentenceId, out var sentenceDraft))
                {
                    sentenceDraft.DraftText = sentenceEditor.Text;
                }
            }

            var localState = dialogState.LocalState;
            var sessionTask = await EnsureTranscriptEditSessionAsync(
                dialogState.Target,
                context,
                task,
                segment,
                localState);
            if (sessionTask is null || localState.EditSessionId is not { } sessionId)
            {
                dialogState.Status.Text = "编辑会话暂不可用，句子草稿已保留，可重试。";
                return;
            }

            var currentTask = sessionTask;
            foreach (var (sentenceId, sentenceEditor) in dialogState.SentenceEditors)
            {
                var sentenceDraft = localState.SentenceDrafts[sentenceId];
                var serverSentence = serverSentences.SingleOrDefault(item =>
                    string.Equals(item.Id, sentenceId, StringComparison.Ordinal));
                if (serverSentence is null)
                {
                    dialogState.Status.Text = "有句子身份已变化，草稿保留。刷新后可按整片文字继续编辑。";
                    return;
                }

                sentenceDraft.DraftText = sentenceEditor.Text;
                if (sentenceDraft.PendingSaveOperationId is { } pendingOperationId
                    && sentenceDraft.PendingSaveText is { } pendingText)
                {
                    if (string.Equals(serverSentence.Text, pendingText, StringComparison.Ordinal))
                    {
                        sentenceDraft.BaseText = pendingText;
                        sentenceDraft.PendingSaveOperationId = null;
                        sentenceDraft.PendingSaveSessionId = null;
                        sentenceDraft.PendingSaveText = null;
                    }
                    else if (!string.Equals(serverSentence.Text, sentenceDraft.BaseText, StringComparison.Ordinal))
                    {
                        dialogState.Status.Text = "服务器句子已变化。当前草稿保留，请核对后重试。";
                        return;
                    }
                    else
                    {
                        _ = pendingOperationId;
                    }
                }

                if (sentenceDraft.PendingSaveOperationId is null
                    && string.Equals(sentenceDraft.DraftText, sentenceDraft.BaseText, StringComparison.Ordinal))
                {
                    continue;
                }

                if (sentenceDraft.PendingSaveOperationId is null
                    && !string.Equals(serverSentence.Text, sentenceDraft.BaseText, StringComparison.Ordinal))
                {
                    if (string.Equals(serverSentence.Text, sentenceDraft.DraftText, StringComparison.Ordinal))
                    {
                        sentenceDraft.BaseText = serverSentence.Text;
                        continue;
                    }

                    dialogState.Status.Text = "服务器句子已变化。当前草稿保留，请核对后重试。";
                    return;
                }

                var operationId = sentenceDraft.PendingSaveOperationId ?? Guid.NewGuid();
                var operationSessionId = sentenceDraft.PendingSaveSessionId ?? sessionId;
                var text = sentenceDraft.PendingSaveText ?? sentenceDraft.DraftText ?? string.Empty;
                sentenceDraft.PendingSaveOperationId = operationId;
                sentenceDraft.PendingSaveSessionId = operationSessionId;
                sentenceDraft.PendingSaveText = text;
                await PersistTranscriptSegmentLocalStateAsync(context, dialogState.Target, localState);

                var request = new NoteAsrSegmentSentenceRequest
                {
                    EditSessionId = operationSessionId.ToString("D"),
                    ExpectedRevision = currentTask.Revision,
                    ExpectedUserId = context.AccountId.ToString("D"),
                    OperationId = operationId.ToString("D"),
                    Text = text,
                };
                var response = await _api.SaveNoteAsrSegmentSentenceAsync(
                    dialogState.Target.TaskId,
                    localState.SegmentIndex,
                    sentenceId,
                    request);
                if (response is not { Code: 0, Data: { } savedTask })
                {
                    if (response is { Code: 40901 })
                    {
                        sentenceDraft.PendingSaveOperationId = null;
                        sentenceDraft.PendingSaveSessionId = null;
                        sentenceDraft.PendingSaveText = null;
                        await PersistTranscriptSegmentLocalStateAsync(
                            context,
                            dialogState.Target,
                            localState);
                        dialogState.Status.Text = "编辑会话或服务器句子已变化。草稿已保留，重试会核对当前状态。";
                        return;
                    }

                    dialogState.Status.Text = response?.Message
                        ?? "句子保存回执未确认。草稿保留，可使用同一请求重试。";
                    return;
                }

                currentTask = RequireTranscriptTaskResponse(
                    response,
                    dialogState.Target.TaskId,
                    dialogState.Target.SourceNoteId,
                    dialogState.Target.SourceVersionId);
                sentenceDraft.BaseText = text;
                sentenceDraft.PendingSaveOperationId = null;
                sentenceDraft.PendingSaveSessionId = null;
                sentenceDraft.PendingSaveText = null;
            }

            await PersistOrDeleteTranscriptSegmentLocalStateAsync(context, dialogState.Target, localState);
            TranscriptStateText.Text = $"已同步片段 {localState.SegmentIndex + 1} 的句子修改。";
            RefreshTranscriptAfterMutation(dialogState.Target);
            dialogState.Status.Text = "已同步。继续编辑会在下一次停顿后保存。";

            var hasDirtySentences = localState.SentenceDrafts.Values.Any(sentenceDraft =>
                sentenceDraft.PendingSaveOperationId is not null
                || !string.Equals(sentenceDraft.DraftText, sentenceDraft.BaseText, StringComparison.Ordinal));
            if (!closeAfterSave || hasDirtySentences)
            {
                if (hasDirtySentences
                    && localState.SentenceDrafts.Values.All(sentenceDraft =>
                        sentenceDraft.PendingSaveOperationId is null))
                {
                    dialogState.DraftTimer.Stop();
                    dialogState.DraftTimer.Start();
                }

                if (closeAfterSave && hasDirtySentences)
                {
                    dialogState.Status.Text = "当前请求已确认，更新的句子输入仍保留并继续同步。";
                }

                return;
            }

            var endedTask = await TryEndTranscriptEditSessionAsync(
                dialogState.Target,
                context,
                currentTask,
                localState);
            if (endedTask is null)
            {
                dialogState.Status.Text = "句子已保存，结束编辑会话未确认，可重试。";
                return;
            }

            await DeleteTranscriptSegmentLocalStateAsync(context, dialogState.Target, localState.SegmentIndex);
            CloseTranscriptEditorAfterSave(dialogState);
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                dialogState.Status.Text = "句子同步未确认，草稿和服务器文字均已保留，可重试。";
                Services.Logger.Warn(
                    $"Native ASR sentence save failed for segment {dialogState.LocalState.SegmentIndex}: {ex.GetType().Name}");
            }
        }
        finally
        {
            dialogState.Busy = false;
            if (!dialogState.AllowClose && dialogState.Window.IsVisible)
            {
                dialogState.SaveButton.IsEnabled = true;
                dialogState.CancelButton.IsEnabled = true;
                dialogState.SaveButton.Content = dialogState.LocalState.SentenceDrafts.Values.Any(sentenceDraft =>
                    sentenceDraft.PendingSaveOperationId is not null)
                    ? "核对上次保存"
                    : "立即同步";
            }
        }
    }

    private async Task RefreshTranscriptHistoryButtonsAsync(TranscriptEditorDialogState dialogState)
    {
        var localState = dialogState.LocalState;
        var hasPendingOperation = localState.PendingHistoryOperationId is not null;
        try
        {
            var response = await _api.GetNoteAsrTranscriptHistoryAsync(dialogState.Target.TaskId);
            if (response is not { Code: 0, Data: { } history })
            {
                dialogState.UndoButton.IsEnabled = hasPendingOperation && !localState.PendingHistoryIsRedo;
                dialogState.RedoButton.IsEnabled = hasPendingOperation && localState.PendingHistoryIsRedo;
                if (!hasPendingOperation)
                {
                    dialogState.Status.Text = response?.Message ?? "编辑历史暂不可用，可稍后重试。";
                }

                return;
            }

            var hasPendingUndo = hasPendingOperation && !localState.PendingHistoryIsRedo;
            var hasPendingRedo = hasPendingOperation && localState.PendingHistoryIsRedo;
            dialogState.UndoButton.Content = hasPendingUndo ? "核对撤销" : "撤销";
            dialogState.RedoButton.Content = hasPendingRedo ? "核对重做" : "重做";
            dialogState.UndoButton.IsEnabled = !dialogState.Busy && (hasPendingUndo || !hasPendingRedo && history.CanUndo);
            dialogState.RedoButton.IsEnabled = !dialogState.Busy && (hasPendingRedo || !hasPendingUndo && history.CanRedo);
        }
        catch (Exception ex)
        {
            dialogState.UndoButton.IsEnabled = hasPendingOperation && !localState.PendingHistoryIsRedo;
            dialogState.RedoButton.IsEnabled = hasPendingOperation && localState.PendingHistoryIsRedo;
            if (!hasPendingOperation)
            {
                dialogState.Status.Text = "编辑历史暂不可用，可稍后重试。";
            }

            if (ex is not OperationCanceledException)
            {
                Services.Logger.Warn(
                    $"Native ASR transcript history read failed for segment {localState.SegmentIndex}: {ex.GetType().Name}");
            }
        }
    }

    private async Task ApplyTranscriptHistoryAsync(TranscriptEditorDialogState dialogState, bool redo)
    {
        if (dialogState.Busy)
        {
            return;
        }

        var localState = dialogState.LocalState;
        if (localState.PendingHistoryOperationId is not null
            && localState.PendingHistoryIsRedo != redo)
        {
            dialogState.Status.Text = localState.PendingHistoryIsRedo
                ? "上一次重做待确认，请先核对该操作。"
                : "上一次撤销待确认，请先核对该操作。";
            return;
        }

        if (HasUnsavedTranscriptDraft(localState))
        {
            await SaveTranscriptEditorAsync(dialogState, closeAfterSave: false);
            if (HasUnsavedTranscriptDraft(localState))
            {
                dialogState.Status.Text = "转写草稿尚未同步，撤销或重做已暂停。请先核对保存状态。";
                return;
            }
        }

        if (!TryCaptureTranscriptMutationContext(dialogState.Target, out var context) || context is null)
        {
            dialogState.Status.Text = "登录范围或笔记内容已变化，历史操作未提交。";
            return;
        }

        dialogState.Busy = true;
        dialogState.DraftTimer.Stop();
        dialogState.SaveButton.IsEnabled = false;
        dialogState.UndoButton.IsEnabled = false;
        dialogState.RedoButton.IsEnabled = false;
        dialogState.CancelButton.IsEnabled = false;
        dialogState.Editor.IsReadOnly = true;
        foreach (var sentenceEditor in dialogState.SentenceEditors.Values)
        {
            sentenceEditor.IsReadOnly = true;
        }

        dialogState.Status.Text = redo ? "正在重做同篇笔记的下一项修改…" : "正在撤销同篇笔记的上一项修改…";
        Guid? confirmedOperationId = null;
        string? confirmedHistoryRevision = null;
        var historyOperationConfirmed = false;
        var confirmedStatePersisted = false;
        try
        {
            dialogState.Context = context;
            string expectedHistoryRevision;
            if (localState.PendingHistoryOperationId is null)
            {
                var historyResponse = await _api.GetNoteAsrTranscriptHistoryAsync(dialogState.Target.TaskId);
                if (historyResponse is not { Code: 0, Data: { } history })
                {
                    dialogState.Status.Text = historyResponse?.Message ?? "无法读取当前编辑历史，请重试。";
                    return;
                }

                if (redo ? !history.CanRedo : !history.CanUndo)
                {
                    dialogState.Status.Text = redo ? "当前没有可重做的修改。" : "当前没有可撤销的修改。";
                    return;
                }

                expectedHistoryRevision = history.Revision;
                localState.PendingHistoryOperationId = Guid.NewGuid();
                localState.PendingHistoryRevision = expectedHistoryRevision;
                localState.PendingHistoryIsRedo = redo;
            }
            else
            {
                expectedHistoryRevision = localState.PendingHistoryRevision ?? string.Empty;
                if (!Guid.TryParse(expectedHistoryRevision, out var pendingRevision)
                    || pendingRevision == Guid.Empty)
                {
                    dialogState.Status.Text = "待确认的历史版本无效。请关闭并重新打开编辑窗核对。";
                    return;
                }
            }

            await PersistTranscriptSegmentLocalStateAsync(context, dialogState.Target, localState);
            if (!IsTranscriptMutationContextCurrent(context))
            {
                dialogState.Status.Text = "登录范围或笔记内容已变化，历史操作待核对。";
                return;
            }

            var request = new NoteAsrTranscriptHistoryOperationRequest
            {
                ExpectedHistoryRevision = expectedHistoryRevision,
                ExpectedUserId = context.AccountId.ToString("D"),
                OperationId = localState.PendingHistoryOperationId!.Value.ToString("D"),
            };
            var response = redo
                ? await _api.RedoNoteAsrTranscriptHistoryAsync(dialogState.Target.TaskId, request)
                : await _api.UndoNoteAsrTranscriptHistoryAsync(dialogState.Target.TaskId, request);
            if (response is not { Code: 0, Data: { } updatedHistory })
            {
                dialogState.Status.Text = response?.Message ?? "历史操作回执未确认，可核对同一操作。";
                if (response is { Code: 40901 })
                {
                    localState.PendingHistoryOperationId = null;
                    localState.PendingHistoryRevision = null;
                    localState.PendingHistoryIsRedo = false;
                    await PersistOrDeleteTranscriptSegmentLocalStateAsync(context, dialogState.Target, localState);
                }

                return;
            }

            confirmedOperationId = localState.PendingHistoryOperationId;
            confirmedHistoryRevision = localState.PendingHistoryRevision;
            historyOperationConfirmed = true;

            var (task, segment) = await ReadFreshTranscriptSegmentAsync(
                dialogState.Target,
                localState.SegmentIndex);
            if (!IsTranscriptMutationContextCurrent(context))
            {
                dialogState.Status.Text = "历史操作已确认，登录范围或笔记来源已变化，请刷新查看。";
                return;
            }

            RequireTranscriptTaskIdentity(
                task,
                dialogState.Target.TaskId,
                dialogState.Target.SourceNoteId,
                dialogState.Target.SourceVersionId);
            localState.PendingHistoryOperationId = null;
            localState.PendingHistoryRevision = null;
            localState.PendingHistoryIsRedo = false;
            localState.BaseTranscript = segment.Transcript ?? string.Empty;
            localState.DraftText = segment.Transcript ?? string.Empty;
            localState.PendingSaveOperationId = null;
            localState.PendingSaveSessionId = null;
            localState.PendingSaveText = null;
            localState.SaveAccepted = false;
            localState.SentenceDrafts.Clear();
            if (segment.Sentences is { Count: > 0 } sentences)
            {
                foreach (var sentence in sentences)
                {
                    localState.SentenceDrafts[sentence.Id] = new TranscriptSentenceDraftState
                    {
                        Ordinal = sentence.Ordinal,
                        BaseText = sentence.Text,
                        DraftText = sentence.Text,
                    };
                }
            }

            dialogState.Editor.Text = segment.Transcript ?? string.Empty;
            var sentenceLayoutMatches = dialogState.SentenceEditors.Count == 0
                ? segment.Sentences is not { Count: > 0 }
                : segment.Sentences is { } restoredSentences
                    && restoredSentences.Count == dialogState.SentenceEditors.Count
                    && restoredSentences.All(sentence => dialogState.SentenceEditors.ContainsKey(sentence.Id));
            if (sentenceLayoutMatches && segment.Sentences is { Count: > 0 } matchingSentences)
            {
                foreach (var sentence in matchingSentences)
                {
                    dialogState.SentenceEditors[sentence.Id].Text = sentence.Text;
                }
            }

            await PersistTranscriptSegmentLocalStateAsync(context, dialogState.Target, localState);
            confirmedStatePersisted = true;
            TranscriptStateText.Text = redo
                ? "已重做同篇笔记的下一项编辑。"
                : "已撤销同篇笔记的上一项编辑。";
            dialogState.Status.Text = redo ? "重做已同步。" : "撤销已同步。";
            RefreshTranscriptAfterMutation(dialogState.Target);
            if (!sentenceLayoutMatches)
            {
                dialogState.AllowClose = true;
                dialogState.DraftTimer.Stop();
                dialogState.Window.DialogResult = true;
                return;
            }

            _ = updatedHistory;
            await RefreshTranscriptHistoryButtonsAsync(dialogState);
        }
        catch (Exception ex)
        {
            if (historyOperationConfirmed
                && !confirmedStatePersisted
                && confirmedOperationId is { } operationId)
            {
                localState.PendingHistoryOperationId = operationId;
                localState.PendingHistoryRevision = confirmedHistoryRevision;
                localState.PendingHistoryIsRedo = redo;
            }

            if (!_closed)
            {
                dialogState.Status.Text = "历史操作未确认，可使用同一操作重试核对。";
                Services.Logger.Warn(
                    $"Native ASR transcript history action failed for segment {localState.SegmentIndex}: {ex.GetType().Name}");
            }
        }
        finally
        {
            dialogState.Busy = false;
            if (!dialogState.AllowClose && dialogState.Window.IsVisible)
            {
                dialogState.SaveButton.IsEnabled = true;
                dialogState.CancelButton.IsEnabled = true;
                dialogState.Editor.IsReadOnly = false;
                foreach (var sentenceEditor in dialogState.SentenceEditors.Values)
                {
                    sentenceEditor.IsReadOnly = false;
                }

                await RefreshTranscriptHistoryButtonsAsync(dialogState);
            }
        }
    }

    private async Task SaveTranscriptEditorAsync(
        TranscriptEditorDialogState dialogState,
        bool closeAfterSave = true)
    {
        if (dialogState.SentenceEditors.Count != 0)
        {
            await SaveTranscriptSentenceDraftsAsync(dialogState, closeAfterSave);
            return;
        }

        if (dialogState.Busy)
        {
            return;
        }

        if (dialogState.LocalState.PendingHistoryOperationId is not null)
        {
            dialogState.Status.Text = "编辑历史操作待确认，请先核对撤销或重做结果。";
            return;
        }

        dialogState.Busy = true;
        dialogState.DraftTimer.Stop();
        dialogState.Editor.IsReadOnly = closeAfterSave;
        dialogState.SaveButton.IsEnabled = false;
        dialogState.CancelButton.IsEnabled = false;
        dialogState.Status.Text = "正在同步当前片段文字。";
        try
        {
            if (!TryCaptureTranscriptMutationContext(dialogState.Target, out var context) || context is null)
            {
                dialogState.Status.Text = "登录范围或笔记内容已变化，草稿已保留。";
                return;
            }

            dialogState.Context = context;
            var localState = dialogState.LocalState;
            var currentDraftText = dialogState.Editor.Text;
            var text = localState.PendingSaveOperationId is not null
                    && localState.PendingSaveText is { } pendingText
                ? pendingText
                : currentDraftText;
            if (!string.IsNullOrWhiteSpace(localState.BaseTranscript)
                && string.IsNullOrWhiteSpace(text)
                && !_confirm(
                    "保存空文字会把本片转写标记为手动清空，自动重转不会覆盖此决定。确认保存吗？",
                    "保存空文字",
                    MessageBoxImage.Warning))
            {
                dialogState.Status.Text = "已取消保存，草稿仍保留在本机。";
                return;
            }

            var (task, freshSegment) = await ReadFreshTranscriptSegmentAsync(
                dialogState.Target,
                dialogState.LocalState.SegmentIndex);
            if (!IsTranscriptMutationContextCurrent(context)
                || freshSegment.NoContentMarked)
            {
                dialogState.Status.Text = "本片状态或登录范围已变化，草稿已保留。";
                return;
            }

            if (localState.SaveAccepted
                && localState.PendingSaveText is { } acceptedText
                && string.Equals(freshSegment.Transcript, acceptedText, StringComparison.Ordinal))
            {
                if (!closeAfterSave)
                {
                    localState.BaseTranscript = acceptedText;
                    localState.DraftText = currentDraftText;
                    localState.PendingSaveOperationId = null;
                    localState.PendingSaveSessionId = null;
                    localState.PendingSaveText = null;
                    localState.SaveAccepted = false;
                    await PersistTranscriptSegmentLocalStateAsync(context, dialogState.Target, localState);
                    dialogState.Status.Text = string.Equals(currentDraftText, acceptedText, StringComparison.Ordinal)
                        ? "已同步。继续编辑会在下一次停顿后保存。"
                        : "上次修改已同步，更新后的输入将在下一次停顿后继续同步。";
                    RefreshTranscriptAfterMutation(dialogState.Target);
                    if (!string.Equals(currentDraftText, acceptedText, StringComparison.Ordinal))
                    {
                        dialogState.DraftTimer.Start();
                    }

                    return;
                }

                var endedTask = await TryEndTranscriptEditSessionAsync(
                    dialogState.Target,
                    context,
                    task,
                    localState);
                if (endedTask is null)
                {
                    dialogState.Status.Text = "文字已保存，结束编辑会话未确认。可重试本按钮。";
                    return;
                }

                await DeleteTranscriptSegmentLocalStateAsync(
                    context,
                    dialogState.Target,
                    localState.SegmentIndex);
                TranscriptStateText.Text = $"已保存片段 {localState.SegmentIndex + 1} 的手动修订。";
                RefreshTranscriptAfterMutation(dialogState.Target);
                CloseTranscriptEditorAfterSave(dialogState);
                return;
            }

            var pendingTextIsCurrent = localState.PendingSaveText is { } confirmedText
                && string.Equals(freshSegment.Transcript, confirmedText, StringComparison.Ordinal);
            var serverTextChanged = !string.Equals(
                localState.BaseTranscript,
                freshSegment.Transcript,
                StringComparison.Ordinal);
            if (serverTextChanged
                && !pendingTextIsCurrent
                && !_confirm(
                    "服务器当前文字已变化。本机草稿会覆盖服务器当前片段文字，确认继续吗？",
                    "确认覆盖当前片段文字",
                    MessageBoxImage.Warning))
            {
                if (localState.SaveAccepted)
                {
                    localState.SaveAccepted = false;
                    dialogState.Editor.IsReadOnly = false;
                }

                dialogState.Status.Text = "服务器文字已变化，本机草稿仍保留。";
                return;
            }

            if (serverTextChanged && !pendingTextIsCurrent)
            {
                localState.BaseTranscript = freshSegment.Transcript;
                localState.PendingSaveOperationId = null;
                localState.PendingSaveSessionId = null;
                localState.PendingSaveText = null;
                localState.SaveAccepted = false;
                text = currentDraftText;
                dialogState.Editor.IsReadOnly = false;
            }

            var hasPendingSaveForCurrentText = localState.PendingSaveOperationId is not null
                && localState.PendingSaveSessionId is { } pendingSessionId
                && string.Equals(localState.PendingSaveText, text, StringComparison.Ordinal);
            NoteAsrTaskDto? activeSessionTask;
            Guid sessionId;
            if (hasPendingSaveForCurrentText)
            {
                activeSessionTask = task;
                sessionId = localState.PendingSaveSessionId!.Value;
            }
            else
            {
                activeSessionTask = await EnsureTranscriptEditSessionAsync(
                    dialogState.Target,
                    context,
                    task,
                    freshSegment,
                    localState);
                if (activeSessionTask is null || localState.EditSessionId is not { } activeSessionId)
                {
                    dialogState.Status.Text = "编辑会话已过期或暂不可用，草稿已保留。关闭后重新打开可恢复会话。";
                    return;
                }

                sessionId = activeSessionId;
            }

            if (localState.PendingSaveOperationId is null
                || !string.Equals(localState.PendingSaveText, text, StringComparison.Ordinal)
                || localState.PendingSaveSessionId != sessionId)
            {
                localState.PendingSaveOperationId = Guid.NewGuid();
                localState.PendingSaveSessionId = sessionId;
                localState.PendingSaveText = text;
                localState.SaveAccepted = false;
            }

            localState.DraftText = text;
            await PersistTranscriptSegmentLocalStateAsync(context, dialogState.Target, localState);
            var request = new NoteAsrSegmentTranscriptRequest
            {
                EditSessionId = sessionId.ToString("D"),
                ExpectedRevision = activeSessionTask.Revision,
                ExpectedUserId = context.AccountId.ToString("D"),
                OperationId = localState.PendingSaveOperationId.Value.ToString("D"),
                Transcript = text,
            };
            var response = await _api.SaveNoteAsrSegmentTranscriptAsync(
                dialogState.Target.TaskId,
                localState.SegmentIndex,
                request);
            if (response is not { Code: 0, Data: { } savedTask })
            {
                if (response is { Code: 40901 } && hasPendingSaveForCurrentText)
                {
                    localState.PendingSaveOperationId = null;
                    localState.PendingSaveSessionId = null;
                    localState.PendingSaveText = null;
                    localState.EditSessionId = null;
                    localState.BeginOperationId = null;
                    localState.PendingEndOperationId = null;
                    localState.SaveAccepted = false;
                    await PersistTranscriptSegmentLocalStateAsync(
                        context,
                        dialogState.Target,
                        localState);
                    dialogState.Status.Text = "编辑会话或服务器文字已变化。草稿已保留，请重试并核对覆盖提示。";
                    return;
                }

                dialogState.Status.Text = response?.Message
                    ?? "服务器尚未确认保存，草稿和原文字均保留。可重试保存。";
                return;
            }

            RequireTranscriptTaskIdentity(
                savedTask,
                dialogState.Target.TaskId,
                dialogState.Target.SourceNoteId,
                dialogState.Target.SourceVersionId);
            var latestDraftText = dialogState.Editor.Text;
            localState.SaveAccepted = true;
            localState.BaseTranscript = text;
            localState.DraftText = latestDraftText;
            if (!string.Equals(latestDraftText, text, StringComparison.Ordinal))
            {
                localState.PendingSaveOperationId = null;
                localState.PendingSaveSessionId = null;
                localState.PendingSaveText = null;
                localState.SaveAccepted = false;
                await PersistTranscriptSegmentLocalStateAsync(context, dialogState.Target, localState);
                dialogState.Editor.IsReadOnly = false;
                dialogState.Status.Text = "上次修改已同步，更新后的输入将在下一次停顿后继续同步。";
                TranscriptStateText.Text = $"已同步片段 {localState.SegmentIndex + 1} 的文字。";
                RefreshTranscriptAfterMutation(dialogState.Target);
                dialogState.DraftTimer.Start();
                return;
            }

            if (!closeAfterSave)
            {
                localState.PendingSaveOperationId = null;
                localState.PendingSaveSessionId = null;
                localState.PendingSaveText = null;
                localState.SaveAccepted = false;
                await PersistTranscriptSegmentLocalStateAsync(context, dialogState.Target, localState);
                dialogState.Editor.IsReadOnly = false;
                dialogState.Status.Text = "已同步。继续编辑会在下一次停顿后保存。";
                TranscriptStateText.Text = $"已同步片段 {localState.SegmentIndex + 1} 的文字。";
                RefreshTranscriptAfterMutation(dialogState.Target);
                return;
            }

            await PersistTranscriptSegmentLocalStateAsync(context, dialogState.Target, localState);
            dialogState.Editor.IsReadOnly = true;
            dialogState.Status.Text = "文字已保存，正在结束编辑会话。";
            TranscriptStateText.Text = $"已保存片段 {localState.SegmentIndex + 1} 的手动修订。";

            var endTask = await TryEndTranscriptEditSessionAsync(
                dialogState.Target,
                context,
                savedTask,
                localState);
            if (endTask is null)
            {
                dialogState.SaveButton.Content = "重试结束会话";
                dialogState.SaveButton.IsEnabled = true;
                dialogState.CancelButton.IsEnabled = true;
                dialogState.Status.Text = "文字已保存，结束编辑会话未确认。重试可核对结束状态。";
                RefreshTranscriptAfterMutation(dialogState.Target);
                return;
            }

            await DeleteTranscriptSegmentLocalStateAsync(
                context,
                dialogState.Target,
                localState.SegmentIndex);
            RefreshTranscriptAfterMutation(dialogState.Target);
            CloseTranscriptEditorAfterSave(dialogState);
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                dialogState.Status.Text = "保存未确认，草稿和原文字仍保留，可重试。";
                Services.Logger.Warn(
                    $"Native ASR transcript save failed for segment {dialogState.LocalState.SegmentIndex}: {ex.GetType().Name}");
            }
        }
        finally
        {
            dialogState.Busy = false;
            if (!dialogState.AllowClose && dialogState.Window.IsVisible)
            {
                dialogState.Editor.IsReadOnly = dialogState.LocalState.SaveAccepted;
                dialogState.SaveButton.IsEnabled = true;
                dialogState.CancelButton.IsEnabled = true;
                if (dialogState.LocalState.SaveAccepted)
                {
                    dialogState.SaveButton.Content = "重试结束会话";
                }
                else if (dialogState.LocalState.PendingSaveOperationId is not null)
                {
                    dialogState.SaveButton.Content = "核对上次保存";
                }
            }
        }
    }

    private async Task CloseTranscriptEditorAsync(TranscriptEditorDialogState dialogState)
    {
        if (dialogState.Busy || dialogState.CloseInFlight)
        {
            return;
        }

        dialogState.CloseInFlight = true;
        dialogState.Busy = true;
        dialogState.DraftTimer.Stop();
        dialogState.SaveButton.IsEnabled = false;
        dialogState.CancelButton.IsEnabled = false;
        try
        {
            var hasCurrentContext = TryCaptureTranscriptMutationContext(
                dialogState.Target,
                out var currentContext)
                && currentContext is not null;
            var context = hasCurrentContext ? currentContext! : dialogState.Context;
            var localState = dialogState.LocalState;
            var text = dialogState.Editor.Text;
            var isDirty = !string.Equals(localState.BaseTranscript, text, StringComparison.Ordinal);
            var hasDirtySentenceDraft = localState.SentenceDrafts.Values.Any(sentenceDraft =>
                sentenceDraft.PendingSaveOperationId is not null
                || !string.Equals(sentenceDraft.DraftText, sentenceDraft.BaseText, StringComparison.Ordinal));
            localState.DraftText = isDirty || localState.PendingSaveOperationId is not null
                || localState.SaveAccepted
                ? text
                : null;
            if (!hasDirtySentenceDraft)
            {
                localState.SentenceDrafts.Clear();
            }
            try
            {
                await PersistOrDeleteTranscriptSegmentLocalStateAsync(
                    context,
                    dialogState.Target,
                    localState);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                dialogState.Status.Text = "本机草稿写入失败，窗口保持打开，请稍候重试。";
                dialogState.Busy = false;
                dialogState.CloseInFlight = false;
                dialogState.SaveButton.IsEnabled = true;
                dialogState.CancelButton.IsEnabled = true;
                return;
            }

            if (hasCurrentContext)
            {
                dialogState.Context = context;
                if (localState.PendingSaveOperationId is null
                    && !localState.SaveAccepted
                    && !localState.SentenceDrafts.Values.Any(sentenceDraft =>
                        sentenceDraft.PendingSaveOperationId is not null)
                    && localState.EditSessionId is not null)
                {
                    var (task, _) = await ReadFreshTranscriptSegmentAsync(
                        dialogState.Target,
                        localState.SegmentIndex);
                    _ = await TryEndTranscriptEditSessionAsync(
                        dialogState.Target,
                        context,
                        task,
                        localState);
                }

                await PersistOrDeleteTranscriptSegmentLocalStateAsync(
                    context,
                    dialogState.Target,
                    localState);
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                Services.Logger.Warn(
                    $"Native ASR transcript editor close failed for segment {dialogState.LocalState.SegmentIndex}: {ex.GetType().Name}");
            }
        }
        finally
        {
            dialogState.Busy = false;
            dialogState.AllowClose = true;
            dialogState.DraftTimer.Stop();
            dialogState.Window.Close();
        }
    }

    private static void CloseTranscriptEditorAfterSave(TranscriptEditorDialogState dialogState)
    {
        dialogState.AllowClose = true;
        dialogState.DraftTimer.Stop();
        dialogState.Window.DialogResult = true;
    }
}
