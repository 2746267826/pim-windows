using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Pim.Client.App.Services;
using Pim.Client.Core.Services;

namespace Pim.Client.App;

public partial class DiagnosticExportWindow : Window
{
    private readonly AuthService _auth;
    private readonly ApiClient _api;
    private readonly DiagnosticExportService _service;
    private readonly ObservableCollection<string> _memoryDumpPaths = [];
    private bool _exporting;
    private string? _lastZipPath;

    public DiagnosticExportWindow()
        : this(
            App.Services.GetRequiredService<AuthService>(),
            App.Services.GetRequiredService<ApiClient>())
    {
    }

    internal DiagnosticExportWindow(
        AuthService auth,
        ApiClient api,
        DiagnosticExportService? service = null)
    {
        InitializeComponent();
        _auth = auth;
        _api = api;
        _service = service ?? new DiagnosticExportService(
            logDirectory: null,
            bootstrapLogDirectory: null,
            serverAddress: api.CurrentBaseUrl,
            accountUsername: auth.CurrentUsername,
            isAuthenticated: auth.IsAuthenticated);
        MemoryDumpsList.ItemsSource = _memoryDumpPaths;
        RefreshSummary();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
        => RefreshSummary();

    private void RefreshSummary()
    {
        AccountStateText.Text = _auth.IsAuthenticated
            ? $"账户：{_auth.CurrentUsername ?? "(未命名)"} 已登录"
            : "账户：未登录";
        ServerStateText.Text =
            "服务器：" + DiagnosticExportService.SanitizeServerAddress(_api.CurrentBaseUrl);
        StatusSummaryText.Text =
            $"状态摘要会记录程序版本、操作系统、机器名、用户名、程序路径和转储数量；"
            + $"当前时间 {DateTime.Now:yyyy-MM-dd HH:mm:ss}。";
    }

    private void OnAddMemoryDumps(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择内存转储文件",
            Filter = "内存转储 (*.dmp;*.mdmp)|*.dmp;*.mdmp|所有文件 (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        foreach (var path in dialog.FileNames)
        {
            var fullPath = Path.GetFullPath(path);
            if (!_memoryDumpPaths.Any(existing =>
                    string.Equals(existing, fullPath, StringComparison.OrdinalIgnoreCase)))
            {
                _memoryDumpPaths.Add(fullPath);
            }
        }

        UpdateMemoryDumpState();
    }

    private void OnRemoveMemoryDumps(object sender, RoutedEventArgs e)
    {
        foreach (var selected in MemoryDumpsList.SelectedItems.Cast<string>().ToArray())
        {
            _memoryDumpPaths.Remove(selected);
        }

        UpdateMemoryDumpState();
    }

    private void UpdateMemoryDumpState()
    {
        MemoryDumpStateText.Text = _memoryDumpPaths.Count == 0
            ? "尚未选择内存转储。"
            : $"已选择 {_memoryDumpPaths.Count} 个内存转储；将按原样打包，不做脱敏。";
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_exporting)
        {
            return;
        }

        _exporting = true;
        ExportButton.IsEnabled = false;
        OpenFolderButton.IsEnabled = false;
        ResultStateText.Text = "正在读取日志并生成 ZIP…";
        try
        {
            var options = new DiagnosticExportOptions(
                IncludeStatusSummary: StatusSummaryCheckBox.IsChecked == true,
                IncludeDayLog: DayLogCheckBox.IsChecked == true,
                IncludeBootstrapLog: BootstrapLogCheckBox.IsChecked == true);
            var result = await _service.ExportAsync(
                DefaultOutputDirectory(),
                _memoryDumpPaths.ToArray(),
                options: options);
            if (!result.Success)
            {
                ResultStateText.Text = "生成失败：" + (result.Error ?? "未知错误");
                MessageBox.Show(
                    ResultStateText.Text,
                    "PIM 诊断导出",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            _lastZipPath = result.ZipPath;
            ResultPathText.Text = result.ZipPath;
            OpenFolderButton.IsEnabled = true;
            var warnings = result.Warnings is { Count: > 0 }
                ? "；" + string.Join("；", result.Warnings.Take(3))
                : "";
            var dumpNotice = result.ContainsMemoryDumps
                ? " ZIP 含原样内存转储，可能包含敏感信息，请谨慎保存和转发。"
                : "";
            ResultStateText.Text = "已生成本机诊断 ZIP，未上传。" + dumpNotice + warnings;
            MessageBox.Show(
                "诊断 ZIP 已保存到本机：\n" + result.ZipPath + "\n\n不会上传任何文件。",
                "PIM 诊断导出",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ResultStateText.Text = "生成失败：" + ex.Message;
            MessageBox.Show(
                ResultStateText.Text,
                "PIM 诊断导出",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _exporting = false;
            ExportButton.IsEnabled = true;
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastZipPath))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(
                "explorer.exe",
                $"/select,\"{_lastZipPath}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "打开所在文件夹失败：" + ex.Message,
                "PIM 诊断导出",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private static string DefaultOutputDirectory()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        return Path.Combine(root, "PIM", "diagnostics");
    }
}
