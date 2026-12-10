using System.Windows;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Pim.Client.Core.Services;
using Forms = System.Windows.Forms;

namespace Pim.Client.App;

internal static class WindowSummoner
{
    private static readonly ConditionalWeakTable<NativeWorkbenchWindow, TrayVisibility> Workbenches = new();

    internal static TWindow ShowOrActivate<TWindow>(
        IEnumerable<TWindow> windows,
        Func<TWindow> factory)
        where TWindow : Window
    {
        var existing = windows.FirstOrDefault(App.InCurrentWorkspace);
        if (existing is not null)
        {
            BringToFront(existing);
            return existing;
        }

        var created = factory() ?? throw new InvalidOperationException("窗口工厂未返回窗口。");
        created.Show();
        if (created is NativeWorkbenchWindow workbench)
            Workbenches.GetValue(workbench, main => new TrayVisibility(main));
        BringToFront(created);
        return created;
    }

    internal static void BringToFront(Window window)
    {
        if (!window.IsVisible)
        {
            window.Show();
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        EnsureVisibleOnScreen(window);
        window.Activate();
        if (window is NativeWorkbenchWindow workbench && Workbenches.TryGetValue(workbench, out var state))
            state.Restore();
    }

    private sealed class TrayVisibility
    {
        private readonly NativeWorkbenchWindow _main;
        private Window[] _hidden = [];
        private Window? _active;
        private bool _saving;

        internal TrayVisibility(NativeWorkbenchWindow main)
        {
            _main = main;
            var source = (HwndSource)PresentationSource.FromVisual(main);
            source.AddHook(OnSystemCommand);
            main.Closed += (_, _) => source.RemoveHook(OnSystemCommand);
        }

        private IntPtr OnSystemCommand(IntPtr handle, int message, IntPtr command, IntPtr data, ref bool handled)
        {
            if (message == 0x0112 && (command.ToInt64() & 0xfff0) == 0xf060)
            {
                handled = true;
                if (!_saving && _main.IsEnabled && _main.IsVisible) _ = HideAsync();
            }
            return IntPtr.Zero;
        }

        private async Task HideAsync()
        {
            _saving = true;
            try
            {
                var pages = (Application.Current is App app ? app.WorkspacePages(_main)
                    : _main.OwnedWindows.Cast<Window>().Where(window => window.IsVisible)).ToArray();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                foreach (var notes in pages.OfType<NativeNotesWindow>())
                    await notes.PrepareDraftForExitAsync(timeout.Token);
                if (!_main.IsVisible || Application.Current.Dispatcher.HasShutdownStarted) return;
                _active = pages.FirstOrDefault(window => window.IsActive);
                _hidden = pages.Where(window => window.IsVisible).ToArray();
                foreach (var page in _hidden) page.Hide();
                _main.Hide();
            }
            catch (Exception error)
            {
                MessageBox.Show(_main, $"未隐藏工作区：{error.Message}", "PIM", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _saving = false;
            }
        }

        internal void Restore()
        {
            if (_hidden.Length == 0) return;
            var pages = _hidden;
            _hidden = [];
            var live = Application.Current.Windows.Cast<Window>().ToHashSet();
            foreach (var page in pages)
                if (live.Contains(page) && App.InCurrentWorkspace(page) && !page.IsVisible) page.Show();
            if (_active is { IsVisible: true } active && live.Contains(active))
            {
                active.Activate();
                if (FocusManager.GetFocusedElement(active) is { } focused) Keyboard.Focus(focused);
            }
            _active = null;
        }
    }

    internal static void EnsureVisibleOnScreen(Window window)
    {
        if (double.IsNaN(window.Left)
            || double.IsNaN(window.Top)
            || double.IsNaN(window.Width)
            || double.IsNaN(window.Height)
            || window.Width <= 0
            || window.Height <= 0)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(window);
        var workAreas = Forms.Screen.AllScreens
            .Select(screen => new WindowRectangle(
                screen.WorkingArea.X / dpi.DpiScaleX,
                screen.WorkingArea.Y / dpi.DpiScaleY,
                screen.WorkingArea.Width / dpi.DpiScaleX,
                screen.WorkingArea.Height / dpi.DpiScaleY))
            .ToArray();
        if (workAreas.Length == 0)
        {
            return;
        }

        var current = new WindowRectangle(window.Left, window.Top, window.Width, window.Height);
        var visible = WindowPlacement.EnsureVisible(current, workAreas);
        if (visible == current)
        {
            return;
        }

        var wasMaximized = window.WindowState == WindowState.Maximized;
        if (wasMaximized)
        {
            var restore = window.RestoreBounds;
            if (restore.IsEmpty || restore.Width <= 0 || restore.Height <= 0)
            {
                return;
            }

            visible = WindowPlacement.EnsureVisible(
                new WindowRectangle(restore.X, restore.Y, restore.Width, restore.Height),
                workAreas);
            window.WindowState = WindowState.Normal;
        }

        window.Left = visible.X;
        window.Top = visible.Y;
        window.Width = visible.Width;
        window.Height = visible.Height;
        if (wasMaximized)
        {
            window.WindowState = WindowState.Maximized;
        }
    }
}
