using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Pim.Client.App.Services;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;

namespace Pim.Client.App;

public partial class NativeFilesWindow : Window
{
    private readonly AuthService _auth;
    private readonly ApiClient _api;
    private readonly ObservableCollection<FileRow> _rows = new();
    private FolderTarget? _directory;
    private CancellationTokenSource? _pending;
    private bool _readingPreview;
    private bool _changingControls = true;
    private bool _closed;
    private int _session;
    private int _displaySession;
    private int _page;
    private int _totalPages;
    private int _totalCount;
    private bool _filtering;

    internal NativeFilesWindow(AuthService auth, ApiClient api)
    {
        _auth = auth;
        _api = api;
        InitializeComponent();
        EntriesList.ItemsSource = _rows;
        _changingControls = false;
        _api.ExternalScopeChanged += OnSessionChanged;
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

    private async void OnLoaded(object sender, RoutedEventArgs e) => await RefreshSourcesAsync();
    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshSourcesAsync();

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
                return;
            }
            await ReadPageAsync(false, token);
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
        if (!_changingControls && IsLoaded)
            await BrowseAsync(null);
    }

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
                // A legacy server predating folderId ignores expectedFolderId, so an empty
                // page carries no row-level ownership evidence. Parent confirmation alone
                // must not publish it as true-empty either: confirm F, re-read the same
                // page under F's identity, then confirm again. A fresh page carrying F's
                // children is published only after the row checks below; a fresh empty
                // page may be published as true-empty. A synchronous swap between the
                // reads cannot be excluded atomically by this protocol.
                if (result.Items.Count == 0)
                {
                    folder = await ConfirmFolderAsync(sourceId, folder, token);
                    CheckCurrent(token);
                    _directory = folder;
                    FileListResponseApiResponse? freshResponse;
                    try
                    {
                        freshResponse = await _api.GetFileItemsAsync(
                            sourceId, folder.Path, page, 100, query: query,
                            expectedFolderId: selected, ct: token);
                    }
                    catch (NoteApiResponseException ex) when (ex.StatusCode == HttpStatusCode.NotFound
                        || (ex.StatusCode == HttpStatusCode.Conflict && ex.Code == 40901))
                    {
                        throw DirectoryIdentityFailure(ex);
                    }
                    CheckCurrent(token);
                    result = ReadData(freshResponse?.Code, freshResponse?.Data?.Result);
                    if (result.Page != page) throw new FileViewException("目录页码已变化，请刷新目录。");
                    if (result.Items is null) throw new FileViewException("文件服务没有返回条目列表。");
                    if (result.FolderId is not null
                        && (!Guid.TryParse(result.FolderId, out var freshReturned) || freshReturned != selected))
                        throw new DirectoryIdentityException();
                    folder = await ConfirmFolderAsync(sourceId, folder, token);
                    CheckCurrent(token);
                    _directory = folder;
                }
                else
                {
                    folder = await ConfirmFolderAsync(sourceId, folder, token);
                    CheckCurrent(token);
                    _directory = folder;
                }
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
        ParentButton.IsEnabled = selectedSource && _directory is not null;
        MoreButton.Visibility = _page > 0 && _page < _totalPages ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.IsEnabled = _pending is null;
        SearchButton.IsEnabled = selectedSource;
        QueryBox.IsEnabled = selectedSource;
        SearchScope.IsEnabled = selectedSource;
    }

    private void OnSessionChanged()
    {
        Interlocked.Increment(ref _session);
        Dispatcher.BeginInvoke((Action)(() =>
        {
            if (_closed) return;
            CancelRead();
            _displaySession = Volatile.Read(ref _session);
            _changingControls = true;
            SourceBox.ItemsSource = null;
            _directory = null;
            DirectoryText.Text = "/";
            QueryBox.Clear();
            SearchScope.SelectedIndex = 0;
            _changingControls = false;
            ClearRows();
            UpdateButtons();
            StatusText.Text = "账号或服务器已变更，请刷新文件来源。";
        }));
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _api.ExternalScopeChanged -= OnSessionChanged;
        CancelRead();
    }
}

internal sealed class FileViewException(string message) : Exception(message) { }
