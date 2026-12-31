using System.Collections.ObjectModel;
using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

internal enum NativeNotesOrganizationView
{
    Root,
    Folder,
    Tag,
    RecycleBin,
}

internal sealed record NativeNotesOrganizationFolderOption(Guid? FolderId, string Label);

internal sealed class NativeNotesOrganizationFolderRow(NativeNoteFolderDto folder)
{
    public NativeNoteFolderDto Folder { get; } = folder;

    public string Name => Folder.Name;

    public bool IsSelected { get; set; }

    public Visibility SelectionVisibility { get; set; }

    public bool SelectionEnabled { get; set; }
}

public partial class NativeNotesWindow
{
    private readonly ObservableCollection<NativeNotesOrganizationFolderRow> _organizationFolders = [];
    private readonly ObservableCollection<NativeNoteTagDto> _organizationTags = [];
    private readonly ObservableCollection<OrganizationRecycleBinRow> _organizationRecycleBin = [];
    private IReadOnlyList<NativeNoteFolderDto> _organizationFolderCatalog = [];
    private IReadOnlyList<NativeNoteTagDto> _organizationTagCatalog = [];
    private Dictionary<Guid, NativeNoteDirectoryItemDto> _organizationItems = [];
    private NativeNotesOrganizationView _organizationView = NativeNotesOrganizationView.Root;
    private Guid? _organizationFolderId;
    private Guid? _organizationTagId;
    private IReadOnlyList<NativeNoteFolderPathSegmentDto> _organizationFolderPath = [];
    private readonly NativeNoteBulkSelection _bulkSelection = new();
    private NativeNoteBulkWorkspaceStore? _bulkWorkspaceStore;
    private NativeNoteBulkWorkspaceState _bulkWorkspace = new();
    private CloudNoteAccountScope? _bulkWorkspaceAccount;
    private CancellationTokenSource _bulkWindowScopeCancellation = new();
    private bool _organizationIncludeDescendants = true;
    private bool _organizationMultiSelect;
    private bool _organizationFilterEnabled;
    private bool _organizationInitialized;
    private bool _organizationBusy;
    private bool _organizationUpdatingControls;
    private long _organizationGeneration;
    private CancellationTokenSource? _organizationCancellation;
    private string _organizationStatus = "登录后可使用服务器目录、标签和回收站。";

    private bool IsOrganizationRecycleBinView
        => _organizationView == NativeNotesOrganizationView.RecycleBin;

    private bool IsOrganizationMultiSelectMode
        => _organizationMultiSelect
            && OrganizationServerAvailable
            && !IsOrganizationRecycleBinView;

    private bool OrganizationApiAvailable
    {
        get
        {
            try
            {
                return _cloud.IsAvailable;
            }
            catch
            {
                return false;
            }
        }
    }

    private bool OrganizationNetworkAvailable
    {
        get
        {
            try
            {
                return NetworkInterface.GetIsNetworkAvailable();
            }
            catch
            {
                return false;
            }
        }
    }

    private bool OrganizationServerAvailable
        => OrganizationApiAvailable && OrganizationNetworkAvailable;

    private bool OrganizationMutationAvailable
        => OrganizationServerAvailable && !_organizationBusy;

    private bool OrganizationWriteAvailable
        => OrganizationServerAvailable && !_organizationBusy && !IsOrganizationRecycleBinView;

    private sealed record OrganizationDirectoryResult(
        IReadOnlyList<NativeNoteDirectoryItemDto> Items,
        IReadOnlyList<NativeNoteFolderDto> ChildFolders,
        IReadOnlyList<NativeNoteFolderPathSegmentDto> Path);

    private sealed record OrganizationRecycleBinRow(UnifiedRecycleBinItemDto Item)
    {
        public string Title => Item.Title;

        public DateTimeOffset? RecycledAt => Item.RecycledAt;

        public string TypeText
            => Item.Type.Trim().ToLowerInvariant() switch
            {
                "note" => "笔记",
                "tag" => "标签",
                "folder" => "文件夹",
                _ => "组织项",
            };

        public string AffectedText
            => Item.AffectedCount > 1 ? $"影响 {Item.AffectedCount} 项关联内容" : string.Empty;
    }

    private sealed record OrganizationViewSnapshot(
        IReadOnlyList<NativeNoteFolderDto> CatalogFolders,
        IReadOnlyList<NativeNoteTagDto> CatalogTags,
        IReadOnlyList<NativeNoteFolderDto> ChildFolders,
        IReadOnlyList<NativeNoteDirectoryItemDto> Items,
        IReadOnlyList<NativeNoteFolderPathSegmentDto> Path,
        IReadOnlyList<UnifiedRecycleBinItemDto> RecycleBinItems);

    private void InitializeOrganizationControls()
    {
        _bulkWorkspaceStore = new NativeNoteBulkWorkspaceStore(_store.Root);
        OrganizationFoldersList.ItemsSource = _organizationFolders;
        OrganizationTagsList.ItemsSource = _organizationTags;
        OrganizationRecycleBinList.ItemsSource = _organizationRecycleBin;
        NetworkChange.NetworkAvailabilityChanged += OnOrganizationNetworkAvailabilityChanged;
        UpdateOrganizationControls();
    }

