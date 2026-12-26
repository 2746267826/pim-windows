using System.IO;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Pim.Client.App.Services;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;

namespace Pim.Client.App;

public partial class NativeFilesWindow : Window
{
    private const int MaximumAutomaticTransferAttempts = 9;
    private static readonly TimeSpan InitialTransferRetryDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaximumTransferRetryDelay = TimeSpan.FromMinutes(15);
    private readonly AuthService _auth;
    private readonly ApiClient _api;
    private readonly FileTransferQueueStore? _transferStore;
    private readonly ObservableCollection<FileRow> _rows = new();
    private readonly Dictionary<Guid, StorageSnapshotDto> _storageSnapshots = new();
    private readonly Dictionary<Guid, long> _storageSummaryRequests = new();
    private readonly HashSet<Guid> _storageSummaryLoading = new();
    private readonly Dictionary<Guid, string> _storageSummaryErrors = new();
    private readonly ObservableCollection<NativeFileTransfer> _transfers = new();
    private readonly Dictionary<Guid, NativeFileTransfer> _transferTasks = new();
    private readonly object _transferRetrySync = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _transferRetryTimers = new();
    private readonly object _transferTaskCancellationSync = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _transferTaskCancellations = new();
    private readonly object _userCancellationSync = new();
    private readonly HashSet<Guid> _userCancelledTransfers = new();
    private FolderTarget? _directory;
    private CancellationTokenSource? _pending;
    private CancellationTokenSource _transferCancellation = new();
    private bool _transferQueueRunning;
    private bool _readingPreview;
    private bool _changingControls = true;
    private bool _closed;
    private StorageCapacityWindow? _storageWindow;
    private bool _transferQueueLoaded;
    private int _session;
    private int _displaySession;
    private TransferIdentity? _activeIdentity;
    private int _page;
    private int _totalPages;
    private int _totalCount;
    private bool _filtering;

    internal NativeFilesWindow(AuthService auth, ApiClient api, FileTransferQueueStore? transferStore = null)
    {
        _auth = auth;
        _api = api;
        _transferStore = transferStore;
        _activeIdentity = CurrentTransferIdentity();
        InitializeComponent();
        EntriesList.ItemsSource = _rows;
        TransferList.ItemsSource = _transfers;
        _changingControls = false;
        _api.ExternalScopeChanged += OnSessionChanged;
        _auth.SessionChanged += OnAuthSessionChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    private sealed record SourceChoice(FileProviderDto Provider, string Label, bool Missing = false);

    // Selected rows carry both the PIM ID and the provider's ID. Going up can initially
    // name only the provider parent ID; bind the corresponding PIM ID before reading it.
    private sealed record FolderTarget(string ProviderId, string Path, string? Id, string? ExternalId, string? ParentExternalId)
    {
        public static FolderTarget From(FileItemDto item) =>
            new(item.ProviderId, item.Path, item.Id, item.ExternalFileId, item.ParentExternalFileId);

        public string ParentPath => ParentPathOf(Path);

        public FolderTarget? Parent() => ParentPath == "/" ? null
            : new(ProviderId, ParentPath, null, ParentExternalId, null);
    }

    private static string ParentPathOf(string path)
    {
        var separator = path.LastIndexOf('/');
        return separator > 0 ? path[..separator] : "/";
    }

    private sealed record FileRow(FileItemDto Item, SourceChoice Owner)
    {
        public string Source => Owner.Label;
        public bool IsFolder => Item.ItemType == "folder";
        public string Kind => IsFolder ? "文件夹" : "文件";
        public string Size => IsFolder ? "—" : Item.Size?.ToString("N0", CultureInfo.CurrentCulture) ?? "未知";
    }

    private sealed record TransferIdentity(string ServerUrl, string UserId);

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await RestoreTransferQueueAsync();
        await RefreshSourcesAsync();
    }
    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshSourcesAsync();

    private void OnStorageSpace(object sender, RoutedEventArgs e)
    {
        if (!_auth.IsAuthenticated)
        {
            StatusText.Text = "请先登录，再查看存储空间。";
            return;
        }

        var providers = (SourceBox.ItemsSource as IEnumerable<SourceChoice>)
            ?.Where(source => !source.Missing)
            .Select(source => source.Provider)
            .ToArray();
        if (providers is not { Length: > 0 })
        {
            StatusText.Text = "请先刷新文件来源，再查看存储空间。";
            return;
        }

        var window = new StorageCapacityWindow(_api, providers, _storageSnapshots) { Owner = this };
        _storageWindow = window;
        try
        {
            window.ShowDialog();
        }
        finally
        {
            if (ReferenceEquals(_storageWindow, window)) _storageWindow = null;
            UpdateStorageSummaryText();
        }
    }

