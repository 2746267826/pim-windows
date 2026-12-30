using System.Windows;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

public partial class NativeNotesWindow
{
    private CancellationTokenSource? _uploadHistoryLoad;
    private (Guid NoteId, Guid VersionId)? _uploadHistoryTarget;

    private void OnOpenNoteLibraryMenu(object sender, RoutedEventArgs e)
    {
        var menu = NoteLibraryMoreButton.ContextMenu;
        menu.PlacementTarget = NoteLibraryMoreButton;
        menu.IsOpen = true;
    }

    private async void OnOpenNoteUploadHistory(object sender, RoutedEventArgs e)
    {
        NoteLibraryMoreButton.ContextMenu.IsOpen = false;
        await OpenUploadHistoryAsync(target: null);
    }

    private async void OnOpenNoteUploadHistoryForRow(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NativeNoteListRow { Binding: { } binding } }
            && _cloud.CurrentAccountScope is { } account
            && binding.ServerUrl == account.ServerUrl
            && binding.AccountId == account.AccountId)
        {
            e.Handled = true;
            await OpenUploadHistoryAsync((binding.NoteId, binding.LastVersionId));
        }
    }

    private async Task OpenUploadHistoryAsync((Guid NoteId, Guid VersionId)? target)
    {
        _uploadHistoryTarget = target;
        NotesList.IsEnabled = false;
        NoteUploadHistoryList.ItemsSource = null;
        NoteUploadHistoryState.Text = "正在读取上传记录…";
        NoteUploadHistoryPanel.Visibility = Visibility.Visible;
        NoteUploadHistoryBackButton.Focus();
        await LoadUploadHistoryAsync(target);
    }

    internal Task OpenUploadHistoryFromNotificationAsync()
        => OpenUploadHistoryAsync(target: null);

    private void RefreshOpenUploadHistory()
    {
        if (NoteUploadHistoryPanel.Visibility == Visibility.Visible)
        {
            var selected = NoteUploadHistoryList.SelectedItem as NoteUploadHistoryRow;
            NoteUploadHistoryList.ItemsSource = null;
            NoteUploadHistoryState.Text = "正在刷新上传记录…";
            _ = LoadUploadHistoryAsync(selected is null
                ? _uploadHistoryTarget
                : (selected.NoteId, selected.VersionId));
        }
    }

    private async Task LoadUploadHistoryAsync((Guid NoteId, Guid VersionId)? target)
    {
        _uploadHistoryLoad?.Cancel();
        using var request = new CancellationTokenSource();
        _uploadHistoryLoad = request;
        var account = _cloud.CurrentAccountScope;
        var accountGeneration = _cloud.AccountGeneration;

        bool IsCurrent() => !_closed
            && ReferenceEquals(_uploadHistoryLoad, request)
            && account == _cloud.CurrentAccountScope
            && accountGeneration == _cloud.AccountGeneration;

        try
        {
            if (account is null)
            {
                NoteUploadHistoryState.Text = "登录后可查看当前账号的上传记录。";
                return;
            }

            var bindings = await _store.ListCloudBindingsAsync(account.ServerUrl, account.AccountId, request.Token);
            IReadOnlyList<LocalNoteSummary> notes = bindings.Count == 0
                ? []
                : await _store.ListAsync(cancellationToken: request.Token);
            if (!IsCurrent())
            {
                return;
            }

            var titles = notes
                .Where(note => note.NoteId != Guid.Empty)
                .ToDictionary(note => note.NoteId, note => note.Title);
            var rows = bindings
                .OrderByDescending(binding => binding.UpdatedAt)
                .ThenBy(binding => binding.NoteId)
                .Select(binding =>
                {
                    var active = string.Equals(binding.Phase, "Uploading", StringComparison.OrdinalIgnoreCase)
                        && _uploadOperations.ContainsKey(binding.NoteId);
                    return new NoteUploadHistoryRow(
                        binding.NoteId,
                        binding.LastVersionId,
                        titles.GetValueOrDefault(binding.NoteId, "无标题笔记"),
                        $"最近同步 {binding.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}",
                        NativeNoteListPresentation.DescribeUploadRecordStatus(binding, active),
                        NativeNoteListPresentation.DescribeUploadError(binding, active),
                        _auth?.IsAdministrator == true
                            ? NativeNoteListPresentation.DescribeUploadDiagnostics(binding)
                            : string.Empty);
                })
                .ToArray();
            NoteUploadHistoryList.ItemsSource = rows;
            var selected = target is { } identity
                ? rows.FirstOrDefault(row => row.NoteId == identity.NoteId && row.VersionId == identity.VersionId)
                : null;
            NoteUploadHistoryList.SelectedItem = selected;
            if (selected is not null)
            {
                NoteUploadHistoryList.ScrollIntoView(selected);
            }

            NoteUploadHistoryState.Text = target is not null && selected is null
                ? "这次上传记录已变更，请查看当前记录。"
                : rows.Length == 0 ? "当前账号还没有上传记录。" : string.Empty;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (IsCurrent())
            {
                NoteUploadHistoryState.Text = $"读取上传记录失败：{FriendlyStatusError(ex)}";
                Services.Logger.Error("读取本机笔记上传记录失败", ex);
            }
        }
        finally
        {
            if (ReferenceEquals(_uploadHistoryLoad, request))
            {
                _uploadHistoryLoad = null;
            }
        }
    }

    private void OnCloseNoteUploadHistory(object sender, RoutedEventArgs e)
    {
        CloseUploadHistory();
        NoteLibraryMoreButton.Focus();
    }

    private void CloseUploadHistory()
    {
        _uploadHistoryLoad?.Cancel();
        _uploadHistoryLoad = null;
        _uploadHistoryTarget = null;
        NoteUploadHistoryPanel.Visibility = Visibility.Collapsed;
        NoteUploadHistoryList.ItemsSource = null;
        NoteUploadHistoryState.Text = string.Empty;
        NotesList.IsEnabled = true;
    }

    private sealed record NoteUploadHistoryRow(
        Guid NoteId,
        Guid VersionId,
        string Title,
        string VersionText,
        string Status,
        string ErrorText,
        string DiagnosticText)
    {
        public Visibility DiagnosticVisibility => string.IsNullOrWhiteSpace(DiagnosticText)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }
}