    private void OnOrganizationNetworkAvailabilityChanged(
        object? sender,
        NetworkAvailabilityEventArgs e)
        => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closed)
            {
                return;
            }

            SetOrganizationStatus(
                e.IsAvailable
                    ? "网络已恢复，可刷新组织视图。"
                    : "网络不可用，当前目录和笔记列表保留。",
                isError: !e.IsAvailable);
        }));

    private async Task InitializeOrganizationAsync()
    {
        if (_closed || _organizationInitialized)
        {
            return;
        }

        _organizationInitialized = true;
        await LoadBulkWorkspaceAsync();
        if (!OrganizationApiAvailable)
        {
            SetOrganizationRootLocalOnly("未登录，仅显示本机缓存笔记。登录后可加载服务器目录。");
            return;
        }

        if (!OrganizationNetworkAvailable)
        {
            SetOrganizationStatus("网络不可用，当前仅显示本机缓存笔记。恢复网络后可刷新服务器目录。", isError: true);
            return;
        }

        await LoadOrganizationViewAsync(
            NativeNotesOrganizationView.Root,
            folderId: null,
            tagId: null,
            preserveSelection: true);
    }

    private async Task LoadBulkWorkspaceAsync()
    {
        var account = _cloud.CurrentAccountScope;
        if (account is null)
        {
            _bulkWorkspaceAccount = null;
            _bulkWorkspace = new NativeNoteBulkWorkspaceState();
            _bulkSelection.Load(null);
            return;
        }
        if (_bulkWorkspaceAccount == account) return;

        var accountGeneration = _cloud.AccountGeneration;
        try
        {
            var workspace = await (_bulkWorkspaceStore
                ?? throw new InvalidOperationException("批量笔记工作区尚未初始化。"))
                .LoadAsync(account);
            if (account != _cloud.CurrentAccountScope
                || accountGeneration != _cloud.AccountGeneration)
            {
                return;
            }

            _bulkWorkspace = workspace;
            _bulkSelection.Load(_bulkWorkspace.Selection, _bulkWorkspace.SelectionCoverage);
            _bulkWorkspaceAccount = account;
            _organizationMultiSelect = _bulkSelection.Items.Count > 0;
            UpdateOrganizationControls();
        }
        catch (Exception exception)
        {
            if (account != _cloud.CurrentAccountScope
                || accountGeneration != _cloud.AccountGeneration)
            {
                return;
            }

            _bulkWorkspaceAccount = account;
            _bulkWorkspace = new NativeNoteBulkWorkspaceState();
            _bulkSelection.Load(null);
            SetOrganizationStatus(
                $"读取已保存的批量操作状态失败：{DescribeOrganizationException(exception)}",
                isError: true);
        }
    }

    private bool IsBulkWorkspaceCurrent(CloudNoteAccountScope account)
        => account == _cloud.CurrentAccountScope && account == _bulkWorkspaceAccount;

    private void RestoreBulkSelection(
        CloudNoteAccountScope account,
        NativeNoteBulkSelection selection)
    {
        if (!IsBulkWorkspaceCurrent(account)) return;
        _bulkSelection.RestoreFrom(selection);
        UpdateOrganizationControls();
    }

    private async Task PersistBulkWorkspaceAsync()
    {
        var account = _cloud.CurrentAccountScope;
        if (account is null || account != _bulkWorkspaceAccount) return;
        var workspace = _bulkWorkspace;
        var previousSelection = workspace.Selection;
        var previousCoverage = workspace.SelectionCoverage;
        workspace.Selection = _bulkSelection.Snapshot();
        workspace.SelectionCoverage = _bulkSelection.SnapshotCoverage();
        try
        {
            await (_bulkWorkspaceStore
            ?? throw new InvalidOperationException("批量笔记工作区尚未初始化。"))
                .SaveAsync(account, workspace);
        }
        catch
        {
            if (ReferenceEquals(_bulkWorkspace, workspace))
            {
                workspace.Selection = previousSelection;
                workspace.SelectionCoverage = previousCoverage;
            }
            throw;
        }
    }

    private void ResetOrganizationStateForScopeChange()
    {
        CancelOrganizationRequest();
        _bulkWindowScopeCancellation.Cancel();
        _bulkWindowScopeCancellation.Dispose();
        _bulkWindowScopeCancellation = new CancellationTokenSource();
        _organizationInitialized = false;
        _bulkWorkspaceAccount = null;
        _bulkWorkspace = new NativeNoteBulkWorkspaceState();
        _bulkSelection.Load(null);
        _organizationMultiSelect = false;
        SetOrganizationRootLocalOnly("账号、服务器或登录凭据已切换；正在重新加载笔记库。");
    }

    private void CancelOrganizationRequest()
    {
        Interlocked.Increment(ref _organizationGeneration);
        var cancellation = Interlocked.Exchange(ref _organizationCancellation, null);
        cancellation?.Cancel();
        cancellation?.Dispose();
        _organizationBusy = false;
        UpdateOrganizationControls();
    }

    private async Task LoadOrganizationViewAsync(
        NativeNotesOrganizationView view,
        Guid? folderId,
        Guid? tagId,
        bool preserveSelection = false)
    {
        if (_closed)
        {
            return;
        }

        if (view == NativeNotesOrganizationView.Root && !OrganizationApiAvailable)
        {
            SetOrganizationRootLocalOnly("未登录，仅显示本机缓存笔记。登录后可加载服务器目录。");
            await RefreshNotesAsync(SearchBox.Text);
            return;
        }

        if (!OrganizationApiAvailable)
        {
            SetOrganizationStatus("组织操作需要先登录当前服务器。", isError: true);
            return;
        }

        if (!OrganizationNetworkAvailable)
        {
            SetOrganizationStatus("网络不可用，组织视图和组织操作已禁用；当前目录和列表保持不变。", isError: true);
            return;
        }

        var request = BeginOrganizationRequest($"正在加载{OrganizationViewName(view)}…");
        try
        {
            var snapshot = await ReadOrganizationViewAsync(view, folderId, tagId, request.Token);
            if (!IsOrganizationRequestCurrent(request.Generation))
            {
                return;
            }

            ApplyOrganizationSnapshot(view, folderId, tagId, snapshot, preserveSelection);
            await RefreshNotesAsync(SearchBox.Text);
            if (IsOrganizationRequestCurrent(request.Generation))
            {
                SetOrganizationStatus(OrganizationLoadedMessage(view, snapshot), isError: false);
            }
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            if (IsOrganizationRequestCurrent(request.Generation) && !_closed)
            {
                SetOrganizationStatus("组织视图加载已取消。", isError: true);
            }
        }
        catch (Exception exception)
        {
            if (IsOrganizationRequestCurrent(request.Generation) && !_closed)
            {
                var message = DescribeOrganizationException(exception);
                Services.Logger.Error($"加载笔记组织视图失败：{OrganizationViewName(view)}", exception);
                SetOrganizationStatus($"组织视图加载失败：{message} 当前目录和列表保持不变。", isError: true);
            }
        }
        finally
        {
            EndOrganizationRequest(request);
        }
    }

    private async Task<OrganizationViewSnapshot> ReadOrganizationViewAsync(
        NativeNotesOrganizationView view,
        Guid? folderId,
        Guid? tagId,
        CancellationToken cancellationToken)
    {
        var foldersResponseTask = _api.GetNativeNoteFoldersAsync(cancellationToken);
        var tagsResponseTask = _api.GetNativeNoteTagsAsync(cancellationToken);
        await Task.WhenAll(foldersResponseTask, tagsResponseTask);

        var foldersResponse = await foldersResponseTask;
        var tagsResponse = await tagsResponseTask;
        var catalogFolders = RequireOrganizationData(
            foldersResponse?.Code ?? -1,
            foldersResponse?.Message ?? "服务器没有返回文件夹目录。",
            foldersResponse?.Data);
        var catalogTags = RequireOrganizationData(
            tagsResponse?.Code ?? -1,
            tagsResponse?.Message ?? "服务器没有返回标签目录。",
            tagsResponse?.Data);

        if (view == NativeNotesOrganizationView.RecycleBin)
        {
            return new OrganizationViewSnapshot(
                catalogFolders,
                catalogTags,
                [],
                [],
                [],
                await ReadRecycleBinItemsAsync(cancellationToken));
        }

        if (view == NativeNotesOrganizationView.Tag)
        {
            if (tagId is null)
            {
                return new OrganizationViewSnapshot(catalogFolders, catalogTags, [], [], [], []);
            }

            var tagDirectory = await ReadTagDirectoryAsync(tagId.Value, cancellationToken);
            return new OrganizationViewSnapshot(
                catalogFolders,
                catalogTags,
                [],
                tagDirectory,
                [],
                []);
        }

        var directory = await ReadDirectoryAsync(
            folderId,
            view == NativeNotesOrganizationView.Root
                ? false
                : _organizationIncludeDescendants,
            cancellationToken);
        return new OrganizationViewSnapshot(
            catalogFolders,
            catalogTags,
            directory.ChildFolders,
            directory.Items,
            directory.Path,
            []);
    }

    private async Task<OrganizationDirectoryResult> ReadDirectoryAsync(
        Guid? folderId,
        bool includeDescendants,
        CancellationToken cancellationToken)
    {
        const int pageSize = 50;
        var items = new Dictionary<Guid, NativeNoteDirectoryItemDto>();
        var childFolders = new Dictionary<Guid, NativeNoteFolderDto>();
        IReadOnlyList<NativeNoteFolderPathSegmentDto> path = [];
        var offset = 0;
        string? cursor = null;

        for (var pageIndex = 0; pageIndex < 1000; pageIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await _api.GetNativeNoteDirectoryAsync(
                folderId,
                includeDescendants,
                offset,
                pageSize,
                sort: null,
                cursor: cursor,
                ct: cancellationToken);
            var data = RequireOrganizationData(
                response?.Code ?? -1,
                response?.Message ?? "服务器没有返回笔记目录。",
                response?.Data);
            var pageItems = data.Items ?? [];

            if (path.Count == 0 || pageIndex == 0)
            {
                path = data.Path ?? [];
            }

            foreach (var folder in data.Folders ?? [])
            {
                if (Guid.TryParse(folder.FolderId, out var parsedFolderId)
                    && parsedFolderId != Guid.Empty)
                {
                    childFolders[parsedFolderId] = folder;
                }
            }

            foreach (var item in pageItems)
            {
                if (Guid.TryParse(item.NoteId, out var noteId) && noteId != Guid.Empty)
                {
                    items[noteId] = item;
                }
            }

            var nextCursor = data.NextCursor;
            if (pageItems.Count == 0
                || items.Count >= data.Total
                || string.IsNullOrWhiteSpace(nextCursor)
                    && pageItems.Count < pageSize
                || string.Equals(nextCursor, cursor, StringComparison.Ordinal))
            {
                break;
            }

            offset += pageItems.Count;
            cursor = nextCursor;
        }

        return new OrganizationDirectoryResult(
            items.Values.ToArray(),
            childFolders.Values
                .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(folder => folder.FolderId, StringComparer.Ordinal)
                .ToArray(),
            path);
    }

    private async Task<IReadOnlyList<NativeNoteDirectoryItemDto>> ReadTagDirectoryAsync(
        Guid tagId,
        CancellationToken cancellationToken)
    {
        const int pageSize = 50;
        var items = new Dictionary<Guid, NativeNoteDirectoryItemDto>();
        var offset = 0;
        string? cursor = null;

        for (var pageIndex = 0; pageIndex < 1000; pageIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await _api.GetNativeNoteTagDirectoryAsync(
                tagId,
                offset,
                pageSize,
                sort: null,
                cursor: cursor,
                ct: cancellationToken);
            var data = RequireOrganizationData(
                response?.Code ?? -1,
                response?.Message ?? "服务器没有返回标签笔记目录。",
                response?.Data);
            var pageItems = data.Items ?? [];

            foreach (var item in pageItems)
            {
                if (Guid.TryParse(item.NoteId, out var noteId) && noteId != Guid.Empty)
                {
                    items[noteId] = item;
                }
            }

            var nextCursor = data.NextCursor;
            if (pageItems.Count == 0
                || items.Count >= data.Total
                || string.IsNullOrWhiteSpace(nextCursor)
                    && pageItems.Count < pageSize
                || string.Equals(nextCursor, cursor, StringComparison.Ordinal))
            {
                break;
            }

            offset += pageItems.Count;
            cursor = nextCursor;
        }

        return items.Values.ToArray();
    }

    private async Task<IReadOnlyList<UnifiedRecycleBinItemDto>> ReadRecycleBinItemsAsync(
        CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        var result = new List<UnifiedRecycleBinItemDto>();
        var readCount = 0;
        for (var page = 1; page <= 1000; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await _api.GetRecycleBinAsync(
                page: page,
                pageSize: pageSize,
                ct: cancellationToken);
            var data = RequireOrganizationData(
                response?.Code ?? -1,
                response?.Message ?? "服务器没有返回回收站内容。",
                response?.Data);
            result.AddRange(data.Items.Where(IsOrganizationRecycleBinItem));
            readCount += data.Items.Count;
            if (data.Items.Count == 0
                || readCount >= data.TotalCount
                || data.Items.Count < pageSize)
            {
                break;
            }
        }

        return result;
    }

    private void ApplyOrganizationSnapshot(
        NativeNotesOrganizationView view,
        Guid? folderId,
        Guid? tagId,
        OrganizationViewSnapshot snapshot,
        bool preserveSelection)
    {
        _organizationView = view;
        _organizationFolderId = folderId;
        _organizationTagId = tagId;
        _organizationFolderPath = snapshot.Path;
        _organizationFolderCatalog = snapshot.CatalogFolders;
        _organizationTagCatalog = snapshot.CatalogTags;
        _organizationItems = snapshot.Items
            .Select(item => (Item: item, Id: Guid.TryParse(item.NoteId, out var id) ? id : Guid.Empty))
            .Where(value => value.Id != Guid.Empty)
            .GroupBy(value => value.Id)
            .ToDictionary(group => group.Key, group => group.First().Item);

        _organizationFolders.Clear();
        foreach (var folder in snapshot.ChildFolders)
        {
            _organizationFolders.Add(new NativeNotesOrganizationFolderRow(folder));
        }

        _organizationTags.Clear();
        foreach (var tag in snapshot.CatalogTags
                     .OrderBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase))
        {
            _organizationTags.Add(tag);
        }

        _organizationRecycleBin.Clear();
        foreach (var item in snapshot.RecycleBinItems)
        {
            _organizationRecycleBin.Add(new OrganizationRecycleBinRow(item));
        }

        _organizationFilterEnabled = view != NativeNotesOrganizationView.RecycleBin;
        UpdateOrganizationControls();
    }

    private void SetOrganizationRootLocalOnly(string message)
    {
        _organizationView = NativeNotesOrganizationView.Root;
        _organizationFolderId = null;
        _organizationTagId = null;
        _organizationFolderPath = [];
        _organizationFolderCatalog = [];
        _organizationTagCatalog = [];
        _organizationItems = [];
        _organizationFilterEnabled = false;
        _organizationMultiSelect = false;
        _organizationFolders.Clear();
        _organizationTags.Clear();
        _organizationRecycleBin.Clear();
        _organizationStatus = message;
        UpdateOrganizationControls();
    }

    private void SetOrganizationStatus(string message, bool isError)
    {
        _organizationStatus = isError ? message : message;
        UpdateOrganizationControls();
    }

    private void ApplyOrganizationRows(IReadOnlyList<NativeNoteListRow> rows)
    {
        var selectionVisible = IsOrganizationMultiSelectMode
            && OrganizationServerAvailable
            && !_organizationBusy;
        var actionsEnabled = OrganizationWriteAvailable;
        foreach (var row in rows)
        {
            _organizationItems.TryGetValue(ServerNoteIdFor(row.Note), out var item);
            var serverNoteId = ServerNoteIdFor(row.Note);
            var serverBacked = item is not null || row.Note.IsServerSource;
            var coveredByFolder = item?.FolderPath?.Any(segment =>
                Guid.TryParse(segment.FolderId, out var folderId)
                && _bulkSelection.Contains("folder", folderId)) == true
                || _bulkSelection.IsCoveredBySelectedFolder("note", serverNoteId);
            row.SetOrganizationMetadata(
                item,
                selectionVisible && serverBacked,
                coveredByFolder || _bulkSelection.Contains("note", serverNoteId),
                selectionVisible && serverBacked && !coveredByFolder,
                actionsEnabled && item is not null);
        }
    }

    private IReadOnlyList<LocalNoteSummary> FilterNotesForOrganization(
        IReadOnlyList<LocalNoteSummary> notes,
        IReadOnlyDictionary<Guid, LocalNoteCloudBinding> bindingByNote)
    {
        if (!_organizationFilterEnabled)
        {
            return notes;
        }

        if (IsOrganizationRecycleBinView)
        {
            return [];
        }

        return notes.Where(note =>
        {
            var serverNoteId = ServerNoteIdFor(note);
            if (_organizationItems.ContainsKey(serverNoteId))
            {
                return true;
            }

            // A local draft has no server identity yet and belongs in the root
            // cache view. Folder and tag views are server-owned by design.
            return _organizationView == NativeNotesOrganizationView.Root
                && !note.IsServerSource
                && !bindingByNote.ContainsKey(note.NoteId);
        }).ToArray();
    }

    private IReadOnlyList<LocalNoteSummary> MergeOrganizationDirectoryItems(
        IReadOnlyList<LocalNoteSummary> notes,
        IReadOnlyDictionary<Guid, LocalNoteCloudBinding> bindingByNote,
        string? query,
        LocalNoteSort sort)
    {
        var filtered = FilterNotesForOrganization(notes, bindingByNote);
        if (!_organizationFilterEnabled
            || IsOrganizationRecycleBinView
            || _organizationItems.Count == 0)
        {
            return filtered;
        }

        var representedServerNoteIds = filtered
            .Select(ServerNoteIdFor)
            .Where(noteId => noteId != Guid.Empty)
            .ToHashSet();
        var directoryOnly = _organizationItems.Values
            .Where(item =>
                Guid.TryParse(item.NoteId, out var noteId)
                && noteId != Guid.Empty
                && !representedServerNoteIds.Contains(noteId)
                && OrganizationDirectoryItemMatchesQuery(item, query))
            .Select(CreateOrganizationDirectorySummary)
            .OfType<LocalNoteSummary>();
        var merged = filtered.Concat(directoryOnly);
        return sort == LocalNoteSort.CreatedAtDescending
            ? merged
                .OrderByDescending(note => note.CreatedAt)
                .ThenByDescending(note => note.UpdatedAt)
                .ThenBy(note => note.NoteId)
                .ToArray()
            : merged
                .OrderByDescending(note => note.UpdatedAt ?? note.CreatedAt)
                .ThenByDescending(note => note.CreatedAt)
                .ThenBy(note => note.NoteId)
                .ToArray();
    }

    private static bool OrganizationDirectoryItemMatchesQuery(
        NativeNoteDirectoryItemDto item,
        string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var searchable = string.Join(
            " ",
            new[] { item.Title }
                .Concat((item.Tags ?? []).Select(tag => tag.Name)));
        return searchable.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static LocalNoteSummary? CreateOrganizationDirectorySummary(
        NativeNoteDirectoryItemDto item)
    {
        if (!Guid.TryParse(item.NoteId, out var noteId)
            || noteId == Guid.Empty
            || !Guid.TryParse(item.CurrentVersionId, out var versionId)
            || versionId == Guid.Empty)
        {
            return null;
        }

        return new LocalNoteSummary(
            noteId,
            string.IsNullOrWhiteSpace(item.Title) ? "未命名笔记" : item.Title,
            "服务器摘要，打开后按需读取正文。",
            item.CreatedAt,
            item.LastModifiedAt ?? item.CreatedAt,
            MaterialCount: 0,
            RecordingCount: item.Audio?.RecordingCount ?? 0,
            CurrentVersionId: versionId,
            RecordingDurationMilliseconds: item.Audio?.TotalDurationMilliseconds,
            IsServerSource: true,
            ServerSourceNoteId: noteId,
            ServerSourceVersionId: versionId);
    }

    private bool IsOrganizationDirectoryOnlySummary(LocalNoteSummary summary)
        => summary.IsServerSource
            && summary.NoteId == summary.ServerSourceNoteId
            && summary.CurrentVersionId == summary.ServerSourceVersionId
            && _organizationItems.ContainsKey(ServerNoteIdFor(summary));

    private static Guid ServerNoteIdFor(LocalNoteSummary note)
        => note.ServerSourceNoteId is { } serverNoteId && serverNoteId != Guid.Empty
            ? serverNoteId
            : note.NoteId;

    private Guid ServerNoteIdForLocalNote(Guid localNoteId)
        => _notes.FirstOrDefault(row => row.Note.NoteId == localNoteId) is { } row
            ? ServerNoteIdFor(row.Note)
            : localNoteId;

    private void UpdateOrganizationControls()
    {
        if (_closed || !IsInitialized)
        {
            return;
        }

        var apiAvailable = OrganizationApiAvailable;
        var networkAvailable = OrganizationNetworkAvailable;
        var serverAvailable = apiAvailable && networkAvailable;
        var canNavigate = !_organizationBusy;
        _organizationUpdatingControls = true;
        try
        {
            OrganizationRootButton.IsEnabled = canNavigate && (!apiAvailable || networkAvailable);
            OrganizationTagsButton.IsEnabled = serverAvailable && canNavigate;
            OrganizationRecycleBinButton.IsEnabled = serverAvailable && canNavigate;
            OrganizationCreateFolderButton.IsEnabled = serverAvailable && canNavigate;
            OrganizationRefreshButton.IsEnabled = serverAvailable && canNavigate;
            OrganizationParentButton.IsEnabled = serverAvailable && canNavigate;
            OrganizationMultiSelectButton.IsEnabled = serverAvailable
                && canNavigate
                && !IsOrganizationRecycleBinView;
            OrganizationIncludeDescendants.IsEnabled = serverAvailable
                && canNavigate
                && _organizationView == NativeNotesOrganizationView.Folder;
            OrganizationIncludeDescendants.IsChecked = _organizationIncludeDescendants;

            OrganizationParentButton.Visibility = _organizationView == NativeNotesOrganizationView.Folder
                && _organizationFolderId is not null
                ? Visibility.Visible
                : Visibility.Collapsed;
            OrganizationFolderOptions.Visibility = _organizationView == NativeNotesOrganizationView.Folder
                ? Visibility.Visible
                : Visibility.Collapsed;
            OrganizationFoldersList.Visibility = _organizationView is
                NativeNotesOrganizationView.Root or NativeNotesOrganizationView.Folder
                ? Visibility.Visible
                : Visibility.Collapsed;
            OrganizationTagsList.Visibility = _organizationView == NativeNotesOrganizationView.Tag
                ? Visibility.Visible
                : Visibility.Collapsed;
            OrganizationRecycleBinList.Visibility = IsOrganizationRecycleBinView
                ? Visibility.Visible
                : Visibility.Collapsed;
            OrganizationPathText.Text = OrganizationPathTextValue();
            OrganizationMultiSelectButton.Content = _organizationMultiSelect
                ? "退出多选"
                : "多选";

            var selectedCount = _bulkSelection.Items.Count;
            var latestReceipt = _bulkWorkspace.Operation?.Attempts.LastOrDefault()?.Receipt;
            var failedCount = latestReceipt?.Status == NativeNoteBulkReceiptStatus.completed
                ? latestReceipt.Items.Count(item => item.Status == NativeNoteBulkResultStatus.failed)
                : 0;
            OrganizationSelectionActions.Visibility = IsOrganizationMultiSelectMode
                ? Visibility.Visible
                : Visibility.Collapsed;
            OrganizationSelectionText.Text = failedCount == 0
                ? $"已选择 {selectedCount} 个根项目"
                : $"已选择 {selectedCount} 个根项目，{failedCount} 项失败待核对";
            OrganizationSelectCurrentScopeButton.IsEnabled = OrganizationServerAvailable
                && !_organizationBusy;
            OrganizationSelectFavoritesButton.IsEnabled = OrganizationServerAvailable
                && !_organizationBusy;
            OrganizationSelectSearchButton.IsEnabled = OrganizationServerAvailable
                && !_organizationBusy
                && _noteSearch.Criteria is not null
                && !_noteSearch.IsLocalCache;
            OrganizationMoveSelectedButton.IsEnabled = OrganizationWriteAvailable
                && selectedCount > 0;
            OrganizationDeleteSelectedButton.IsEnabled = OrganizationWriteAvailable
                && selectedCount > 0;
            OrganizationRetryFailedButton.Visibility = failedCount > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            OrganizationRetryFailedButton.IsEnabled = OrganizationWriteAvailable;
            OrganizationOpenBulkReceiptButton.Visibility = _bulkWorkspace.Operation is null
                ? Visibility.Collapsed
                : Visibility.Visible;
            OrganizationOpenBulkReceiptButton.IsEnabled = OrganizationServerAvailable && !_organizationBusy;
            OrganizationClearSelectionButton.IsEnabled = !_organizationBusy;
            OrganizationStatusText.Text = _organizationBusy
                ? _organizationStatus
                : _organizationStatus;
        }
        finally
        {
            _organizationUpdatingControls = false;
        }

        foreach (var folder in _organizationFolders)
        {
            var hasFolderId = Guid.TryParse(folder.Folder.FolderId, out var folderId);
            folder.SelectionVisibility = IsOrganizationMultiSelectMode && !_organizationBusy
                && OrganizationServerAvailable
                ? Visibility.Visible
                : Visibility.Collapsed;
            folder.IsSelected = hasFolderId && IsOrganizationFolderSelected(folderId);
            folder.SelectionEnabled = IsOrganizationMultiSelectMode
                && !_organizationBusy
                && hasFolderId
                && !IsOrganizationFolderCoveredBySelectedAncestor(folderId)
                && !_bulkSelection.IsCoveredBySelectedFolder("folder", folderId);
        }
        OrganizationFoldersList.Items.Refresh();

        ApplyOrganizationRows(_notes);
    }

    private bool IsOrganizationFolderSelected(Guid folderId)
        => _bulkSelection.Contains("folder", folderId)
            || _bulkSelection.IsCoveredBySelectedFolder("folder", folderId)
            || IsOrganizationFolderCoveredBySelectedAncestor(folderId);

    private bool IsOrganizationFolderCoveredBySelectedAncestor(Guid folderId)
    {
        var currentFolderId = folderId;
        var visited = new HashSet<Guid>();
        while (visited.Add(currentFolderId))
        {
            var folder = _organizationFolderCatalog.FirstOrDefault(candidate =>
                Guid.TryParse(candidate.FolderId, out var id) && id == currentFolderId);
            if (folder?.ParentFolderId is not { Length: > 0 } parentText
                || !Guid.TryParse(parentText, out currentFolderId))
            {
                return false;
            }

            if (_bulkSelection.Contains("folder", currentFolderId)) return true;
        }

        return false;
    }

    private bool IsOrganizationFolderInSubtree(Guid folderId, Guid ancestorFolderId)
    {
        if (folderId == ancestorFolderId) return true;

        var currentFolderId = folderId;
        var visited = new HashSet<Guid>();
        while (visited.Add(currentFolderId))
        {
            var folder = _organizationFolderCatalog.FirstOrDefault(candidate =>
                Guid.TryParse(candidate.FolderId, out var id) && id == currentFolderId);
            if (folder?.ParentFolderId is not { Length: > 0 } parentText
                || !Guid.TryParse(parentText, out var parentFolderId))
            {
                return false;
            }

            if (parentFolderId == ancestorFolderId) return true;
            currentFolderId = parentFolderId;
        }

        return false;
    }

    private string OrganizationPathTextValue()
    {
        return _organizationView switch
        {
            NativeNotesOrganizationView.Root => "根目录",
            NativeNotesOrganizationView.Tag when _organizationTagId is null => "标签",
            NativeNotesOrganizationView.Tag => $"标签：{_organizationTagCatalog.FirstOrDefault(tag =>
                Guid.TryParse(tag.TagId, out var id) && id == _organizationTagId)?.Name ?? "当前标签"}",
            NativeNotesOrganizationView.RecycleBin => "回收站",
            _ => _organizationFolderPath.Count == 0
                ? "文件夹"
                : $"文件夹：{string.Join(" / ", _organizationFolderPath.Select(segment => segment.Name))}",
        };
    }

    private static string OrganizationViewName(NativeNotesOrganizationView view)
        => view switch
        {
            NativeNotesOrganizationView.Root => "根目录",
            NativeNotesOrganizationView.Folder => "文件夹",
            NativeNotesOrganizationView.Tag => "标签",
            NativeNotesOrganizationView.RecycleBin => "回收站",
            _ => "组织视图",
        };

    private static string OrganizationLoadedMessage(
        NativeNotesOrganizationView view,
        OrganizationViewSnapshot snapshot)
        => view switch
        {
            NativeNotesOrganizationView.Root => $"已加载服务器根目录，共 {snapshot.Items.Count} 篇服务器笔记。",
            NativeNotesOrganizationView.Folder => $"已加载当前文件夹，共 {snapshot.Items.Count} 篇笔记。",
            NativeNotesOrganizationView.Tag when snapshot.Items.Count == 0 => "当前标签没有笔记。",
            NativeNotesOrganizationView.Tag => $"已加载当前标签，共 {snapshot.Items.Count} 篇笔记。",
            NativeNotesOrganizationView.RecycleBin => $"回收站中有 {snapshot.RecycleBinItems.Count} 个笔记组织项。",
            _ => "组织视图已更新。",
        };

    private (long Generation, CancellationTokenSource Source, CancellationToken Token) BeginOrganizationRequest(
        string status)
    {
        var source = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _organizationCancellation, source);
        previous?.Cancel();
        previous?.Dispose();
        var generation = Interlocked.Increment(ref _organizationGeneration);
        _organizationBusy = true;
        _organizationStatus = status;
        UpdateOrganizationControls();
        return (generation, source, source.Token);
    }

    private bool IsOrganizationRequestCurrent(long generation)
        => !_closed && generation == Interlocked.Read(ref _organizationGeneration);

    private void EndOrganizationRequest((long Generation, CancellationTokenSource Source, CancellationToken Token) request)
    {
        if (Interlocked.CompareExchange(ref _organizationCancellation, null, request.Source) == request.Source)
        {
            request.Source.Dispose();
        }

        if (request.Generation == Interlocked.Read(ref _organizationGeneration))
        {
            _organizationBusy = false;
            UpdateOrganizationControls();
        }
    }

    private static T RequireOrganizationData<T>(int code, string message, T? data)
        where T : class
    {
        if (code != 0)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(message) ? "服务器组织操作失败。" : message);
        }

        return data ?? throw new InvalidDataException("服务器没有返回组织操作数据。");
    }

    private static void RequireOrganizationSuccess(int code, string message)
    {
        if (code != 0)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(message) ? "服务器组织操作失败。" : message);
        }
    }

    private static bool IsOrganizationRecycleBinItem(UnifiedRecycleBinItemDto item)
    {
        var domain = item.Domain.Trim().ToLowerInvariant();
        var type = item.Type.Trim().ToLowerInvariant();
        return domain switch
        {
            "notes" => type is "note" or "tag" or "folder",
            "note" => type == "note",
            "note_tag" => type == "tag",
            "note_folder" => type == "folder",
            _ => false,
        };
    }

    private static bool IsOrganizationRecycleBinNote(UnifiedRecycleBinItemDto item)
        => item.Type.Trim().Equals("note", StringComparison.OrdinalIgnoreCase)
            && (item.Domain.Trim().Equals("notes", StringComparison.OrdinalIgnoreCase)
                || item.Domain.Trim().Equals("note", StringComparison.OrdinalIgnoreCase));

    private static string OrganizationRecycleBinItemLabel(UnifiedRecycleBinItemDto item)
        => item.Type.Trim().ToLowerInvariant() switch
        {
            "note" => "笔记",
            "tag" => "标签",
            "folder" => "文件夹",
            _ => "组织项",
        };

    private static string DescribeOrganizationException(Exception exception)
    {
        return CloudNoteErrorMessage.Describe(exception);
    }

    private async Task<bool> RunOrganizationMutationAsync(
        string operation,
        Func<CancellationToken, Task> action)
    {
        if (!OrganizationMutationAvailable)
        {
            SetOrganizationStatus("当前账号或网络不可用，组织操作已禁用。", isError: true);
            return false;
        }

        var request = BeginOrganizationRequest($"正在{operation}…");
        try
        {
            await action(request.Token);
            if (!IsOrganizationRequestCurrent(request.Generation))
            {
                return false;
            }

            _organizationStatus = $"{operation}已完成。";
            return true;
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            if (IsOrganizationRequestCurrent(request.Generation) && !_closed)
            {
                SetOrganizationStatus($"{operation}已取消。", isError: true);
            }

            return false;
        }
        catch (Exception exception)
        {
            if (IsOrganizationRequestCurrent(request.Generation) && !_closed)
            {
                Services.Logger.Error($"笔记组织操作失败：{operation}", exception);
                CloudDiagnosticsText.Text = exception is NoteApiResponseException
                    { CorrelationId: { Length: > 0 } correlationId }
                    ? $"组织操作关联编号：{correlationId}"
                    : string.Empty;
                UpdateRoleRestrictedVisibility();
                SetOrganizationStatus($"{operation}失败：{DescribeOrganizationException(exception)}", isError: true);
            }

            return false;
        }
        finally
        {
            EndOrganizationRequest(request);
        }
    }

    private NativeNoteBulkScopeRequest? CurrentBulkScopeRequest()
    {
        return _organizationView switch
        {
            NativeNotesOrganizationView.Root or NativeNotesOrganizationView.Folder => new NativeNoteBulkScopeRequest
            {
                Scope = "directory",
                FolderId = _organizationFolderId?.ToString("D"),
                IncludeDescendants = _organizationView == NativeNotesOrganizationView.Root
                    || _organizationIncludeDescendants,
            },
            NativeNotesOrganizationView.Tag when _organizationTagId is { } tagId => new NativeNoteBulkScopeRequest
            {
                Scope = "tag",
                TagId = tagId.ToString("D"),
            },
            _ => null,
        };
    }

    private async Task AddBulkScopeAsync(NativeNoteBulkScopeRequest scope, string description)
    {
        if (!OrganizationServerAvailable
            || !IsOrganizationMultiSelectMode
            || _cloud.CurrentAccountScope is not { } account
            || !IsBulkWorkspaceCurrent(account))
        {
            SetOrganizationStatus("当前账号或网络不可用，多选组织操作已禁用。", isError: true);
            return;
        }

        var previousSelection = _bulkSelection.Clone();
        var request = BeginOrganizationRequest($"正在读取{description}…");
        try
        {
            var response = await _api.GetNativeNoteBulkScopeAsync(scope, request.Token);
            var serverScope = RequireOrganizationData(
                response?.Code ?? -1,
                response?.Message ?? "服务器没有返回完整批量范围。",
                response?.Data);
            if (!IsOrganizationRequestCurrent(request.Generation)
                || !IsBulkWorkspaceCurrent(account))
            {
                return;
            }

            _bulkSelection.MergeScope(serverScope);
            var normalizedRoots = await NormalizeBulkSelectionAsync(request.Token);
            if (!IsOrganizationRequestCurrent(request.Generation)
                || !IsBulkWorkspaceCurrent(account))
            {
                RestoreBulkSelection(account, previousSelection);
                return;
            }
            _bulkSelection.ReplaceRoots(normalizedRoots);

            await PersistBulkWorkspaceAsync();
            if (!IsBulkWorkspaceCurrent(account)) return;
            SetOrganizationStatus(
                $"已把{description}加入选择，当前共 {_bulkSelection.Items.Count} 个根项目。",
                isError: false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            RestoreBulkSelection(account, previousSelection);
            if (IsOrganizationRequestCurrent(request.Generation))
                SetOrganizationStatus("完整范围读取已取消，原选择保留。", isError: true);
        }
        catch (Exception exception)
        {
            RestoreBulkSelection(account, previousSelection);
            if (IsOrganizationRequestCurrent(request.Generation))
                SetOrganizationStatus($"读取{description}失败，原选择保留：{DescribeOrganizationException(exception)}", isError: true);
        }
        finally
        {
            EndOrganizationRequest(request);
        }
    }

    private async Task<IReadOnlyList<NativeNoteBulkPreviewItemDto>> NormalizeBulkSelectionAsync(
        CancellationToken cancellationToken)
    {
        if (_bulkSelection.Items.Count == 0) return [];
        var response = await _api.PreviewNativeNoteBulkAsync(
            new NativeNoteBulkPreviewRequest
            {
                Action = "selection",
                Items = _bulkSelection.Snapshot(),
            },
            cancellationToken);
        var preview = RequireOrganizationData(
            response?.Code ?? -1,
            response?.Message ?? "服务器没有返回规范化后的选择。",
            response?.Data);
        return preview.Items;
    }

    private async void OnOrganizationSelectCurrentScopeClick(object sender, RoutedEventArgs e)
    {
        var scope = CurrentBulkScopeRequest();
        if (scope is null)
        {
            SetOrganizationStatus("请先打开一个文件夹或具体标签，再添加其完整范围。", isError: true);
            return;
        }
        await AddBulkScopeAsync(scope, "当前完整范围");
    }

    private async void OnOrganizationSelectFavoritesClick(object sender, RoutedEventArgs e)
        => await AddBulkScopeAsync(new NativeNoteBulkScopeRequest { Scope = "favorites" }, "全部收藏");

    private async void OnOrganizationSelectSearchClick(object sender, RoutedEventArgs e)
    {
        var criteria = _noteSearch.Criteria;
        if (criteria is null || _noteSearch.IsLocalCache)
        {
            SetOrganizationStatus("请先完成一次服务器全文搜索。", isError: true);
            return;
        }
        await AddBulkScopeAsync(
            new NativeNoteBulkScopeRequest
            {
                Scope = "search",
                Q = criteria.Query,
                Match = criteria.Match,
                NoteFields = string.Join(',', criteria.NoteFields),
            },
            "服务器全文搜索结果");
    }

    private async void OnOrganizationFolderSelectClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NativeNotesOrganizationFolderRow row
            || !Guid.TryParse(row.Folder.FolderId, out var folderId))
        {
            return;
        }
        if (!OrganizationServerAvailable
            || !IsOrganizationMultiSelectMode
            || _cloud.CurrentAccountScope is not { } account
            || !IsBulkWorkspaceCurrent(account))
        {
            SetOrganizationStatus("当前账号或网络不可用，多选组织操作已禁用。", isError: true);
            return;
        }

        var previousSelection = _bulkSelection.Clone();
        var request = BeginOrganizationRequest("正在读取文件夹的完整子树…");
        try
        {
            var response = await _api.GetNativeNoteBulkScopeAsync(
                new NativeNoteBulkScopeRequest
                {
                    Scope = "directory",
                    FolderId = folderId.ToString("D"),
                    IncludeDescendants = true,
                },
                request.Token);
            var subtree = RequireOrganizationData(
                response?.Code ?? -1,
                response?.Message ?? "服务器没有返回文件夹子树。",
                response?.Data);
            if (!IsOrganizationRequestCurrent(request.Generation)
                || !IsBulkWorkspaceCurrent(account))
            {
                return;
            }

            _bulkSelection.ToggleFolder(folderId, subtree);
            var normalizedRoots = await NormalizeBulkSelectionAsync(request.Token);
            if (!IsOrganizationRequestCurrent(request.Generation)
                || !IsBulkWorkspaceCurrent(account))
            {
                RestoreBulkSelection(account, previousSelection);
                return;
            }
            _bulkSelection.ReplaceRoots(normalizedRoots);

            await PersistBulkWorkspaceAsync();
            if (!IsBulkWorkspaceCurrent(account)) return;
            SetOrganizationStatus(
                $"文件夹子树已更新，当前选择 {_bulkSelection.Items.Count} 个根项目。",
                isError: false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            RestoreBulkSelection(account, previousSelection);
            if (IsOrganizationRequestCurrent(request.Generation))
                SetOrganizationStatus("文件夹范围读取已取消，原选择保留。", isError: true);
        }
        catch (Exception exception)
        {
            RestoreBulkSelection(account, previousSelection);
            if (IsOrganizationRequestCurrent(request.Generation))
                SetOrganizationStatus($"文件夹范围读取失败，原选择保留：{DescribeOrganizationException(exception)}", isError: true);
        }
        finally
        {
            EndOrganizationRequest(request);
        }
        e.Handled = true;
    }

    private async Task ToggleBulkNoteAsync(NativeNoteListRow row)
    {
        if (!OrganizationServerAvailable
            || !IsOrganizationMultiSelectMode
            || _cloud.CurrentAccountScope is not { } account
            || !IsBulkWorkspaceCurrent(account)) return;
        var noteId = ServerNoteIdFor(row.Note);
        if (noteId == Guid.Empty) return;
        Guid[] folderPath = _organizationItems.TryGetValue(noteId, out var item)
            ? item.FolderPath
                .Select(segment => Guid.TryParse(segment.FolderId, out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty)
                .ToArray()
            : [];

        var request = BeginOrganizationRequest("正在更新混合选择…");
        var previousSelection = _bulkSelection.Clone();
        try
        {
            _bulkSelection.ToggleNote(noteId, folderPath);
            var normalizedRoots = await NormalizeBulkSelectionAsync(request.Token);
            if (!IsOrganizationRequestCurrent(request.Generation)
                || !IsBulkWorkspaceCurrent(account))
            {
                RestoreBulkSelection(account, previousSelection);
                return;
            }
            _bulkSelection.ReplaceRoots(normalizedRoots);

            await PersistBulkWorkspaceAsync();
            if (!IsBulkWorkspaceCurrent(account)) return;
            SetOrganizationStatus($"当前选择 {_bulkSelection.Items.Count} 个根项目。", isError: false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            RestoreBulkSelection(account, previousSelection);
            if (IsOrganizationRequestCurrent(request.Generation))
                SetOrganizationStatus($"更新选择失败，原选择保留：{DescribeOrganizationException(exception)}", isError: true);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            RestoreBulkSelection(account, previousSelection);
            if (IsOrganizationRequestCurrent(request.Generation))
                SetOrganizationStatus("更新选择已取消，原选择保留。", isError: true);
        }
        finally
        {
            EndOrganizationRequest(request);
        }
    }

    private async Task PersistBulkWorkspaceFromWindowAsync(
        NativeNoteBulkWorkspaceState state,
        CloudNoteAccountScope account)
    {
        if (!IsBulkWorkspaceCurrent(account))
            throw new InvalidOperationException("笔记账号已切换，批量操作窗口已停止写入旧账号状态。");
        _bulkWorkspace = state;
        _bulkSelection.ReplaceItemsPreservingCoverage(state.Selection);
        state.SelectionCoverage = _bulkSelection.SnapshotCoverage();
        _bulkWorkspaceAccount = account;
        await (_bulkWorkspaceStore
            ?? throw new InvalidOperationException("批量笔记工作区尚未初始化。"))
            .SaveAsync(account, state);
        UpdateOrganizationControls();
    }

    private bool HasUnfinishedBulkOperation()
    {
        var latest = _bulkWorkspace.Operation?.Attempts.LastOrDefault();
        if (latest is null) return false;
        return latest.Receipt is null
            || latest.Receipt.Status is NativeNoteBulkReceiptStatus.processing or NativeNoteBulkReceiptStatus.stale;
    }

    private async Task OpenBulkOperationWindowAsync(string action, bool openStoredOperation = false)
    {
        if (!OrganizationServerAvailable || _cloud.CurrentAccountScope is not { } account)
        {
            SetOrganizationStatus("当前账号或网络不可用，批量操作已禁用。", isError: true);
            return;
        }

        if (openStoredOperation || HasUnfinishedBulkOperation())
        {
            if (_bulkWorkspace.Operation is null)
            {
                SetOrganizationStatus("没有可恢复的批量操作回执。", isError: true);
                return;
            }
            action = _bulkWorkspace.Operation.Action;
        }
        NativeNoteBulkOperationState? previousOperation = null;
        if (!openStoredOperation && !HasUnfinishedBulkOperation())
        {
            if (_bulkSelection.Items.Count == 0)
            {
                SetOrganizationStatus("请先选择笔记或文件夹，或添加一个完整服务器范围。", isError: true);
                return;
            }
            previousOperation = _bulkWorkspace.Operation;
            _bulkWorkspace.Operation = null;
        }

        var scopeCancellationToken = _bulkWindowScopeCancellation.Token;
        _organizationMultiSelect = true;
        var dialog = new NativeNoteBulkOperationWindow(
            _api,
            _organizationFolderCatalog,
            _bulkWorkspace,
            () => IsBulkWorkspaceCurrent(account)
                && OrganizationApiAvailable
                && OrganizationNetworkAvailable,
            scopeCancellationToken,
            _bulkSelection.Snapshot(),
            action,
            state => PersistBulkWorkspaceFromWindowAsync(state, account),
            async receipt =>
            {
                if (IsBulkWorkspaceCurrent(account)
                    && receipt.Status == NativeNoteBulkReceiptStatus.completed)
                    await LoadOrganizationViewAsync(_organizationView, _organizationFolderId, _organizationTagId, preserveSelection: true);
            })
        {
            Owner = this,
        };
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            if (previousOperation is not null
                && _bulkWorkspace.Operation is null
                && IsBulkWorkspaceCurrent(account))
            {
                _bulkWorkspace.Operation = previousOperation;
            }
        }

        if (IsBulkWorkspaceCurrent(account))
        {
            _bulkSelection.Load(_bulkWorkspace.Selection, _bulkWorkspace.SelectionCoverage);
            if (_bulkSelection.Items.Count > 0) _organizationMultiSelect = true;
        }
        UpdateOrganizationControls();
    }

    private bool IsOrganizationNoteRecording(Guid noteId)
        => _recording.IsRecording && _recording.CurrentNoteId == noteId;

    private async void OnOrganizationRootClick(object sender, RoutedEventArgs e)
        => await LoadOrganizationViewAsync(
            NativeNotesOrganizationView.Root,
            folderId: null,
            tagId: null);

    private async void OnOrganizationTagsClick(object sender, RoutedEventArgs e)
        => await LoadOrganizationViewAsync(
            NativeNotesOrganizationView.Tag,
            folderId: null,
            tagId: null);

    private async void OnOrganizationRecycleBinClick(object sender, RoutedEventArgs e)
        => await LoadOrganizationViewAsync(
            NativeNotesOrganizationView.RecycleBin,
            folderId: null,
            tagId: null);

    private async void OnOrganizationParentClick(object sender, RoutedEventArgs e)
    {
        if (_organizationFolderId is not { } currentFolderId)
        {
            return;
        }

        var current = _organizationFolderCatalog.FirstOrDefault(folder =>
            Guid.TryParse(folder.FolderId, out var id) && id == currentFolderId);
        if (current?.ParentFolderId is not { Length: > 0 } parentText
            || !Guid.TryParse(parentText, out var parentFolderId))
        {
            await LoadOrganizationViewAsync(
                NativeNotesOrganizationView.Root,
                folderId: null,
                tagId: null);
            return;
        }

        await LoadOrganizationViewAsync(
            NativeNotesOrganizationView.Folder,
            parentFolderId,
            tagId: null);
    }

    private async void OnOrganizationFolderOpenClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NativeNotesOrganizationFolderRow row
            || !Guid.TryParse(row.Folder.FolderId, out var folderId))
        {
            return;
        }

        await LoadOrganizationViewAsync(
            NativeNotesOrganizationView.Folder,
            folderId,
            tagId: null);
    }

    private async void OnOrganizationTagOpenClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NativeNoteTagDto tag
            || !Guid.TryParse(tag.TagId, out var tagId))
        {
            return;
        }

        await LoadOrganizationViewAsync(
            NativeNotesOrganizationView.Tag,
            folderId: null,
            tagId);
    }

    private async void OnOrganizationRefreshClick(object sender, RoutedEventArgs e)
        => await LoadOrganizationViewAsync(
            _organizationView,
            _organizationFolderId,
            _organizationTagId,
            preserveSelection: true);

    private async void OnOrganizationIncludeDescendantsChanged(object sender, RoutedEventArgs e)
    {
        if (_organizationUpdatingControls || _organizationView != NativeNotesOrganizationView.Folder)
        {
            return;
        }

        _organizationIncludeDescendants = OrganizationIncludeDescendants.IsChecked == true;
        await LoadOrganizationViewAsync(
            NativeNotesOrganizationView.Folder,
            _organizationFolderId,
            tagId: null);
    }

    private void OnOrganizationMultiSelectClick(object sender, RoutedEventArgs e)
    {
        if (!OrganizationServerAvailable || IsOrganizationRecycleBinView)
        {
            SetOrganizationStatus("当前账号或网络不可用，多选组织操作已禁用。", isError: true);
            return;
        }

        _organizationMultiSelect = !_organizationMultiSelect;
        UpdateOrganizationControls();
    }

    private async void OnOrganizationNoteCheckBoxClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NativeNoteListRow row)
        {
            return;
        }

        if (!OrganizationServerAvailable || !IsOrganizationMultiSelectMode)
        {
            SetOrganizationStatus("当前账号或网络不可用，多选组织操作已禁用。", isError: true);
            e.Handled = true;
            return;
        }

        await ToggleBulkNoteAsync(row);
        e.Handled = true;
    }

    private async void OnOrganizationClearSelectionClick(object sender, RoutedEventArgs e)
    {
        var account = _cloud.CurrentAccountScope;
        var previousSelection = _bulkSelection.Clone();
        _bulkSelection.Load(null);
        try
        {
            await PersistBulkWorkspaceAsync();
        }
        catch (Exception exception)
        {
            if (account is not null && IsBulkWorkspaceCurrent(account))
                _bulkSelection.RestoreFrom(previousSelection);
            SetOrganizationStatus(
                $"清空选择未能保存，原选择已恢复：{DescribeOrganizationException(exception)}",
                isError: true);
        }
        UpdateOrganizationControls();
    }

    private async void OnOrganizationMoveSelectedClick(object sender, RoutedEventArgs e)
        => await OpenBulkOperationWindowAsync("move");

    private async void OnOrganizationDeleteSelectedClick(object sender, RoutedEventArgs e)
        => await OpenBulkOperationWindowAsync("recycle");

    private async void OnOrganizationRetryFailedClick(object sender, RoutedEventArgs e)
        => await OpenBulkOperationWindowAsync(_bulkWorkspace.Operation?.Action ?? "recycle", openStoredOperation: true);

    private async void OnOrganizationOpenBulkReceiptClick(object sender, RoutedEventArgs e)
        => await OpenBulkOperationWindowAsync(_bulkWorkspace.Operation?.Action ?? "recycle", openStoredOperation: true);

    private async void OnOrganizationMoveNoteClick(object sender, RoutedEventArgs e)
    {
        var row = (sender as FrameworkElement)?.DataContext as NativeNoteListRow;
        var currentFolderId = row is not null
            && _organizationItems.TryGetValue(ServerNoteIdFor(row.Note), out var organizationItem)
            && Guid.TryParse(organizationItem.FolderId, out var parsedFolderId)
            ? parsedFolderId
            : (Guid?)null;
        if (row is null
            || !OrganizationWriteAvailable
            || !TryChooseOrganizationFolder(
                "移动笔记",
                currentFolderId,
                excludedFolderId: null,
                out var folderId))
        {
            return;
        }

        if (await RunOrganizationMutationAsync(
                "移动笔记",
                cancellationToken => MoveNoteToFolderAsync(row.Note.NoteId, folderId, cancellationToken)))
        {
            var persistenceError = await RemoveBulkSelectionNoteAsync(ServerNoteIdFor(row.Note));
            await LoadOrganizationViewAsync(
                _organizationView,
                _organizationFolderId,
                _organizationTagId,
                preserveSelection: true);
            if (persistenceError is not null)
                SetOrganizationStatus($"笔记已移动，但选择状态未能保存：{persistenceError}", isError: true);
        }
    }

    private async Task<string?> RemoveBulkSelectionNoteAsync(Guid noteId)
    {
        _bulkSelection.Remove([("note", noteId)]);
        try
        {
            await PersistBulkWorkspaceAsync();
            UpdateOrganizationControls();
            return null;
        }
        catch (Exception exception)
        {
            UpdateOrganizationControls();
            return DescribeOrganizationException(exception);
        }
    }

    private async void OnOrganizationEditTagsClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NativeNoteListRow row
            || !OrganizationWriteAvailable)
        {
            return;
        }

        IReadOnlyList<NativeNoteTagSummaryDto> existing;
        try
        {
            var response = await _api.GetNativeNoteTagsForNoteAsync(
                ServerNoteIdFor(row.Note));
            existing = RequireOrganizationData(
                response?.Code ?? -1,
                response?.Message ?? "服务器没有返回笔记标签。",
                response?.Data).Tags;
        }
        catch (Exception exception)
        {
            SetOrganizationStatus($"读取笔记标签失败：{DescribeOrganizationException(exception)}", isError: true);
            return;
        }

        var names = PromptOrganizationTags(existing);
        if (names is null) return;
        if (await RunOrganizationMutationAsync(
                "更新笔记标签",
                async cancellationToken =>
                {
                    var response = await _api.SetNativeNoteTagsAsync(
                        ServerNoteIdFor(row.Note),
                    new SetNativeNoteTagsRequest { Names = names.ToList() },
                        cancellationToken);
                    RequireOrganizationData(
                        response?.Code ?? -1,
                        response?.Message ?? "服务器没有返回笔记标签更新结果。",
                        response?.Data);
                }))
        {
            await LoadOrganizationViewAsync(
                _organizationView,
                _organizationFolderId,
                _organizationTagId,
                preserveSelection: true);
        }
    }

    private async void OnOrganizationMoveFolderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NativeNotesOrganizationFolderRow row
            || !Guid.TryParse(row.Folder.FolderId, out var folderId)
            || !OrganizationWriteAvailable
            || !TryChooseOrganizationFolder(
                "移动文件夹",
                row.Folder.ParentFolderId is { Length: > 0 }
                    && Guid.TryParse(row.Folder.ParentFolderId, out var currentParent)
                    ? currentParent
                    : null,
                folderId,
                out var parentFolderId))
        {
            return;
        }

        if (parentFolderId == folderId)
        {
            return;
        }

        if (await RunOrganizationMutationAsync(
                "移动文件夹",
                async cancellationToken =>
                {
                    var response = await _api.MoveNativeNoteFolderAsync(
                        folderId,
                        new MoveNativeNoteFolderRequest
                        {
                            ParentFolderId = parentFolderId?.ToString("D"),
                        },
                        cancellationToken);
                    RequireOrganizationData(
                        response?.Code ?? -1,
                        response?.Message ?? "服务器没有返回文件夹移动结果。",
                        response?.Data);
                }))
        {
            await LoadOrganizationViewAsync(
                _organizationView,
                _organizationFolderId,
                _organizationTagId,
                preserveSelection: true);
        }
    }

    private async void OnOrganizationRenameFolderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NativeNotesOrganizationFolderRow row
            || !Guid.TryParse(row.Folder.FolderId, out var folderId)
            || !OrganizationWriteAvailable)
        {
            return;
        }
        var folder = row.Folder;

        var name = PromptOrganizationText("重命名文件夹", "文件夹名称", folder.Name);
        if (name is null || string.Equals(name, folder.Name, StringComparison.Ordinal)) return;
        if (await RunOrganizationMutationAsync(
                "重命名文件夹",
                async cancellationToken =>
                {
                    var response = await _api.RenameNativeNoteFolderAsync(
                        folderId,
                        new RenameNativeNoteFolderRequest { Name = name },
                        cancellationToken);
                    RequireOrganizationData(
                        response?.Code ?? -1,
                        response?.Message ?? "服务器没有返回文件夹改名结果。",
                        response?.Data);
                }))
        {
            await LoadOrganizationViewAsync(
                _organizationView,
                _organizationFolderId,
                _organizationTagId,
                preserveSelection: true);
        }
    }

    private async void OnOrganizationDeleteFolderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NativeNotesOrganizationFolderRow row
            || !Guid.TryParse(row.Folder.FolderId, out var folderId)
            || !OrganizationWriteAvailable)
        {
            return;
        }
        var folder = row.Folder;
        NativeNoteBulkScopeDto bulkScope;
        NativeNoteFolderDeletePreviewDto preview;
        try
        {
            var scopeResponse = await _api.GetNativeNoteBulkScopeAsync(
                new NativeNoteBulkScopeRequest
                {
                    Scope = "directory",
                    FolderId = folderId.ToString("D"),
                    IncludeDescendants = true,
                });
            bulkScope = RequireOrganizationData(
                scopeResponse?.Code ?? -1,
                scopeResponse?.Message ?? "服务器没有返回文件夹完整范围。",
                scopeResponse?.Data);
            var response = await _api.GetNativeNoteFolderDeletePreviewAsync(folderId);
            preview = RequireOrganizationData(
                response?.Code ?? -1,
                response?.Message ?? "服务器没有返回文件夹删除预览。",
                response?.Data);
        }
        catch (Exception exception)
        {
            SetOrganizationStatus($"读取文件夹删除预览失败：{DescribeOrganizationException(exception)}", isError: true);
            return;
        }

        if (!_confirm(
                $"确定回收文件夹“{preview.Name}”吗？将包含 {preview.FolderCount} 个文件夹和 {preview.NoteCount} 篇笔记。",
                "回收文件夹",
                MessageBoxImage.Warning)) return;

        if (await RunOrganizationMutationAsync(
                "回收文件夹",
                async cancellationToken =>
                {
                    var response = await _api.DeleteNativeNoteFolderAsync(
                        folderId,
                        preview.PreviewToken,
                        cancellationToken);
                    RequireOrganizationData(
                        response?.Code ?? -1,
                        response?.Message ?? "服务器没有返回文件夹回收结果。",
                        response?.Data);
                }))
        {
            var affectedSelection = new HashSet<(string Kind, Guid Id)> { ("folder", folderId) };
            foreach (var candidate in _organizationFolderCatalog)
            {
                if (Guid.TryParse(candidate.FolderId, out var candidateId)
                    && IsOrganizationFolderInSubtree(candidateId, folderId))
                {
                    affectedSelection.Add(("folder", candidateId));
                }
            }
            foreach (var noteIdText in bulkScope.NoteIds)
            {
                if (Guid.TryParse(noteIdText, out var noteId))
                    affectedSelection.Add(("note", noteId));
            }
            _bulkSelection.Remove(affectedSelection);
            string? persistenceError = null;
            try
            {
                await PersistBulkWorkspaceAsync();
            }
            catch (Exception exception)
            {
                persistenceError = DescribeOrganizationException(exception);
            }
            await LoadOrganizationViewAsync(
                _organizationView,
                _organizationFolderId,
                _organizationTagId,
                preserveSelection: true);
            if (persistenceError is not null)
                SetOrganizationStatus($"文件夹已回收，但选择状态未能保存：{persistenceError}", isError: true);
        }
    }


    private async Task OpenOrganizationDirectoryRowAsync(NativeNoteListRow row)
    {
        if (row.Note.ServerSourceNoteId is not { } serverNoteId
            || serverNoteId == Guid.Empty
            || !OrganizationServerAvailable
            || _cloud.CurrentAccountScope is not { } account)
        {
            RestoreSelectedNote(_current?.NoteId);
            SetOrganizationStatus("当前账号或网络不可用，云端笔记暂时无法打开。", isError: true);
            return;
        }

        var choice = ++_noteChoiceGeneration;
        var selectionGeneration = _cloudUi.BeginNoteSelection();
        var artifactGeneration = _cloudUi.BeginArtifactSelection();
        var previousNoteId = _current?.NoteId;
        var accountGeneration = _cloud.AccountGeneration;
        bool CanOpen()
            => IsCurrentNoteOpen(choice, selectionGeneration)
                && account == _cloud.CurrentAccountScope
                && _cloud.AccountGeneration == accountGeneration;

        if (_cloudUi.IsDraftDirty && !ConfirmDiscardCloudDraft("读取云端笔记"))
        {
            RestoreSelectedNote(previousNoteId);
            RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
            return;
        }

        try
        {
            if (!_confirm(
                    $"这篇云端笔记还没有本机副本。\n\n是否读取服务器当前版本并生成本机副本？\n生成本机副本不会覆盖或替换服务器内容。",
                    "打开云端笔记",
                    MessageBoxImage.Question)
                || !CanOpen())
            {
                RestoreSelectedNote(previousNoteId);
                RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
                return;
            }

            var current = await _cloud.GetCurrentSearchTargetAsync(
                serverNoteId,
                expectedAccountScope: account,
                expectedAccountGeneration: accountGeneration);
            if (!CanOpen())
            {
                return;
            }

            var restored = await _cloud.RestoreVersionAsync(
                current.VersionId,
                userConfirmedLocalCopy: true,
                expectedAccountScope: current.Account,
                expectedAccountGeneration: current.AccountGeneration);
            if (!CanOpen())
            {
                return;
            }

            var wasLoading = _loading;
            _loading = true;
            try
            {
                SearchBox.Clear();
            }
            finally
            {
                _loading = wasLoading;
            }

            if (!await RefreshNotesAsync(applyGuard: CanOpen) || !CanOpen())
            {
                return;
            }

            if (FindNoteRow(restored.Import.NoteId) is not { } imported)
            {
                throw new InvalidDataException("读取完成后，本机列表中没有找到导入的笔记。");
            }

            var opened = await LoadNoteThroughBarrierAsync(
                imported.Note,
                choice,
                selectionGeneration,
                artifactGeneration,
                previousNoteId,
                applyGuard: CanOpen);
            if (opened && CanOpen())
            {
                CollapseOverlayLibrary();
            }
        }
        catch (Exception exception)
        {
            if (CanOpen())
            {
                RestoreSelectedNote(previousNoteId);
                RestoreCloudResultEditor(selectionGeneration, artifactGeneration);
                ShowFailure(
                    "打开云端笔记失败；本机内容未切换",
                    exception,
                    () => RetryOrganizationDirectoryNoteAsync(serverNoteId));
            }
        }
    }

    private async Task RetryOrganizationDirectoryNoteAsync(Guid serverNoteId)
    {
        var row = _notes.FirstOrDefault(candidate =>
            candidate.IsOrganizationDirectoryOnly
            && ServerNoteIdFor(candidate.Note) == serverNoteId);
        if (row is null)
        {
            await LoadOrganizationViewAsync(
                _organizationView,
                _organizationFolderId,
                _organizationTagId,
                preserveSelection: true);
            row = _notes.FirstOrDefault(candidate =>
                candidate.IsOrganizationDirectoryOnly
                && ServerNoteIdFor(candidate.Note) == serverNoteId);
        }

        if (row is null)
        {
            SetOrganizationStatus("当前目录中没有找到这篇服务器笔记，请刷新组织视图后重试。", isError: true);
            return;
        }

        await OpenOrganizationDirectoryRowAsync(row);
    }

    private async void OnOrganizationRecycleNoteClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NativeNoteListRow row
            || !OrganizationWriteAvailable)
        {
            return;
        }

        if (IsOrganizationNoteRecording(row.Note.NoteId))
        {
            SetOrganizationStatus("当前笔记正在录音，请先停止并保存录音后再回收。", isError: true);
            return;
        }

        if (!_confirm(
                $"确定回收“{row.Title}”吗？回收后可以从回收站恢复。",
                "回收笔记",
                MessageBoxImage.Warning))
        {
            return;
        }

        if (await RunOrganizationMutationAsync(
                "回收笔记",
                cancellationToken => RecycleNoteAsync(row.Note.NoteId, cancellationToken)))
        {
            var persistenceError = await RemoveBulkSelectionNoteAsync(ServerNoteIdFor(row.Note));
            await LoadOrganizationViewAsync(
                _organizationView,
                _organizationFolderId,
                _organizationTagId,
                preserveSelection: true);
            if (persistenceError is not null)
                SetOrganizationStatus($"笔记已回收，但选择状态未能保存：{persistenceError}", isError: true);
        }
    }

    private async Task MoveNoteToFolderAsync(
        Guid noteId,
        Guid? folderId,
        CancellationToken cancellationToken)
    {
        var response = await _api.MoveNativeNoteToFolderAsync(
            ServerNoteIdForLocalNote(noteId),
            new MoveNativeNoteToFolderRequest
            {
                FolderId = folderId?.ToString("D"),
            },
            cancellationToken);
        RequireOrganizationData(
            response?.Code ?? -1,
            response?.Message ?? "服务器没有返回笔记归档结果。",
            response?.Data);
    }

    private async Task RecycleNoteAsync(Guid noteId, CancellationToken cancellationToken)
    {
        var response = await _api.DeleteNativeNoteAsync(
            ServerNoteIdForLocalNote(noteId),
            cancellationToken);
        RequireOrganizationData(
            response?.Code ?? -1,
            response?.Message ?? "服务器没有返回笔记回收结果。",
            response?.Data);
    }

    private async void OnOrganizationCreateFolderClick(object sender, RoutedEventArgs e)
    {
        if (!OrganizationWriteAvailable)
        {
            return;
        }

        var name = PromptOrganizationText("新建文件夹", "文件夹名称");
        if (name is null)
        {
            return;
        }

        if (await RunOrganizationMutationAsync(
                "新建文件夹",
                async cancellationToken =>
                {
                    var response = await _api.CreateNativeNoteFolderAsync(
                        new CreateNativeNoteFolderRequest
                        {
                            Name = name,
                            ParentFolderId = _organizationFolderId?.ToString("D"),
                        },
                        cancellationToken);
                    RequireOrganizationData(
                        response?.Code ?? -1,
                        response?.Message ?? "服务器没有返回文件夹创建结果。",
                        response?.Data);
                }))
        {
            await LoadOrganizationViewAsync(
                _organizationView,
                _organizationFolderId,
                _organizationTagId,
                preserveSelection: true);
        }
    }

    private async void OnOrganizationRenameTagClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NativeNoteTagDto tag
            || !Guid.TryParse(tag.TagId, out var tagId)
            || !OrganizationWriteAvailable)
        {
            return;
        }

        var name = PromptOrganizationText("重命名标签", "标签名称", tag.Name);
        if (name is null || string.Equals(name, tag.Name, StringComparison.Ordinal))
        {
            return;
        }

        NativeNoteTagRenamePreviewDto preview;
        try
        {
            var response = await _api.GetNativeNoteTagRenamePreviewAsync(tagId, name);
            preview = RequireOrganizationData(
                response?.Code ?? -1,
                response?.Message ?? "服务器没有返回标签改名预览。",
                response?.Data);
        }
        catch (Exception exception)
        {
            SetOrganizationStatus($"读取标签改名预览失败：{DescribeOrganizationException(exception)}", isError: true);
            return;
        }

        var mergeExisting = false;
        if (preview.RequiresMergeConfirmation)
        {
            mergeExisting = _confirm(
                $"标签“{name}”已经存在。确定合并标签吗？现有 {preview.SourceNoteCount} 篇笔记将使用同一个标签。",
                "合并标签",
                MessageBoxImage.Warning);
            if (!mergeExisting)
            {
                return;
            }
        }

        if (await RunOrganizationMutationAsync(
                "重命名标签",
                async cancellationToken =>
                {
                    var response = await _api.RenameNativeNoteTagAsync(
                        tagId,
                        new RenameNativeNoteTagRequest
                        {
                            Name = name,
                            ExpectedPreviewToken = preview.PreviewToken,
                            ExpectedTargetTagId = preview.TargetTagId,
                            MergeExisting = mergeExisting,
                        },
                        cancellationToken);
                    RequireOrganizationData(
                        response?.Code ?? -1,
                        response?.Message ?? "服务器没有返回标签改名结果。",
                        response?.Data);
                }))
        {
            await LoadOrganizationViewAsync(
                _organizationView,
                _organizationFolderId,
                _organizationTagId,
                preserveSelection: true);
        }
    }

    private async void OnOrganizationDeleteTagClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NativeNoteTagDto tag
            || !Guid.TryParse(tag.TagId, out var tagId)
            || !OrganizationWriteAvailable)
        {
            return;
        }

        if (!_confirm(
                $"确定回收标签“{tag.Name}”吗？将移除它与 {tag.NoteCount} 篇正常笔记的关联。",
                "回收标签",
                MessageBoxImage.Warning))
        {
            return;
        }

        if (await RunOrganizationMutationAsync(
                "回收标签",
                async cancellationToken =>
                {
                    var response = await _api.DeleteNativeNoteTagAsync(tagId, cancellationToken);
                    RequireOrganizationData(
                        response?.Code ?? -1,
                        response?.Message ?? "服务器没有返回标签回收结果。",
                        response?.Data);
                }))
        {
            await LoadOrganizationViewAsync(
                _organizationView,
                _organizationFolderId,
                _organizationTagId,
                preserveSelection: true);
        }
    }

    private async void OnOrganizationRestoreRecycleClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not OrganizationRecycleBinRow row
            || !IsOrganizationRecycleBinItem(row.Item)
            || !OrganizationServerAvailable
            || !Guid.TryParse(row.Item.Id, out _))
        {
            SetOrganizationStatus("回收项缺少恢复所需的版本或删除时间，请刷新回收站后重试。", isError: true);
            return;
        }

        var item = row.Item;
        var isNote = IsOrganizationRecycleBinNote(item);
        if (isNote && string.IsNullOrWhiteSpace(item.Revision)
            || !isNote && item.ExpectedDeletedAt is not { })
        {
            SetOrganizationStatus("回收项缺少恢复所需的版本或删除时间，请刷新回收站后重试。", isError: true);
            return;
        }

        var label = OrganizationRecycleBinItemLabel(item);

        if (!_confirm(
                $"确定恢复{label}“{item.Title}”吗？恢复后会回到原归档位置。",
                $"恢复{label}",
                MessageBoxImage.Information))
        {
            return;
        }

        if (await RunOrganizationMutationAsync(
                $"恢复{label}",
                async cancellationToken =>
                {
                    var response = await _api.RestoreRecycleBinAsync(
                        new UnifiedRecycleBinRestoreRequest
                        {
                            Items =
                            [
                                new UnifiedRecycleBinRestoreItem
                                {
                                    Domain = item.Domain,
                                    Type = item.Type,
                                    Id = item.Id,
                                    ExpectedRevision = item.Revision,
                                    ExpectedDeletedAt = item.ExpectedDeletedAt,
                                    RequestId = isNote ? Guid.NewGuid().ToString("D") : null,
                                },
                            ],
                        },
                        cancellationToken);
                    RequireOrganizationData(
                        response?.Code ?? -1,
                        response?.Message ?? "服务器没有返回笔记恢复结果。",
                        response?.Data);
                }))
        {
            await LoadOrganizationViewAsync(
                NativeNotesOrganizationView.RecycleBin,
                folderId: null,
                tagId: null);
        }
    }

    private async void OnOrganizationPurgeRecycleClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not OrganizationRecycleBinRow row
            || !IsOrganizationRecycleBinItem(row.Item)
            || !OrganizationServerAvailable
            || row.Item.ExpectedDeletedAt is not { } expectedDeletedAt)
        {
            SetOrganizationStatus("回收项缺少彻底清理所需的删除时间，请刷新回收站后重试。", isError: true);
            return;
        }

        var item = row.Item;
        var label = OrganizationRecycleBinItemLabel(item);

        if (!_confirm(
                $"确定彻底清理{label}“{item.Title}”吗？清理后无法从回收站恢复。",
                $"彻底清理{label}",
                MessageBoxImage.Warning))
        {
            return;
        }

        if (await RunOrganizationMutationAsync(
                $"彻底清理{label}",
                async cancellationToken =>
                {
                    var response = await _api.PurgeRecycleBinAsync(
                        new RecycleBinPurgeRequest
                        {
                            OperationId = Guid.NewGuid().ToString("D"),
                            Items =
                            [
                                new RecycleBinItemRef
                                {
                                    Domain = item.Domain,
                                    Id = item.Id,
                                    ExpectedDeletedAt = expectedDeletedAt,
                                },
                            ],
                        },
                        cancellationToken);
                    RequireOrganizationData(
                        response?.Code ?? -1,
                        response?.Message ?? "服务器没有返回彻底清理结果。",
                        response?.Data);
                }))
        {
            await LoadOrganizationViewAsync(
                NativeNotesOrganizationView.RecycleBin,
                folderId: null,
                tagId: null);
        }
    }

    private string? PromptOrganizationText(string title, string label, string initial = "")
    {
        var dialog = new Window
        {
            Owner = this,
            Title = title,
            Width = 360,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        var valueBox = new TextBox
        {
            Text = initial,
            MinWidth = 300,
            Margin = new Thickness(0, 5, 0, 0),
        };
        var errorText = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.IndianRed,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        var confirmButton = new Button
        {
            Content = "确定",
            IsDefault = true,
            MinWidth = 70,
            Margin = new Thickness(5, 0, 0, 0),
        };
        confirmButton.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(valueBox.Text))
            {
                errorText.Text = "名称不能为空。";
                errorText.Visibility = Visibility.Visible;
                valueBox.Focus();
                return;
            }

            dialog.DialogResult = true;
        };
        var cancelButton = new Button
        {
            Content = "取消",
            IsCancel = true,
            MinWidth = 70,
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(confirmButton);
        var content = new StackPanel { Margin = new Thickness(16) };
        content.Children.Add(new TextBlock { Text = label });
        content.Children.Add(valueBox);
        content.Children.Add(errorText);
        content.Children.Add(buttons);
        dialog.Content = content;
        dialog.Loaded += (_, _) =>
        {
            valueBox.Focus();
            valueBox.SelectAll();
        };
        return dialog.ShowDialog() == true ? valueBox.Text.Trim() : null;
    }

    private IReadOnlyList<string>? PromptOrganizationTags(
        IReadOnlyList<NativeNoteTagSummaryDto> existing)
    {
        var names = _organizationTagCatalog
            .Select(tag => tag.Name.Trim())
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var dialog = new Window
        {
            Owner = this,
            Title = "编辑笔记标签",
            Width = 420,
            Height = 470,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize,
            ShowInTaskbar = false,
        };
        var tagList = new ListBox
        {
            SelectionMode = SelectionMode.Multiple,
            MinHeight = 220,
            ItemsSource = names,
        };
        foreach (var name in names)
        {
            if (existing.Any(tag => string.Equals(tag.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                tagList.SelectedItems.Add(name);
            }
        }

        var newTagsBox = new TextBox
        {
            MinWidth = 350,
            Margin = new Thickness(0, 5, 0, 0),
            ToolTip = "多个新标签可用逗号分隔",
        };
        var errorText = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.IndianRed,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        var result = (IReadOnlyList<string>?)null;
        var confirmButton = new Button
        {
            Content = "保存",
            IsDefault = true,
            MinWidth = 70,
            Margin = new Thickness(5, 0, 0, 0),
        };
        confirmButton.Click += (_, _) =>
        {
            var selected = tagList.SelectedItems.Cast<string>()
                .Concat(newTagsBox.Text.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries))
                .Select(value => value.Trim())
                .Where(value => value.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (selected.Any(value => value.Length > 80))
            {
                errorText.Text = "标签名称不能超过 80 个字符。";
                errorText.Visibility = Visibility.Visible;
                return;
            }

            result = selected;
            dialog.DialogResult = true;
        };
        var cancelButton = new Button
        {
            Content = "取消",
            IsCancel = true,
            MinWidth = 70,
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(confirmButton);
        var content = new StackPanel { Margin = new Thickness(16) };
        content.Children.Add(new TextBlock { Text = "选择已有标签，或输入新标签" });
        content.Children.Add(tagList);
        content.Children.Add(new TextBlock { Text = "新增标签" });
        content.Children.Add(newTagsBox);
        content.Children.Add(errorText);
        content.Children.Add(buttons);
        dialog.Content = content;
        dialog.ShowDialog();
        return result;
    }

    private bool TryChooseOrganizationFolder(
        string title,
        Guid? currentFolderId,
        Guid? excludedFolderId,
        out Guid? folderId)
    {
        if (!OrganizationServerAvailable)
        {
            SetOrganizationStatus("当前账号或网络不可用，目标文件夹选择已禁用。", isError: true);
            folderId = null;
            return false;
        }

        var options = new List<NativeNotesOrganizationFolderOption>
        {
            new(null, "根目录"),
        };
        foreach (var folder in _organizationFolderCatalog
                     .Where(folder => Guid.TryParse(folder.FolderId, out _))
                     .OrderBy(folder => FolderPathLabel(folder), StringComparer.OrdinalIgnoreCase))
        {
            if (!Guid.TryParse(folder.FolderId, out var id)
                || id == excludedFolderId
                || excludedFolderId is { } excluded && IsFolderDescendant(id, excluded))
            {
                continue;
            }

            options.Add(new NativeNotesOrganizationFolderOption(id, FolderPathLabel(folder)));
        }

        var dialog = new Window
        {
            Owner = this,
            Title = title,
            Width = 390,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        var picker = new ComboBox
        {
            ItemsSource = options,
            DisplayMemberPath = nameof(NativeNotesOrganizationFolderOption.Label),
            MinWidth = 320,
            SelectedItem = options.FirstOrDefault(option => option.FolderId == currentFolderId)
                ?? options[0],
        };
        var ok = new Button
        {
            Content = "确定",
            IsDefault = true,
            MinWidth = 70,
            Margin = new Thickness(5, 0, 0, 0),
        };
        ok.Click += (_, _) => dialog.DialogResult = true;
        var cancel = new Button
        {
            Content = "取消",
            IsCancel = true,
            MinWidth = 70,
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        var content = new StackPanel { Margin = new Thickness(16) };
        content.Children.Add(new TextBlock { Text = "归档到" });
        content.Children.Add(picker);
        content.Children.Add(buttons);
        dialog.Content = content;
        if (dialog.ShowDialog() != true
            || picker.SelectedItem is not NativeNotesOrganizationFolderOption selected)
        {
            folderId = null;
            return false;
        }

        folderId = selected.FolderId;
        return true;
    }

    private string FolderPathLabel(NativeNoteFolderDto folder)
    {
        if (!Guid.TryParse(folder.FolderId, out var folderId))
        {
            return folder.Name;
        }

        var names = new List<string>();
        var visited = new HashSet<Guid>();
        var currentId = folderId;
        while (visited.Add(currentId)
            && _organizationFolderCatalog.FirstOrDefault(candidate =>
                Guid.TryParse(candidate.FolderId, out var id) && id == currentId) is { } current)
        {
            names.Add(current.Name);
            if (current.ParentFolderId is not { Length: > 0 }
                || !Guid.TryParse(current.ParentFolderId, out currentId))
            {
                break;
            }
        }

        names.Reverse();
        return names.Count == 0 ? folder.Name : string.Join(" / ", names);
    }

    private bool IsFolderDescendant(Guid folderId, Guid possibleAncestorId)
    {
        var visited = new HashSet<Guid>();
        var currentId = folderId;
        while (visited.Add(currentId)
            && _organizationFolderCatalog.FirstOrDefault(folder =>
                Guid.TryParse(folder.FolderId, out var id) && id == currentId) is { } folder)
        {
            if (folder.ParentFolderId is not { Length: > 0 }
                || !Guid.TryParse(folder.ParentFolderId, out currentId))
            {
                return false;
            }

            if (currentId == possibleAncestorId)
            {
                return true;
            }
        }

        return false;
    }
}
