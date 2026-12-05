using System.Threading;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App.Services;
using Pim.Client.Core;
using Pim.Client.Core.Services;

namespace Pim.Client.App;

/// <summary>
/// L09 首启与 L08 账号/服务器设置共用的原生窗口：
/// 未配置服务器时先显示“连接并继续”，保存目标并用匿名 API operation 验证后进入登录。
/// 登录表单支持用户名或邮箱、密码、显示密码；不提供注册或建号入口。
/// </summary>
public partial class LoginWindow : Window
{
    private readonly AuthService _authService;
    private readonly ServerConnectionCoordinator _coordinator;
    private readonly bool _dialogMode;
    private readonly CancellationTokenSource _closed = new();
    private bool _isClosed;
    private bool _operationRunning;
    private Task _activeOperation = Task.CompletedTask;

    public event Action? LoginSucceeded;

    public LoginWindow()
        : this(startAtServerPage: false)
    {
    }

    public LoginWindow(bool startAtServerPage)
        : this(
            App.Services.GetRequiredService<AuthService>(),
            new DaemonAccountPreferencesStore(),
            () => new ApiClient(),
            startAtServerPage,
            dialogMode: true)
    {
    }

    internal LoginWindow(
        AuthService authService,
        IAccountPreferencesStore preferences,
        Func<ApiClient> probeClientFactory,
        bool startAtServerPage,
        bool dialogMode)
    {
        InitializeComponent();

        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _coordinator = new ServerConnectionCoordinator(
            authService,
            preferences,
            probeClientFactory,
            Logger.Info);
        _dialogMode = dialogMode;

        ServerUrlBox.Text = _coordinator.CommittedServerUrl ?? ClientDefaults.DefaultServerUrl;
        Closed += (_, _) =>
        {
            _isClosed = true;
            _closed.Cancel();
        };

        if (startAtServerPage || _coordinator.NeedsServerConfiguration)
        {
            ShowServerPage();
        }
        else
        {
            ShowLoginPage();
        }
    }

    internal Task ActiveOperation => _activeOperation;

    internal bool ServerPageVisible => ServerPanel.Visibility == Visibility.Visible;

    internal bool LoginPageVisible => LoginPanel.Visibility == Visibility.Visible;

    private void ShowServerPage()
    {
        ServerPanel.Visibility = Visibility.Visible;
        LoginPanel.Visibility = Visibility.Collapsed;
        ServerErrorText.Visibility = Visibility.Collapsed;
        ServerStatusText.Visibility = Visibility.Collapsed;
        ServerStatusText.Text = string.Empty;
        if (string.IsNullOrWhiteSpace(ServerUrlBox.Text))
        {
            ServerUrlBox.Text = ClientDefaults.DefaultServerUrl;
        }

        ServerUrlBox.Focus();
        ServerUrlBox.SelectAll();
    }

    private void ShowLoginPage()
    {
        var server = _coordinator.CommittedServerUrl;
        if (server is null || !_coordinator.IsTargetVerified)
        {
            ShowServerPage();
            return;
        }

        ServerPanel.Visibility = Visibility.Collapsed;
        LoginPanel.Visibility = Visibility.Visible;
        LoginHeaderText.Text = _authService.IsAuthenticated ? "重新登录 PIM" : "登录 PIM";
        ServerSummaryText.Text = $"服务器：{server}";
        UsernameBox.Text = _authService.CurrentUsername
            ?? _coordinator.LastUsername
            ?? UsernameBox.Text;
        PasswordBox.Clear();
        PasswordVisibleBox.Clear();
        ShowPasswordCheckBox.IsChecked = false;
        ApplyPasswordVisibility(showPassword: false);
        ErrorText.Visibility = Visibility.Collapsed;
        UsernameBox.Focus();
    }

    private async void OnConnectAndContinue(object sender, RoutedEventArgs e)
    {
        if (_operationRunning || _isClosed)
        {
            return;
        }

        var operation = ConnectAndContinueCoreAsync();
        _activeOperation = operation;
        await operation;
    }

