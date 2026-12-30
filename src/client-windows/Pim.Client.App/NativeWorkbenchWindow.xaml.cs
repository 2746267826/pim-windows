using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App.Services;
using Pim.Client.Core.Services;

namespace Pim.Client.App;

public partial class NativeWorkbenchWindow : Window
{
    private const double NarrowNavigationBreakpoint = 640;
    private const double ExpandedNavigationWidth = 232;
    private const double CollapsedNavigationWidth = 64;
    private const double DrawerNavigationWidth = 280;

    private readonly AuthService _auth;
    private readonly ApiClient _api;
    private readonly FileTransferQueueStore? _transferStore;
    private readonly WorkbenchSidebarPreferenceStore _sidebarPreferenceStore;
    private readonly (Button Button, string Label, string Glyph)[] _navigationItems;
    private bool _sidebarCollapsed;
    private bool _isNarrow;
    private bool _drawerOpen;
    private Button? _selectedNavigationItem;

    public NativeWorkbenchWindow()
        : this(
            App.Services.GetRequiredService<AuthService>(),
            App.Services.GetRequiredService<ApiClient>(),
            App.Services.GetRequiredService<FileTransferQueueStore>())
    {
    }

    internal NativeWorkbenchWindow(
        AuthService auth,
        ApiClient api,
        FileTransferQueueStore? transferStore = null,
        WorkbenchSidebarPreferenceStore? sidebarPreferenceStore = null)
    {
        InitializeComponent();
        _auth = auth;
        _api = api;
        _transferStore = transferStore;
        _sidebarPreferenceStore = sidebarPreferenceStore ?? new WorkbenchSidebarPreferenceStore();
        _api.ExternalScopeChanged += OnExternalScopeChanged;

        _navigationItems =
        [
            (TodayButton, "原生今日", "▦"),
            (TasksButton, "任务", "✓"),
            (PlannerButton, "原生日历与任务", "◷"),
            (WorkbenchButton, "工作台", "⌂"),
            (ComputerHistoryButton, "电脑记录", "▤"),
            (AppKnowledgeButton, "应用知识与分类", "◇"),
            (LocationHistoryButton, "历史位置", "◎"),
            (NotesButton, "原生笔记", "✎"),
            (FilesButton, "文件", "▧"),
            (RecycleBinButton, "统一回收站", "♲"),
            (DataCenterButton, "数据中心（Web 兼容）", "▥"),
            (DeviceCenterButton, "设备中心", "▣"),
            (StorageCacheButton, "存储与缓存", "▣"),
            (DiagnosticsButton, "导出诊断包", "⬇"),
            (StatusButton, "状态 / 账户 / 服务器", "●"),
            (WebTodayButton, "今日（Web 兼容）", "⌂"),
            (WebQuickNotesButton, "旧快速记录（Web 兼容）", "+"),
            (WebWorkbenchButton, "完整 Web 工作台（兼容）", "↗"),
        ];
        SelectNavigationItem(WorkbenchButton);

        if (!_sidebarPreferenceStore.TryReadCollapsed(out _sidebarCollapsed, out _))
        {
            _sidebarCollapsed = false;
            Logger.Warn("Workbench sidebar preference could not be read.");
        }

        _isNarrow = Width < NarrowNavigationBreakpoint;
        ApplyResponsiveLayout(Width);
        RefreshAccountState();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshAccountState();
        ApplyResponsiveLayout(ActualWidth);
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
        => ApplyWindowWidth(e.NewSize.Width);

    private void ApplyWindowWidth(double width)
    {
        var navigationHadFocus = NavigationPanel.IsKeyboardFocusWithin
            || OpenNavigationButton.IsKeyboardFocused;
        var wasNarrow = _isNarrow;
        ApplyResponsiveLayout(width);

        if (wasNarrow != _isNarrow && navigationHadFocus)
        {
            FocusVisibleNavigationControl();
        }
    }

    private void ApplyResponsiveLayout(double width)
    {
        var isNarrow = width > 0 && width < NarrowNavigationBreakpoint;
        if (isNarrow != _isNarrow)
        {
            _drawerOpen = false;
        }

        _isNarrow = isNarrow;
        if (_isNarrow)
        {
            NavigationColumn.Width = new GridLength(0);
            Grid.SetColumn(MainContent, 0);
            Grid.SetColumnSpan(MainContent, 2);
            Grid.SetColumnSpan(NavigationPanel, 2);
            NavigationPanel.Width = DrawerNavigationWidth;
            NavigationPanel.HorizontalAlignment = HorizontalAlignment.Left;
            NavigationPanel.Visibility = _drawerOpen ? Visibility.Visible : Visibility.Collapsed;
            NavigationScrim.Visibility = _drawerOpen ? Visibility.Visible : Visibility.Collapsed;
            OpenNavigationButton.Visibility = Visibility.Visible;
        }
        else
        {
            NavigationColumn.Width = new GridLength(
                _sidebarCollapsed ? CollapsedNavigationWidth : ExpandedNavigationWidth);
            Grid.SetColumn(MainContent, 1);
            Grid.SetColumnSpan(MainContent, 1);
            Grid.SetColumn(NavigationPanel, 0);
            Grid.SetColumnSpan(NavigationPanel, 1);
            NavigationPanel.Width = double.NaN;
            NavigationPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
            NavigationPanel.Visibility = Visibility.Visible;
            NavigationScrim.Visibility = Visibility.Collapsed;
            OpenNavigationButton.Visibility = Visibility.Collapsed;
        }

        UpdateNavigationPresentation();
    }

    private void UpdateNavigationPresentation()
    {
        var showLabels = _isNarrow || !_sidebarCollapsed;
        BrandTextPanel.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        WorkGroupHeader.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        InsightGroupHeader.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        CollectionGroupHeader.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        GovernanceGroupHeader.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        SystemGroupHeader.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;

        foreach (var (button, label, glyph) in _navigationItems)
        {
            button.Content = showLabels ? label : glyph;
            button.HorizontalContentAlignment = showLabels
                ? HorizontalAlignment.Left
                : HorizontalAlignment.Center;
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
        }

        var toggleLabel = _isNarrow
            ? "关闭导航"
            : _sidebarCollapsed ? "展开侧栏" : "收起侧栏";
        ToggleNavigationButton.Content = _isNarrow
            ? "×"
            : _sidebarCollapsed ? "›" : "‹";
        ToggleNavigationButton.ToolTip = toggleLabel;
        AutomationProperties.SetName(ToggleNavigationButton, toggleLabel);
        ToggleNavigationButton.HorizontalContentAlignment = HorizontalAlignment.Center;
    }

    private void OnOpenNavigation(object sender, RoutedEventArgs e)
        => OpenNavigationDrawer(ActualWidth > 0 ? ActualWidth : Width);

    private void OpenNavigationDrawer(double width)
    {
        if (width <= 0 || width >= NarrowNavigationBreakpoint)
        {
            return;
        }

        _drawerOpen = true;
        ApplyResponsiveLayout(width);
        (_selectedNavigationItem ?? TodayButton).Focus();
    }

    private void OnToggleNavigation(object sender, RoutedEventArgs e)
    {
        if (_isNarrow)
        {
            CloseNavigationDrawer(restoreFocus: true);
            return;
        }

        _sidebarCollapsed = !_sidebarCollapsed;
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : Width);
        if (!_sidebarPreferenceStore.TrySaveCollapsed(_sidebarCollapsed, out _))
        {
            Logger.Warn("Workbench sidebar preference could not be saved.");
            WorkspaceStateText.Text = "侧栏偏好未能保存在本机。";
        }
        else
        {
            WorkspaceStateText.Text = _auth.IsAuthenticated
                ? "原生入口已就绪。"
                : "原生入口仍可打开；登录后才能读取当前账户的数据。";
        }

        ToggleNavigationButton.Focus();
    }

