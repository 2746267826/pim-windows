using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.Http;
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
            await BrowseAsync("/");
    }

    private Task BrowseAsync(string directory, string? providerId = null)
    {
        _changingControls = true;
        if (providerId is not null)
            SourceBox.SelectedValue = providerId;
        DirectoryText.Text = directory;
        QueryBox.Clear();
        SearchScope.SelectedIndex = 0;
        _changingControls = false;
        return LoadPageAsync(false);
    }

    private async void OnParent(object sender, RoutedEventArgs e)
    {
        var current = DirectoryText.Text.TrimEnd('/');
        var parentEnd = current.LastIndexOf('/');
        await BrowseAsync(parentEnd > 0 ? current[..parentEnd] : "/");
    }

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
            var response = await _api.GetFileItemsAsync(sourceId, DirectoryText.Text, next, 100,
                query: terms.FirstOrDefault(), ct: token);
            CheckCurrent(token);
            var result = ReadData(response?.Code, response?.Data?.Result);
            if (result.Page != next) throw new FileViewException("目录页码已变化，请刷新目录。");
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
            await BrowseAsync(row.Item.Path, row.Owner.Provider.Id);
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
            if (row.Owner.Provider.Provider != "local" || row.Item.MimeType != "text/plain")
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
            or FileViewException or System.IO.IOException)
        {
            if (pending.IsCancellationRequested || _displaySession != Volatile.Read(ref _session)) return;
            var reason = ex switch
            {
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
        ParentButton.IsEnabled = selectedSource && DirectoryText.Text != "/";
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