    private async void OnUpload(object sender, RoutedEventArgs e)
    {
        if (!TryGetUploadTarget(out var source, out var directoryPath)) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择要上传的文件",
            Multiselect = true,
            CheckFileExists = true,
            CheckPathExists = true,
            ValidateNames = true,
        };
        if (dialog.ShowDialog(this) == true)
            await EnqueueUploadsAsync(dialog.FileNames, source, directoryPath);
    }

    private void OnFilesDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && CanAcceptUploads()
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnFilesDropped(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths
            || !TryGetUploadTarget(out var source, out var directoryPath)) return;
        await EnqueueUploadsAsync(paths, source, directoryPath);
    }

    private async void OnFilesPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || (Keyboard.Modifiers & ModifierKeys.Control) == 0
            || Keyboard.FocusedElement is TextBox or PasswordBox
            || !Clipboard.ContainsFileDropList()) return;
        e.Handled = true;
        if (!TryGetUploadTarget(out var source, out var directoryPath)) return;
        try
        {
            var files = Clipboard.GetFileDropList().Cast<string>().ToArray();
            await EnqueueUploadsAsync(files, source, directoryPath);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or IOException)
        {
            StatusText.Text = "无法读取剪贴板中的文件，请重新复制文件后重试。";
            Logger.Warn("[Files] clipboard file selection failed errorType=" + ex.GetType().Name);
        }
    }

    private bool TryGetUploadTarget(out SourceChoice source, out string directoryPath)
    {
        source = null!;
        directoryPath = "/";
        if (!_auth.IsAuthenticated || CurrentTransferIdentity() is null)
        {
            StatusText.Text = "请先登录，再上传文件。";
            return false;
        }
        if (SourceBox.SelectedItem is not SourceChoice selected || selected.Missing
            || selected.Provider.Status != "connected" || !Guid.TryParse(selected.Provider.Id, out _))
        {
            StatusText.Text = "请先选择已连接的文件来源。";
            return false;
        }
        if (SearchScope.SelectedIndex != 0 || !string.IsNullOrWhiteSpace(QueryBox.Text))
        {
            StatusText.Text = "请先返回目标目录并清除搜索条件，再上传文件。";
            return false;
        }
        source = selected;
        directoryPath = _directory?.Path ?? "/";
        return true;
    }

    private bool CanAcceptUploads()
        => _auth.IsAuthenticated && CurrentTransferIdentity() is not null
            && SourceBox.SelectedItem is SourceChoice { Missing: false, Provider.Status: "connected" }
            && SearchScope.SelectedIndex == 0 && string.IsNullOrWhiteSpace(QueryBox.Text);

    private async Task EnqueueUploadsAsync(IEnumerable<string> paths, SourceChoice source, string directoryPath)
    {
        var identity = CurrentTransferIdentity();
        if (!_auth.IsAuthenticated || identity is null || !Guid.TryParse(source.Provider.Id, out var providerId))
        {
            StatusText.Text = "登录状态或文件来源已变化，请刷新后重新选择文件。";
            return;
        }

        var session = Volatile.Read(ref _session);
        var queued = 0;
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsTransferScopeCurrent(identity, session))
            {
                StatusText.Text = "账号或服务器已变化，未继续加入所选文件。";
                return;
            }
            try
            {
                var fingerprint = await FileTransferClient.GetFingerprintAsync(path, _transferCancellation.Token);
                if (fingerprint.Length > 2L * 1024 * 1024 * 1024)
                {
                    StatusText.Text = $"“{Path.GetFileName(path)}”超过 2 GiB，未加入上传队列。";
                    continue;
                }
                var task = new NativeFileTransfer(
                    Guid.NewGuid(), NativeFileTransferKind.Upload, identity.ServerUrl, identity.UserId,
                    providerId, source.Provider.Provider, directoryPath, Path.GetFileName(path), path, null,
                    fingerprint.Length, fingerprint.LastWriteTimeUtc, fingerprint.Sha256, 0,
                    null, null, null, NativeFileTransferState.Queued, null, 0);
                if (!await AddTransferAsync(task)) return;
                queued++;
            }
            catch (OperationCanceledException) when (!IsTransferScopeCurrent(identity, session))
            {
                StatusText.Text = "账号或服务器已变化，未继续加入所选文件。";
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StatusText.Text = $"无法读取“{Path.GetFileName(path)}”，该文件未加入队列。";
                Logger.Warn("[Files] upload source fingerprint failed errorType=" + ex.GetType().Name);
            }
        }

        if (queued > 0)
        {
            StatusText.Text = $"已将 {queued} 个文件加入传输队列。";
            await ProcessTransferQueueAsync();
        }
    }

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        if (EntriesList.SelectedItem is not FileRow row || row.IsFolder) return;
        if (!Guid.TryParse(row.Item.Id, out var itemId) || !Guid.TryParse(row.Item.ProviderId, out var providerId))
        {
            StatusText.Text = "文件标识无效，请刷新列表后重试。";
            return;
        }
        var identity = CurrentTransferIdentity();
        if (!_auth.IsAuthenticated || identity is null)
        {
            StatusText.Text = "请先登录，再下载文件。";
            return;
        }
        if (row.Item.Size is null or > 104857600)
        {
            var message = row.Item.Size is null
                ? "文件大小未知，或超过 100 MiB。仍要继续下载吗？"
                : "该文件超过 100 MiB，仍要继续下载吗？";
            if (MessageBox.Show(this, message, "确认下载", MessageBoxButton.YesNo, MessageBoxImage.Question)
                != MessageBoxResult.Yes) return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "保存文件",
            FileName = SafeFileName(row.Item.Name),
            Filter = "所有文件 (*.*)|*.*",
            OverwritePrompt = false,
            AddExtension = false,
            CheckPathExists = true,
        };
        var session = Volatile.Read(ref _session);
        if (dialog.ShowDialog(this) != true || !IsTransferScopeCurrent(identity, session)) return;
        if (File.Exists(dialog.FileName))
        {
            StatusText.Text = "目标文件已存在。请选择新的文件名，现有文件未被覆盖。";
            return;
        }

        var task = new NativeFileTransfer(
            Guid.NewGuid(), NativeFileTransferKind.Download, identity.ServerUrl, identity.UserId,
            providerId, row.Owner.Provider.Provider, ParentPathOf(row.Item.Path), row.Item.Name,
            dialog.FileName, itemId, row.Item.Size, DateTime.MinValue,
            IsSha256(row.Item.ContentHash) ? row.Item.ContentHash : null, 0,
            null, null, null, NativeFileTransferState.Queued, null, 0);
        if (!await AddTransferAsync(task)) return;
        await ProcessTransferQueueAsync();
    }

    private async Task ExecuteDownloadAsync(Guid taskId, int session, CancellationToken cancellation)
    {
        if (!_transferTasks.TryGetValue(taskId, out var task)
            || task.Kind != NativeFileTransferKind.Download || task.LocalPath is null) return;
        if (task.FileItemId is null)
        {
            await SetTransferAsync(task.Id, current => current with
            {
                State = NativeFileTransferState.Failed,
                Error = "下载条目标识缺失，请刷新文件列表后重新加入下载。",
            });
            return;
        }
        string? temporaryPath = null;
        try
        {
            temporaryPath = DownloadTemporaryPath(task);
            if (!_auth.IsAuthenticated || !IsTransferScopeCurrent(task, session, cancellation))
                throw new OperationCanceledException(cancellation);
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                await SetTransferAsync(task.Id, current => current with
                {
                    State = NativeFileTransferState.WaitingForNetwork,
                    Error = "当前没有网络连接，网络恢复后将继续下载。",
                });
                return;
            }
            using var operationScope = _api.BeginOperationScope();
            if (File.Exists(task.LocalPath))
                throw new IOException("目标文件已存在，未覆盖。");
            TryDelete(temporaryPath);
            if (!await SetTransferAsync(task.Id, current => current with
            {
                State = NativeFileTransferState.Downloading,
                Error = null,
                RetryCount = current.RetryCount + 1,
                NextRetryAt = null,
                ConfirmedBytes = 0,
            }))
            {
                PauseUnpersistedTransfer(task.Id);
                return;
            }
            var progress = new Progress<long>(bytes => ReportTransferProgress(task.Id, bytes));
            await using (var output = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
            {
                await FileTransferClient.DownloadAsync(
                    _api, task.FileItemId.Value, output, task.FileSize, progress, cancellation, task.Sha256);
                await output.FlushAsync(cancellation);
                output.Flush(flushToDisk: true);
            }
            cancellation.ThrowIfCancellationRequested();
            if (!IsTransferScopeCurrent(task, session, cancellation))
                throw new OperationCanceledException(cancellation);
            File.Move(temporaryPath, task.LocalPath);
            await SetTransferAsync(task.Id, current => current with
            {
                State = NativeFileTransferState.Completed,
                Error = null,
                ConfirmedBytes = current.FileSize ?? current.ConfirmedBytes,
            });
            CancelScheduledTransferRetry(task.Id);
            StatusText.Text = $"已下载并保存“{task.FileName}”。";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || _closed
            || !IsTransferScopeCurrent(task, session, cancellation))
        {
            var userCancellation = IsUserCancellationRequested(task.Id);
            var saved = await SetTransferAsync(task.Id, current =>
            {
                if (userCancellation) return CreateCanceledTransfer(current);
                return current with
                {
                    State = NativeFileTransferState.Paused,
                    Error = "账号、服务器或窗口已变化，任务已暂停。",
                };
            });
            if (userCancellation && !saved && !_closed)
            {
                StatusText.Text = "取消已执行，但队列状态未能持久化。请保持当前账号后重试保存。";
                Logger.Warn($"[Files] transfer cancellation state persistence failed taskId={task.Id:D}");
            }
        }
        catch (Exception) when (_closed || !IsTransferScopeCurrent(task, session, cancellation))
        {
            await SetTransferAsync(task.Id, current =>
            {
                if (IsUserCancellationRequested(task.Id)) return CreateCanceledTransfer(current);
                return current with
                {
                    State = NativeFileTransferState.Paused,
                    Error = "账号或服务器已变化，任务已暂停。",
                };
            });
        }
        catch (Exception ex)
        {
            var (state, reason) = ClassifyTransferFailure(ex, download: true, hasUploadSession: false);
            var failure = await HandleTransferFailureAsync(task, session, cancellation, ex, state, reason);
            StatusText.Text = "下载失败：" + failure.Reason;
            LogTransferFailure(task, "download", ex);
        }
        finally
        {
            if (temporaryPath is not null) TryDelete(temporaryPath);
        }
    }

    private async Task ProcessTransferQueueAsync()
    {
        if (_transferQueueRunning || _closed) return;
        _transferQueueRunning = true;
        var cancellation = _transferCancellation;
        var session = Volatile.Read(ref _session);
        try
        {
            while (!_closed && !cancellation.IsCancellationRequested)
            {
                var next = _transferTasks.Values.FirstOrDefault(task =>
                    task.State == NativeFileTransferState.Queued
                    && IsTaskVisibleInCurrentScope(task));
                if (next is null) break;
                var taskCancellation = BeginTaskCancellation(next.Id, cancellation.Token);
                try
                {
                    if (next.Kind == NativeFileTransferKind.Upload)
                        await ProcessUploadAsync(next, session, taskCancellation.Token);
                    else
                        await ExecuteDownloadAsync(next.Id, session, taskCancellation.Token);
                }
                finally
                {
                    RemoveTaskCancellation(next.Id, taskCancellation);
                    ClearUserCancellation(next.Id);
                }
            }
        }
        finally
        {
            _transferQueueRunning = false;
            if (!_closed && !_transferCancellation.IsCancellationRequested
                && _transferTasks.Values.Any(task => task.State == NativeFileTransferState.Queued
                    && IsTaskVisibleInCurrentScope(task)))
                Dispatcher.BeginInvoke((Action)(async () => await ProcessTransferQueueAsync()));
        }
    }

    private CancellationTokenSource BeginTaskCancellation(Guid taskId, CancellationToken queueCancellation)
    {
        var taskCancellation = CancellationTokenSource.CreateLinkedTokenSource(queueCancellation);
        lock (_transferTaskCancellationSync)
        {
            _transferTaskCancellations[taskId] = taskCancellation;
        }
        return taskCancellation;
    }

    private void RemoveTaskCancellation(Guid taskId, CancellationTokenSource taskCancellation)
    {
        lock (_transferTaskCancellationSync)
        {
            if (_transferTaskCancellations.TryGetValue(taskId, out var current)
                && ReferenceEquals(current, taskCancellation))
                _transferTaskCancellations.Remove(taskId);
        }
        taskCancellation.Dispose();
    }

    private bool TryCancelActiveTaskTransfer(Guid taskId)
    {
        lock (_transferTaskCancellationSync)
        {
            if (!_transferTaskCancellations.TryGetValue(taskId, out var taskCancellation)) return false;
            lock (_userCancellationSync) _userCancelledTransfers.Add(taskId);
            taskCancellation.Cancel();
            return true;
        }
    }

    private bool IsUserCancellationRequested(Guid taskId)
    {
        lock (_userCancellationSync) return _userCancelledTransfers.Contains(taskId);
    }

    private void ClearUserCancellation(Guid taskId)
    {
        lock (_userCancellationSync) _userCancelledTransfers.Remove(taskId);
    }

    private async Task ProcessUploadAsync(NativeFileTransfer task, int session, CancellationToken cancellation)
    {
        if (!_auth.IsAuthenticated || !IsTransferScopeCurrent(task, session, cancellation)) return;

        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                await SetTransferAsync(task.Id, current => current with
                {
                    State = NativeFileTransferState.WaitingForNetwork,
                    Error = "当前没有网络连接，网络恢复后将继续上传。",
                });
                return;
            }
            using var operationScope = _api.BeginOperationScope();
            if (!IsTransferScopeCurrent(task, session, cancellation))
                throw new OperationCanceledException(cancellation);
            if (task.RequiresReconciliation)
            {
                var recovered = await ReconcileUploadAsync(task, session, cancellation);
                if (recovered is not null)
                {
                    await MarkUploadCompletedAsync(task, recovered);
                    return;
                }
                task = _transferTasks[task.Id];
            }

            var localPath = task.LocalPath;
            if (localPath is null || !File.Exists(localPath))
            {
                await SetTransferAsync(task.Id, current => current with
                {
                    State = NativeFileTransferState.NeedsOriginal,
                    Error = "原文件不可访问，选择原文件并通过 SHA-256 指纹核对后可继续。",
                });
                return;
            }

            if (task.UploadUrl is null && await FindNameConflictAsync(task, task.FileName, cancellation))
            {
                await SetTransferAsync(task.Id, current => current with
                {
                    State = NativeFileTransferState.NameConflict,
                    Error = "目标目录已有同名条目。选择“保留两份”或“跳过”后可继续其他任务。",
                });
                return;
            }

            if (!await SetTransferAsync(task.Id, current => current with
            {
                State = NativeFileTransferState.Uploading,
                Error = null,
                RetryCount = current.RetryCount + 1,
                NextRetryAt = null,
                RequiresReconciliation = true,
            }))
            {
                PauseUnpersistedTransfer(task.Id);
                return;
            }
            task = _transferTasks[task.Id];
            var checkpoint = task.UploadUrl is null ? null : new FileTransferClient.UploadCheckpoint(
                task.UploadUrl, task.UploadExpiration, task.ConfirmedBytes, task.UploadedItemId);
            var progress = new Progress<long>(bytes => ReportTransferProgress(task.Id, bytes));
            var item = await FileTransferClient.UploadAsync(
                _api, task.ProviderId, task.DirectoryPath, localPath, progress, cancellation,
                task.Sha256, checkpoint,
                async value =>
                {
                    var saved = await SetTransferAsync(task.Id, current => current with
                    {
                        UploadUrl = value.UploadUrl,
                        UploadExpiration = value.ExpirationDateTime,
                        ConfirmedBytes = value.ConfirmedBytes,
                        UploadedItemId = value.UploadedItemId,
                    });
                    if (!saved) throw new IOException("无法安全保存上传检查点，已停止传输。");
                },
                task.FileName);
            if (!IsTransferScopeCurrent(task, session, cancellation))
                throw new OperationCanceledException(cancellation);
            _api.EnsureOperationScopeCurrent();
            await MarkUploadCompletedAsync(task, item);
            if (!_closed && IsTaskVisibleInCurrentScope(task)
                && string.Equals((SourceBox.SelectedItem as SourceChoice)?.Provider.Id,
                    task.ProviderId.ToString("D"), StringComparison.OrdinalIgnoreCase)
                && string.Equals(_directory?.Path ?? "/", task.DirectoryPath, StringComparison.Ordinal))
                await LoadPageAsync(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || _closed
            || !IsTransferScopeCurrent(task, session, cancellation))
        {
            var userCancellation = IsUserCancellationRequested(task.Id);
            var saved = await SetTransferAsync(task.Id, current =>
            {
                if (userCancellation) return CreateCanceledTransfer(current);
                return current with
                {
                    State = NativeFileTransferState.Paused,
                    Error = "账号、服务器或窗口已变化，任务已暂停。",
                };
            });
            if (userCancellation && !saved && !_closed)
            {
                StatusText.Text = "取消已执行，但队列状态未能持久化。请保持当前账号后重试保存。";
                Logger.Warn($"[Files] transfer cancellation state persistence failed taskId={task.Id:D}");
            }
        }
        catch (Exception) when (_closed || !IsTransferScopeCurrent(task, session, cancellation))
        {
            await SetTransferAsync(task.Id, current =>
            {
                if (IsUserCancellationRequested(task.Id)) return CreateCanceledTransfer(current);
                return current with
                {
                    State = NativeFileTransferState.Paused,
                    Error = "账号或服务器已变化，任务已暂停。",
                };
            });
        }
        catch (Exception ex)
        {
            var hasSession = _transferTasks.TryGetValue(task.Id, out var current) && current.UploadUrl is not null;
            var (state, reason) = ClassifyTransferFailure(ex, download: false, hasUploadSession: hasSession);
            await HandleTransferFailureAsync(task, session, cancellation, ex, state, reason);
            LogTransferFailure(task, "upload", ex);
        }
    }

    private async Task<FileItemDto?> ReconcileUploadAsync(
        NativeFileTransfer task, int session, CancellationToken cancellation)
    {
        if (!IsTransferScopeCurrent(task, session, cancellation))
            throw new OperationCanceledException(cancellation);
        await SetTransferAsync(task.Id, current => current with
        {
            State = NativeFileTransferState.OutcomeUnknown,
            Error = "正在核对原目标中的远端内容。",
        });
        if (task.UploadedItemId is not null && task.UploadUrl is not null)
        {
            var completed = await _api.CompleteFileUploadSessionAsync(new CompleteUploadRequest
            {
                ProviderId = task.ProviderId.ToString("D"),
                Path = task.DirectoryPath,
                FileName = task.FileName,
                UploadedItemId = task.UploadedItemId,
            }, cancellation);
            _api.EnsureOperationScopeCurrent();
            if (completed?.Code == 0 && completed.Data is not null) return completed.Data;
        }
        var candidate = await FindMatchingRemoteFileAsync(task, cancellation);
        if (candidate is not null)
        {
            if (task.UploadUrl is null) return candidate;
            var response = await _api.CompleteFileUploadSessionAsync(new CompleteUploadRequest
            {
                ProviderId = task.ProviderId.ToString("D"),
                Path = task.DirectoryPath,
                FileName = task.FileName,
                UploadedItemId = candidate.ExternalFileId,
            }, cancellation);
            _api.EnsureOperationScopeCurrent();
            var completedCandidate = ReadData(response?.Code, response?.Data);
            if (!await SetTransferAsync(task.Id, current => current with
            {
                UploadedItemId = candidate.ExternalFileId,
            }))
                throw new IOException("无法安全保存远端结果核对状态，已停止登记。");
            return completedCandidate;
        }

        if (task.UploadUrl is not null && task.UploadExpiration is { } expiration && expiration <= DateTimeOffset.UtcNow)
        {
            await SetTransferAsync(task.Id, current => current with
            {
                UploadUrl = null,
                UploadExpiration = null,
                UploadedItemId = null,
                ConfirmedBytes = 0,
                State = NativeFileTransferState.Queued,
                Error = "未发现与原文件指纹一致的已登记条目，将创建新上传会话。",
            });
        }
        return null;
    }

    private async Task<FileItemDto?> FindMatchingRemoteFileAsync(
        NativeFileTransfer task, CancellationToken cancellation)
    {
        if (task.Sha256 is null) return null;
        foreach (var candidate in await ReadDirectoryMatchesAsync(task, task.FileName, cancellation))
        {
            if (!string.Equals(candidate.ItemType, "file", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(candidate.ContentHash, task.Sha256, StringComparison.OrdinalIgnoreCase)
                && IsSha256(candidate.ContentHash)) return candidate;
            if (!Guid.TryParse(candidate.Id, out var itemId)) continue;
            var actual = await FileTransferClient.DownloadAsync(
                _api, itemId, Stream.Null, candidate.Size, ct: cancellation);
            if (string.Equals(actual, task.Sha256, StringComparison.OrdinalIgnoreCase)) return candidate;
        }
        return null;
    }

    private async Task<IReadOnlyList<FileItemDto>> ReadDirectoryMatchesAsync(
        NativeFileTransfer task, string fileName, CancellationToken cancellation)
    {
        var matches = new List<FileItemDto>();
        var page = 1;
        var totalPages = 1;
        while (page <= totalPages)
        {
            var response = await _api.GetFileItemsAsync(
                task.ProviderId, task.DirectoryPath, page, 100, query: fileName, ct: cancellation);
            _api.EnsureOperationScopeCurrent();
            var result = ReadData(response?.Code, response?.Data?.Result);
            if (result.Items is null) throw new FileViewException("文件服务没有返回目录条目。");
            totalPages = result.TotalPages;
            foreach (var item in result.Items)
            {
                if (item is not null && Guid.TryParse(item.ProviderId, out var providerId)
                    && providerId == task.ProviderId
                    && string.Equals(item.Name, fileName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(ParentPathOf(item.Path), task.DirectoryPath, StringComparison.OrdinalIgnoreCase))
                    matches.Add(item);
            }
            page++;
        }
        return matches;
    }

    private async Task<bool> FindNameConflictAsync(
        NativeFileTransfer task, string fileName, CancellationToken cancellation)
        => (await ReadDirectoryMatchesAsync(task, fileName, cancellation)).Count > 0;

    private async void OnKeepBoth(object sender, RoutedEventArgs e)
    {
        if (TransferList.SelectedItem is not NativeFileTransfer task
            || task.State != NativeFileTransferState.NameConflict || task.Kind != NativeFileTransferKind.Upload
            || !IsTaskVisibleInCurrentScope(task)) return;
        var session = Volatile.Read(ref _session);
        var cancellation = _transferCancellation.Token;
        try
        {
            using var operationScope = _api.BeginOperationScope();
            if (!IsTransferScopeCurrent(task, session, cancellation))
                throw new OperationCanceledException(cancellation);
            var extension = Path.GetExtension(task.FileName);
            var stem = Path.GetFileNameWithoutExtension(task.FileName);
            for (var suffix = 1; suffix <= 100; suffix++)
            {
                if (!IsTransferScopeCurrent(task, session, cancellation))
                    throw new OperationCanceledException(cancellation);
                var candidate = $"{stem} ({suffix}){extension}";
                if (await FindNameConflictAsync(task, candidate, cancellation)) continue;
                _api.EnsureOperationScopeCurrent();
                CancelScheduledTransferRetry(task.Id);
                await SetTransferAsync(task.Id, current => current with
                {
                    FileName = candidate,
                    UploadUrl = null,
                    UploadExpiration = null,
                    UploadedItemId = null,
                    ConfirmedBytes = 0,
                    RetryCount = 0,
                    RequiresReconciliation = false,
                    NextRetryAt = null,
                    State = NativeFileTransferState.Queued,
                    Error = null,
                });
                await ProcessTransferQueueAsync();
                return;
            }
            StatusText.Text = "未找到可用文件名，请手动重命名原文件后重试。";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || _closed
            || !IsTransferScopeCurrent(task, session, cancellation))
        {
        }
        catch (Exception ex)
        {
            StatusText.Text = "无法核对目标目录名称，请刷新目录后重试。";
            Logger.Warn("[Files] upload conflict lookup failed taskId=" + task.Id.ToString("D")
                + " errorType=" + ex.GetType().Name + " httpStatus=" + ReadHttpStatus(ex)
                + " apiCode=" + ReadApiCode(ex));
        }
    }

    private async void OnSkipTransfer(object sender, RoutedEventArgs e)
    {
        if (TransferList.SelectedItem is not NativeFileTransfer task
            || task.State != NativeFileTransferState.NameConflict || !IsTaskVisibleInCurrentScope(task)) return;
        CancelScheduledTransferRetry(task.Id);
        await SetTransferAsync(task.Id, current => current with
        {
            State = NativeFileTransferState.Skipped,
            Error = null,
            ConfirmedBytes = 0,
            UploadUrl = null,
            UploadExpiration = null,
            UploadedItemId = null,
            RequiresReconciliation = false,
            NextRetryAt = null,
        });
    }

    private async void OnCancelTransfer(object sender, RoutedEventArgs e)
    {
        if (TransferList.SelectedItem is not NativeFileTransfer task || !CanCancel(task)
            || !IsTaskVisibleInCurrentScope(task)) return;

        CancelScheduledTransferRetry(task.Id);
        if (TryCancelActiveTaskTransfer(task.Id))
        {
            StatusText.Text = $"正在取消“{task.FileName}”…";
            return;
        }

        var saved = await SetTransferAsync(task.Id, current => CreateCanceledTransfer(current));
        StatusText.Text = saved
            ? $"已取消“{task.FileName}”。"
            : "取消已执行，但本机无法安全保存队列状态。";
    }

    private async void OnRetryTransfer(object sender, RoutedEventArgs e)
    {
        if (TransferList.SelectedItem is not NativeFileTransfer task || !CanRetry(task)) return;
        var identity = CurrentTransferIdentity();
        var session = Volatile.Read(ref _session);
        var cancellation = _transferCancellation.Token;
        if (!_auth.IsAuthenticated || identity is null || !TaskBelongsToIdentity(task, identity))
        {
            StatusText.Text = "请切回任务所属账号和服务器后再继续。";
            return;
        }
        CancelScheduledTransferRetry(task.Id);

        if (task.Kind == NativeFileTransferKind.Upload)
        {
            if (task.State == NativeFileTransferState.NeedsOriginal
                || task.LocalPath is null || !File.Exists(task.LocalPath))
            {
                var dialog = new OpenFileDialog
                {
                    Title = "选择原上传文件",
                    Multiselect = false,
                    CheckFileExists = true,
                    CheckPathExists = true,
                    ValidateNames = true,
                };
                if (dialog.ShowDialog(this) != true) return;
                try
                {
                    var fingerprint = await FileTransferClient.GetFingerprintAsync(dialog.FileName, cancellation);
                    if (!IsTransferScopeCurrent(identity, session)) return;
                    if (!string.Equals(fingerprint.Sha256, task.Sha256, StringComparison.OrdinalIgnoreCase)
                        || fingerprint.Length != task.FileSize)
                    {
                        StatusText.Text = "所选文件内容与原任务不一致，未替换队列中的原文件。";
                        return;
                    }
                    task = task with
                    {
                        LocalPath = dialog.FileName,
                        LastWriteTimeUtc = fingerprint.LastWriteTimeUtc,
                    };
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested
                    || !IsTransferScopeCurrent(identity, session))
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    StatusText.Text = "无法读取所选原文件，请检查本机文件权限。";
                    return;
                }
            }
            await SetTransferAsync(task.Id, current => task with
            {
                State = NativeFileTransferState.Queued,
                Error = null,
                RetryCount = 0,
                NextRetryAt = null,
            });
            await ProcessTransferQueueAsync();
            return;
        }

        var save = new SaveFileDialog
        {
            Title = "选择下载位置",
            FileName = SafeFileName(task.FileName),
            Filter = "所有文件 (*.*)|*.*",
            OverwritePrompt = false,
            AddExtension = false,
            CheckPathExists = true,
        };
        if (save.ShowDialog(this) != true || !IsTransferScopeCurrent(identity, session)) return;
        if (File.Exists(save.FileName))
        {
            StatusText.Text = "目标文件已存在。请选择新的文件名，现有文件未被覆盖。";
            return;
        }
        await SetTransferAsync(task.Id, current => current with
        {
            LocalPath = save.FileName,
            State = NativeFileTransferState.Queued,
            Error = null,
            RetryCount = 0,
            NextRetryAt = null,
        });
        await ProcessTransferQueueAsync();
    }

    private async void OnRemoveTransfer(object sender, RoutedEventArgs e)
    {
        if (TransferList.SelectedItem is not NativeFileTransfer task
            || task.State is NativeFileTransferState.Uploading or NativeFileTransferState.Downloading
            || !IsTaskVisibleInCurrentScope(task)) return;
        CancelScheduledTransferRetry(task.Id);
        _transferTasks.Remove(task.Id);
        RefreshTransferRows();
        await PersistTransferQueueAsync();
    }

    private void OnTransferSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateTransferButtons();

    private void UpdateTransferButtons()
    {
        var task = TransferList.SelectedItem as NativeFileTransfer;
        RetryTransferButton.IsEnabled = task is not null && CanRetry(task);
        CancelTransferButton.IsEnabled = task is not null && CanCancel(task);
        KeepBothTransferButton.IsEnabled = task?.State == NativeFileTransferState.NameConflict
            && task.Kind == NativeFileTransferKind.Upload;
        SkipTransferButton.IsEnabled = task?.State == NativeFileTransferState.NameConflict;
        RemoveTransferButton.IsEnabled = task is not null
            && task.State is not (NativeFileTransferState.Uploading or NativeFileTransferState.Downloading);
    }

    internal static bool CanRetry(NativeFileTransfer task) => task.State is
        NativeFileTransferState.Queued or NativeFileTransferState.WaitingForNetwork
        or NativeFileTransferState.NeedsOriginal or NativeFileTransferState.SessionExpired
        or NativeFileTransferState.OutcomeUnknown or NativeFileTransferState.Failed
        or NativeFileTransferState.Paused or NativeFileTransferState.Canceled;

    internal static bool CanResumeWaitingTransfer(NativeFileTransfer task, bool networkAvailable) =>
        networkAvailable && task.State == NativeFileTransferState.WaitingForNetwork;

    private static bool CanCancel(NativeFileTransfer task) => task.State is
        NativeFileTransferState.Queued or NativeFileTransferState.Uploading
        or NativeFileTransferState.Downloading or NativeFileTransferState.WaitingForNetwork
        or NativeFileTransferState.Paused;

    internal static NativeFileTransfer CreateCanceledTransfer(NativeFileTransfer task) => task with
    {
        State = NativeFileTransferState.Canceled,
        Error = task.Kind == NativeFileTransferKind.Upload && task.RequiresReconciliation
            ? "已取消。再次重试前会先核对远端结果。"
            : "已取消。",
        ConfirmedBytes = task.Kind == NativeFileTransferKind.Download ? 0 : task.ConfirmedBytes,
        NextRetryAt = null,
    };

    private async Task RestoreTransferQueueAsync()
    {
        if (_transferQueueLoaded || _transferStore is null) return;
        _transferQueueLoaded = true;
        try
        {
            var saved = await _transferStore.LoadAsync();
            foreach (var item in saved)
            {
                var interrupted = item.State is NativeFileTransferState.Uploading or NativeFileTransferState.Downloading;
                var interruptedDownload = item.Kind == NativeFileTransferKind.Download
                    && item.State is not (NativeFileTransferState.Completed or NativeFileTransferState.Skipped);
                var restored = item;
                if (interrupted)
                    restored = restored with
                    {
                        State = NativeFileTransferState.Paused,
                        Error = "应用关闭时任务仍在传输，已保留可恢复状态。",
                    };
                if (interruptedDownload)
                {
                    if (restored.LocalPath is not null) TryDelete(DownloadTemporaryPath(restored));
                    restored = restored with { ConfirmedBytes = 0 };
                }
                _transferTasks[restored.Id] = restored;
            }
            RefreshTransferRows();
            if (!await PersistTransferQueueAsync())
                StatusText.Text = "传输队列恢复后无法写入检查点，恢复任务前请检查本机磁盘权限。";
            else if (_auth.IsAuthenticated && CurrentTransferIdentity() is not null)
            {
                await ResumePausedTransfersAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
            or JsonException or PlatformNotSupportedException or InvalidDataException)
        {
            StatusText.Text = "无法安全读取加密的传输队列，任务未自动启动。";
            Logger.Warn("[Files] transfer queue restore failed errorType=" + ex.GetType().Name);
        }
    }

    private TransferIdentity? CurrentTransferIdentity()
    {
        var userId = _auth.CurrentUserId;
        if (string.IsNullOrWhiteSpace(userId)) return null;
        try
        {
            return new TransferIdentity(ApiClient.NormalizeServerUrl(_api.CurrentBaseUrl), userId);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private bool IsTaskVisibleInCurrentScope(NativeFileTransfer task)
    {
        var identity = CurrentTransferIdentity();
        return identity is not null && TaskBelongsToIdentity(task, identity);
    }

    private static bool TaskBelongsToIdentity(NativeFileTransfer task, TransferIdentity identity)
        => string.Equals(task.ServerUrl, identity.ServerUrl, StringComparison.OrdinalIgnoreCase)
            && string.Equals(task.UserId, identity.UserId, StringComparison.Ordinal);

    private bool IsTransferScopeCurrent(TransferIdentity identity, int session)
    {
        var current = CurrentTransferIdentity();
        return !_closed && session == Volatile.Read(ref _session)
            && current is not null && current == identity;
    }

    private bool IsTransferScopeCurrent(NativeFileTransfer task, int session, CancellationToken cancellation)
        => !cancellation.IsCancellationRequested && session == Volatile.Read(ref _session)
            && !_closed && IsTaskVisibleInCurrentScope(task);

    private async Task<bool> AddTransferAsync(NativeFileTransfer task)
    {
        _transferTasks[task.Id] = task;
        RefreshTransferRows();
        var saved = await PersistTransferQueueAsync();
        UpdateTransferButtons();
        return saved;
    }

    private async Task<bool> SetTransferAsync(Guid id, Func<NativeFileTransfer, NativeFileTransfer> update)
    {
        if (!Dispatcher.CheckAccess())
            return await Dispatcher.InvokeAsync(() => SetTransferAsync(id, update)).Task.Unwrap();
        if (!_transferTasks.TryGetValue(id, out var current)) return false;
        var updated = update(current);
        _transferTasks[id] = updated;
        if (IsTaskVisibleInCurrentScope(updated))
        {
            var index = _transfers.ToList().FindIndex(item => item.Id == id);
            if (index < 0) _transfers.Add(updated);
            else _transfers[index] = updated;
        }
        var saved = await PersistTransferQueueAsync();
        UpdateTransferButtons();
        return saved;
    }

    private void PauseUnpersistedTransfer(Guid id)
    {
        if (!_transferTasks.TryGetValue(id, out var current)) return;
        var paused = current with
        {
            State = NativeFileTransferState.Paused,
            Error = "传输检查点未能安全保存，任务已暂停。",
        };
        _transferTasks[id] = paused;
        var index = _transfers.ToList().FindIndex(item => item.Id == id);
        if (index >= 0) _transfers[index] = paused;
        UpdateTransferButtons();
    }

    private void ReportTransferProgress(Guid id, long bytes)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke((Action)(() => ReportTransferProgress(id, bytes)));
            return;
        }
        if (!_transferTasks.TryGetValue(id, out var current)) return;
        if (current.State is not (NativeFileTransferState.Uploading or NativeFileTransferState.Downloading)) return;
        var updated = current with { ConfirmedBytes = Math.Max(current.ConfirmedBytes, bytes) };
        _transferTasks[id] = updated;
        var index = _transfers.ToList().FindIndex(item => item.Id == id);
        if (index >= 0) _transfers[index] = updated;
    }

    private void RefreshTransferRows()
    {
        _transfers.Clear();
        if (CurrentTransferIdentity() is { } identity)
            foreach (var task in _transferTasks.Values.Where(item => TaskBelongsToIdentity(item, identity)))
                _transfers.Add(task);
        UpdateTransferButtons();
    }

    private async Task<bool> PersistTransferQueueAsync()
    {
        if (_transferStore is null) return true;
        try
        {
            await _transferStore.SaveAsync(_transferTasks.Values.ToArray());
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
            or PlatformNotSupportedException)
        {
            if (!_closed) StatusText.Text = "无法安全保存传输队列，文件传输已暂停。";
            Logger.Warn("[Files] transfer queue persistence failed errorType=" + ex.GetType().Name);
            return false;
        }
    }

    private async Task MarkUploadCompletedAsync(NativeFileTransfer task, FileItemDto item)
    {
        ValidateUploadReceipt(task, item);
        var itemId = Guid.Parse(item.Id);
        CancelScheduledTransferRetry(task.Id);
        await SetTransferAsync(task.Id, current => current with
        {
            FileItemId = itemId,
            FileName = item.Name,
            UploadUrl = null,
            UploadExpiration = null,
            UploadedItemId = null,
            ConfirmedBytes = current.FileSize ?? current.ConfirmedBytes,
            State = NativeFileTransferState.Completed,
            Error = null,
            RequiresReconciliation = false,
            NextRetryAt = null,
        });
    }

    internal static void ValidateUploadReceipt(NativeFileTransfer task, FileItemDto item)
    {
        var itemPath = item.Path?.TrimEnd('/');
        var separator = itemPath?.LastIndexOf('/') ?? -1;
        var parentPath = separator > 0 ? itemPath![..separator] : "/";
        var pathName = itemPath is null ? null : itemPath[(separator + 1)..];
        if (!Guid.TryParse(item.Id, out var itemId) || itemId == Guid.Empty
            || !Guid.TryParse(item.ProviderId, out var providerId) || providerId != task.ProviderId
            || !string.Equals(item.ItemType, "file", StringComparison.OrdinalIgnoreCase)
            || item.IsDeleted || item.DeletedAt is not null
            || string.IsNullOrWhiteSpace(item.Name)
            || !string.Equals(item.Name, pathName, StringComparison.Ordinal)
            || !string.Equals(parentPath, task.DirectoryPath, StringComparison.OrdinalIgnoreCase)
            || task.FileSize is { } expectedSize && item.Size != expectedSize
            || task.UploadedItemId is { Length: > 0 } uploadedItemId
                && !string.Equals(item.ExternalFileId, uploadedItemId, StringComparison.Ordinal)
            || IsSha256(item.ContentHash) && !string.Equals(item.ContentHash, task.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("上传完成回执与原文件内容、来源或目标目录不一致，已停止登记。");
    }

    internal static (NativeFileTransferState State, string Reason) ClassifyTransferFailure(
        Exception ex, bool download, bool hasUploadSession)
    {
        if (ex is FileUploadSessionExpiredException)
            return (NativeFileTransferState.SessionExpired, "上传会话已过期。重试时会先核对目标内容，再决定是否新建会话。");
        if (!download && ex is IOException io && io.Message.Contains("SHA-256", StringComparison.OrdinalIgnoreCase))
            return (NativeFileTransferState.NeedsOriginal, io.Message);
        if (ex is OperationCanceledException)
            return (NativeFileTransferState.WaitingForNetwork, "传输请求超时，联网后可重试。");
        if (ex is NoteApiResponseException api)
        {
            var reason = !string.IsNullOrWhiteSpace(api.Reason) && !ContainsSensitiveCapability(api.Reason)
                ? api.Reason
                : "文件服务拒绝请求";
            if (api.Code == 40901 || api.StatusCode == HttpStatusCode.Conflict)
                return (NativeFileTransferState.NameConflict, reason + "。请处理目标名称冲突后继续。");
            if (api.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                || (int)api.StatusCode >= 500)
                return (NativeFileTransferState.WaitingForNetwork,
                    $"{reason}（HTTP {(int)api.StatusCode}，错误码 {api.Code}），联网后可重试。");
            return (NativeFileTransferState.Failed,
                $"{reason}（HTTP {(int)api.StatusCode}，错误码 {api.Code}）。");
        }
        if (ex is HttpRequestException { StatusCode: { } status })
        {
            if (status == HttpStatusCode.Conflict)
                return (NativeFileTransferState.NameConflict, "目标名称已被占用，请选择保留两份或跳过。");
            if (status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                || (int)status >= 500)
                return (NativeFileTransferState.WaitingForNetwork, $"传输服务返回 HTTP {(int)status}，联网后可重试。");
            return (NativeFileTransferState.Failed, $"传输服务返回 HTTP {(int)status}，请检查授权和目标空间。");
        }
        if (ex is HttpRequestException)
            return (!download && !hasUploadSession ? NativeFileTransferState.OutcomeUnknown
                    : NativeFileTransferState.WaitingForNetwork,
                !download && !hasUploadSession
                    ? "小文件上传回执未知。重试前会核对原目标中的内容指纹。"
                    : "网络连接中断，已保留检查点，联网后可继续。");
        if (ex is FileNotFoundException or UnauthorizedAccessException)
            return (download ? NativeFileTransferState.Failed : NativeFileTransferState.NeedsOriginal,
                download ? "本机下载目标不可访问，请重新选择保存位置。" : "原文件不可访问，请重新选择原文件后继续。");
        if (ex is IOException)
            return (NativeFileTransferState.Failed,
                download ? "下载内容完整性或本机落盘失败，请检查磁盘与目标文件。" : ex.Message);
        if (ex is InvalidOperationException)
            return (NativeFileTransferState.Failed,
                ContainsSensitiveCapability(ex.Message) ? "文件服务返回了无效响应。" : ex.Message);
        return (NativeFileTransferState.Failed, download ? "下载失败，请检查连接后重试。" : "上传失败，请检查来源授权和空间后重试。");
    }

    private static bool ContainsSensitiveCapability(string value) =>
        value.Contains("http://", StringComparison.OrdinalIgnoreCase)
        || value.Contains("https://", StringComparison.OrdinalIgnoreCase)
        || value.Contains("ticket=", StringComparison.OrdinalIgnoreCase)
        || value.Contains("token", StringComparison.OrdinalIgnoreCase)
        || value.Contains("authorization", StringComparison.OrdinalIgnoreCase)
        || value.Contains("bearer", StringComparison.OrdinalIgnoreCase);

    private static int? ReadHttpStatus(Exception ex)
        => ex is HttpRequestException { StatusCode: { } status } ? (int)status : null;

    private static int? ReadApiCode(Exception ex) => ex is NoteApiResponseException api ? api.Code : null;

    private async Task<(NativeFileTransferState State, string Reason)> HandleTransferFailureAsync(
        NativeFileTransfer task, int session, CancellationToken cancellation, Exception exception,
        NativeFileTransferState state, string reason)
    {
        if (state != NativeFileTransferState.WaitingForNetwork)
        {
            await SetTransferAsync(task.Id, current => current with
            {
                State = state,
                Error = reason,
                NextRetryAt = null,
            });
            return (state, reason);
        }

        var currentTask = _transferTasks.TryGetValue(task.Id, out var current) ? current : task;
        if (!NetworkInterface.GetIsNetworkAvailable())
        {
            reason = "当前没有网络连接，失败次数未增加。网络恢复后将继续。";
            await SetTransferAsync(task.Id, item => item with
            {
                State = NativeFileTransferState.WaitingForNetwork,
                RetryCount = Math.Max(0, item.RetryCount - 1),
                Error = reason,
                NextRetryAt = null,
            });
            return (NativeFileTransferState.WaitingForNetwork, reason);
        }

        var failedAttempts = Math.Max(1, currentTask.RetryCount);
        if (failedAttempts >= MaximumAutomaticTransferAttempts)
        {
            reason = $"连续 {MaximumAutomaticTransferAttempts} 次临时失败，自动重试已停止。{reason} 请手动核对并重试。";
            await SetTransferAsync(task.Id, item => item with { State = NativeFileTransferState.Failed, Error = reason });
            return (NativeFileTransferState.Failed, reason);
        }

        var delay = GetAutomaticTransferRetryDelay(failedAttempts, exception);
        var nextRetryAt = DateTimeOffset.UtcNow + delay;
        var seconds = Math.Ceiling(delay.TotalSeconds);
        reason = $"{reason}（第 {failedAttempts}/{MaximumAutomaticTransferAttempts} 次临时失败，{seconds:N0} 秒后自动重试。）";
        await SetTransferAsync(task.Id, item => item with
        {
            State = NativeFileTransferState.WaitingForNetwork,
            RetryCount = Math.Max(item.RetryCount, failedAttempts),
            Error = reason,
            NextRetryAt = nextRetryAt,
        });
        ScheduleTransferRetry(task.Id, session, cancellation, delay);
        return (NativeFileTransferState.WaitingForNetwork, reason);
    }

    internal static TimeSpan GetAutomaticTransferRetryDelay(int failedAttempts, Exception exception)
    {
        var serverDelay = exception switch
        {
            NoteApiResponseException { RetryAfter: { } retryAfter } => retryAfter,
            FileTransferRetryException { RetryAfter: { } retryAfter } => retryAfter,
            _ => (TimeSpan?)null,
        };
        if (serverDelay is { } specified && specified >= TimeSpan.Zero) return specified;

        var exponent = Math.Clamp(failedAttempts - 1, 0, 30);
        var seconds = Math.Min(InitialTransferRetryDelay.TotalSeconds * Math.Pow(2, exponent),
            MaximumTransferRetryDelay.TotalSeconds);
        return TimeSpan.FromSeconds(seconds);
    }

    internal static TimeSpan GetRemainingTransferRetryDelay(NativeFileTransfer task, DateTimeOffset now)
    {
        if (task.NextRetryAt is not { } nextRetryAt || nextRetryAt <= now) return TimeSpan.Zero;
        return nextRetryAt - now;
    }

    private async Task RetryTransferAfterDelayAsync(
        Guid taskId, int session, CancellationTokenSource timer, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, timer.Token);
            await Dispatcher.InvokeAsync(async () =>
            {
                if (timer.IsCancellationRequested || _closed || session != Volatile.Read(ref _session)
                    || !_auth.IsAuthenticated || !NetworkInterface.GetIsNetworkAvailable()
                    || !_transferTasks.TryGetValue(taskId, out var task)
                    || task.State != NativeFileTransferState.WaitingForNetwork
                    || !IsTransferScopeCurrent(task, session, timer.Token)) return;
                await SetTransferAsync(taskId, current => current with
                {
                    State = NativeFileTransferState.Queued,
                    Error = null,
                    NextRetryAt = null,
                });
                await ProcessTransferQueueAsync();
            }).Task.Unwrap();
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Warn($"[Files] scheduled transfer retry failed taskId={taskId:D} errorType={ex.GetType().Name}");
        }
        finally
        {
            lock (_transferRetrySync)
            {
                if (_transferRetryTimers.TryGetValue(taskId, out var current)
                    && ReferenceEquals(current, timer))
                    _transferRetryTimers.Remove(taskId);
            }
            timer.Dispose();
        }
    }

    private void ScheduleTransferRetry(
        Guid taskId, int session, CancellationToken cancellation, TimeSpan delay)
    {
        CancellationTokenSource timer;
        CancellationTokenSource? previous;
        lock (_transferRetrySync)
        {
            _transferRetryTimers.Remove(taskId, out previous);
            timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            _transferRetryTimers[taskId] = timer;
        }
        CancelRetryTimer(previous);
        _ = RetryTransferAfterDelayAsync(taskId, session, timer, delay);
    }

    private void CancelScheduledTransferRetry(Guid taskId)
    {
        CancellationTokenSource? timer;
        lock (_transferRetrySync)
        {
            _transferRetryTimers.Remove(taskId, out timer);
        }
        CancelRetryTimer(timer);
    }

    private void CancelAllScheduledTransferRetries()
    {
        CancellationTokenSource[] timers;
        lock (_transferRetrySync)
        {
            timers = _transferRetryTimers.Values.ToArray();
            _transferRetryTimers.Clear();
        }
        foreach (var timer in timers) CancelRetryTimer(timer);
    }

    private static void CancelRetryTimer(CancellationTokenSource? timer)
    {
        if (timer is null) return;
        try { timer.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static void LogTransferFailure(NativeFileTransfer task, string stage, Exception ex)
    {
        var accountScope = Convert.ToHexString(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(task.ServerUrl + "\n" + task.UserId))).ToLowerInvariant()[..16];
        var providerScope = Convert.ToHexString(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(task.ProviderId.ToString("D")))).ToLowerInvariant()[..16];
        Logger.Warn($"[Files] transfer failed taskId={task.Id:D} accountScope={accountScope} "
            + $"providerScope={providerScope} stage={stage} retry={task.RetryCount + 1} "
            + $"errorType={ex.GetType().Name} httpStatus={ReadHttpStatus(ex)} apiCode={ReadApiCode(ex)}");
    }

    private static bool IsSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        try { return Convert.FromHexString(value).Length == 32; }
        catch (FormatException) { return false; }
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var safe = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "download" : safe;
    }

    private static string DownloadTemporaryPath(NativeFileTransfer task) =>
        Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(task.LocalPath!)) ?? ".",
            $".pim-{task.Id:N}.download.tmp");

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private Task RefreshSourcesAsync()
    {
        ClearRows();
        return RunReadAsync("读取文件来源", async token =>
        {
            var response = await _api.GetFileProvidersAsync(token);
            CheckCurrent(token);
            var providers = ReadData(response?.Code, response?.Data);
            var ids = new HashSet<Guid>();
            if (providers.Any(p => p is null || !Guid.TryParse(p.Id, out var id) || !ids.Add(id)))
                throw new FileViewException("文件服务返回的来源标识无效或重复。");
            var sources = providers.Select((p, i) => new SourceChoice(p, SourceLabel(p, i + 1))).ToList();
            var previous = SourceBox.SelectedItem as SourceChoice;
            var selected = sources.FirstOrDefault(s => string.Equals(s.Provider.Id, previous?.Provider.Id, StringComparison.OrdinalIgnoreCase));
            if (previous is not null && selected is null)
            {
                selected = previous with { Missing = true };
                sources.Add(selected);
            }
            selected ??= sources.FirstOrDefault(s => s.Provider.IsDefault) ?? sources.FirstOrDefault();
            _changingControls = true;
            SourceBox.ItemsSource = sources;
            SourceBox.SelectedItem = selected;
            _changingControls = false;
            if (selected is null)
            {
                StatusText.Text = "没有可用的文件来源。";
                UpdateStorageSummaryText();
                return;
            }
            await ReadPageAsync(false, token);
            await RefreshStorageSummaryAsync(selected.Provider, token);
        });
    }

    private static string SourceLabel(FileProviderDto provider, int index)
    {
        var label = provider.Provider switch
        {
            "local" => "内置存储",
            "onedrive" => "OneDrive",
            "google" => "Google Drive",
            _ => provider.Provider,
        };
        if (!string.IsNullOrWhiteSpace(provider.AccountName))
            return provider.Provider == "local" ? provider.AccountName : $"{label} · {provider.AccountName}";
        return provider.Provider == "local" ? label : $"{label}（来源 {index}）";
    }

    private async void OnSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_changingControls && IsLoaded && SourceBox.SelectedItem is SourceChoice selected)
        {
            await BrowseAsync(null);
            await RefreshStorageSummaryAsync(selected.Provider);
        }
    }

    private async Task RefreshStorageSummaryAsync(FileProviderDto provider, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(provider.Id, out var providerId) || _closed) return;
        var session = Volatile.Read(ref _session);
        if (_displaySession != session) return;
        if (!string.Equals(provider.Status, "connected", StringComparison.OrdinalIgnoreCase))
        {
            _storageSummaryErrors.Remove(providerId);
            _storageSummaryLoading.Remove(providerId);
            UpdateStorageSummaryText();
            return;
        }

        var requestVersion = _storageSummaryRequests.GetValueOrDefault(providerId) + 1;
        _storageSummaryRequests[providerId] = requestVersion;
        _storageSummaryLoading.Add(providerId);
        _storageSummaryErrors.Remove(providerId);
        UpdateStorageSummaryText();
        try
        {
            using var operation = _api.BeginOperationScope();
            var response = await _api.GetFileProviderStorageAsync(providerId, cancellationToken);
            if (!IsCurrentStorageRequest(providerId, requestVersion, session)) return;
            if (response is null || response.Code != 0 || response.Data is null)
                throw new InvalidOperationException(response?.Code is > 0
                    ? $"文件服务返回错误码 {response.Code}。"
                    : "文件服务没有返回容量数据。");
            if (!Guid.TryParse(response.Data.ProviderId, out var returnedProviderId)
                || returnedProviderId != providerId
                || !string.Equals(response.Data.Provider, provider.Provider, StringComparison.Ordinal))
                throw new InvalidOperationException("文件服务返回的容量来源与所选来源不一致。");
            if (string.Equals(response.Data.State, "error", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(response.Data.VerificationIssue ?? "容量读取失败，保留上次成功数据。");

            _storageSnapshots[providerId] = response.Data;
            _storageSummaryErrors.Remove(providerId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
        {
            if (!IsCurrentStorageRequest(providerId, requestVersion, session)) return;
            _storageSummaryErrors[providerId] = StorageCapacityWindow.DescribeFailure(error);
        }
        finally
        {
            if (IsCurrentStorageRequest(providerId, requestVersion, session))
            {
                _storageSummaryLoading.Remove(providerId);
                UpdateStorageSummaryText();
            }
        }
    }

    private bool IsCurrentStorageRequest(Guid providerId, long requestVersion, int session) =>
        !_closed && session == Volatile.Read(ref _session)
        && _storageSummaryRequests.GetValueOrDefault(providerId) == requestVersion;

    private void UpdateStorageSummaryText()
    {
        if (SourceBox.SelectedItem is not SourceChoice { Missing: false } selected)
        {
            StorageSummaryText.Text = "暂无可用存储来源";
            StorageSummaryText.ToolTip = null;
            return;
        }

        if (!string.Equals(selected.Provider.Status, "connected", StringComparison.OrdinalIgnoreCase))
        {
            StorageSummaryText.Text = "授权不可用";
            StorageSummaryText.ToolTip = null;
            return;
        }

        var providerId = Guid.Parse(selected.Provider.Id);
        if (_storageSnapshots.TryGetValue(providerId, out var snapshot))
        {
            StorageSummaryText.Text = FormatStorageSummary(snapshot);
            StorageSummaryText.ToolTip = _storageSummaryErrors.GetValueOrDefault(providerId);
            return;
        }

        StorageSummaryText.Text = _storageSummaryLoading.Contains(providerId)
            ? "正在读取…"
            : "暂无已确认数据";
        StorageSummaryText.ToolTip = _storageSummaryErrors.GetValueOrDefault(providerId);
    }

    private static string FormatStorageSummary(StorageSnapshotDto snapshot) =>
        StorageCapacityWindow.FormatStorageSummary(snapshot);

    private Task BrowseAsync(FolderTarget? directory, SourceChoice? owner = null)
    {
        _changingControls = true;
        if (owner is not null)
            SourceBox.SelectedItem = owner;
        _directory = directory is { Path: "/" } ? null : directory;
        DirectoryText.Text = _directory?.Path ?? "/";
        QueryBox.Clear();
        SearchScope.SelectedIndex = 0;
        _changingControls = false;
        return LoadPageAsync(false);
    }

    private async void OnParent(object sender, RoutedEventArgs e)
        => await BrowseAsync(_directory?.Parent());

    private void OnQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (_changingControls || !IsLoaded) return;
        CancelRead();
        ClearRows();
        StatusText.Text = "按 Enter 或点击“搜索”读取结果。";
        UpdateButtons();
    }

    private async void OnSearchScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_changingControls && IsLoaded && SourceBox.SelectedItem is not null)
            await LoadPageAsync(false);
    }

    private async void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await LoadPageAsync(false);
    }

    private async void OnSearch(object sender, RoutedEventArgs e) => await LoadPageAsync(false);
    private async void OnMore(object sender, RoutedEventArgs e) => await LoadPageAsync(true);

    private Task LoadPageAsync(bool append)
    {
        if (!append) ClearRows();
        return RunReadAsync("读取文件列表", token => ReadPageAsync(append, token));
    }

    private async Task ReadPageAsync(bool append, CancellationToken token)
    {
        if (SourceBox.SelectedItem is not SourceChoice source) return;
        var terms = QueryBox.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var search = terms.Length > 0 && SearchScope.SelectedIndex != 0;
        var allSources = search && SearchScope.SelectedIndex == 2;
        if (!allSources && (source.Missing || source.Provider.Status != "connected"))
            throw new FileViewException("此来源未连接，请重新连接原账号或选择其他来源。");
        if (!Guid.TryParse(source.Provider.Id, out var sourceId))
            throw new FileViewException("文件服务返回的来源标识无效。");

        var next = append ? _page + 1 : 1;
        List<FileItemDto> items;
        int pages, total;
        if (search)
        {
            // Search returns MIME matches and treats its q as one literal. Fetch candidates for
            // one term, then match every term against name/path across all candidate pages.
            var response = await _api.SearchFilesAsync(terms[0], allSources ? null : sourceId, next, 100, token);
            CheckCurrent(token);
            var result = ReadData(response?.Code, response?.Data);
            (items, pages, total) = (result.Items, result.TotalPages, result.TotalCount);
        }
        else
        {
            var result = await ReadDirectoryPageAsync(sourceId, next, terms.FirstOrDefault(), token);
            CheckCurrent(token);
            (items, pages, total) = (result.Items, result.TotalPages, result.TotalCount);
        }

        var sources = SourceBox.Items.Cast<SourceChoice>().ToDictionary(s => s.Provider.Id, StringComparer.OrdinalIgnoreCase);
        var incoming = new List<FileRow>();
        var seen = _rows.Select(row => (row.Item.ProviderId, row.Item.Id)).ToHashSet();
        if (items is null) throw new FileViewException("文件服务没有返回条目列表。");
        foreach (var item in items)
        {
            if (item is null || !Guid.TryParse(item.Id, out _) || item.ProviderId is null
                || !sources.TryGetValue(item.ProviderId, out var owner) || (!allSources && owner != source)
                || string.IsNullOrEmpty(item.Name) || item.Path?.StartsWith('/') != true)
                throw new FileViewException("条目与当前来源或目录不一致，请刷新来源。");
            if (terms.All(term => item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (search && item.Path.Contains(term, StringComparison.OrdinalIgnoreCase)))
                && seen.Add((item.ProviderId, item.Id)))
                incoming.Add(new FileRow(item, owner));
        }
        foreach (var row in incoming) _rows.Add(row);
        (_page, _totalPages, _totalCount) = (next, pages, total);
        _filtering = terms.Length > 0;
        StatusText.Text = CountText();
    }

    private async Task<FileItemDtoPagedResult> ReadDirectoryPageAsync(
        Guid sourceId, int page, string? query, CancellationToken token)
    {
        var folder = _directory;
        if (folder is not null)
        {
            if (!Guid.TryParse(folder.ProviderId, out var expectedProvider) || sourceId != expectedProvider)
                throw new DirectoryIdentityException();
            if (folder.Id is null)
            {
                // A parent step names only the provider-side parent ID. Resolve the PIM ID
                // once so this read, later pages and retries all carry the same identity.
                folder = await ConfirmFolderAsync(sourceId, folder, token);
                CheckCurrent(token);
                _directory = folder;
            }
        }

        Guid? expectedFolderId = folder is null ? null : FolderIdOf(folder);
        FileListResponseApiResponse? response;
        try
        {
            response = await _api.GetFileItemsAsync(
                sourceId, folder?.Path ?? "/", page, 100, query: query,
                expectedFolderId: expectedFolderId, ct: token);
        }
        catch (NoteApiResponseException ex) when (folder is not null
            && (ex.StatusCode == HttpStatusCode.NotFound
                || (ex.StatusCode == HttpStatusCode.Conflict && ex.Code == 40901)))
        {
            throw DirectoryIdentityFailure(ex);
        }
        CheckCurrent(token);
        var result = ReadData(response?.Code, response?.Data?.Result);
        if (result.Page != page) throw new FileViewException("目录页码已变化，请刷新目录。");
        if (result.Items is null) throw new FileViewException("文件服务没有返回条目列表。");
        if (folder is null) return result;

        if (expectedFolderId is { } selected)
        {
            if (result.FolderId is not null)
            {
                if (!Guid.TryParse(result.FolderId, out var returned) || returned != selected)
                    throw new DirectoryIdentityException();
            }
            else
            {
                // A legacy server predating folderId ignores expectedFolderId, so a page
                // without folderId has no same-read ownership evidence. Confirm the folder
                // for diagnosis, but never publish a true-empty state from this page: the
                // parent listing proves only path ownership at its own query time, and a
                // re-read can again hit a swapped folder. Without folderId the page cannot
                // be distinguished from a real empty F, so both enter the unconfirmed state
                // and the user can refresh or go back. Non-empty pages stay publishable
                // because their rows carry parentExternalFileId, path, source and deleted
                // flags to verify ownership.
                folder = await ConfirmFolderAsync(sourceId, folder, token);
                CheckCurrent(token);
                _directory = folder;
                if (result.Items.Count == 0)
                    throw new DirectoryIdentityException(
                        "目录归属未确认：服务未返回目录标识，且空页没有子项可核实归属。请刷新或返回上一级重新选择。");
            }
        }

        // Only a first page with zero items and zero total is a true empty folder.
        // An out-of-range or emptied later page must not be shown as F's empty state.
        if (expectedFolderId is not null && result.Items.Count == 0
            && (result.TotalCount != 0 || page != 1))
            throw new DirectoryIdentityException("目录分页已变化，请刷新目录。");

        foreach (var item in result.Items)
        {
            if (string.IsNullOrEmpty(item?.ParentExternalFileId))
                throw new DirectoryIdentityException("来源未返回子项的父目录标识，无法核实归属。请刷新或返回上一级。");
            if (item.ParentExternalFileId != folder.ExternalId || item.IsDeleted
                || string.IsNullOrEmpty(item.Path) || ParentPathOf(item.Path) != folder.Path)
                throw new DirectoryIdentityException();
        }
        return result;
    }

    private static Guid FolderIdOf(FolderTarget folder) =>
        Guid.TryParse(folder.Id, out var id) && id != Guid.Empty
            ? id
            : throw new DirectoryIdentityException("来源未提供目录标识，无法确认目录。请返回上一级重新选择。");

    private static DirectoryIdentityException DirectoryIdentityFailure(NoteApiResponseException ex)
    {
        if (ex.StatusCode == HttpStatusCode.Conflict)
        {
            var code = ex.Code is { } apiCode ? $" / 业务码 {apiCode}" : "";
            return new DirectoryIdentityException(
                $"目录已被同路径的其他目录替换（HTTP 409{code}），已清除不可信条目。请返回上一级重新选择。",
                ex.StatusCode,
                ex.Code);
        }

        return new DirectoryIdentityException(
            "文件或目录已移动或删除，请刷新或返回上一级。",
            ex.StatusCode,
            ex.Code);
    }

    private async Task<FolderTarget> ConfirmFolderAsync(Guid providerId, FolderTarget expected, CancellationToken token)
    {
        if (string.IsNullOrEmpty(expected.ExternalId))
            throw new DirectoryIdentityException("来源未提供目录标识，无法确认目录。请返回上一级重新选择。");
        if (!Guid.TryParse(expected.ProviderId, out var expectedProvider) || providerId != expectedProvider)
            throw new DirectoryIdentityException();

        var name = expected.Path[(expected.Path.LastIndexOf('/') + 1)..];
        FolderTarget? match = null;
        int? lastPage = null;
        for (var page = 1; ; page++)
        {
            var reply = await _api.GetFileItemsAsync(providerId, expected.ParentPath, page, 100,
                query: name, itemType: "folder", ct: token);
            CheckCurrent(token);
            var result = ReadData(reply?.Code, reply?.Data?.Result);
            lastPage ??= result.TotalPages;
            if (result.Page != page || result.TotalPages != lastPage || result.Items is null)
                throw new DirectoryIdentityException("无法核对目录所在的分页，请刷新目录。");
            foreach (var item in result.Items)
            {
                if (item?.Path != expected.Path) continue;
                if (match is not null || item.ItemType != "folder" || item.IsDeleted || !Guid.TryParse(item.Id, out _)
                    || !string.Equals(item.ProviderId, expected.ProviderId, StringComparison.OrdinalIgnoreCase)
                    || item.ExternalFileId != expected.ExternalId
                    || (expected.Id is not null && !string.Equals(item.Id, expected.Id, StringComparison.OrdinalIgnoreCase)))
                    throw new DirectoryIdentityException();
                match = FolderTarget.From(item);
            }
            if (page >= result.TotalPages) return match ?? throw new DirectoryIdentityException();
            if (result.Items.Count == 0) throw new DirectoryIdentityException("目录分页已变化，请刷新目录。");
        }
    }

    private sealed class DirectoryIdentityException(
        string message = "目录已移动、删除或被替换。请返回上一级重新选择。",
        HttpStatusCode? status = null,
        int? code = null) : Exception(message)
    {
        public HttpStatusCode? Status { get; } = status;
        public int? Code { get; } = code;
    }

    private string CountText()
    {
        if (!_filtering) return $"已载入 {_rows.Count} 项，共 {_totalCount} 项。";
        // Upstream totals include candidate rows that do not meet the complete query.
        return _page < _totalPages ? $"已找到 {_rows.Count} 项，可继续加载。" : $"已找到 {_rows.Count} 项。";
    }

    private void OnEntryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingControls || !IsLoaded) return;
        if (_readingPreview) CancelRead();
        ClearPreview();
        if (_page > 0) StatusText.Text = CountText();
        UpdateButtons();
    }

    private async void OnEntryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject element
            && ItemsControl.ContainerFromElement(EntriesList, element) is ListViewItem)
            await OpenSelectedAsync();
    }

    private async void OnEntryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await OpenSelectedAsync();
    }

    private async void OnOpen(object sender, RoutedEventArgs e) => await OpenSelectedAsync();

    private async Task OpenSelectedAsync()
    {
        if (EntriesList.SelectedItem is not FileRow row) return;
        if (row.IsFolder)
        {
            await BrowseAsync(FolderTarget.From(row.Item), row.Owner);
            return;
        }
        ClearPreview();
        await RunReadAsync("读取文件预览", async token =>
        {
            var apiBase = _api.CurrentBaseUrl;
            var response = await _api.GetFilePreviewUrlAsync(Guid.Parse(row.Item.Id), token);
            CheckCurrent(token);
            var link = ReadData(response?.Code, response?.Data).Url;
            if (string.IsNullOrWhiteSpace(link))
                throw new FileViewException("来源未返回预览地址，请重试。");
            if (row.Owner.Provider.Provider != "local"
                || !MediaTypeHeaderValue.TryParse(row.Item.MimeType, out var mime)
                || !string.Equals(mime.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase))
            {
                StatusText.Text = "已取得所选文件的预览链接。当前窗口支持内置存储的纯文本预览。";
                return;
            }
            var text = await LocalFileTextPreview.ReadAsync(apiBase, link, token);
            CheckCurrent(token);
            PreviewBody.Text = text;
            PreviewPanel.Header = row.Item.Name;
            PreviewPanel.Visibility = Visibility.Visible;
            StatusText.Text = text.Length == 0 ? "文件为空。" : "已读取所选文件。";
        }, preview: true);
    }

    private static T ReadData<T>(int? code, T? data) where T : class =>
        code == 0 && data is not null ? data : throw new FileViewException(
            code is > 0 ? $"文件服务返回错误码 {code}。" : "文件服务没有返回所需数据。");

    private async Task RunReadAsync(string action, Func<CancellationToken, Task> read, bool preview = false)
    {
        CancelRead();
        if (_closed || _displaySession != Volatile.Read(ref _session)) return;
        if (!_auth.IsAuthenticated)
        {
            StatusText.Text = "请先登录，再刷新文件来源。";
            UpdateButtons();
            return;
        }
        using var pending = new CancellationTokenSource();
        _pending = pending;
        _readingPreview = preview;
        UpdateButtons();
        StatusText.Text = action + "中…";
        try
        {
            await read(pending.Token);
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested || _displaySession != Volatile.Read(ref _session)) { }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
            or FileViewException or DirectoryIdentityException or System.IO.IOException)
        {
            if (pending.IsCancellationRequested || _displaySession != Volatile.Read(ref _session)) return;
            if (ex is DirectoryIdentityException) ClearRows();
            var reason = ex switch
            {
                DirectoryIdentityException identity => identity.Message,
                FileViewException known => known.Message,
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => "登录已失效，请重新登录。",
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => "没有读取权限，或来源授权已失效。",
                HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "文件或目录已移动或删除，请刷新或返回上一级。",
                HttpRequestException { StatusCode: { } status } => $"文件服务返回 HTTP {(int)status}，请重试。",
                OperationCanceledException => "读取超时，请重试。",
                JsonException => "文件服务返回的数据格式无效。",
                _ => "无法读取文件服务，请检查连接后重试。",
            };
            StatusText.Text = action + "失败：" + reason;
            Logger.Warn($"[Files] {action}失败：{reason}");
        }
        finally
        {
            if (ReferenceEquals(_pending, pending))
            {
                _pending = null;
                _readingPreview = false;
                UpdateButtons();
            }
        }
    }

    private void CheckCurrent(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_closed || _displaySession != Volatile.Read(ref _session))
            throw new OperationCanceledException(token);
    }

    private void CancelRead()
    {
        _pending?.Cancel();
        _pending = null;
        _readingPreview = false;
    }

    private void ClearRows()
    {
        (_page, _totalPages, _totalCount) = (0, 0, 0);
        _filtering = false;
        _rows.Clear();
        ClearPreview();
    }

    private void ClearPreview()
    {
        PreviewBody.Clear();
        PreviewPanel.Header = "预览";
        PreviewPanel.Visibility = Visibility.Collapsed;
    }

    private void UpdateButtons()
    {
        var selectedSource = SourceBox.SelectedItem is SourceChoice;
        var row = EntriesList.SelectedItem as FileRow;
        OpenButton.IsEnabled = row is not null && _pending is null;
        OpenButton.Content = row is { IsFolder: false } ? "预览" : "打开";
        DownloadButton.IsEnabled = row is { IsFolder: false } && _pending is null && _auth.IsAuthenticated;
        UploadButton.IsEnabled = selectedSource && _auth.IsAuthenticated
            && SearchScope.SelectedIndex == 0 && string.IsNullOrWhiteSpace(QueryBox.Text)
            && SourceBox.SelectedItem is SourceChoice { Missing: false, Provider.Status: "connected" };
        ParentButton.IsEnabled = selectedSource && _directory is not null;
        MoreButton.Visibility = _page > 0 && _page < _totalPages ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.IsEnabled = _pending is null;
        SearchButton.IsEnabled = selectedSource;
        QueryBox.IsEnabled = selectedSource;
        SearchScope.IsEnabled = selectedSource;
    }

    private void OnSessionChanged() => QueueScopeChange(force: true);

    private void OnAuthSessionChanged() => QueueScopeChange(force: false);

    private void QueueScopeChange(bool force)
    {
        var identity = CurrentTransferIdentity();
        if (!force && identity == _activeIdentity) return;
        Interlocked.Increment(ref _session);
        var previousTransfers = Interlocked.Exchange(ref _transferCancellation, new CancellationTokenSource());
        previousTransfers.Cancel();
        previousTransfers.Dispose();
        CancelAllScheduledTransferRetries();
        Dispatcher.BeginInvoke((Action)(async () =>
        {
            if (_closed) return;
            CancelRead();
            _displaySession = Volatile.Read(ref _session);
            _activeIdentity = identity;
            _storageWindow?.Close();
            _storageSnapshots.Clear();
            _storageSummaryRequests.Clear();
            _storageSummaryLoading.Clear();
            _storageSummaryErrors.Clear();
            _changingControls = true;
            SourceBox.ItemsSource = null;
            _directory = null;
            DirectoryText.Text = "/";
            QueryBox.Clear();
            SearchScope.SelectedIndex = 0;
            _changingControls = false;
            ClearRows();
            UpdateStorageSummaryText();
            foreach (var task in _transferTasks.Values.ToArray())
            {
                if (task.State is NativeFileTransferState.Uploading or NativeFileTransferState.Downloading)
                    _transferTasks[task.Id] = task with
                    {
                        State = NativeFileTransferState.Paused,
                        Error = "账号、服务器或凭据已变化，任务已暂停。",
                    };
            }
            RefreshTransferRows();
            await PersistTransferQueueAsync();
            UpdateButtons();
            StatusText.Text = "账号或服务器已变化，请刷新文件来源。";
            if (_auth.IsAuthenticated && identity is not null)
                await ResumePausedTransfersAsync();
        }));
    }

    private async Task ResumePausedTransfersAsync()
    {
        foreach (var task in _transferTasks.Values.Where(task => IsTaskVisibleInCurrentScope(task)
            && task.State == NativeFileTransferState.Paused).ToArray())
        {
            await SetTransferAsync(task.Id, current => current with
            {
                State = NativeFileTransferState.Queued,
                Error = null,
            });
        }

        await ResumeWaitingTransfersAsync();

        await ProcessTransferQueueAsync();
    }

    private async Task ResumeWaitingTransfersAsync()
    {
        if (!NetworkInterface.GetIsNetworkAvailable()) return;

        var session = Volatile.Read(ref _session);
        var cancellation = _transferCancellation.Token;
        foreach (var task in _transferTasks.Values.Where(task => IsTaskVisibleInCurrentScope(task)
            && CanResumeWaitingTransfer(task, networkAvailable: true)).ToArray())
        {
            var delay = GetRemainingTransferRetryDelay(task, DateTimeOffset.UtcNow);
            if (delay > TimeSpan.Zero)
            {
                ScheduleTransferRetry(task.Id, session, cancellation, delay);
                continue;
            }

            CancelScheduledTransferRetry(task.Id);
            await SetTransferAsync(task.Id, current => current with
            {
                State = NativeFileTransferState.Queued,
                Error = null,
                NextRetryAt = null,
            });
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable) return;
        Dispatcher.BeginInvoke((Action)(async () =>
        {
            if (_closed || !_auth.IsAuthenticated) return;
            await ResumeWaitingTransfersAsync();
            await ProcessTransferQueueAsync();
        }));
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _api.ExternalScopeChanged -= OnSessionChanged;
        _auth.SessionChanged -= OnAuthSessionChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _transferCancellation.Cancel();
        _transferCancellation.Dispose();
        CancelAllScheduledTransferRetries();
        CancelRead();
        foreach (var task in _transferTasks.Values.ToArray())
        {
            if (task.State is NativeFileTransferState.Uploading or NativeFileTransferState.Downloading)
                _transferTasks[task.Id] = task with
                {
                    State = NativeFileTransferState.Paused,
                    Error = "窗口关闭时任务已暂停，可重新打开后继续。",
                };
        }
        _ = PersistTransferQueueAsync();
    }

}

internal sealed class FileViewException(string message) : Exception(message) { }