    private void OnNavigationScrimMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseNavigationDrawer(restoreFocus: true);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = HandleNavigationKey(e.Key, Keyboard.Modifiers);
    }

    internal bool HandleNavigationKey(Key key, ModifierKeys modifiers)
    {
        if (!_isNarrow || !_drawerOpen)
        {
            return false;
        }

        if (key == Key.Escape)
        {
            CloseNavigationDrawer(restoreFocus: true);
            return true;
        }

        if (key != Key.Tab)
        {
            return false;
        }

        var focusIsInsideDrawer = NavigationPanel.IsKeyboardFocusWithin;
        var shiftIsPressed = (modifiers & ModifierKeys.Shift) != 0;
        var firstControl = ToggleNavigationButton;
        var lastControl = _navigationItems[^1].Button;
        if (shiftIsPressed
            && (!focusIsInsideDrawer || ReferenceEquals(Keyboard.FocusedElement, firstControl)))
        {
            lastControl.Focus();
            return true;
        }

        if (!shiftIsPressed
            && (!focusIsInsideDrawer || ReferenceEquals(Keyboard.FocusedElement, lastControl)))
        {
            firstControl.Focus();
            return true;
        }

        return false;
    }

    private void CloseNavigationDrawer(bool restoreFocus)
    {
        if (!_isNarrow || !_drawerOpen)
        {
            return;
        }

        _drawerOpen = false;
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : Width);
        if (restoreFocus)
        {
            OpenNavigationButton.Focus();
        }
    }

    private void FocusVisibleNavigationControl()
    {
        var target = _isNarrow
            ? OpenNavigationButton
            : _selectedNavigationItem ?? TodayButton;
        target.Focus();
    }

    private void OnNavigateToPage(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string page)
        {
            return;
        }

        SelectNavigationItem(button);
        if (_isNarrow) CloseNavigationDrawer(restoreFocus: true);

        switch (page)
        {
            case "Workbench":
                break;
            case "Today":
                App.ShowTodayWindow(this);
                break;
            case "Tasks":
                OpenPlannerPage(1);
                break;
            case "Calendar":
                OpenPlannerPage(0);
                break;
            case "Notes":
                App.ShowNotesWindow();
                break;
            case "Files":
                WindowSummoner.ShowOrActivate(OwnedWindows.OfType<NativeFilesWindow>(),
                    () => new NativeFilesWindow(_auth, _api, _transferStore) { Owner = this });
                break;
            case "RecycleBin":
                App.ShowRecycleBinWindow(this);
                break;
            case "History":
                WindowSummoner.ShowOrActivate(
                    Application.Current.Windows.OfType<ComputerHistoryWindow>(),
                    () => new ComputerHistoryWindow { Owner = this });
                break;
            case "Knowledge":
                WindowSummoner.ShowOrActivate(
                    Application.Current.Windows.OfType<AppKnowledgeWindow>(),
                    () => new AppKnowledgeWindow { Owner = this });
                break;
            case "LocationHistory":
                WindowSummoner.ShowOrActivate(OwnedWindows.OfType<NativeLocationHistoryWindow>(),
                    () => new NativeLocationHistoryWindow(_auth, _api) { Owner = this });
                break;
            case "Diagnostics":
                WindowSummoner.ShowOrActivate(
                    Application.Current.Windows.OfType<DiagnosticExportWindow>(),
                    () => new DiagnosticExportWindow(_auth, _api) { Owner = this });
                break;
            case "StorageCache":
                WindowSummoner.ShowOrActivate(
                    Application.Current.Windows.OfType<StorageCacheWindow>(),
                    () => new StorageCacheWindow { Owner = this });
                break;
            case "Devices":
                WindowSummoner.ShowOrActivate(
                    Application.Current.Windows.OfType<DeviceCenterWindow>(),
                    () => new DeviceCenterWindow { Owner = this });
                break;
            case "DataCenter":
                WebCompatibilityLinks.Open(_api.CurrentBaseUrl, "/data-center");
                break;
            case "Status":
                WindowSummoner.ShowOrActivate(
                    Application.Current.Windows.OfType<StatusWindow>(),
                    () => new StatusWindow());
                break;
            case "WebToday":
                WebCompatibilityLinks.Open(_api.CurrentBaseUrl, "/today");
                break;
            case "WebQuickNotes":
                WebCompatibilityLinks.Open(_api.CurrentBaseUrl, "/quick-notes");
                break;
            case "WebWorkbench":
                WebCompatibilityLinks.Open(_api.CurrentBaseUrl, "/");
                break;
            default:
                return;
        }
    }

    private void SelectNavigationItem(Button button)
    {
        if (_selectedNavigationItem is not null)
        {
            _selectedNavigationItem.ClearValue(BackgroundProperty);
            _selectedNavigationItem.ClearValue(ForegroundProperty);
            _selectedNavigationItem.ClearValue(BorderBrushProperty);
        }

        _selectedNavigationItem = button;
        button.Background = (System.Windows.Media.Brush)FindResource("PimPrimaryBrush");
        button.Foreground = System.Windows.Media.Brushes.White;
        button.BorderBrush = (System.Windows.Media.Brush)FindResource("PimPrimaryBrush");
        SelectedPageText.Text = _navigationItems
            .First(item => ReferenceEquals(item.Button, button)).Label;
    }

    private void OpenPlannerPage(int selectedTab)
    {
        App.ShowPlannerWindow(this);
        var planner = Application.Current.Windows.OfType<NativePlannerWindow>()
            .FirstOrDefault(App.InCurrentWorkspace);
        if (planner is not null)
        {
            planner.PlannerTabs.SelectedIndex = selectedTab;
        }
    }

    private void RefreshAccountState()
    {
        AccountStateText.Text = _auth.IsAuthenticated
            ? $"账户状态：{_auth.CurrentUsername} 已登录"
            : "账户状态：未登录";
        ServerStateText.Text = $"服务器：{_api.CurrentBaseUrl}";
        WorkspaceStateText.Text = _auth.IsAuthenticated
            ? "原生入口已就绪。"
            : "原生入口仍可打开；登录后才能读取当前账户的数据。";
    }

    private void OnExternalScopeChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke((Action)RefreshAccountState);
            return;
        }

        RefreshAccountState();
    }

    private void OnClosed(object? sender, EventArgs e)
        => _api.ExternalScopeChanged -= OnExternalScopeChanged;
}