    private async Task ConnectAndContinueCoreAsync()
    {
        _operationRunning = true;
        ConnectButton.IsEnabled = false;
        ConnectButton.Content = "连接中...";
        ServerErrorText.Visibility = Visibility.Collapsed;
        ServerStatusText.Visibility = Visibility.Collapsed;

        try
        {
            var result = await _coordinator
                .ConnectAndContinueAsync(ServerUrlBox.Text, _closed.Token);
            if (_isClosed)
            {
                return;
            }

            if (!result.Success)
            {
                ServerErrorText.Text = result.ErrorMessage ?? "连接失败";
                ServerErrorText.Visibility = Visibility.Visible;
                return;
            }

            ServerStatusText.Text = string.IsNullOrWhiteSpace(result.ServerVersion)
                ? "服务器连接成功"
                : $"服务器连接成功：PIM {result.ServerVersion}";
            ServerStatusText.Visibility = Visibility.Visible;
            ShowLoginPage();
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
        }
        finally
        {
            if (!_isClosed)
            {
                _operationRunning = false;
                ConnectButton.IsEnabled = true;
                ConnectButton.Content = "连接并继续";
            }
        }
    }

    private async void OnLogin(object sender, RoutedEventArgs e)
    {
        if (_operationRunning || _isClosed)
        {
            return;
        }

        var operation = LoginCoreAsync();
        _activeOperation = operation;
        await operation;
    }

    private async Task LoginCoreAsync()
    {
        _operationRunning = true;
        LoginButton.IsEnabled = false;
        LoginButton.Content = "登录中...";
        ErrorText.Visibility = Visibility.Collapsed;

        try
        {
            var password = ShowPasswordCheckBox.IsChecked == true
                ? PasswordVisibleBox.Text
                : PasswordBox.Password;
            var result = await _coordinator
                .LoginAsync(UsernameBox.Text, password, _closed.Token);
            if (_isClosed)
            {
                return;
            }

            if (!result.Success)
            {
                ErrorText.Text = result.ErrorMessage ?? "登录失败";
                ErrorText.Visibility = Visibility.Visible;
                return;
            }

            LoginSucceeded?.Invoke();
            // L09：登录成功后直接进入既有的“今日”窗口；ShowTodayWindow 会复用已开窗口。
            App.ShowTodayWindow();
            if (_dialogMode)
            {
                DialogResult = true;
                Close();
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
        }
        finally
        {
            if (!_isClosed)
            {
                _operationRunning = false;
                LoginButton.IsEnabled = true;
                LoginButton.Content = "登录";
            }
        }
    }

    private void OnShowPasswordChanged(object sender, RoutedEventArgs e)
    {
        var showPassword = ShowPasswordCheckBox.IsChecked == true;
        if (showPassword)
        {
            PasswordVisibleBox.Text = PasswordBox.Password;
        }
        else
        {
            PasswordBox.Password = PasswordVisibleBox.Text;
        }

        ApplyPasswordVisibility(showPassword);
        if (showPassword)
        {
            PasswordVisibleBox.Focus();
            PasswordVisibleBox.CaretIndex = PasswordVisibleBox.Text.Length;
        }
        else
        {
            PasswordBox.Focus();
        }
    }

    private void ApplyPasswordVisibility(bool showPassword)
    {
        PasswordBox.Visibility = showPassword ? Visibility.Collapsed : Visibility.Visible;
        PasswordVisibleBox.Visibility = showPassword ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnChangeServer(object sender, RoutedEventArgs e)
    {
        ServerUrlBox.Text = _coordinator.CommittedServerUrl ?? ServerUrlBox.Text;
        ShowServerPage();
    }

    private void OnServerCancel(object sender, RoutedEventArgs e)
    {
        if (_coordinator.IsTargetVerified)
        {
            ShowLoginPage();
            return;
        }

        CloseWithResult(false);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => CloseWithResult(false);

    private void CloseWithResult(bool result)
    {
        if (_dialogMode)
        {
            DialogResult = result;
        }

        Close();
    }
}
