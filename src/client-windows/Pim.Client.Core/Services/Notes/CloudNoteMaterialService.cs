using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services.Notes;

public sealed record CloudNoteMaterialSyncResult(
    NoteMaterialUploadDto Upload,
    LocalNoteCloudBinding Binding,
    IReadOnlyList<NoteMaterialUploadDto> Versions,
    LocalNotePayloadCleanupResult? Cleanup = null);

public sealed record CloudNoteMaterialRestoreResult(
    NoteMaterialVersionDto ServerVersion,
    LocalNoteServerImport Import);

public sealed record CloudNoteAccountScope(string ServerUrl, string AccountId);

public sealed record CloudNoteSearchFailure(
    string Code,
    string Message,
    string CorrelationId,
    bool Retryable);

public sealed record CloudNoteSearchPage(
    string Query,
    string Match,
    string Sort,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<SearchResult> Items,
    CloudNoteSearchFailure? Failure,
    CloudNoteAccountScope Account,
    long AccountGeneration);

public sealed record CloudNoteCurrentSearchTarget(
    Guid NoteId,
    Guid VersionId,
    CloudNoteAccountScope Account,
    long AccountGeneration);

/// <summary>Uploads immutable local versions and reads owner-bound server versions and results.</summary>
public sealed partial class CloudNoteMaterialService
{
    internal const int MaximumAutomaticUploadFailures = 9;

    private static class AutomaticUploadFailureKind
    {
        internal const string AuthenticationRequired = "AuthenticationRequired";
        internal const string PermissionRequired = "PermissionRequired";
        internal const string QuotaExceeded = "QuotaExceeded";
        internal const string TemporaryNetwork = "TemporaryNetwork";
        internal const string ChecksumFailed = "ChecksumFailed";
        internal const string ValidationFailed = "ValidationFailed";
        internal const string RateLimited = "RateLimited";
        internal const string Unknown = "Unknown";
    }

    internal sealed record AutomaticUploadFailure(
        string Phase,
        string Kind,
        bool Retry,
        TimeSpan? RetryAfter = null,
        HttpStatusCode? StatusCode = null,
        int? Code = null);

    private sealed class CloudOperationResponseException(int code, string message)
        : InvalidOperationException(message)
    {
        internal int Code { get; } = code;
    }

    private readonly ApiClient _api;
    private readonly LocalNoteStore _store;
    private readonly ServerNoteMaterialBundleBuilder _builder;
    private readonly Func<CloudNoteAccountScope?> _accountProvider;
    private readonly Action<string>? _automaticUploadFailureLogger;
    private readonly LocalNoteImportLimits _restoreLimits;
    private readonly Func<Guid, bool>? _isNoteRecording;
    private readonly LocalStorageCacheSettingsStore? _storageSettings;
    private long _accountGeneration;
    private readonly HashSet<UploadTicket> _uploads = [];
    private readonly HashSet<UploadTicket> _exitReceipts = [];
    private readonly HashSet<Guid> _pausedHere = [];
    private readonly SemaphoreSlim _resumeGate = new(1, 1);
    private readonly SemaphoreSlim _pauseGate = new(1, 1);
    private readonly SemaphoreSlim _automaticWake = new(0, 1);
    private readonly object _automaticSync = new();
    private CancellationTokenSource? _automaticStop;
    private Task? _automaticTask;
    private bool _exitHold;

    private sealed class UploadTicket(Guid noteId, Guid versionId, CloudNoteAccountScope account,
        CancellationToken caller, LocalNoteCloudBinding? resume, bool automatic, Guid? taskId)
    {
        internal Guid NoteId { get; } = noteId;
        internal Guid VersionId { get; } = versionId;
        internal CloudNoteAccountScope Account { get; } = account;
        internal Guid Attempt { get; } = Guid.NewGuid();
        internal Guid TaskId { get; set; } = resume?.UploadTaskId ?? resume?.UploadAttemptId
            ?? taskId ?? Guid.NewGuid();
        internal CancellationToken Caller { get; } = caller;
        internal bool IsAutomatic { get; } = automatic || resume?.IsAutomatic == true;
        internal CancellationTokenSource Stop { get; } = new();
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile bool Pausing;
        internal LocalNoteCloudBinding? Resume { get; } = resume;
        internal LocalNoteCloudBinding? Before { get; set; }
        internal bool ReadBefore { get; set; }
        internal LocalNoteCloudBinding? Started { get; set; }
        internal LocalNoteCloudBinding? Desired { get; set; }
        internal LocalNoteCloudBinding? Saved { get; set; }
        internal string? Source { get; set; }
        internal int? PartSize { get; set; }
        internal int? CarriedPartSize { get; set; }
        internal Dictionary<int, int[]>? CarriedParts { get; set; }
        internal Dictionary<int, HashSet<int>> Parts { get; } = [];
    }

    public CloudNoteMaterialService(ApiClient api, AuthService auth, LocalNoteStore store)
        : this(api, auth, store, null)
    {
    }

    public CloudNoteMaterialService(
        ApiClient api,
        AuthService auth,
        LocalNoteStore store,
        Func<Guid, bool>? isNoteRecording)
        : this(api, store, () =>
        {
            if (!auth.IsAuthenticated || string.IsNullOrWhiteSpace(auth.CurrentUserId))
            {
                return null;
            }

            return new CloudNoteAccountScope(
                ApiClient.NormalizeServerUrl(auth.ServerUrl),
                Guid.TryParse(auth.CurrentUserId, out var accountId)
                    ? accountId.ToString("D")
                    : throw new InvalidDataException("当前登录账号标识无效。"));
        },
        isNoteRecording: isNoteRecording)
    {
    }

    public CloudNoteMaterialService(
        ApiClient api,
        AuthService auth,
        LocalNoteStore store,
        Func<Guid, bool>? isNoteRecording,
        LocalStorageCacheSettingsStore? storageSettings,
        Action<string>? automaticUploadFailureLogger = null)
        : this(api, store, () =>
        {
            if (!auth.IsAuthenticated || string.IsNullOrWhiteSpace(auth.CurrentUserId))
            {
                return null;
            }

            return new CloudNoteAccountScope(
                ApiClient.NormalizeServerUrl(auth.ServerUrl),
                Guid.TryParse(auth.CurrentUserId, out var accountId)
                    ? accountId.ToString("D")
                    : throw new InvalidDataException("当前登录账号标识无效。"));
        },
        isNoteRecording: isNoteRecording,
        storageSettings: storageSettings,
        automaticUploadFailureLogger: automaticUploadFailureLogger)
    {
    }

    public CloudNoteMaterialService(
        ApiClient api,
        LocalNoteStore store,
        Func<CloudNoteAccountScope?> accountProvider,
        LocalNoteImportLimits? restoreLimits = null,
        Func<Guid, bool>? isNoteRecording = null,
        LocalStorageCacheSettingsStore? storageSettings = null,
        Action<string>? automaticUploadFailureLogger = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _accountProvider = accountProvider ?? throw new ArgumentNullException(nameof(accountProvider));
        _builder = new ServerNoteMaterialBundleBuilder(store);
        _restoreLimits = restoreLimits ?? LocalNoteImportLimits.Default;
        _restoreLimits.Validate();
        _isNoteRecording = isNoteRecording;
        _storageSettings = storageSettings;
        _automaticUploadFailureLogger = automaticUploadFailureLogger;
        _api.ExternalScopeChanged += OnExternalScopeChanged;
    }

    public bool IsAvailable
    {
        get
        {
            try
            {
                return _accountProvider() is not null;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Raised after a binding write that belongs to the current local store.
    /// The event never changes the operation result; the persisted file is the
    /// source of truth.
    /// </summary>
    public event Action<LocalNoteCloudBinding>? UploadStateChanged;

    public event Action<LocalNoteCloudBinding>? AutomaticUploadNeedsAttention;

    public Task<LocalNoteAutomaticUploadAuthorization?> GetAutomaticUploadAuthorizationAsync(
        CancellationToken cancellationToken = default)
        => _store.LoadAutomaticUploadAuthorizationAsync(cancellationToken);

    public async Task<bool> IsAutomaticRecordingUploadAuthorizedAsync(
        CancellationToken cancellationToken = default)
    {
        var account = CurrentAccountScope;
        if (account is null)
        {
            return false;
        }

        var authorization = await _store.LoadAutomaticUploadAuthorizationAsync(cancellationToken)
            .ConfigureAwait(false);
        return authorization is { Enabled: true }
            && string.Equals(authorization.ServerUrl, account.ServerUrl, StringComparison.Ordinal)
            && string.Equals(authorization.AccountId, account.AccountId, StringComparison.Ordinal);
    }

    public async Task SetAutomaticRecordingUploadAuthorizationAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        var account = RequireAccount();
        if (CurrentAccountScope != account)
        {
            throw new InvalidOperationException("账号或服务器已切换，未保存自动上传授权。");
        }

        await _store.SaveAutomaticUploadAuthorizationAsync(
                new LocalNoteAutomaticUploadAuthorization
                {
                    ServerUrl = account.ServerUrl,
                    AccountId = account.AccountId,
                    Enabled = enabled,
                    UpdatedAt = DateTimeOffset.UtcNow,
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (enabled)
        {
            EnsureAutomaticScheduler();
            WakeAutomaticUploads();
        }
    }

    public Task<CloudNoteMaterialSyncResult> UploadVersionAsync(
        Guid noteId,
        Guid versionId,
        bool userConfirmedStorage,
        CancellationToken cancellationToken = default)
    {
        if (!userConfirmedStorage)
        {
            throw new InvalidOperationException("上传前必须由用户明确确认本次固定材料存入当前服务器。");
        }

        return RunUploadAsync(noteId, versionId, null, cancellationToken, automatic: false);
    }

    /// <summary>Persists a queue item for one sealed recording version.</summary>
    public async Task QueueAutomaticRecordingUploadAsync(
        Guid noteId,
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        if (noteId == Guid.Empty || versionId == Guid.Empty)
        {
            throw new ArgumentException("笔记或固定版本标识不能为空。");
        }

        var account = RequireAccount();
        var authorization = await _store.LoadAutomaticUploadAuthorizationAsync(cancellationToken)
            .ConfigureAwait(false);
        if (authorization is not { Enabled: true }
            || !string.Equals(authorization.ServerUrl, account.ServerUrl, StringComparison.Ordinal)
            || !string.Equals(authorization.AccountId, account.AccountId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("当前账号和服务器没有有效的完整材料自动上传授权。");
        }

        var version = await _store.LoadVersionAsync(noteId, versionId, cancellationToken)
            .ConfigureAwait(false);
        if (!version.Materials.Any(material =>
                (material.Kind is LocalNoteMaterialKind.Recording or LocalNoteMaterialKind.RecordingSegment)
                && string.Equals(material.MediaType, "audio/ogg", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("自动录音上传要求固定版本包含已封口的 Ogg 录音材料。");
        }
        var queuedTasks = await _store.ListAutomaticUploadTasksAsync(
                account.ServerUrl,
                account.AccountId,
                cancellationToken)
            .ConfigureAwait(false);
        if (queuedTasks.Any(task => task.NoteId == noteId && task.VersionId == versionId))
        {
            EnsureAutomaticScheduler();
            WakeAutomaticUploads();
            return;
        }
        var existing = await _store.LoadCloudBindingAsync(
                noteId,
                account.ServerUrl,
                account.AccountId,
                cancellationToken)
            .ConfigureAwait(false);
        if (existing is { LastVersionId: var existingVersion }
            && existingVersion == versionId)
        {
            if (IsCompleteUploadPhase(existing.Phase))
            {
                return;
            }
        }

        var networkAvailable = NetworkInterface.GetIsNetworkAvailable();
        var now = DateTimeOffset.UtcNow;
        var taskId = Guid.NewGuid();
        var task = await _store.AddAutomaticUploadTaskAsync(
                new LocalNoteAutomaticUploadTask
                {
                    TaskId = taskId,
                    NoteId = noteId,
                    VersionId = versionId,
                    ServerUrl = account.ServerUrl,
                    AccountId = account.AccountId,
                    Phase = networkAvailable ? "Queued" : "WaitingForNetwork",
                    CreatedAt = now,
                    UpdatedAt = now,
                    FailureKind = networkAvailable
                        ? null
                        : AutomaticUploadFailureKind.TemporaryNetwork,
                    Error = networkAvailable
                        ? null
                        : "网络不可达，已保留任务，联网后自动继续。",
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (task.TaskId != taskId)
        {
            EnsureAutomaticScheduler();
            WakeAutomaticUploads();
            return;
        }
        lock (_uploads)
        {
            if (_uploads.Concat(_exitReceipts).Any(upload =>
                    upload.NoteId == noteId && upload.Account == account))
            {
                EnsureAutomaticScheduler();
                WakeAutomaticUploads();
                return;
            }
        }

        var queued = new LocalNoteCloudBinding
        {
            NoteId = noteId,
            ServerUrl = account.ServerUrl,
            AccountId = account.AccountId,
            BaseVersionId = existing?.CurrentVersionId,
            CurrentVersionId = existing?.CurrentVersionId,
            LastVersionId = versionId,
            Phase = networkAvailable ? "Queued" : "WaitingForNetwork",
            HasConflict = false,
            UpdatedAt = DateTimeOffset.UtcNow,
            UploadTaskId = task.TaskId,
            UploadError = networkAvailable
                ? null
                : "网络不可达，已保留任务，联网后自动继续。",
            UploadFailureKind = networkAvailable
                ? null
                : AutomaticUploadFailureKind.TemporaryNetwork,
            IsAutomatic = true,
            NeedsUploadBaseLookup = existing is null || existing.NeedsUploadBaseLookup,
        };
        bool bindingSaved;
        try
        {
            bindingSaved = await _store.SaveCloudBindingIfUnchangedAsync(
                    queued,
                    existing,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            EnsureAutomaticScheduler();
            WakeAutomaticUploads();
            throw;
        }
        if (!bindingSaved)
        {
            EnsureAutomaticScheduler();
            WakeAutomaticUploads();
            throw new InvalidOperationException("自动上传任务已被另一项上传更新，请稍后重试。");
        }

        NotifyUploadState(queued);
        EnsureAutomaticScheduler();
        WakeAutomaticUploads();
    }

    private void EnsureAutomaticScheduler()
    {
        lock (_automaticSync)
        {
            if (_automaticTask is not null)
            {
                return;
            }

            _automaticStop = new CancellationTokenSource();
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            _automaticTask = Task.Run(() => RunAutomaticUploadLoopAsync(_automaticStop.Token));
        }
    }

    private void WakeAutomaticUploads()
    {
        try
        {
            _automaticWake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args)
    {
        if (args.IsAvailable)
        {
            WakeAutomaticUploads();
        }
    }

    private async Task RunAutomaticUploadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await _automaticWake.WaitAsync(cancellationToken).ConfigureAwait(false);
                while (!cancellationToken.IsCancellationRequested)
                {
                    DateTimeOffset? nextAttempt;
                    try
                    {
                        nextAttempt = await ProcessAutomaticUploadsAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        nextAttempt = DateTimeOffset.UtcNow.AddSeconds(30);
                    }
                    if (nextAttempt is null)
                    {
                        break;
                    }

                    var delay = nextAttempt.Value - DateTimeOffset.UtcNow;
                    if (delay <= TimeSpan.Zero)
                    {
                        continue;
                    }
                    if (delay > TimeSpan.FromDays(1))
                    {
                        delay = TimeSpan.FromDays(1);
                    }

                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var wake = _automaticWake.WaitAsync(wait.Token);
                    var timer = Task.Delay(delay, wait.Token);
                    var finished = await Task.WhenAny(wake, timer).ConfigureAwait(false);
                    wait.Cancel();
                    try
                    {
                        await finished.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                    }
                    if (finished == wake)
                    {
                        continue;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task<DateTimeOffset?> ProcessAutomaticUploadsAsync(
        CancellationToken cancellationToken)
    {
        var account = CurrentAccountScope;
        if (account is null)
        {
            return DateTimeOffset.UtcNow.AddMinutes(1);
        }

        lock (_uploads)
        {
            if (_exitHold)
            {
                return null;
            }
        }

        var tasks = await _store.ListAutomaticUploadTasksAsync(
                account.ServerUrl,
                account.AccountId,
                cancellationToken)
            .ConfigureAwait(false);
        var automatic = tasks
            .Where(task => IsAutomaticUploadAttemptable(task.Phase))
            .OrderBy(task => task.NextAttemptAt ?? DateTimeOffset.MinValue)
            .ThenBy(task => task.CreatedAt)
            .ToArray();
        if (automatic.Length == 0)
        {
            return null;
        }
        var earliestTaskIds = automatic
            .GroupBy(task => task.NoteId)
            .Select(group => group.OrderBy(task => task.CreatedAt).First().TaskId)
            .ToHashSet();

        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? next = null;
        var completedAny = false;
        foreach (var task in automatic)
        {
            if (!earliestTaskIds.Contains(task.TaskId))
            {
                continue;
            }

            if (task.NextAttemptAt is { } scheduled && scheduled > now)
            {
                next = next is null || scheduled < next.Value ? scheduled : next;
                continue;
            }

            if (CurrentAccountScope != account)
            {
                return null;
            }

            var previousBinding = await _store.LoadCloudBindingAsync(
                    task.NoteId,
                    task.ServerUrl,
                    task.AccountId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (previousBinding?.LastVersionId == task.VersionId
                && previousBinding.UploadTaskId == task.TaskId
                && IsCompleteUploadPhase(previousBinding.Phase))
            {
                await _store.RemoveAutomaticUploadTaskAsync(task.TaskId, cancellationToken)
                    .ConfigureAwait(false);
                await PromoteLatestAutomaticTaskBindingAsync(
                        task.NoteId,
                        account,
                        task.VersionId,
                        task.TaskId)
                    .ConfigureAwait(false);
                completedAny = true;
                continue;
            }

            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                await MarkAutomaticWaitingForNetworkAsync(task, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            lock (_uploads)
            {
                if (_exitHold
                    || _uploads.Any(item => item.NoteId == task.NoteId && item.Account == account))
                {
                    return next;
                }
            }

            var uploadingTask = task with
            {
                Phase = "Uploading",
                NextAttemptAt = null,
                Error = null,
                FailureKind = null,
                FailureCode = null,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            try
            {
                if (!await _store.SaveAutomaticUploadTaskIfUnchangedAsync(
                        uploadingTask,
                        task,
                        cancellationToken)
                    .ConfigureAwait(false))
                {
                    continue;
                }

                var binding = await _store.LoadCloudBindingAsync(
                        task.NoteId,
                        task.ServerUrl,
                        task.AccountId,
                        cancellationToken)
                    .ConfigureAwait(false);
                await RunUploadAsync(
                        task.NoteId,
                        task.VersionId,
                        binding?.LastVersionId == task.VersionId
                            && binding.UploadTaskId == task.TaskId
                            ? binding
                            : null,
                        cancellationToken,
                        automatic: true,
                        automaticTaskId: task.TaskId,
                        expectedAccountScope: account)
                    .ConfigureAwait(false);
                completedAny = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                await RecoverAutomaticUploadAfterUnexpectedFailureAsync(
                        task,
                        uploadingTask,
                        account,
                        error,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            now = DateTimeOffset.UtcNow;
        }

        if (completedAny)
        {
            return DateTimeOffset.UtcNow;
        }

        var refreshedTasks = await _store.ListAutomaticUploadTasksAsync(
                account.ServerUrl,
                account.AccountId,
                cancellationToken)
            .ConfigureAwait(false);
        foreach (var task in refreshedTasks.Where(item =>
                     IsAutomaticUploadAttemptable(item.Phase)
                     && item.NextAttemptAt is not null))
        {
            var scheduled = task.NextAttemptAt!.Value;
            if (scheduled <= now)
            {
                return DateTimeOffset.UtcNow;
            }
            next = next is null || scheduled < next.Value ? scheduled : next;
        }
        if (refreshedTasks.Any(item =>
                item.NextAttemptAt is null
                && item.Phase is "Queued" or "WaitingForNetwork" or "PausedForExit" or "Uploading"))
        {
            return DateTimeOffset.UtcNow;
        }
        return next;
    }

    private async Task MarkAutomaticWaitingForNetworkAsync(
        LocalNoteAutomaticUploadTask task,
        CancellationToken cancellationToken)
    {
        var waiting = task with
        {
            Phase = "WaitingForNetwork",
            FailureKind = AutomaticUploadFailureKind.TemporaryNetwork,
            FailureCode = null,
            Error = "网络不可达，已保留任务，联网后自动继续。",
            NextAttemptAt = null,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        if (await _store.SaveAutomaticUploadTaskIfUnchangedAsync(waiting, task, cancellationToken)
                .ConfigureAwait(false))
        {
            var binding = await _store.LoadCloudBindingAsync(
                    task.NoteId,
                    task.ServerUrl,
                    task.AccountId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (binding?.LastVersionId == task.VersionId && binding.UploadTaskId == task.TaskId)
            {
                var updatedBinding = binding with
                {
                    Phase = waiting.Phase,
                    UploadError = waiting.Error,
                    UploadFailureKind = waiting.FailureKind,
                    UploadFailureCode = waiting.FailureCode,
                    NextAttemptAt = null,
                    UpdatedAt = waiting.UpdatedAt,
                };
                if (await _store.SaveCloudBindingIfUnchangedAsync(
                        updatedBinding,
                        binding,
                        cancellationToken)
                    .ConfigureAwait(false))
                {
                    NotifyUploadState(updatedBinding);
                }
            }
        }
    }

    private async Task RecoverAutomaticUploadAfterUnexpectedFailureAsync(
        LocalNoteAutomaticUploadTask previousTask,
        LocalNoteAutomaticUploadTask uploadingTask,
        CloudNoteAccountScope account,
        Exception error,
        CancellationToken cancellationToken)
    {
        var tasks = await _store.ListAutomaticUploadTasksAsync(
                account.ServerUrl,
                account.AccountId,
                cancellationToken)
            .ConfigureAwait(false);
        var currentTask = tasks.SingleOrDefault(task => task.TaskId == uploadingTask.TaskId);
        if (currentTask is null || currentTask.Phase != "Uploading")
        {
            return;
        }

        var binding = await _store.LoadCloudBindingAsync(
                currentTask.NoteId,
                currentTask.ServerUrl,
                currentTask.AccountId,
                cancellationToken)
            .ConfigureAwait(false);
        if (binding is { } completedBinding
            && completedBinding.LastVersionId == currentTask.VersionId
            && completedBinding.UploadTaskId == currentTask.TaskId
            && IsCompleteUploadPhase(completedBinding.Phase))
        {
            await _store.RemoveAutomaticUploadTaskAsync(currentTask.TaskId, cancellationToken)
                .ConfigureAwait(false);
            await PromoteLatestAutomaticTaskBindingAsync(
                    currentTask.NoteId,
                    account,
                    currentTask.VersionId,
                    currentTask.TaskId)
                .ConfigureAwait(false);
            WakeAutomaticUploads();
            return;
        }

        bool deferForActiveUpload;
        lock (_uploads)
        {
            deferForActiveUpload = _exitHold
                || _uploads.Concat(_exitReceipts).Any(upload =>
                    upload.NoteId == currentTask.NoteId && upload.Account == account);
        }
        if (deferForActiveUpload)
        {
            var restoredTask = currentTask with
            {
                Phase = previousTask.Phase,
                NextAttemptAt = previousTask.NextAttemptAt,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await _store.SaveAutomaticUploadTaskIfUnchangedAsync(
                    restoredTask,
                    currentTask,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (CurrentAccountScope != account || IsAccountScopeChanged(error))
        {
            var restoredTask = currentTask with
            {
                Phase = previousTask.Phase,
                NextAttemptAt = previousTask.NextAttemptAt,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await _store.SaveAutomaticUploadTaskIfUnchangedAsync(
                    restoredTask,
                    currentTask,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var failure = ClassifyAutomaticUploadFailure(error);
        var ticket = new UploadTicket(
            currentTask.NoteId,
            currentTask.VersionId,
            account,
            CancellationToken.None,
            resume: null,
            automatic: true,
            taskId: currentTask.TaskId)
        {
            Before = binding,
            ReadBefore = true,
        };
        await SaveUploadFailureAsync(
                ticket,
                failure.Phase,
                CloudNoteErrorMessage.Describe(error),
                CancellationToken.None,
                (error as NoteApiResponseException)?.CorrelationId,
                failure)
            .ConfigureAwait(false);
    }

    internal static bool IsAutomaticUploadPending(string phase)
        => phase is "Queued" or "WaitingForNetwork" or "RetryScheduled" or "RateLimited"
            or "PausedForExit" or "Uploading" or "AuthenticationRequired";

    private static bool IsAutomaticUploadAttemptable(string phase)
        => phase is "Queued" or "WaitingForNetwork" or "RetryScheduled" or "RateLimited"
            or "PausedForExit" or "Uploading";

    private static bool IsAccountScopeChanged(Exception error)
        => error is InvalidOperationException invalidOperation
            && invalidOperation.Message.Contains("账号或服务器在操作期间已切换", StringComparison.Ordinal);

    private async Task<CloudNoteMaterialSyncResult> RunUploadAsync(Guid noteId, Guid versionId,
        LocalNoteCloudBinding? resume, CancellationToken caller, bool automatic,
        Guid? automaticTaskId = null,
        CloudNoteAccountScope? expectedAccountScope = null)
    {
        using var operation = BeginOperation();
        if (expectedAccountScope is not null && operation.Account != expectedAccountScope)
        {
            throw new InvalidOperationException("自动上传任务绑定的账号或服务器已切换，任务仍保留在原作用域。");
        }
        if (resume is not null && (resume.ServerUrl != operation.Account.ServerUrl || resume.AccountId != operation.Account.AccountId))
            throw new InvalidOperationException("上传回执不属于当前账号或服务器。");
        var ticket = new UploadTicket(
            noteId,
            versionId,
            operation.Account,
            caller,
            resume,
            automatic,
            automaticTaskId);
        lock (_uploads)
        {
            if (_exitHold || _uploads.Concat(_exitReceipts).Any(other => other.Account == ticket.Account && other.NoteId == noteId))
                throw new InvalidOperationException("正在保全或上传这篇笔记，没有启动第二个任务。");
            _uploads.Add(ticket);
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, ticket.Stop.Token);
            var result = await UploadCoreAsync(ticket, operation, linked.Token).ConfigureAwait(false);
            if (ticket.IsAutomatic)
            {
                await _store.RemoveAutomaticUploadTaskAsync(ticket.TaskId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else
            {
                await _store.RemoveAutomaticUploadTasksForVersionAsync(
                        noteId,
                        versionId,
                        operation.Account.ServerUrl,
                        operation.Account.AccountId,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            await PromoteLatestAutomaticTaskBindingAsync(
                    noteId,
                    operation.Account,
                    versionId,
                    ticket.TaskId)
                .ConfigureAwait(false);

            return result;
        }
        finally
        {
            lock (_uploads)
            {
                if (ticket.Desired is not null && ticket.Saved is null) _exitReceipts.Add(ticket);
                _uploads.Remove(ticket);
                ticket.Finished.TrySetResult();
            }
            ticket.Stop.Dispose();
            if (!ticket.IsAutomatic
                || ticket.Saved is { } saved && IsCompleteUploadPhase(saved.Phase))
            {
                WakeAutomaticUploads();
            }
        }
    }

    private async Task PromoteLatestAutomaticTaskBindingAsync(
        Guid noteId,
        CloudNoteAccountScope account,
        Guid completedVersionId,
        Guid completedTaskId)
    {
        var current = await _store.LoadCloudBindingAsync(
                noteId,
                account.ServerUrl,
                account.AccountId,
                CancellationToken.None)
            .ConfigureAwait(false);
        if (current is null
            || current.LastVersionId != completedVersionId
            || current.UploadTaskId != completedTaskId)
        {
            return;
        }

        var remaining = await _store.ListAutomaticUploadTasksAsync(
                account.ServerUrl,
                account.AccountId,
                CancellationToken.None)
            .ConfigureAwait(false);
        var latest = remaining
            .Where(task => task.NoteId == noteId)
            .OrderByDescending(task => task.CreatedAt)
            .ThenByDescending(task => task.TaskId)
            .FirstOrDefault();
        if (latest is null)
        {
            return;
        }

        var promoted = current with
        {
            BaseVersionId = current.CurrentVersionId,
            LastVersionId = latest.VersionId,
            Phase = latest.Phase,
            HasConflict = false,
            UpdatedAt = DateTimeOffset.UtcNow,
            UploadAttemptId = null,
            UploadTaskId = latest.TaskId,
            UploadSourceSha256 = null,
            UploadPartSize = null,
            ConfirmedUploadParts = null,
            NeedsUploadBaseLookup = false,
            UploadError = latest.Error,
            UploadCorrelationId = null,
            IsAutomatic = true,
            AutomaticRetryCount = latest.RetryCount,
            NextAttemptAt = latest.NextAttemptAt,
            UploadFailureKind = latest.FailureKind,
            UploadFailureCode = latest.FailureCode,
        };
        if (await _store.SaveCloudBindingIfUnchangedAsync(promoted, current, CancellationToken.None)
                .ConfigureAwait(false))
        {
            NotifyUploadState(promoted);
        }
    }

    private async Task<CloudNoteMaterialSyncResult> UploadCoreAsync(UploadTicket ticket, CloudOperation operation,
        CancellationToken cancellationToken)
    {
        var noteId = ticket.NoteId;
        var versionId = ticket.VersionId;
        var account = ticket.Account;
        var attemptId = ticket.Attempt;
        var binding = await _store.LoadCloudBindingAsync(
            noteId,
            account.ServerUrl,
            account.AccountId,
            ticket.Caller);
        ticket.Before = binding;
        ticket.ReadBefore = true;
        if (ticket.Resume is { } resume && !SameReceipt(resume, binding))
            throw new InvalidOperationException("暂停回执已被更新；不重放旧任务。");
        if (binding?.LastVersionId == versionId
            && (!ticket.IsAutomatic || binding.UploadTaskId == ticket.TaskId))
            ticket.TaskId = binding.UploadTaskId ?? binding.UploadAttemptId ?? ticket.TaskId;
        // Keep the old server-confirmed part progress in the ticket before
        // the bundle build. An exit pause can cancel this same fixed version
        // during BuildAsync, before a Begin response exists; that pause must
        // still write the old part size and indexes instead of a blank receipt.
        var carriedReceipt = ticket.Resume ?? binding;
        if (carriedReceipt is { UploadPartSize: > 0 }
            && carriedReceipt.LastVersionId == versionId
            && carriedReceipt.UploadSourceSha256 is not null)
        {
            ticket.CarriedPartSize = carriedReceipt.UploadPartSize;
            ticket.CarriedParts = CloneParts(carriedReceipt.ConfirmedUploadParts);
        }
        var bundle = await _builder.BuildAsync(noteId, versionId, cancellationToken);
        ticket.Source = SourceDigest(bundle);
        if (binding?.LastVersionId == versionId && binding.UploadSourceSha256 is { } expected && expected != ticket.Source)
            throw new InvalidDataException("固定版本与原上传任务的材料摘要不一致。");
        if (ticket.CarriedPartSize is not null
            && carriedReceipt?.UploadSourceSha256 != ticket.Source)
        {
            ticket.CarriedPartSize = null;
            ticket.CarriedParts = null;
        }
        RequireOperationCurrent(operation);
        if (binding is not null
            && binding.LastVersionId == bundle.VersionId
            && !binding.HasConflict)
        {
            var existingVersions = await LoadVersionsAsync(noteId, operation, cancellationToken)
                .ConfigureAwait(false);
            var completed = existingVersions.FirstOrDefault(item =>
                string.Equals(item.VersionId, versionId.ToString("D"), StringComparison.Ordinal)
                && !string.Equals(item.Phase, "Uploading", StringComparison.OrdinalIgnoreCase));
            if (completed is not null)
            {
                var completedBinding = binding with
                {
                    BaseVersionId = ParseOptionalGuid(completed.BaseVersionId),
                    CurrentVersionId = ParseOptionalGuid(completed.CurrentVersionId),
                    Phase = completed.Phase,
                    HasConflict = completed.HasConflict,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    UploadAttemptId = null,
                    UploadError = null,
                    UploadCorrelationId = null,
                    UploadTaskId = ticket.TaskId,
                    IsAutomatic = ticket.IsAutomatic,
                    AutomaticRetryCount = 0,
                    NextAttemptAt = null,
                    UploadFailureKind = null,
                    UploadFailureCode = null,
                    UploadSourceSha256 = ticket.Source,
                    ConfirmedUploadParts = null,
                    UploadPartSize = null,
                    NeedsUploadBaseLookup = false,
                };
                if (binding.UploadAttemptId is { } uploadAttemptId
                    && uploadAttemptId != Guid.Empty)
                {
                    if (await _store.SaveCloudBindingIfAttemptAsync(
                            completedBinding,
                            uploadAttemptId,
                            cancellationToken).ConfigureAwait(false))
                    {
                        NotifyUploadState(completedBinding);
                    }
                    else throw new InvalidOperationException("旧任务的完成回执没有覆盖较新的上传。");
                }
                else if (!string.Equals(binding.Phase, "Uploaded", StringComparison.OrdinalIgnoreCase)
                    || binding.CurrentVersionId != completedBinding.CurrentVersionId)
                {
                    if (!await _store.SaveCloudBindingIfUnchangedAsync(completedBinding, binding, cancellationToken))
                        throw new InvalidOperationException("旧任务的完成回执没有覆盖较新的上传。");
                    NotifyUploadState(completedBinding);
                }
                else completedBinding = binding;
                ticket.Saved = completedBinding;
                if (ticket.IsAutomatic && completedBinding.HasConflict)
                {
                    NotifyAutomaticUploadNeedsAttention(completedBinding);
                }

                var cleanup = await CleanupAfterCompleteAsync(
                        operation,
                        operation.Account,
                        bundle,
                        completed,
                        cancellationToken)
                    .ConfigureAwait(false);
                return new CloudNoteMaterialSyncResult(
                    completed,
                    completedBinding,
                    existingVersions,
                    cleanup);
            }
        }

        Guid? baseVersionId;
        Guid? currentVersionId = binding?.CurrentVersionId;
        if (binding?.LastVersionId == versionId && !binding.NeedsUploadBaseLookup)
        {
            baseVersionId = binding.BaseVersionId;
        }
        else if (binding is not null && !binding.NeedsUploadBaseLookup)
        {
            baseVersionId = binding.CurrentVersionId;
        }
        else
        {
            // Recover the owner/server head after a restart or binding-file loss.
            var existing = await LoadVersionsAsync(noteId, operation, cancellationToken)
                .ConfigureAwait(false);
            var sameVersion = existing.SingleOrDefault(item =>
                string.Equals(item.VersionId, versionId.ToString("D"), StringComparison.Ordinal));
            baseVersionId = sameVersion is not null
                ? ParseOptionalGuid(sameVersion.BaseVersionId)
                : ParseOptionalGuid(existing.SingleOrDefault(item => item.IsCurrent)?.VersionId);
            currentVersionId = ParseOptionalGuid(
                existing.SingleOrDefault(item => item.IsCurrent)?.VersionId);
        }
        var request = new BeginNoteMaterialUploadRequest
        {
            BaseVersionId = baseVersionId?.ToString("D"),
            InputJson = bundle.InputJson,
            ManifestJson = bundle.ManifestJson,
            NoteId = bundle.NoteId.ToString("D"),
            StorageConsent = true,
            VersionId = bundle.VersionId.ToString("D"),
        };
        var uploadingBinding = new LocalNoteCloudBinding
        {
            NoteId = noteId,
            ServerUrl = account.ServerUrl,
            AccountId = account.AccountId,
            BaseVersionId = baseVersionId,
            CurrentVersionId = currentVersionId,
            LastVersionId = bundle.VersionId,
            Phase = "Uploading",
            HasConflict = false,
            UpdatedAt = DateTimeOffset.UtcNow,
            UploadAttemptId = attemptId,
            UploadError = null,
            UploadTaskId = ticket.TaskId,
            UploadSourceSha256 = ticket.Source,
            UploadPartSize = ticket.CarriedPartSize,
            ConfirmedUploadParts = CloneParts(ticket.CarriedParts),
            IsAutomatic = ticket.IsAutomatic,
            AutomaticRetryCount = binding?.AutomaticRetryCount ?? 0,
        };
        if (!await _store.SaveCloudBindingIfUnchangedAsync(uploadingBinding, binding, cancellationToken))
            throw new InvalidOperationException("启动上传时已有较新的回执，没有覆盖。");
        ticket.Started = uploadingBinding;
        NotifyUploadState(uploadingBinding);
        try
        {
            RequireOperationCurrent(operation);
            var response = await _api.BeginNoteMaterialUploadAsync(request, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidDataException("服务器没有返回材料上传状态。");
            RequireOperationCurrent(operation);
            var upload = RequireResponse(response.Code, response.Message, response.Data);
            RequireUploadIdentity(upload, bundle.NoteId, bundle.VersionId);

            var partSize = upload.Limits.PartSizeBytes;
            if (partSize is < 1 or > 1_048_576)
            {
                throw new InvalidDataException("服务器返回了不受支持的材料分片大小；本机固定版本保持不变。");
            }

            if (upload.Files.Count != bundle.Files.Count
                || upload.Files.Select(file => file.Index).Distinct().Count() != bundle.Files.Count)
            {
                throw new InvalidDataException("服务器材料文件数量或索引与本机固定清单不一致。");
            }

            var orderedFiles = upload.Files.OrderBy(file => file.Index).ToArray();

            // Capture every file's server-confirmed progress before uploading
            // the first part. A pause can interrupt part 0 of the first file;
            // the receipt must still prove what the server already confirmed
            // for every other file in this exact fixed version.
            var validatedParts = new Dictionary<int, HashSet<int>>();
            foreach (var serverFile in orderedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (serverFile.Index < 0 || serverFile.Index >= bundle.Files.Count)
                {
                    throw new InvalidDataException("服务器材料文件索引与固定清单不匹配。");
                }

                var localFile = bundle.Files[serverFile.Index];
                if (!string.Equals(localFile.Path, serverFile.Path, StringComparison.Ordinal)
                    || !string.Equals(localFile.Kind, serverFile.Kind, StringComparison.Ordinal)
                    || !string.Equals(localFile.Sha256, serverFile.Sha256, StringComparison.Ordinal)
                    || localFile.SizeBytes != serverFile.SizeBytes)
                {
                    throw new InvalidDataException("服务器材料索引与本机固定清单不一致；没有覆盖服务器内容。");
                }

                var expectedParts = localFile.SizeBytes == 0
                    ? 0
                    : checked((int)((localFile.SizeBytes + partSize - 1) / partSize));
                if (expectedParts != serverFile.PartCount)
                {
                    throw new InvalidDataException("服务器材料分片数量与本机固定清单不一致。");
                }

                var uploaded = serverFile.UploadedParts.ToHashSet();
                if (uploaded.Any(part => part < 0 || part >= expectedParts)
                    || uploaded.Count != serverFile.UploadedParts.Count)
                {
                    throw new InvalidDataException("服务器返回了无效或重复的已完成分片索引。");
                }
                validatedParts[serverFile.Index] = uploaded;
            }

            // Only a fully validated Begin response may replace the old
            // receipt. Until every file and part index has passed, a failure
            // must keep the carried part size and confirmed indexes intact.
            ticket.PartSize = partSize;
            ticket.Parts.Clear();
            foreach (var (index, uploaded) in validatedParts)
            {
                ticket.Parts[index] = uploaded;
            }

            foreach (var serverFile in orderedFiles)
            {
                var localFile = bundle.Files[serverFile.Index];
                var uploaded = ticket.Parts[serverFile.Index];
                var expectedParts = localFile.SizeBytes == 0
                    ? 0
                    : checked((int)((localFile.SizeBytes + partSize - 1) / partSize));
                for (var partIndex = 0; partIndex < expectedParts; partIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (uploaded.Contains(partIndex))
                    {
                        continue;
                    }

                    var offset = checked((long)partIndex * partSize);
                    var length = checked((int)Math.Min(partSize, localFile.SizeBytes - offset));
                    await using var source = localFile.OpenRead();
                    source.Position = offset;
                    var bytes = new byte[length];
                    await source.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                    RequireOperationCurrent(operation);
                    var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    await using var part = new MemoryStream(bytes, writable: false);
                    var partResponse = await _api.UploadNoteMaterialPartAsync(
                            bundle.VersionId,
                            serverFile.Index,
                            partIndex,
                            digest,
                            part,
                            cancellationToken)
                        .ConfigureAwait(false)
                        ?? throw new InvalidDataException("服务器没有返回材料分片状态。");
                    RequireOperationCurrent(operation);
                    RequireSuccess(partResponse.Code, partResponse.Message);
                    uploaded.Add(partIndex);
                }
            }

            var completeResponse = await _api.CompleteNoteMaterialUploadAsync(
                    bundle.VersionId,
                    cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidDataException("服务器没有返回材料完成状态。");
            RequireOperationCurrent(operation);
            upload = RequireResponse(completeResponse.Code, completeResponse.Message, completeResponse.Data);
            RequireUploadIdentity(upload, bundle.NoteId, bundle.VersionId);
            if (string.Equals(upload.Phase, "Uploading", StringComparison.Ordinal))
            {
                throw new InvalidDataException("服务器仍将材料版本标记为上传中；本机未生成完成绑定。");
            }

            var updatedBinding = new LocalNoteCloudBinding
            {
                NoteId = noteId,
                ServerUrl = account.ServerUrl,
                AccountId = account.AccountId,
                BaseVersionId = baseVersionId,
                CurrentVersionId = ParseOptionalGuid(upload.CurrentVersionId),
                LastVersionId = bundle.VersionId,
                Phase = upload.Phase,
                HasConflict = upload.HasConflict,
                UpdatedAt = DateTimeOffset.UtcNow,
                UploadAttemptId = null,
                UploadError = null,
                UploadTaskId = ticket.TaskId,
                UploadSourceSha256 = ticket.Source,
                IsAutomatic = ticket.IsAutomatic,
                AutomaticRetryCount = 0,
                NextAttemptAt = null,
                UploadFailureKind = null,
                UploadFailureCode = null,
            };
            if (!await _store.SaveCloudBindingIfAttemptAsync(
                    updatedBinding,
                    attemptId,
                    cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "上传期间已有新的上传任务；本次旧任务结果没有覆盖新的本机状态。");
            }
            ticket.Saved = updatedBinding;
            NotifyUploadState(updatedBinding);
            if (ticket.IsAutomatic && updatedBinding.HasConflict)
            {
                NotifyAutomaticUploadNeedsAttention(updatedBinding);
            }
            try
            {
                RequireOperationCurrent(operation);
            }
            catch
            {
                try
                {
                    await _store.RemoveCloudBindingAsync(updatedBinding, CancellationToken.None);
                }
                catch
                {
                    // The binding is still scoped to the original owner/server, never the new session.
                }

                throw;
            }

            IReadOnlyList<NoteMaterialUploadDto> versions;
            try
            {
                versions = await LoadVersionsAsync(noteId, operation, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                versions = [];
            }
            catch (HttpRequestException)
            {
                versions = [];
            }

            var cleanup = await CleanupAfterCompleteAsync(
                    operation,
                    account,
                    bundle,
                    upload,
                    cancellationToken)
                .ConfigureAwait(false);
            return new CloudNoteMaterialSyncResult(upload, updatedBinding, versions, cleanup);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (ticket.Pausing || ticket.Saved is not null) throw;
            await SaveUploadFailureAsync(
                ticket,
                "Cancelled",
                "上传已取消；服务器可能保留已上传分片，可在同一固定版本上重试。",
                CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            if (ticket.Pausing || ticket.Saved is not null) throw;
            if (ticket.IsAutomatic && IsAccountScopeChanged(ex)) throw;
            if (ticket.IsAutomatic
                && IsOfflineTemporaryUploadFailure(ex, NetworkInterface.GetIsNetworkAvailable()))
            {
                var automaticTask = (await _store.ListAutomaticUploadTasksAsync(
                        ticket.Account.ServerUrl,
                        ticket.Account.AccountId,
                        CancellationToken.None)
                    .ConfigureAwait(false))
                    .SingleOrDefault(task => task.TaskId == ticket.TaskId);
                if (automaticTask is not null)
                {
                    await MarkAutomaticWaitingForNetworkAsync(automaticTask, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                throw;
            }

            await SaveUploadFailureAsync(
                ticket,
                ticket.Resume is not null && !ticket.IsAutomatic && IsTemporaryUploadFailure(ex)
                    ? "PausedForExit"
                    : ticket.IsAutomatic ? ClassifyAutomaticUploadFailure(ex).Phase : "Failed",
                CloudNoteErrorMessage.Describe(ex),
                CancellationToken.None,
                (ex as NoteApiResponseException)?.CorrelationId,
                ticket.IsAutomatic ? ClassifyAutomaticUploadFailure(ex) : null);
            throw;
        }
    }

    public async Task<IReadOnlyList<NoteMaterialUploadDto>> GetVersionsAsync(
        Guid noteId,
        CancellationToken cancellationToken = default)
    {
        using var operation = BeginOperation();
        return await LoadVersionsAsync(noteId, operation, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Re-reads one exact server version after another device explicitly
    /// selects or merges it. Cleanup is authorized only by the whole-version
    /// Uploaded receipt and a byte-identical fixed manifest; a changed current
    /// version or a vanished hasConflict flag is not sufficient on its own.
    /// </summary>
    public async Task<LocalNotePayloadCleanupResult> ReconfirmResolvedVersionAsync(
        Guid noteId,
        Guid versionId,
        CancellationToken cancellationToken = default,
        bool allowWhenAutomaticCleanupDisabled = false)
    {
        if (noteId == Guid.Empty || versionId == Guid.Empty)
        {
            throw new ArgumentException("笔记或固定版本标识不能为空。");
        }

        LocalNoteVersion localVersion;
        try
        {
            localVersion = await _store.LoadVersionAsync(noteId, versionId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (LocalNoteStoreException)
        {
            return new LocalNotePayloadCleanupResult(
                LocalNotePayloadCleanupOutcome.NotApplicable,
                "本机没有该固定版本；无需清理本机副本。",
                null,
                [],
                0);
        }

        if (localVersion.PayloadState == LocalNotePayloadState.Cleaned
            && !await _store.HasPresentCleanupReceiptFilesAsync(
                noteId,
                versionId,
                cancellationToken).ConfigureAwait(false))
        {
            return new LocalNotePayloadCleanupResult(
                LocalNotePayloadCleanupOutcome.AlreadyCleaned,
                "该固定版本的本机材料副本此前已清理。",
                localVersion.LastCleanup,
                localVersion.LastCleanup?.Materials ?? [],
                0);
        }

        if (!allowWhenAutomaticCleanupDisabled
            && !await IsAutomaticCleanupEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            return new LocalNotePayloadCleanupResult(
                LocalNotePayloadCleanupOutcome.NotApplicable,
                "自动清理已关闭；本机原件保留。用户可以在“设置 → 存储与缓存”中手动核对并重试。",
                localVersion.LastCleanup,
                localVersion.LastCleanup?.Materials ?? [],
                0);
        }

        using var operation = BeginOperation();
        var account = operation.Account;
        RequireOperationCurrent(operation);
        var response = await _api.GetNoteMaterialVersionAsync(versionId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回固定版本详情。");
        RequireOperationCurrent(operation);
        var serverVersion = RequireResponse(response.Code, response.Message, response.Data);
        try
        {
            ValidateServerVersion(serverVersion, versionId);
            if (!Guid.TryParse(serverVersion.Upload.NoteId, out var serverNoteId)
                || serverNoteId != noteId)
            {
                throw new InvalidDataException("服务器固定版本不属于当前笔记。");
            }

            if (!IsCompleteUploadPhase(serverVersion.Upload.Phase))
            {
                return new LocalNotePayloadCleanupResult(
                    LocalNotePayloadCleanupOutcome.Retained,
                    string.Equals(
                        serverVersion.Upload.Phase,
                        "Conflict",
                        StringComparison.OrdinalIgnoreCase)
                        ? "服务器已完整保存冲突候选；本机正文和固定材料进入安全清理。"
                        : "服务器固定版本尚未完成；本机原件保留。",
                    null,
                    [],
                    0);
            }

            if (string.Equals(
                    serverVersion.Upload.Phase,
                    "Conflict",
                    StringComparison.OrdinalIgnoreCase))
            {
                if (!serverVersion.Upload.HasConflict
                    || serverVersion.Upload.IsCurrent
                    || !Guid.TryParse(
                        serverVersion.Upload.CurrentVersionId,
                        out var currentVersionId)
                    || currentVersionId == Guid.Empty)
                {
                    return new LocalNotePayloadCleanupResult(
                        LocalNotePayloadCleanupOutcome.Retained,
                        "冲突回执缺少可确认的云端当前版本；本机原件保留。",
                        null,
                        [],
                        0);
                }

                var serverVersions = await LoadVersionsAsync(
                        noteId,
                        operation,
                        cancellationToken)
                    .ConfigureAwait(false);
                var currentHead = serverVersions.FirstOrDefault(item =>
                    string.Equals(
                        item.VersionId,
                        currentVersionId.ToString("D"),
                        StringComparison.OrdinalIgnoreCase));
                if (currentHead is null
                    || !currentHead.IsCurrent
                    || currentHead.HasConflict
                    || !IsCompleteUploadPhase(currentHead.Phase))
                {
                    return new LocalNotePayloadCleanupResult(
                        LocalNotePayloadCleanupOutcome.Retained,
                        "冲突回执对应的云端当前版本尚未完成或无法确认；本机原件保留。",
                        null,
                        [],
                        0);
                }
            }

            var parsed = ServerNoteMaterialRestoreParser.Parse(
                serverVersion.InputJson,
                serverVersion.ManifestJson);
            if (parsed.NoteId != noteId || parsed.VersionId != versionId)
            {
                throw new InvalidDataException("服务器固定版本详情与笔记或版本身份不一致。");
            }

            LocalNotePayloadCleanupAuthorization authorization;
            try
            {
                var localBundle = await _builder.BuildAsync(noteId, versionId, cancellationToken)
                    .ConfigureAwait(false);
                ValidateServerVersionManifest(serverVersion, localBundle, parsed);
                authorization = LocalNotePayloadCleanupAuthorization.FromBundle(
                    noteId,
                    versionId,
                    account.ServerUrl,
                    account.AccountId,
                    serverVersion.Upload.Phase,
                    serverVersion.Upload.IsCurrent,
                    serverVersion.Upload.HasConflict,
                    ParseOptionalGuid(serverVersion.Upload.CurrentVersionId),
                    localBundle);
            }
            catch (Exception ex) when (
                ex is LocalNoteStoreException or IOException or UnauthorizedAccessException)
            {
                if (localVersion.LastCleanup is not { } previousReceipt
                    || previousReceipt.Files.Count == 0
                    || previousReceipt.NoteId != noteId
                    || previousReceipt.VersionId != versionId
                    || !string.Equals(
                        previousReceipt.AccountScopeHash,
                        LocalNotePayloadCleanupAuthorization.ComputeScopeHash(
                            account.ServerUrl,
                            account.AccountId),
                        StringComparison.Ordinal))
                {
                    throw;
                }

                ValidateServerManifestAgainstReceipt(serverVersion, previousReceipt, parsed);
                authorization = new LocalNotePayloadCleanupAuthorization
                {
                    NoteId = noteId,
                    VersionId = versionId,
                    ServerUrl = account.ServerUrl,
                    AccountId = account.AccountId,
                    Phase = serverVersion.Upload.Phase,
                    IsCurrent = serverVersion.Upload.IsCurrent,
                    HasConflict = serverVersion.Upload.HasConflict,
                    CurrentVersionId = ParseOptionalGuid(serverVersion.Upload.CurrentVersionId),
                    ManifestSha256 = previousReceipt.ManifestSha256,
                    Files = previousReceipt.Files,
                };
            }

            var cleanup = await _store.CleanupUploadedVersionAsync(
                    authorization,
                    _isNoteRecording,
                    cancellationToken)
                .ConfigureAwait(false);
            RequireOperationCurrent(operation);
            return cleanup;
        }
        catch (Exception ex) when (
            ex is InvalidDataException
                or LocalNoteStoreException
                or IOException
                or UnauthorizedAccessException)
        {
            return new LocalNotePayloadCleanupResult(
                LocalNotePayloadCleanupOutcome.Retained,
                "无法用该版本的完整回执核对本机原件，未删除任何材料：" + ex.Message,
                null,
                [],
                0);
        }
    }

    /// <summary>
    /// After a refresh, looks again at the last conflicted local version and
    /// any retained/partly cleaned version. It never treats the visible current
    /// head as authorization; every candidate must pass the exact version
    /// receipt and manifest check in <see cref="ReconfirmResolvedVersionAsync"/>.
    /// </summary>
    public async Task<LocalNotePayloadCleanupResult?> ReconcileResolvedCleanupAsync(
        Guid noteId,
        CancellationToken cancellationToken = default,
        bool allowWhenAutomaticCleanupDisabled = false)
    {
        using var operation = BeginOperation();
        var account = operation.Account;
        var binding = await _store.LoadCloudBindingAsync(
                noteId,
                account.ServerUrl,
                account.AccountId,
                cancellationToken)
            .ConfigureAwait(false);
        if (binding is null)
        {
            return null;
        }

        var versions = await _store.ListVersionsAsync(noteId, cancellationToken)
            .ConfigureAwait(false);
        var candidates = new List<Guid>();
        if (IsCompleteUploadPhase(binding.Phase)
            && versions.Any(version => version.VersionId == binding.LastVersionId))
        {
            candidates.Add(binding.LastVersionId);
        }
        candidates.AddRange(versions
            .Where(version => version.PayloadState is LocalNotePayloadState.Retained
                or LocalNotePayloadState.PartlyCleaned
                or LocalNotePayloadState.Cleaned)
            .Select(version => version.VersionId));

        LocalNotePayloadCleanupResult? latest = null;
        foreach (var versionId in candidates.Distinct())
        {
            RequireOperationCurrent(operation);
            latest = await ReconfirmResolvedVersionAsync(
                    noteId,
                    versionId,
                    cancellationToken,
                    allowWhenAutomaticCleanupDisabled)
                .ConfigureAwait(false);
            if (latest.Outcome is LocalNotePayloadCleanupOutcome.Cleaned
                or LocalNotePayloadCleanupOutcome.PartlyCleaned)
            {
                break;
            }
        }

        return latest;
    }

    private async Task<bool> IsAutomaticCleanupEnabledAsync(
        CancellationToken cancellationToken)
    {
        if (_storageSettings is null)
        {
            return true;
        }

        return (await _storageSettings.LoadAsync(cancellationToken).ConfigureAwait(false))
            .Settings.AutomaticCleanupEnabled;
    }

    /// <summary>
    /// Downloads one immutable owner/server version using the typed binary
    /// operation and imports it as a new local note. Account/deployment changes
    /// cancel pending I/O and are fenced again immediately before local commit.
    /// </summary>
    public async Task<CloudNoteMaterialRestoreResult> RestoreVersionAsync(
        Guid versionId,
        bool userConfirmedLocalCopy,
        CancellationToken cancellationToken = default,
        CloudNoteAccountScope? expectedAccountScope = null,
        long? expectedAccountGeneration = null)
    {
        if (!userConfirmedLocalCopy)
        {
            throw new InvalidOperationException("恢复云端材料前必须由用户明确确认生成本机副本。");
        }
        if (versionId == Guid.Empty)
        {
            throw new ArgumentException("版本身份不能为空。", nameof(versionId));
        }

        using var operation = BeginOperation();
        if (expectedAccountScope is not null
            && (!string.Equals(
                    expectedAccountScope.ServerUrl,
                    operation.Account.ServerUrl,
                    StringComparison.Ordinal)
                || !string.Equals(
                    expectedAccountScope.AccountId,
                    operation.Account.AccountId,
                    StringComparison.Ordinal)
                || expectedAccountGeneration != AccountGeneration))
        {
            throw new InvalidOperationException(
                "所选服务器笔记来自已切换的账号或服务器；请刷新目录后重试。");
        }

        using var linkedCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void OnScopeChanged() => linkedCancellation.Cancel();
        _api.ExternalScopeChanged += OnScopeChanged;
        string? stagingDirectory = null;
        try
        {
            RequireOperationCurrent(operation);
            var response = await _api.GetNoteMaterialVersionAsync(
                    versionId,
                    linkedCancellation.Token)
                .ConfigureAwait(false)
                ?? throw new InvalidDataException("服务器没有返回固定版本详情。");
            RequireOperationCurrent(operation);
            var serverVersion = RequireResponse(response.Code, response.Message, response.Data);
            ValidateServerVersion(serverVersion, versionId);

            var inputBytes = Encoding.UTF8.GetByteCount(serverVersion.InputJson);
            var manifestBytes = Encoding.UTF8.GetByteCount(serverVersion.ManifestJson);
            if (inputBytes > _restoreLimits.MaxMetadataEntryBytes
                || manifestBytes > _restoreLimits.MaxMetadataEntryBytes)
            {
                throw new InvalidDataException("服务器材料元数据超过客户端单项容量上限。");
            }

            var metadata = ServerNoteMaterialRestoreParser.Parse(
                serverVersion.InputJson,
                serverVersion.ManifestJson);
            if (metadata.NoteId != Guid.Parse(serverVersion.Upload.NoteId)
                || metadata.VersionId != versionId)
            {
                throw new InvalidDataException("服务器版本详情与材料 input 的身份不一致。");
            }

            if (metadata.Files.Count > _restoreLimits.MaxArchiveEntries)
            {
                throw new InvalidDataException("服务器恢复材料文件项超过客户端上限。");
            }

            var totalBytes = metadata.Files.Aggregate(
                checked((long)inputBytes + manifestBytes),
                (total, file) => checked(total + file.SizeBytes));
            if (totalBytes > _restoreLimits.MaxTotalUncompressedBytes)
            {
                throw new InvalidDataException("服务器恢复材料总量超过客户端上限。");
            }

            stagingDirectory = Path.Combine(
                Path.GetTempPath(),
                "pim-server-restore-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingDirectory);
            var stagedFiles = new Dictionary<string, string>(StringComparer.Ordinal);
            var uploadFiles = ValidateUploadFiles(serverVersion.Upload, metadata.Files);
            var remainingBytes = _restoreLimits.MaxTotalUncompressedBytes - inputBytes - manifestBytes;
            foreach (var uploadFile in uploadFiles)
            {
                RequireOperationCurrent(operation);
                var manifestFile = metadata.Files.Single(file =>
                    string.Equals(file.Path, uploadFile.Path, StringComparison.Ordinal));
                var perFileLimit = manifestFile.Kind switch
                {
                    "Document" => _restoreLimits.MaxMetadataEntryBytes,
                    "Markdown" => _restoreLimits.MaxDocumentEntryBytes,
                    "RecordingManifest" => _restoreLimits.MaxMetadataEntryBytes,
                    _ => _restoreLimits.MaxMaterialEntryBytes,
                };
                if (manifestFile.SizeBytes > perFileLimit
                    || manifestFile.SizeBytes > remainingBytes)
                {
                    throw new InvalidDataException(
                        $"服务器材料文件超过客户端预算：{manifestFile.Path}");
                }

                var maxBytes = Math.Max(1, manifestFile.SizeBytes);
                await using var download = await _api.DownloadNoteMaterialFileAsync(
                        versionId,
                        uploadFile.Index,
                        maxBytes,
                        linkedCancellation.Token)
                    .ConfigureAwait(false)
                    ?? throw new InvalidDataException(
                        $"服务器没有返回材料文件：{manifestFile.Path}");
                RequireOperationCurrent(operation);
                if (!string.Equals(
                        download.Headers.Sha256,
                        manifestFile.Sha256,
                        StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"服务器材料响应摘要与固定清单不一致：{manifestFile.Path}");
                }
                if (!string.Equals(
                        download.Headers.FileName,
                        Path.GetFileName(manifestFile.Path),
                        StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"服务器材料响应文件名与固定清单不一致：{manifestFile.Path}");
                }

                var stagedPath = Path.Combine(
                    stagingDirectory,
                    stagedFiles.Count.ToString("D6", CultureInfo.InvariantCulture) + ".bin");
                var copied = await CopyDownloadToFileAsync(
                        download,
                        stagedPath,
                        manifestFile.SizeBytes,
                        maxBytes,
                        linkedCancellation.Token)
                    .ConfigureAwait(false);
                RequireOperationCurrent(operation);
                if (copied.Length != manifestFile.SizeBytes
                    || !string.Equals(copied.Sha256, manifestFile.Sha256, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"服务器材料实际字节与固定清单不一致：{manifestFile.Path}");
                }

                stagedFiles.Add(manifestFile.Path, stagedPath);
                remainingBytes = checked(remainingBytes - copied.Length);
            }

            var noteJson = await ReadBoundedUtf8Async(
                    stagedFiles["note.json"],
                    _restoreLimits.MaxMetadataEntryBytes,
                    linkedCancellation.Token)
                .ConfigureAwait(false);
            var markdown = await ReadBoundedUtf8Async(
                    stagedFiles["document.md"],
                    _restoreLimits.MaxDocumentEntryBytes,
                    linkedCancellation.Token)
                .ConfigureAwait(false);
            RequireOperationCurrent(operation);
            var parsed = ServerNoteMaterialRestoreParser.Parse(
                serverVersion.InputJson,
                serverVersion.ManifestJson,
                markdown);
            var restorePackage = await BuildRestorePackageAsync(
                    parsed,
                    serverVersion.Upload.CreatedAt,
                    noteJson,
                    serverVersion.InputJson,
                    serverVersion.ManifestJson,
                    stagedFiles,
                    stagingDirectory,
                    _restoreLimits,
                    linkedCancellation.Token)
                .ConfigureAwait(false);
            RequireOperationCurrent(operation);
            restorePackage = restorePackage with
            {
                ServerSource = restorePackage.ServerSource with
                {
                    ServerUrl = operation.Account.ServerUrl,
                    AccountId = operation.Account.AccountId,
                },
            };
            var import = await _store.ImportServerRestoreAsync(
                    restorePackage,
                    beforeCommit: () =>
                    {
                        RequireOperationCurrent(operation);
                        return Task.CompletedTask;
                    },
                    linkedCancellation.Token)
                .ConfigureAwait(false);
            RequireOperationCurrent(operation);
            return new CloudNoteMaterialRestoreResult(serverVersion, import);
        }
        catch (OperationCanceledException) when (
            !cancellationToken.IsCancellationRequested
            && linkedCancellation.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "云端笔记账号或服务器在恢复期间已切换；本次恢复已中止，未提交旧账号副本。");
        }
        finally
        {
            _api.ExternalScopeChanged -= OnScopeChanged;
            if (stagingDirectory is not null)
            {
                try
                {
                    Directory.Delete(stagingDirectory, recursive: true);
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>
    /// Reads one page of the server-owned note search. The service validates the
    /// response identity and carries the account/generation snapshot so callers
    /// cannot open an old account's hit after a switch.
    /// </summary>
    public async Task<CloudNoteSearchPage> SearchNotesAsync(
        string query,
        string match = "all",
        string sort = "relevance",
        int page = 1,
        int pageSize = 20,
        IReadOnlyList<string>? noteFields = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedQuery = query?.Trim() ?? string.Empty;
        if (normalizedQuery.Length == 0)
        {
            throw new ArgumentException("搜索关键词不能为空。", nameof(query));
        }
        if (normalizedQuery.Length > 200)
        {
            throw new ArgumentException("搜索关键词最多 200 个字符。", nameof(query));
        }
        if (match is not ("all" or "any"))
        {
            throw new ArgumentOutOfRangeException(nameof(match));
        }
        if (sort is not ("relevance" or "recent_edited" or "recent_created"))
        {
            throw new ArgumentOutOfRangeException(nameof(sort));
        }
        if (page < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(page));
        }
        if (pageSize is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        }
        ValidateSearchNoteFields(noteFields);
        var requestedNoteFields = noteFields is not null && !NoteSearchFields.IsAll(noteFields)
            ? string.Join(",", noteFields)
            : null;

        using var operation = BeginOperation();
        var response = await _api.SearchAsync(
                normalizedQuery,
                "note",
                match,
                sort,
                page,
                pageSize,
                ct: cancellationToken,
                noteFields: requestedNoteFields)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回笔记搜索响应。");
        RequireOperationCurrent(operation);
        var data = RequireResponse(response.Code, response.Message, response.Data);
        var expectedTotalPages = data.TotalCount <= 0
            ? 0
            : (int)Math.Ceiling(data.TotalCount / (double)pageSize);
        if (data.Page != page
            || data.PageSize != pageSize
            || !string.Equals(data.Query, normalizedQuery, StringComparison.Ordinal)
            || !string.Equals(data.Match, match, StringComparison.Ordinal)
            || !string.Equals(data.Sort, sort, StringComparison.Ordinal))
        {
            throw new InvalidDataException("服务器返回的搜索条件与请求不一致。");
        }
        if (!string.Equals(data.Scope, "note", StringComparison.Ordinal)
            || data.TotalCount < 0
            || data.TotalPages < 0
            || data.TotalPages != expectedTotalPages
            || data.Items is null
            || data.Groups is null)
        {
            throw new InvalidDataException("服务器返回的笔记搜索元数据无效。");
        }

        var noteGroup = data.Groups.SingleOrDefault(group =>
            string.Equals(group.Domain, "note", StringComparison.Ordinal));
        if (noteGroup is null)
        {
            throw new InvalidDataException("服务器搜索响应缺少笔记领域。");
        }
        if (noteGroup.TotalCount != data.TotalCount
            || !noteGroup.Items.Select(item => item.Id)
                .SequenceEqual(data.Items.Select(item => item.Id), StringComparer.Ordinal))
        {
            throw new InvalidDataException("服务器返回的笔记分页信息不一致。");
        }
        CloudNoteSearchFailure? failure = null;
        if (noteGroup.Failure is { } groupFailure)
        {
            if (string.IsNullOrWhiteSpace(groupFailure.Code)
                || string.IsNullOrWhiteSpace(groupFailure.Message)
                || string.IsNullOrWhiteSpace(groupFailure.CorrelationId))
            {
                throw new InvalidDataException("服务器返回的搜索失败信息不完整。");
            }
            if (data.Items.Count > 0
                || noteGroup.Items.Count > 0
                || noteGroup.TotalCount != 0)
            {
                throw new InvalidDataException("服务器返回的搜索失败与命中互相矛盾。");
            }

            failure = new CloudNoteSearchFailure(
                groupFailure.Code,
                groupFailure.Message,
                groupFailure.CorrelationId,
                groupFailure.Retryable);
        }

        var items = new List<SearchResult>(data.Items.Count);
        foreach (var item in data.Items)
        {
            if (!string.Equals(item.Domain, "note", StringComparison.Ordinal)
                || !Guid.TryParse(item.Id, out var noteId)
                || noteId == Guid.Empty)
            {
                throw new InvalidDataException("服务器返回了无效的笔记搜索命中。");
            }

            items.Add(item);
        }

        return new CloudNoteSearchPage(
            data.Query,
            data.Match,
            data.Sort,
            data.Page,
            data.PageSize,
            data.TotalCount,
            data.TotalPages,
            data.GeneratedAt,
            items,
            failure,
            operation.Account,
            operation.Generation);
    }

    private static void ValidateSearchNoteFields(IReadOnlyList<string>? noteFields)
    {
        if (noteFields is not null
            && (noteFields.Count == 0
                || noteFields.Distinct(StringComparer.Ordinal).Count() != noteFields.Count
                || noteFields.Any(field => !NoteSearchFields.All.Contains(field, StringComparer.Ordinal))))
        {
            throw new ArgumentException("内容范围必须是非空的六类已知字段。", nameof(noteFields));
        }
    }

    /// <summary>
    /// Resolves the current immutable version of a search hit without writing a
    /// local copy. The caller must obtain explicit confirmation before passing
    /// this version to <see cref="RestoreVersionAsync"/>.
    /// </summary>
    public async Task<CloudNoteCurrentSearchTarget> GetCurrentSearchTargetAsync(
        Guid noteId,
        CancellationToken cancellationToken = default,
        CloudNoteAccountScope? expectedAccountScope = null,
        long? expectedAccountGeneration = null)
    {
        if (noteId == Guid.Empty)
        {
            throw new ArgumentException("笔记身份不能为空。", nameof(noteId));
        }

        using var operation = BeginOperation();
        RequireExpectedScope(operation, expectedAccountScope, expectedAccountGeneration);
        var response = await _api.GetNativeNoteCurrentAsync(noteId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回当前笔记版本。");
        RequireOperationCurrent(operation);
        var version = RequireResponse(response.Code, response.Message, response.Data);
        if (version.Upload is null
            || !Guid.TryParse(version.Upload.NoteId, out var returnedNoteId)
            || returnedNoteId != noteId
            || !Guid.TryParse(version.Upload.VersionId, out var versionId)
            || versionId == Guid.Empty
            || !version.Upload.IsCurrent
            || string.Equals(version.Upload.Phase, "Uploading", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("服务器返回的当前笔记版本身份无效。");
        }

        return new CloudNoteCurrentSearchTarget(
            noteId,
            versionId,
            operation.Account,
            operation.Generation);
    }

    public async Task<NoteMaterialUploadDto> PromoteVersionAsync(
        Guid noteId,
        Guid versionId,
        Guid? expectedCurrentVersionId,
        CancellationToken cancellationToken = default)
    {
        using var operation = BeginOperation();
        var account = operation.Account;
        RequireOperationCurrent(operation);
        var response = await _api.PromoteNoteMaterialVersionAsync(
                versionId,
                new PromoteNoteMaterialVersionRequest
                {
                    ExpectedCurrentVersionId = expectedCurrentVersionId?.ToString("D"),
                },
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回版本选择结果。");
        RequireOperationCurrent(operation);
        var upload = RequireResponse(response.Code, response.Message, response.Data);
        RequireUploadIdentity(upload, noteId, versionId);
        var updatedBinding = new LocalNoteCloudBinding
        {
            NoteId = noteId,
            ServerUrl = account.ServerUrl,
            AccountId = account.AccountId,
            BaseVersionId = ParseOptionalGuid(upload.BaseVersionId),
            CurrentVersionId = ParseOptionalGuid(upload.CurrentVersionId),
            LastVersionId = versionId,
            Phase = upload.Phase,
            HasConflict = upload.HasConflict,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        RequireOperationCurrent(operation);
        await _store.SaveCloudBindingAsync(updatedBinding, cancellationToken);
        try
        {
            RequireOperationCurrent(operation);
        }
        catch
        {
            try
            {
                await _store.RemoveCloudBindingAsync(updatedBinding, CancellationToken.None);
            }
            catch
            {
                // The binding remains owner/server scoped and cannot be consumed by the new session.
            }

            throw;
        }

        return upload;
    }

    public async Task<IReadOnlyList<NoteDerivedArtifactDto>> GetDerivedArtifactsAsync(
        Guid noteId,
        CancellationToken cancellationToken = default)
    {
        using var operation = BeginOperation();
        RequireOperationCurrent(operation);
        var response = await _api.GetNoteDerivedArtifactsAsync(noteId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回派生结果。");
        RequireOperationCurrent(operation);
        return RequireResponse(response.Code, response.Message, response.Data);
    }

    public async Task<NoteDerivedVersionDto> GetDerivedVersionAsync(
        Guid artifactId,
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        using var operation = BeginOperation();
        RequireOperationCurrent(operation);
        var response = await _api.GetNoteDerivedArtifactVersionAsync(
                artifactId,
                versionId,
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回派生版本。");
        RequireOperationCurrent(operation);
        return RequireResponse(response.Code, response.Message, response.Data);
    }

    public async Task<NoteDerivedMutationDto> SaveManualRevisionAsync(
        Guid artifactId,
        Guid? expectedHeadVersionId,
        string expectedHeadRevision,
        string contentMarkdown,
        CancellationToken cancellationToken = default)
    {
        using var operation = BeginOperation();
        var request = new SaveNoteDerivedManualRevisionRequest
        {
            ContentMarkdown = contentMarkdown ?? string.Empty,
            ExpectedHeadRevision = expectedHeadRevision,
            ExpectedHeadVersionId = expectedHeadVersionId?.ToString("D"),
            RevisionId = Guid.NewGuid().ToString("D"),
        };
        RequireOperationCurrent(operation);
        var response = await _api.SaveNoteDerivedManualRevisionAsync(artifactId, request, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回人工修订结果。");
        RequireOperationCurrent(operation);
        return RequireResponse(response.Code, response.Message, response.Data);
    }

    public async Task<NoteDerivedArtifactDto> SelectDerivedVersionAsync(
        Guid artifactId,
        Guid versionId,
        string expectedHeadRevision,
        CancellationToken cancellationToken = default)
    {
        using var operation = BeginOperation();
        var response = await _api.SelectNoteDerivedArtifactVersionAsync(
                artifactId,
                new SelectNoteDerivedVersionRequest
                {
                    ExpectedHeadRevision = expectedHeadRevision,
                    VersionId = versionId.ToString("D"),
                },
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回版本选择结果。");
        RequireOperationCurrent(operation);
        return RequireResponse(response.Code, response.Message, response.Data);
    }

    /// <summary>
    /// Reads the owner-scoped high-level status for exactly one immutable
    /// server material version. The response must echo the requested
    /// note/version identity before the caller may display it.
    /// </summary>
    public async Task<NoteProcessingStatusDto> GetProcessingStatusAsync(
        Guid noteId,
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        if (noteId == Guid.Empty)
        {
            throw new ArgumentException("笔记标识不能为空。", nameof(noteId));
        }
        if (versionId == Guid.Empty)
        {
            throw new ArgumentException("固定版本标识不能为空。", nameof(versionId));
        }

        using var operation = BeginOperation();
        RequireOperationCurrent(operation);
        var response = await _api.GetNoteProcessingStatusAsync(
                noteId,
                versionId,
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回笔记处理状态。");
        RequireOperationCurrent(operation);
        var status = RequireResponse(response.Code, response.Message, response.Data);
        if (!Guid.TryParse(status.NoteId, out var returnedNoteId)
            || returnedNoteId != noteId
            || !Guid.TryParse(status.VersionId, out var returnedVersionId)
            || returnedVersionId != versionId
            || !Guid.TryParse(status.ProcessingId, out var processingId)
            || processingId == Guid.Empty)
        {
            throw new InvalidDataException(
                "服务器返回的笔记处理状态与所选固定版本不一致；界面未更新。");
        }

        return status;
    }

    public async Task<IReadOnlyList<NoteAsrSourceDto>> GetMaterialSourcesAsync(
        int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        using var operation = BeginOperation();
        if (pageSize is < 1 or > 50)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        }

        var result = new List<NoteAsrSourceDto>();
        for (var offset = 0; ; offset = checked(offset + pageSize))
        {
            RequireOperationCurrent(operation);
            var response = await _api.GetNoteAsrSourcesAsync(offset, pageSize, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidDataException("服务器没有返回材料版本目录。");
            RequireOperationCurrent(operation);
            var page = RequireResponse(response.Code, response.Message, response.Data);
            result.AddRange(page.Items);
            if (result.Count >= page.Total || page.Items.Count == 0)
            {
                return result;
            }
        }
    }

    public async Task<IReadOnlyList<NoteDerivedTaskDto>> GetDerivedTasksAsync(
        Guid? noteId = null,
        CancellationToken cancellationToken = default)
    {
        using var operation = BeginOperation();
        var response = await _api.GetNoteDerivedTasksAsync(noteId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回派生任务。");
        RequireOperationCurrent(operation);
        return RequireResponse(response.Code, response.Message, response.Data);
    }

    public long AccountGeneration => Interlocked.Read(ref _accountGeneration);

    public CloudNoteAccountScope? CurrentAccountScope
    {
        get
        {
            try
            {
                return _accountProvider();
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }
    }

    private async Task<IReadOnlyList<NoteMaterialUploadDto>> LoadVersionsAsync(
        Guid noteId,
        CloudOperation operation,
        CancellationToken cancellationToken)
    {
        RequireOperationCurrent(operation);
        var response = await _api.GetNoteMaterialVersionsAsync(noteId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回固定版本列表。");
        RequireOperationCurrent(operation);
        return RequireResponse(response.Code, response.Message, response.Data);
    }

    public async Task PrepareUploadsForExitAsync(CancellationToken cancellationToken)
    {
        await _pauseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            UploadTicket[] pending;
            lock (_uploads)
            {
                _exitHold = true;
                foreach (var ticket in _uploads)
                {
                    _exitReceipts.Add(ticket);
                    ticket.Pausing = !ticket.Caller.IsCancellationRequested;
                }
                pending = _exitReceipts.ToArray();
            }
            foreach (var ticket in pending.Where(item => item.Pausing))
            {
                try { ticket.Stop.Cancel(); }
                catch (ObjectDisposedException) when (ticket.Finished.Task.IsCompleted) { }
            }
            foreach (var ticket in pending)
            {
                await ticket.Finished.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                await VerifyExitReceiptAsync(ticket, cancellationToken).ConfigureAwait(false);
                lock (_uploads)
                {
                    _exitReceipts.Remove(ticket);
                    if (ticket.Saved?.Phase == "PausedForExit") _pausedHere.Add(ticket.TaskId);
                }
            }
        }
        finally { _pauseGate.Release(); }
    }

    public void PreventNewUploadsForExit()
    {
        lock (_uploads) _exitHold = true;
    }

    public void AllowUploadsAfterExitFailure()
    {
        lock (_uploads)
        {
            _exitHold = false;
            // A failed exit leaves the paused rows intact, but the same
            // process must be able to resume them in place after the fault is
            // cleared. A successful exit never reaches this method.
            _pausedHere.Clear();
        }
        WakeAutomaticUploads();
    }

    public async Task ResumePausedUploadsAsync(CancellationToken cancellationToken = default)
    {
        var account = CurrentAccountScope;
        if (account is null) return;
        var generation = AccountGeneration;
        await ReconcileAutomaticUploadStateAsync(account, requeueAuthentication: true, cancellationToken)
            .ConfigureAwait(false);
        var automaticTasks = await _store.ListAutomaticUploadTasksAsync(
                account.ServerUrl,
                account.AccountId,
                cancellationToken)
            .ConfigureAwait(false);
        if (automaticTasks.Any(task => IsAutomaticUploadPending(task.Phase)
            && task.Phase != "AuthenticationRequired"))
        {
            EnsureAutomaticScheduler();
            WakeAutomaticUploads();
        }
        if (!await _resumeGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        try
        {
            lock (_uploads) if (_exitHold) return;
            var rows = await _store.ListCloudBindingsAsync(account.ServerUrl, account.AccountId, cancellationToken).ConfigureAwait(false);
            List<Exception> errors = [];
            foreach (var row in rows.Where(item => !item.IsAutomatic
                         && item.Phase == "PausedForExit" && item.UploadAttemptId is not null))
            {
                if (CurrentAccountScope != account || AccountGeneration != generation) return;
                lock (_uploads)
                {
                    if (_exitHold) return;
                    if (row.UploadTaskId is { } taskId && _pausedHere.Contains(taskId)) continue;
                    if (_uploads.Any(item => item.NoteId == row.NoteId && item.Account == account)) continue;
                }
                try { await RunUploadAsync(row.NoteId, row.LastVersionId, row, cancellationToken, automatic: false).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count != 0) throw new AggregateException("部分原上传任务尚未恢复。", errors);
        }
        finally { _resumeGate.Release(); }
    }

    private static bool IsTemporaryUploadFailure(Exception error) =>
        error is TimeoutException or OperationCanceledException
        || error is HttpRequestException request && (request.StatusCode is null || (int)request.StatusCode >= 500
            || (int)request.StatusCode is 408 or 429);

    internal static AutomaticUploadFailure ClassifyAutomaticUploadFailure(Exception error)
    {
        var apiResponse = error as NoteApiResponseException
            ?? error.InnerException as NoteApiResponseException;
        var operationResponse = error as CloudOperationResponseException
            ?? error.InnerException as CloudOperationResponseException;
        var request = error as HttpRequestException ?? error.InnerException as HttpRequestException;
        var status = apiResponse?.StatusCode ?? request?.StatusCode;
        var retryAfter = apiResponse?.RetryAfter;
        var code = apiResponse?.Code ?? operationResponse?.Code;
        if (status == HttpStatusCode.TooManyRequests)
        {
            return new AutomaticUploadFailure("RateLimited", AutomaticUploadFailureKind.RateLimited,
                true, retryAfter, status, code);
        }
        if (status == HttpStatusCode.Unauthorized)
        {
            return new AutomaticUploadFailure("AuthenticationRequired",
                AutomaticUploadFailureKind.AuthenticationRequired, false, StatusCode: status, Code: code);
        }
        if (status == HttpStatusCode.Forbidden)
        {
            return new AutomaticUploadFailure("PermissionRequired",
                AutomaticUploadFailureKind.PermissionRequired, false, StatusCode: status, Code: code);
        }

        var reason = apiResponse?.Reason ?? operationResponse?.Message ?? error.GetBaseException().Message;
        if (reason.Contains("登录", StringComparison.Ordinal)
            || reason.Contains("认证", StringComparison.Ordinal)
            || reason.Contains("token", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("未登录", StringComparison.Ordinal))
        {
            return new AutomaticUploadFailure(
                "AuthenticationRequired",
                AutomaticUploadFailureKind.AuthenticationRequired,
                false,
                StatusCode: status,
                Code: code);
        }
        if (reason.Contains("权限", StringComparison.Ordinal)
            || reason.Contains("forbidden", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("无权", StringComparison.Ordinal)
            || reason.Contains("禁止", StringComparison.Ordinal))
        {
            return new AutomaticUploadFailure(
                "PermissionRequired",
                AutomaticUploadFailureKind.PermissionRequired,
                false,
                StatusCode: status,
                Code: code);
        }
        if ((int?)status is 413 or 507
            || (reason?.Contains("quota", StringComparison.OrdinalIgnoreCase) ?? false)
            || (reason?.Contains("storage", StringComparison.OrdinalIgnoreCase) ?? false)
            || (reason?.Contains("limit", StringComparison.OrdinalIgnoreCase) ?? false)
            || (reason?.Contains("容量", StringComparison.Ordinal) ?? false)
            || (reason?.Contains("限额", StringComparison.Ordinal) ?? false)
            || (reason?.Contains("空间不足", StringComparison.Ordinal) ?? false))
        {
            return new AutomaticUploadFailure(
                "QuotaExceeded",
                AutomaticUploadFailureKind.QuotaExceeded,
                false,
                StatusCode: status,
                Code: code);
        }
        if (status is HttpStatusCode.BadRequest
            or HttpStatusCode.Conflict
            or HttpStatusCode.UnprocessableEntity)
        {
            var checksumFailure = reason?.Contains("摘要", StringComparison.Ordinal) == true
                || reason?.Contains("SHA", StringComparison.OrdinalIgnoreCase) == true
                || reason?.Contains("hash", StringComparison.OrdinalIgnoreCase) == true;
            return new AutomaticUploadFailure(
                checksumFailure ? "ChecksumFailed" : "ValidationFailed",
                checksumFailure ? AutomaticUploadFailureKind.ChecksumFailed
                    : AutomaticUploadFailureKind.ValidationFailed,
                false,
                StatusCode: status,
                Code: code);
        }
        if (error is InvalidDataException
            || error.InnerException is InvalidDataException
            || reason?.Contains("摘要", StringComparison.Ordinal) == true
            || reason?.Contains("校验", StringComparison.Ordinal) == true
            || reason?.Contains("manifest", StringComparison.OrdinalIgnoreCase) == true)
        {
            var checksum = reason?.Contains("摘要", StringComparison.Ordinal) == true
                || reason?.Contains("SHA", StringComparison.OrdinalIgnoreCase) == true
                || reason?.Contains("hash", StringComparison.OrdinalIgnoreCase) == true;
            return new AutomaticUploadFailure(
                checksum ? "ChecksumFailed" : "ValidationFailed",
                checksum ? AutomaticUploadFailureKind.ChecksumFailed : AutomaticUploadFailureKind.ValidationFailed,
                false,
                StatusCode: status,
                Code: code);
        }
        if (status == HttpStatusCode.RequestTimeout
            || status is { } serverStatus && (int)serverStatus >= 500
            || error is TimeoutException or TaskCanceledException
            || error is HttpRequestException { StatusCode: null })
        {
            return new AutomaticUploadFailure(
                "RetryScheduled",
                AutomaticUploadFailureKind.TemporaryNetwork,
                true,
                StatusCode: status,
                Code: code);
        }

        return new AutomaticUploadFailure(
            "Failed",
            AutomaticUploadFailureKind.Unknown,
            false,
            StatusCode: status,
            Code: code);
    }

    internal static bool IsOfflineTemporaryUploadFailure(Exception error, bool networkAvailable)
    {
        if (networkAvailable)
        {
            return false;
        }

        return error is HttpRequestException { StatusCode: null } or TimeoutException or TaskCanceledException
            || error.InnerException is HttpRequestException { StatusCode: null } or TimeoutException or TaskCanceledException;
    }

    internal static TimeSpan AutomaticRetryDelay(int retryCount)
    {
        var seconds = Math.Min(900, 15 * Math.Pow(2, Math.Clamp(retryCount - 1, 0, 20)));
        return TimeSpan.FromSeconds(seconds);
    }

    internal static bool ShouldScheduleAutomaticRetry(int consecutiveFailures)
        => consecutiveFailures < MaximumAutomaticUploadFailures;

    internal static DateTimeOffset ComputeAutomaticRetryAt(
        DateTimeOffset now,
        TimeSpan? retryAfter,
        int retryCount)
    {
        var delay = retryAfter ?? AutomaticRetryDelay(retryCount);
        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        var maximumDelay = DateTimeOffset.MaxValue - now;
        return delay >= maximumDelay ? DateTimeOffset.MaxValue : now + delay;
    }

    private static string SourceDigest(ServerNoteMaterialBundle bundle)
    {
        var input = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(bundle.InputJson));
        var manifest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(bundle.ManifestJson));
        return Convert.ToHexString(SHA256.HashData([.. input, .. manifest]));
    }

    private static bool SameReceipt(LocalNoteCloudBinding expected, LocalNoteCloudBinding? actual)
        => actual is not null && expected.NoteId == actual.NoteId && expected.LastVersionId == actual.LastVersionId
            && expected.ServerUrl == actual.ServerUrl && expected.AccountId == actual.AccountId
            && expected.UploadAttemptId == actual.UploadAttemptId && expected.UploadTaskId == actual.UploadTaskId
            && expected.UpdatedAt == actual.UpdatedAt && expected.Phase == actual.Phase
            && expected.CurrentVersionId == actual.CurrentVersionId && expected.BaseVersionId == actual.BaseVersionId
            && expected.HasConflict == actual.HasConflict
            && expected.UploadSourceSha256 == actual.UploadSourceSha256 && expected.UploadPartSize == actual.UploadPartSize
            && expected.NeedsUploadBaseLookup == actual.NeedsUploadBaseLookup
            && expected.IsAutomatic == actual.IsAutomatic
            && expected.AutomaticRetryCount == actual.AutomaticRetryCount
            && expected.NextAttemptAt == actual.NextAttemptAt
            && expected.UploadFailureKind == actual.UploadFailureKind
            && expected.UploadFailureCode == actual.UploadFailureCode
            && (expected.ConfirmedUploadParts is null ? actual.ConfirmedUploadParts is null :
                actual.ConfirmedUploadParts is { } parts && parts.Count == expected.ConfirmedUploadParts.Count
                && expected.ConfirmedUploadParts.All(pair => parts.TryGetValue(pair.Key, out var indexes)
                    && indexes.SequenceEqual(pair.Value)));

    private static Dictionary<int, int[]>? CloneParts(
        IReadOnlyDictionary<int, int[]>? parts)
        => parts?.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.ToArray());

    private async Task VerifyExitReceiptAsync(UploadTicket ticket, CancellationToken cancellationToken)
    {
        var disk = await _store.LoadCloudBindingAsync(ticket.NoteId, ticket.Account.ServerUrl,
            ticket.Account.AccountId, cancellationToken).ConfigureAwait(false);
        if (ticket.Saved is not null && !SameReceipt(ticket.Saved, disk))
            throw new IOException("原上传任务的持久回执已不同，未覆盖新任务。");
        if (ticket.Saved is { Phase: not ("Failed" or "Cancelled" or "PausedForExit") }) return;

        var bundle = await _builder.BuildAsync(ticket.NoteId, ticket.VersionId, cancellationToken).ConfigureAwait(false);
        var source = SourceDigest(bundle);
        if ((ticket.Source ?? ticket.Resume?.UploadSourceSha256) is { } expected && source != expected)
            throw new IOException("原笔记固定版本的材料摘要已不同，未确认暂停。");
        if (ticket.PartSize is null && ticket.CarriedPartSize is not null)
        {
            var carried = ticket.Before;
            if (carried is null
                || carried.LastVersionId != ticket.VersionId
                || carried.UploadSourceSha256 != source
                || (carried.UploadTaskId ?? carried.UploadAttemptId) != ticket.TaskId)
            {
                throw new IOException(
                    "原上传任务的固定版本、任务或材料摘要已不同，未确认暂停。");
            }
        }
        if (ticket.Saved is not null) return;
        var before = ticket.Started ?? ticket.Before;
        if (!ticket.ReadBefore && disk is not null)
            throw new IOException("启动时未能读取原上传绑定，未覆盖现有任务。");
        // A build-phase exit cancellation can happen before the carried
        // fields are copied into the ticket. Never replace a same-task,
        // same-version, same-source receipt with a blank part receipt.
        var prior = ticket.Before;
        var preservePrevious = ticket.PartSize is null
            && ticket.CarriedPartSize is null
            && prior is { UploadPartSize: > 0 }
            && prior.LastVersionId == ticket.VersionId
            && prior.UploadSourceSha256 == source
            && (prior.UploadTaskId ?? prior.UploadAttemptId) == ticket.TaskId;
        var desired = ticket.Desired ??= (ticket.Started ?? new LocalNoteCloudBinding
        {
            NoteId = ticket.NoteId, LastVersionId = ticket.VersionId,
            AccountId = ticket.Account.AccountId, ServerUrl = ticket.Account.ServerUrl,
            BaseVersionId = before?.LastVersionId == ticket.VersionId ? before.BaseVersionId : before?.CurrentVersionId,
            CurrentVersionId = before?.CurrentVersionId,
            NeedsUploadBaseLookup = before is null || before.NeedsUploadBaseLookup,
            Phase = "Uploading", UpdatedAt = DateTimeOffset.UtcNow
        }) with
        {
            Phase = ticket.Pausing ? "PausedForExit" : "Cancelled",
            UploadTaskId = ticket.TaskId, UploadAttemptId = ticket.Attempt, UploadSourceSha256 = source,
            UploadPartSize = ticket.PartSize ?? ticket.CarriedPartSize
                ?? (preservePrevious ? prior!.UploadPartSize : null),
            ConfirmedUploadParts = ticket.PartSize is not null
                ? ticket.Parts.ToDictionary(pair => pair.Key, pair => pair.Value.Order().ToArray())
                : ticket.CarriedParts is not null
                    ? CloneParts(ticket.CarriedParts)
                    : preservePrevious ? CloneParts(prior!.ConfirmedUploadParts) : null,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        if (!SameReceipt(desired, disk)
            && !await _store.SaveCloudBindingIfUnchangedAsync(desired, before, cancellationToken).ConfigureAwait(false))
            throw new IOException("暂停期间原任务已被替换，没有覆盖较新的上传回执。");
        var readback = await _store.LoadCloudBindingAsync(ticket.NoteId, ticket.Account.ServerUrl,
            ticket.Account.AccountId, cancellationToken).ConfigureAwait(false);
        if (!SameReceipt(desired, readback)) throw new IOException("无法回读本次上传暂停的持久状态。");
        ticket.Saved = desired;
        if (ticket.IsAutomatic)
        {
            await UpdateAutomaticTaskAfterPauseAsync(ticket, desired, cancellationToken)
                .ConfigureAwait(false);
        }
        NotifyUploadState(desired);
    }

    private async Task UpdateAutomaticTaskAfterPauseAsync(
        UploadTicket ticket,
        LocalNoteCloudBinding binding,
        CancellationToken cancellationToken)
    {
        var task = (await _store.ListAutomaticUploadTasksAsync(
                ticket.Account.ServerUrl,
                ticket.Account.AccountId,
                cancellationToken)
            .ConfigureAwait(false))
            .SingleOrDefault(item => item.TaskId == ticket.TaskId);
        if (task is null)
        {
            throw new IOException("退出时自动上传任务已消失，没有确认暂停状态。");
        }

        var paused = task with
        {
            Phase = binding.Phase,
            NextAttemptAt = null,
            Error = binding.UploadError,
            FailureKind = binding.UploadFailureKind,
            FailureCode = binding.UploadFailureCode,
            UpdatedAt = binding.UpdatedAt,
        };
        if (!await _store.SaveAutomaticUploadTaskIfUnchangedAsync(paused, task, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new IOException("退出时自动上传任务已变化，没有确认暂停状态。");
        }
    }

    private async Task ReconcileAutomaticUploadStateAsync(
        CloudNoteAccountScope account,
        bool requeueAuthentication,
        CancellationToken cancellationToken)
    {
        var tasks = await _store.ListAutomaticUploadTasksAsync(
                account.ServerUrl,
                account.AccountId,
                cancellationToken)
            .ConfigureAwait(false);
        foreach (var task in tasks)
        {
            var updatedTask = task;
            if (task.Phase == "Uploading"
                || requeueAuthentication && task.Phase == "AuthenticationRequired")
            {
                updatedTask = task with
                {
                    Phase = "Queued",
                    NextAttemptAt = null,
                    Error = null,
                    FailureKind = null,
                    FailureCode = null,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                if (!await _store.SaveAutomaticUploadTaskIfUnchangedAsync(
                        updatedTask,
                        task,
                        cancellationToken)
                    .ConfigureAwait(false))
                {
                    continue;
                }
            }

            if (IsAutomaticUploadPending(updatedTask.Phase))
            {
                continue;
            }

            var binding = await _store.LoadCloudBindingAsync(
                    updatedTask.NoteId,
                    updatedTask.ServerUrl,
                    updatedTask.AccountId,
                    cancellationToken)
                .ConfigureAwait(false);
            var reconciled = (binding ?? new LocalNoteCloudBinding
            {
                NoteId = updatedTask.NoteId,
                ServerUrl = updatedTask.ServerUrl,
                AccountId = updatedTask.AccountId,
                LastVersionId = updatedTask.VersionId,
                Phase = updatedTask.Phase,
                HasConflict = false,
                UpdatedAt = DateTimeOffset.UtcNow,
            }) with
            {
                LastVersionId = updatedTask.VersionId,
                Phase = updatedTask.Phase,
                UploadTaskId = updatedTask.TaskId,
                UploadError = updatedTask.Error,
                UploadFailureKind = updatedTask.FailureKind,
                UploadFailureCode = updatedTask.FailureCode,
                AutomaticRetryCount = updatedTask.RetryCount,
                NextAttemptAt = updatedTask.NextAttemptAt,
                IsAutomatic = true,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            if (await _store.SaveCloudBindingIfUnchangedAsync(
                    reconciled,
                    binding,
                    cancellationToken)
                .ConfigureAwait(false))
            {
                NotifyUploadState(reconciled);
                NotifyAutomaticUploadNeedsAttention(reconciled);
            }
        }
    }

    private async Task SaveUploadFailureAsync(
        UploadTicket ticket,
        string phase,
        string error,
        CancellationToken cancellationToken,
        string? correlationId = null,
        AutomaticUploadFailure? automaticFailure = null)
    {
        var persistedBefore = ticket.Started ?? ticket.Resume ?? ticket.Before;

        LocalNoteAutomaticUploadTask? automaticTask = null;
        if (ticket.IsAutomatic)
        {
            automaticTask = (await _store.ListAutomaticUploadTasksAsync(
                    ticket.Account.ServerUrl,
                    ticket.Account.AccountId,
                    cancellationToken)
                .ConfigureAwait(false))
                .SingleOrDefault(task => task.TaskId == ticket.TaskId);
            if (automaticTask is null)
            {
                throw new IOException("自动上传任务在失败分类前已消失。");
            }
        }

        var previousRetryCount = automaticTask?.RetryCount ?? persistedBefore?.AutomaticRetryCount ?? 0;
        var retryCount = automaticFailure?.Retry == true
            ? checked(previousRetryCount + 1)
            : previousRetryCount;
        var scheduleRetry = automaticFailure?.Retry == true
            && ShouldScheduleAutomaticRetry(retryCount);
        DateTimeOffset? retryAt = scheduleRetry
            ? ComputeAutomaticRetryAt(DateTimeOffset.UtcNow, automaticFailure!.RetryAfter, retryCount)
            : null;
        var failurePhase = automaticFailure?.Retry == true && !scheduleRetry
            ? "Failed"
            : phase;
        var previous = persistedBefore is { } stored
            && stored.LastVersionId == ticket.VersionId
                ? stored
                : new LocalNoteCloudBinding
                {
                    NoteId = ticket.NoteId,
                    ServerUrl = ticket.Account.ServerUrl,
                    AccountId = ticket.Account.AccountId,
                    BaseVersionId = persistedBefore?.CurrentVersionId,
                    CurrentVersionId = persistedBefore?.CurrentVersionId,
                    LastVersionId = ticket.VersionId,
                    Phase = "Queued",
                    HasConflict = false,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    UploadTaskId = ticket.TaskId,
                    IsAutomatic = ticket.IsAutomatic,
                    AutomaticRetryCount = previousRetryCount,
                    NeedsUploadBaseLookup = persistedBefore is null
                        || persistedBefore.NeedsUploadBaseLookup,
                };
        var failed = previous with
        {
            Phase = failurePhase,
            UploadAttemptId = ticket.Attempt,
            UploadTaskId = ticket.TaskId,
            UploadPartSize = ticket.PartSize ?? ticket.CarriedPartSize,
            ConfirmedUploadParts = ticket.PartSize is null ? CloneParts(ticket.CarriedParts) :
                ticket.Parts.ToDictionary(pair => pair.Key, pair => pair.Value.Order().ToArray()),
            UploadError = NoteProcessingStatusView.SanitizeUserVisibleText(error),
            UploadCorrelationId = correlationId,
            IsAutomatic = ticket.IsAutomatic,
            AutomaticRetryCount = retryCount,
            NextAttemptAt = retryAt,
            UploadFailureKind = automaticFailure?.Kind,
            UploadFailureCode = automaticFailure?.Code,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        ticket.Desired = failed;
        if (automaticTask is not null && automaticFailure is not null)
        {
            var updatedTask = automaticTask with
            {
                Phase = failurePhase,
                RetryCount = retryCount,
                NextAttemptAt = retryAt,
                Error = failed.UploadError,
                FailureKind = automaticFailure.Kind,
                FailureCode = automaticFailure.Code,
                UpdatedAt = failed.UpdatedAt,
            };
            if (!await _store.SaveAutomaticUploadTaskIfUnchangedAsync(
                    updatedTask,
                    automaticTask,
                    cancellationToken)
                .ConfigureAwait(false))
            {
                throw new IOException("自动上传失败状态未保存：队列任务已被更新。");
            }
        }
        var saved = ticket.Started is not null
            ? await _store.SaveCloudBindingIfAttemptAsync(failed, ticket.Attempt, cancellationToken)
                .ConfigureAwait(false)
            : await _store.SaveCloudBindingIfUnchangedAsync(failed, persistedBefore, cancellationToken)
                .ConfigureAwait(false);
        if (!saved)
            throw new IOException("上传状态未保存：原任务已被替换。");
        ticket.Saved = failed;
        NotifyUploadState(failed);
        if (automaticFailure is not null)
        {
            var retryDetails = automaticFailure.Retry
                ? $" consecutiveFailures={retryCount}/{MaximumAutomaticUploadFailures}"
                    + (retryAt is { } due ? $" nextAttemptUtc={due:O}" : " automaticRetryPaused=true")
                : string.Empty;
            try
            {
                _automaticUploadFailureLogger?.Invoke(
                    $"Automatic recording upload failed; noteId={ticket.NoteId:D}; versionId={ticket.VersionId:D};"
                    + $"taskId={ticket.TaskId:D}; kind={automaticFailure.Kind}; phase={failurePhase};"
                    + (automaticFailure.StatusCode is { } status ? $" httpStatus={(int)status};" : string.Empty)
                    + (automaticFailure.Code is { } code ? $" serverCode={code};" : string.Empty)
                    + retryDetails
                    + (correlationId is { Length: > 0 } id ? $" correlationId={id}" : string.Empty));
            }
            catch
            {
                // Diagnostics cannot invalidate the persisted queue and receipt.
            }

            if (!automaticFailure.Retry || retryAt is null)
            {
                NotifyAutomaticUploadNeedsAttention(failed);
            }
        }
    }

    private void NotifyAutomaticUploadNeedsAttention(LocalNoteCloudBinding binding)
    {
        try
        {
            AutomaticUploadNeedsAttention?.Invoke(binding);
        }
        catch
        {
            // A notification observer cannot invalidate a persisted upload result.
        }
    }

    private void NotifyUploadState(LocalNoteCloudBinding binding)
    {
        try
        {
            UploadStateChanged?.Invoke(binding);
        }
        catch
        {
            // UI observers cannot turn a durable local write into an upload failure.
        }
    }

    private static void ValidateServerVersion(NoteMaterialVersionDto version, Guid versionId)
    {
        if (version.Upload is null
            || version.Upload.Files is null
            || !Guid.TryParse(version.Upload.NoteId, out var noteId)
            || noteId == Guid.Empty
            || !Guid.TryParse(version.Upload.VersionId, out var actualVersionId)
            || actualVersionId != versionId
            || string.Equals(version.Upload.Phase, "Uploading", StringComparison.OrdinalIgnoreCase)
            || version.Upload.Files.Count == 0)
        {
            throw new InvalidDataException("服务器固定版本尚未完成或身份无效。");
        }
    }

    private static void ValidateServerVersionManifest(
        NoteMaterialVersionDto serverVersion,
        ServerNoteMaterialBundle localBundle,
        ServerNoteMaterialRestorePackage parsed)
    {
        var serverFiles = ValidateUploadFiles(serverVersion.Upload, parsed.Files);
        if (localBundle.Files.Count != parsed.Files.Count
            || localBundle.Files.Count != serverFiles.Count)
        {
            throw new InvalidDataException(
                "服务器固定版本清单与本机固定版本文件数量不一致；本机原件保留。");
        }

        for (var index = 0; index < localBundle.Files.Count; index++)
        {
            var local = localBundle.Files[index];
            var manifest = parsed.Files[index];
            var upload = serverFiles[index];
            if (!string.Equals(local.Path, manifest.Path, StringComparison.Ordinal)
                || !string.Equals(local.Kind, manifest.Kind, StringComparison.Ordinal)
                || !string.Equals(local.Sha256, manifest.Sha256, StringComparison.Ordinal)
                || local.SizeBytes != manifest.SizeBytes
                || !string.Equals(upload.Path, local.Path, StringComparison.Ordinal)
                || !string.Equals(upload.Kind, local.Kind, StringComparison.Ordinal)
                || !string.Equals(upload.Sha256, local.Sha256, StringComparison.Ordinal)
                || upload.SizeBytes != local.SizeBytes)
            {
                throw new InvalidDataException(
                    $"服务器固定版本清单与本机指纹不一致：{local.Path}；本机原件保留。");
            }
        }
    }

    private static void ValidateServerManifestAgainstReceipt(
        NoteMaterialVersionDto serverVersion,
        LocalNotePayloadCleanupReceipt receipt,
        ServerNoteMaterialRestorePackage parsed)
    {
        _ = ValidateUploadFiles(serverVersion.Upload, parsed.Files);
        var manifestSha = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(serverVersion.ManifestJson)))
            .ToLowerInvariant();
        if (!string.Equals(manifestSha, receipt.ManifestSha256, StringComparison.OrdinalIgnoreCase)
            || receipt.Files.Count != parsed.Files.Count)
        {
            throw new InvalidDataException(
                "服务器固定版本 manifest 与此前整版回执不一致；本机原件保留。");
        }

        var files = receipt.Files.OrderBy(file => file.Index).ToArray();
        for (var index = 0; index < files.Length; index++)
        {
            var receiptFile = files[index];
            var manifestFile = parsed.Files[index];
            if (receiptFile.Index != index
                || !string.Equals(
                    receiptFile.Path,
                    manifestFile.Path,
                    StringComparison.Ordinal)
                || !string.Equals(
                    receiptFile.Kind,
                    manifestFile.Kind,
                    StringComparison.Ordinal)
                || !string.Equals(
                    receiptFile.Sha256,
                    manifestFile.Sha256,
                    StringComparison.Ordinal)
                || receiptFile.SizeBytes != manifestFile.SizeBytes)
            {
                throw new InvalidDataException(
                    $"服务器固定版本 manifest 与此前整版回执不一致：{manifestFile.Path}；本机原件保留。");
            }
        }
    }

    private static void ValidateUploadMatchesBundle(
        NoteMaterialUploadDto upload,
        ServerNoteMaterialBundle bundle)
    {
        if (upload.Files.Count != bundle.Files.Count
            || upload.Files.Select(file => file.Index).Distinct().Count()
                != bundle.Files.Count)
        {
            throw new InvalidDataException("服务器完成回执的文件数量与本机固定清单不一致。");
        }

        var files = upload.Files.OrderBy(file => file.Index).ToArray();
        for (var index = 0; index < files.Length; index++)
        {
            var serverFile = files[index];
            var localFile = bundle.Files[index];
            if (serverFile.Index != index
                || !string.Equals(serverFile.Path, localFile.Path, StringComparison.Ordinal)
                || !string.Equals(serverFile.Kind, localFile.Kind, StringComparison.Ordinal)
                || !string.Equals(serverFile.Sha256, localFile.Sha256, StringComparison.Ordinal)
                || serverFile.SizeBytes != localFile.SizeBytes)
            {
                throw new InvalidDataException(
                    $"服务器完成回执的固定清单与本机不一致：{localFile.Path}；本机原件保留。");
            }
        }
    }

    private async Task<LocalNotePayloadCleanupResult> CleanupAfterCompleteAsync(
        CloudOperation operation,
        CloudNoteAccountScope account,
        ServerNoteMaterialBundle bundle,
        NoteMaterialUploadDto upload,
        CancellationToken cancellationToken)
    {
        try
        {
            RequireOperationCurrent(operation);
            ValidateUploadMatchesBundle(upload, bundle);
            if (!IsCompleteUploadPhase(upload.Phase))
            {
                return new LocalNotePayloadCleanupResult(
                    LocalNotePayloadCleanupOutcome.Retained,
                    string.Equals(
                        upload.Phase,
                        "Conflict",
                        StringComparison.OrdinalIgnoreCase)
                        ? "服务器已完整保存冲突候选；本机正文和固定材料进入安全清理。"
                        : "服务器上传回执尚未完成；本机原件保留。",
                    null,
                    [],
                    0);
            }

            if (_storageSettings is not null
                && !(await _storageSettings.LoadAsync(cancellationToken)
                    .ConfigureAwait(false)).Settings.AutomaticCleanupEnabled)
            {
                return new LocalNotePayloadCleanupResult(
                    LocalNotePayloadCleanupOutcome.NotApplicable,
                    "自动清理已关闭；本机原件保留，可在“设置 → 存储与缓存”中手动检查。",
                    null,
                    [],
                    0);
            }

            var authorization = LocalNotePayloadCleanupAuthorization.FromBundle(
                bundle.NoteId,
                bundle.VersionId,
                account.ServerUrl,
                account.AccountId,
                upload.Phase,
                upload.IsCurrent,
                upload.HasConflict,
                ParseOptionalGuid(upload.CurrentVersionId),
                bundle);
            return await _store.CleanupUploadedVersionAsync(
                    authorization,
                    _isNoteRecording,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new LocalNotePayloadCleanupResult(
                LocalNotePayloadCleanupOutcome.Retained,
                "本机清理在完成前被取消；本机原件保留，可重试。",
                null,
                [],
                0);
        }
        catch (Exception ex) when (
            ex is InvalidDataException
                or LocalNoteStoreException
                or IOException
                or UnauthorizedAccessException
                or InvalidOperationException)
        {
            return new LocalNotePayloadCleanupResult(
                LocalNotePayloadCleanupOutcome.Retained,
                "服务器已完整保存本次版本，但本机清理未完成；原件保留：" + ex.Message,
                null,
                [],
                0);
        }
    }

    private static bool IsCompleteUploadPhase(string? phase)
        => string.Equals(phase, "Uploaded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(phase, "Conflict", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<NoteMaterialUploadFileDto> ValidateUploadFiles(
        NoteMaterialUploadDto upload,
        IReadOnlyList<ServerNoteMaterialRestoreFile> manifestFiles)
    {
        if (upload.Files.Count != manifestFiles.Count
            || upload.Files.Select(file => file.Index).Distinct().Count() != manifestFiles.Count)
        {
            throw new InvalidDataException("服务器固定版本文件索引与 manifest 数量不一致。");
        }

        var byPath = manifestFiles.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var ordered = upload.Files.OrderBy(file => file.Index).ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            var file = ordered[index];
            if (file.Index != index
                || !byPath.TryGetValue(file.Path, out var manifest)
                || !string.Equals(file.Kind, manifest.Kind, StringComparison.Ordinal)
                || !string.Equals(file.Sha256, manifest.Sha256, StringComparison.Ordinal)
                || file.SizeBytes != manifest.SizeBytes)
            {
                throw new InvalidDataException(
                    $"服务器固定版本文件索引与 manifest 不一致：{file.Path}");
            }
        }

        return ordered;
    }

    private static async Task<(string Sha256, long Length)> CopyDownloadToFileAsync(
        NoteMaterialFileDownload download,
        string path,
        long expectedLength,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        await using var target = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long length = 0;
        while (true)
        {
            var read = await download.Content.ReadAsync(buffer, cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            length = checked(length + read);
            if (length > expectedLength || length > maxBytes)
            {
                throw new InvalidDataException("服务器材料响应超过固定版本声明长度。");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
            hash.AppendData(buffer, 0, read);
        }

        await target.FlushAsync(cancellationToken).ConfigureAwait(false);
        return (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), length);
    }

    private static async Task<string> ReadBoundedUtf8Async(
        string path,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var length = new FileInfo(path).Length;
        if (length > maxBytes)
        {
            throw new InvalidDataException("服务器文本材料超过客户端上限。");
        }

        await using var source = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var output = new MemoryStream((int)Math.Min(length, 64 * 1024));
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total = checked(total + read);
            if (total > maxBytes)
            {
                throw new InvalidDataException("服务器文本材料读取超过客户端上限。");
            }

            output.Write(buffer, 0, read);
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(output.ToArray());
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("服务器文本材料不是有效 UTF-8。", ex);
        }
    }

    private static async Task<LocalNoteServerRestorePackage> BuildRestorePackageAsync(
        ServerNoteMaterialRestorePackage parsed,
        DateTimeOffset acceptedAt,
        string noteJson,
        string inputJson,
        string manifestJson,
        IReadOnlyDictionary<string, string> stagedFiles,
        string stagingDirectory,
        LocalNoteImportLimits restoreLimits,
        CancellationToken cancellationToken)
    {
        using var document = System.Text.Json.JsonDocument.Parse(noteJson);
        using var input = System.Text.Json.JsonDocument.Parse(inputJson);
        var note = document.RootElement;
        if (!System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(note.GetRawText()),
                System.Text.Json.Nodes.JsonNode.Parse(
                    input.RootElement.GetProperty("note").GetRawText())))
        {
            throw new InvalidDataException("服务器 note.json 与 input.note 内容不一致。");
        }
        if (!note.TryGetProperty("blocks", out var _))
        {
            throw new InvalidDataException("服务器 note.json 缺少 blocks。");
        }

        var fileByBlock = parsed.Files
            .Where(file => !string.IsNullOrWhiteSpace(file.BlockId))
            .ToDictionary(file => file.BlockId!, StringComparer.Ordinal);
        var consumed = new HashSet<string>(StringComparer.Ordinal)
        {
            "note.json",
            "document.md",
        };
        var materials = new List<LocalNoteServerMaterialInput>();
        var ids = new HashSet<Guid>();
        var materialIdsByPath = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var blockMaterials = new Dictionary<string, IReadOnlyList<Guid>>(StringComparer.Ordinal);
        var recordingManifestJsonByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        var photoIndex = 0;
        var inkIndex = 0;
        foreach (var block in parsed.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (block.Kind == "markdown")
            {
                blockMaterials.Add(block.Id, []);
                continue;
            }

            var materialFile = fileByBlock[block.Id];
            consumed.Add(materialFile.Path);
            if (block.Kind == "photo")
            {
                var extension = block.MimeType switch
                {
                    "image/png" => "png",
                    "image/jpeg" => "jpg",
                    "image/webp" => "webp",
                    _ => throw new InvalidDataException("服务器照片媒体类型无效。"),
                };
                var materialId = Guid.Parse(block.AssetId!);
                if (!ids.Add(materialId))
                {
                    throw new InvalidDataException("服务器照片块重复引用同一材料标识。");
                }

                photoIndex++;
                materials.Add(new LocalNoteServerMaterialInput(
                    materialId,
                    LocalNoteMaterialKind.Photo,
                    $"照片-{photoIndex:D3}.{extension}",
                    block.Sha256!,
                    block.MimeType!,
                    materialFile.SizeBytes,
                    stagedFiles[materialFile.Path],
                    ToPixel(block.Width),
                    ToPixel(block.Height)));
                materialIdsByPath.Add(materialFile.Path, materialId);
                blockMaterials.Add(block.Id, [materialId]);
                continue;
            }

            inkIndex++;
            var ink = block.InkJson
                ?? throw new InvalidDataException("服务器手写块缺少笔迹 JSON。");
            var localInk = ConvertServerInkToLocalSource(ink, block.Width, block.Height);
            var inkPath = Path.Combine(stagingDirectory, $"ink-{inkIndex:D3}.json");
            await File.WriteAllTextAsync(
                    inkPath,
                    localInk,
                    new UTF8Encoding(false),
                    cancellationToken)
                .ConfigureAwait(false);
            var inkBytes = Encoding.UTF8.GetBytes(localInk);
            var inkSha = Convert.ToHexString(SHA256.HashData(inkBytes)).ToLowerInvariant();
            var sourceMaterialId = ServerNoteMaterialStableId.Create("server-ink-source", block.Id);
            var previewMaterialId = ServerNoteMaterialStableId.Create("server-ink-preview", block.Id);
            materials.Add(new LocalNoteServerMaterialInput(
                sourceMaterialId,
                LocalNoteMaterialKind.HandwritingSource,
                $"手写-{inkIndex:D3}.ink.json",
                inkSha,
                "application/vnd.pim.ink+json",
                inkBytes.Length,
                inkPath,
                ToPixel(block.Width),
                ToPixel(block.Height)));
            materials.Add(new LocalNoteServerMaterialInput(
                previewMaterialId,
                LocalNoteMaterialKind.Handwriting,
                $"手写-{inkIndex:D3}.png",
                materialFile.Sha256,
                "image/png",
                materialFile.SizeBytes,
                stagedFiles[materialFile.Path],
                ToPixel(block.Width),
                ToPixel(block.Height)));
            materialIdsByPath.Add(materialFile.Path, previewMaterialId);
            blockMaterials.Add(block.Id, [sourceMaterialId, previewMaterialId]);
        }

        var recordingManifests = parsed.Files
            .Where(file => file.Kind == "RecordingManifest")
            .ToArray();
        if (!input.RootElement.TryGetProperty("recordings", out var rawRecordings)
            || rawRecordings.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            throw new InvalidDataException("服务器 input 缺少 recordings 数组。");
        }
        var inputRecordings = new Dictionary<Guid, System.Text.Json.JsonElement>();
        foreach (var recording in rawRecordings.EnumerateArray())
        {
            var recordingId = Guid.Parse(recording.GetProperty("id").GetString()!);
            if (!inputRecordings.TryAdd(recordingId, recording))
            {
                throw new InvalidDataException("服务器录音 input 包含重复 recordingId。");
            }
        }
        foreach (var recordingManifest in recordingManifests)
        {
            consumed.Add(recordingManifest.Path);
            var recordingId = Guid.Parse(recordingManifest.RecordingId!);
            if (!inputRecordings.TryGetValue(recordingId, out var recordingJson))
            {
                throw new InvalidDataException("服务器录音 input 缺少对应 manifest 身份。");
            }
            var recordingManifestText = await ReadBoundedUtf8Async(
                    stagedFiles[recordingManifest.Path],
                    restoreLimits.MaxMetadataEntryBytes,
                    cancellationToken)
                .ConfigureAwait(false);
            using var downloadedRecording = System.Text.Json.JsonDocument.Parse(recordingManifestText);
            if (!System.Text.Json.Nodes.JsonNode.DeepEquals(
                    System.Text.Json.Nodes.JsonNode.Parse(downloadedRecording.RootElement.GetRawText()),
                    System.Text.Json.Nodes.JsonNode.Parse(recordingJson.GetRawText())))
            {
                throw new InvalidDataException("服务器 recording manifest 与 input 记录不一致。");
            }

            if (Guid.Parse(recordingJson.GetProperty("id").GetString()!) != recordingId
                || Guid.Parse(recordingJson.GetProperty("noteId").GetString()!) != parsed.NoteId
                || recordingJson.GetProperty("schemaVersion").GetInt32() != 1
                || !string.Equals(
                    recordingJson.GetProperty("phase").GetString(),
                    "Completed",
                    StringComparison.Ordinal)
                || !recordingJson.TryGetProperty("currentSegment", out var currentSegmentValue)
                || !currentSegmentValue.TryGetInt32(out var currentSegment)
                || currentSegment <= 0
                || !recordingJson.TryGetProperty("chunks", out var recordingChunks)
                || recordingChunks.ValueKind != System.Text.Json.JsonValueKind.Array
                || recordingChunks.GetArrayLength() == 0)
            {
                throw new InvalidDataException("服务器录音 input 与 manifest 身份或状态无效。");
            }

            var audioFiles = parsed.Files
                .Where(file => file.Kind == "AudioChunk"
                    && string.Equals(file.RecordingId, recordingId.ToString("D"), StringComparison.Ordinal))
                .ToArray();
            var previousSegment = 0;
            var expectedChunkIndex = 0;
            var chunkNumber = 0;
            foreach (var chunk in recordingChunks.EnumerateArray())
            {
                var segment = chunk.GetProperty("segment").GetInt32();
                var chunkIndex = chunk.GetProperty("index").GetInt32();
                var samples = chunk.GetProperty("samples").GetInt64();
                if (segment < 1 || segment > currentSegment || chunkIndex < 1 || samples <= 0
                    || previousSegment == 0 && (segment != 1 || chunkIndex != 1)
                    || segment < previousSegment
                    || (segment == previousSegment && chunkIndex != expectedChunkIndex + 1)
                    || (segment > previousSegment && chunkIndex != 1)
                    || (previousSegment > 0 && segment > previousSegment + 1))
                {
                    throw new InvalidDataException("服务器录音 chunks 顺序、segment 或采样数无效。");
                }

                var matches = audioFiles.Where(file => file.Segment == segment
                    && file.ChunkIndex == chunkIndex
                    && file.Samples == samples).ToArray();
                if (matches.Length != 1 || !consumed.Add(matches[0].Path))
                {
                    throw new InvalidDataException("服务器录音 manifest 与材料文件缺失、重复或不匹配。");
                }

                var materialFile = matches[0];
                var materialId = ServerNoteMaterialStableId.ForRecordingChunk(
                    recordingId,
                    segment,
                    chunkIndex,
                    samples);
                if (!ids.Add(materialId))
                {
                    throw new InvalidDataException("服务器录音分片材料标识重复。");
                }

                var extension = Path.GetExtension(materialFile.Path).ToLowerInvariant();
                var mediaType = extension switch
                {
                    ".wav" => "audio/wav",
                    ".opus" => "audio/ogg",
                    _ => throw new InvalidDataException("服务器录音分片格式不受支持。"),
                };
                chunkNumber++;
                materials.Add(new LocalNoteServerMaterialInput(
                    materialId,
                    LocalNoteMaterialKind.RecordingSegment,
                    $"录音-{materials.Count + 1:D3}-s{segment:D4}-c{chunkIndex:D6}{extension}",
                    materialFile.Sha256,
                    mediaType,
                    materialFile.SizeBytes,
                    stagedFiles[materialFile.Path],
                    ExpectedSamples: samples,
                    RecordingId: recordingId,
                    RecordingSegment: segment,
                    RecordingChunkIndex: chunkIndex));
                materialIdsByPath.Add(materialFile.Path, materialId);
                previousSegment = segment;
                expectedChunkIndex = chunkIndex;
            }

            if (chunkNumber != audioFiles.Length || previousSegment != currentSegment)
            {
                throw new InvalidDataException("服务器录音材料包含 manifest 未引用的分片。");
            }

            recordingManifestJsonByPath.Add(recordingManifest.Path, recordingManifestText);
            inputRecordings.Remove(recordingId);
        }

        if (inputRecordings.Count != 0
            || parsed.Files.Any(file => file.Kind == "AudioChunk" && !consumed.Contains(file.Path)))
        {
            throw new InvalidDataException("服务器录音 input、manifest 与所有分片文件不一致。");
        }

        if (consumed.Count != parsed.Files.Count)
        {
            throw new InvalidDataException("服务器材料清单包含客户端无法映射的文件。");
        }

        var serverSource = new LocalNoteServerSource(
            parsed.NoteId,
            parsed.VersionId,
            inputJson,
            manifestJson,
            noteJson,
            parsed.Markdown,
            parsed.Blocks.Select(block => new LocalNoteServerSourceBlock(
                block.Id,
                block.Kind,
                block.RawJson,
                blockMaterials[block.Id])).ToArray(),
            parsed.Files.Select(file => new LocalNoteServerSourceFile(
                file.Path,
                file.Kind,
                file.Sha256,
                file.SizeBytes,
                file.BlockId,
                file.RecordingId,
                file.Segment,
                file.ChunkIndex,
                file.Samples,
                materialIdsByPath.GetValueOrDefault(file.Path),
                file.Kind switch
                {
                    "Document" => noteJson,
                    "Markdown" => parsed.Markdown,
                    "RecordingManifest" => recordingManifestJsonByPath[file.Path],
                    _ => null,
                })).ToArray());
        ServerNoteSourceIntegrity.Validate(
            serverSource,
            parsed.Title,
            parsed.Markdown,
            materials.Select(material => new LocalNoteMaterial
            {
                MaterialId = material.MaterialId,
                Kind = material.Kind,
                DisplayName = material.DisplayName,
                ContentSha256 = material.ContentSha256,
                RelativePath = string.Empty,
                MediaType = material.MediaType,
                Length = material.Length,
                AddedAt = DateTimeOffset.UnixEpoch,
                Width = material.Width,
                Height = material.Height,
                DurationMilliseconds = material.DurationMilliseconds,
                RecordingId = material.RecordingId,
                RecordingSegment = material.RecordingSegment,
                RecordingChunkIndex = material.RecordingChunkIndex,
                RecordingSamples = material.ExpectedSamples,
            }).ToArray());

        return new LocalNoteServerRestorePackage(
            parsed.NoteId,
            parsed.VersionId,
            parsed.Title,
            parsed.Markdown,
            materials,
            serverSource)
        {
            CreatedAt = parsed.CreatedAt,
            // The server accepts a client save time up to one day after upload acceptance.
            ContentUpdatedAt = parsed.ContentUpdatedAt is { } savedAt
                && savedAt.ToUnixTimeMilliseconds() <= acceptedAt.ToUnixTimeMilliseconds() + 86_400_000
                ? savedAt
                : null,
        };
    }

    internal static string ConvertServerInkToLocalSource(
        string inkJson,
        double? blockWidth,
        double? blockHeight)
    {
        LocalInkDocument ink;
        try
        {
            ink = LocalInkDocumentCodec.Parse(inkJson);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("服务器手写块尺寸、样式或笔迹无效。", ex);
        }

        if (ink.Strokes.Any(stroke => stroke.Points.Any(point =>
                point.X < 0 || point.X > ink.Width || point.Y < 0 || point.Y > ink.Height)))
        {
            throw new InvalidDataException("服务器手写笔迹点超出画布范围。");
        }

        if (blockWidth is { } expectedWidth && Math.Abs(ink.Width - expectedWidth) > 1
            || blockHeight is { } expectedHeight && Math.Abs(ink.Height - expectedHeight) > 1)
        {
            throw new InvalidDataException("服务器手写块尺寸与材料清单不一致。");
        }

        return LocalInkDocumentCodec.Serialize(ink);
    }

    private static int? ToPixel(double? value)
        => value is null
            ? null
            : checked((int)Math.Round(value.Value, MidpointRounding.AwayFromZero));

    private CloudOperation BeginOperation()
    {
        var account = RequireAccount();
        return new CloudOperation(account, AccountGeneration, _api.BeginOperationScope());
    }

    private void OnExternalScopeChanged()
    {
        Interlocked.Increment(ref _accountGeneration);
        EnsureAutomaticScheduler();
        var account = CurrentAccountScope;
        if (account is not null)
        {
            _ = ReconcileAutomaticUploadStateAsync(
                account,
                requeueAuthentication: true,
                CancellationToken.None);
        }
        WakeAutomaticUploads();
    }

    private void RequireOperationCurrent(CloudOperation operation)
    {
        CloudNoteAccountScope current;
        try
        {
            current = RequireAccount();
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException(
                "云端笔记账号或服务器在操作期间已切换；本次操作已中止，未写入旧账号回执。");
        }

        if (!string.Equals(current.ServerUrl, operation.Account.ServerUrl, StringComparison.Ordinal)
            || !string.Equals(current.AccountId, operation.Account.AccountId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "云端笔记账号或服务器在操作期间已切换；本次操作已中止，未写入旧账号回执。");
        }

        try
        {
            _api.EnsureOperationScopeCurrent();
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                "云端笔记账号或服务器在操作期间已切换；本次操作已中止，未写入旧账号回执。",
                ex);
        }
    }

    private void RequireExpectedScope(
        CloudOperation operation,
        CloudNoteAccountScope? expectedAccountScope,
        long? expectedAccountGeneration)
    {
        var scopeMismatch = expectedAccountScope is not null
            && (!string.Equals(
                    expectedAccountScope.ServerUrl,
                    operation.Account.ServerUrl,
                    StringComparison.Ordinal)
                || !string.Equals(
                    expectedAccountScope.AccountId,
                    operation.Account.AccountId,
                    StringComparison.Ordinal));
        var generationMismatch = expectedAccountGeneration is { } generation
            && (generation != operation.Generation
                || generation != AccountGeneration);
        if (scopeMismatch || generationMismatch)
        {
            throw new InvalidOperationException(
                "所选服务器笔记来自已切换的账号或服务器；请刷新搜索结果后重试。");
        }
    }

    private CloudNoteAccountScope RequireAccount()
    {
        return _accountProvider()
            ?? throw new InvalidOperationException("云端笔记需要先登录；本机固定版本仍可离线使用。");
    }

    private static Guid? ParseOptionalGuid(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : Guid.Parse(value);

    private static void RequireUploadIdentity(
        NoteMaterialUploadDto upload,
        Guid expectedNoteId,
        Guid expectedVersionId)
    {
        if (!Guid.TryParse(upload.NoteId, out var noteId)
            || !Guid.TryParse(upload.VersionId, out var versionId)
            || noteId != expectedNoteId
            || versionId != expectedVersionId)
        {
            throw new InvalidDataException("服务器返回的材料版本身份与本次固定版本不一致。");
        }
    }

    private static void RequireSuccess(int code, string message)
    {
        if (code != 0)
        {
            throw new CloudOperationResponseException(
                code,
                string.IsNullOrWhiteSpace(message) ? "服务器操作失败。" : message);
        }
    }

    private static T RequireResponse<T>(int code, string message, T? data)
        where T : class
    {
        RequireSuccess(code, message);

        return data ?? throw new InvalidDataException("服务器响应没有数据。");
    }

    private sealed class CloudOperation(
        CloudNoteAccountScope account,
        long generation,
        ApiClient.ApiOperationScope apiScope) : IDisposable
    {
        public CloudNoteAccountScope Account { get; } = account;
        public long Generation { get; } = generation;
        public void Dispose() => apiScope.Dispose();
    }
}
