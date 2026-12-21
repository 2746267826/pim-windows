using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using System.Windows.Threading;
using Microsoft.Win32;
using Pim.Client.App.Services;

namespace Pim.Client.App;

internal enum AppearancePreference
{
    System,
    Light,
    Dark,
}

internal enum AppearanceMode
{
    Light,
    Dark,
}

internal readonly record struct AppearanceChangeResult(bool Saved, string? Error);

internal sealed record AppearanceThemeChangedEventArgs(
    AppearancePreference Preference,
    AppearanceMode EffectiveMode);

internal interface IAppearancePreferenceStore
{
    AppearancePreference Load();

    bool TrySave(AppearancePreference preference, out string? error);
}

internal sealed class DaemonAppearancePreferenceStore : IAppearancePreferenceStore
{
    private readonly DaemonAccountPreferencesStore _store = new();

    public AppearancePreference Load()
        => AppearancePreferenceValues.Parse(_store.ReadAppearancePreference());

    public bool TrySave(AppearancePreference preference, out string? error)
        => _store.TrySaveAppearancePreference(preference, out error);
}

internal static class AppearancePreferenceValues
{
    public static AppearancePreference Parse(string? value)
    {
        if (Enum.TryParse<AppearancePreference>(value, ignoreCase: true, out var preference)
            && Enum.IsDefined(preference))
        {
            return preference;
        }

        return AppearancePreference.System;
    }

    public static string ToStorageValue(AppearancePreference preference)
        => preference switch
        {
            AppearancePreference.Light => nameof(AppearancePreference.Light),
            AppearancePreference.Dark => nameof(AppearancePreference.Dark),
            _ => nameof(AppearancePreference.System),
        };

    public static string ToDisplayName(AppearancePreference preference)
        => preference switch
        {
            AppearancePreference.Light => "浅色",
            AppearancePreference.Dark => "深色",
            _ => "跟随系统",
        };

    public static string ToDisplayName(AppearanceMode mode)
        => mode == AppearanceMode.Dark ? "深色" : "浅色";
}

internal sealed class AppearanceThemeService : IDisposable
{
    private const string PersonalizeRegistryPath =
        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int LegacyDwmwaUseImmersiveDarkMode = 19;

    private readonly Application _application;
    private readonly IAppearancePreferenceStore _preferenceStore;
    private readonly Func<bool> _systemDarkReader;
    private readonly Action<string> _warningLogger;
    private bool _initialized;
    private bool _disposed;
    private bool _systemIsDark;

    private readonly record struct ThemeToken(
        string ColorKey,
        string BrushKey,
        Color Light,
        Color Dark);

    private static readonly ThemeToken[] Tokens =
    [
        new("PimPrimaryColor", "PimPrimaryBrush",
            Color.FromRgb(0x25, 0x63, 0xEB), Color.FromRgb(0x25, 0x63, 0xEB)),
        new("PimPrimaryHoverColor", "PimPrimaryHoverBrush",
            Color.FromRgb(0x1D, 0x4E, 0xD8), Color.FromRgb(0x3B, 0x82, 0xF6)),
        new("PimActivityColor", "PimActivityBrush",
            Color.FromRgb(0x14, 0xB8, 0xA6), Color.FromRgb(0x2D, 0xD4, 0xBF)),
        new("PimWarningColor", "PimWarningBrush",
            Color.FromRgb(0xF5, 0x9E, 0x0B), Color.FromRgb(0xFB, 0xBF, 0x24)),
        new("PimDangerColor", "PimDangerBrush",
            Color.FromRgb(0xEF, 0x44, 0x44), Color.FromRgb(0xF8, 0x71, 0x71)),
        new("PimTextColor", "PimTextBrush",
            Color.FromRgb(0x0F, 0x17, 0x2A), Color.FromRgb(0xF8, 0xFA, 0xFC)),
        new("PimMutedTextColor", "PimMutedTextBrush",
            Color.FromRgb(0x64, 0x74, 0x8B), Color.FromRgb(0x94, 0xA3, 0xB8)),
        new("PimSurfaceColor", "PimSurfaceBrush", Colors.White, Colors.Black),
        new("PimMutedSurfaceColor", "PimMutedSurfaceBrush",
            Color.FromRgb(0xF8, 0xFA, 0xFC), Colors.Black),
        new("PimBorderColor", "PimBorderBrush",
            Color.FromRgb(0xDF, 0xE7, 0xF1), Color.FromRgb(0x33, 0x41, 0x55)),
        new("PimFocusColor", "PimFocusBrush",
            Color.FromRgb(0x25, 0x63, 0xEB), Color.FromRgb(0x60, 0xA5, 0xFA)),
        new("PimDisabledTextColor", "PimDisabledTextBrush",
            Color.FromRgb(0x94, 0xA3, 0xB8), Color.FromRgb(0x64, 0x74, 0x8B)),
        new("PimLoginErrorColor", "PimLoginErrorBrush",
            Color.FromRgb(0xC6, 0x28, 0x28), Color.FromRgb(0xF8, 0x71, 0x71)),
        new("PimLoginSuccessColor", "PimLoginSuccessBrush",
            Color.FromRgb(0x2E, 0x7D, 0x32), Color.FromRgb(0x4A, 0xDE, 0x80)),
    ];

    public AppearanceThemeService(Application application)
        : this(
            application,
            new DaemonAppearancePreferenceStore(),
            ReadWindowsSystemDark,
            message =>
            {
                try
                {
                    Logger.Warn(message);
                }
                catch
                {
                }
            })
    {
    }

    internal AppearanceThemeService(
        Application application,
        IAppearancePreferenceStore preferenceStore,
        Func<bool> systemDarkReader,
        Action<string>? warningLogger = null)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _preferenceStore = preferenceStore ?? throw new ArgumentNullException(nameof(preferenceStore));
        _systemDarkReader = systemDarkReader ?? throw new ArgumentNullException(nameof(systemDarkReader));
        _warningLogger = warningLogger ?? (_ => { });
    }

    public AppearancePreference Preference { get; private set; } = AppearancePreference.System;

    public AppearanceMode EffectiveMode
        => Preference == AppearancePreference.Dark
            || (Preference == AppearancePreference.System && _systemIsDark)
            ? AppearanceMode.Dark
            : AppearanceMode.Light;

    public event EventHandler<AppearanceThemeChangedEventArgs>? Changed;

    public void Initialize()
    {
        if (_initialized || _disposed)
        {
            return;
        }

        try
        {
            Preference = _preferenceStore.Load();
        }
        catch (Exception ex)
        {
            Preference = AppearancePreference.System;
            LogWarning($"外观偏好读取失败，已使用跟随系统：{ex.Message}");
        }

        _systemIsDark = ReadSystemDarkSafely();
        ApplyTheme();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _initialized = true;
    }

    public AppearanceChangeResult TrySetPreference(AppearancePreference preference)
    {
        if (!_initialized)
        {
            Initialize();
        }

        if (_disposed)
        {
            return new AppearanceChangeResult(false, "外观服务已关闭");
        }

        if (!Enum.IsDefined(preference))
        {
            preference = AppearancePreference.System;
        }

        Preference = preference;
        if (preference == AppearancePreference.System)
        {
            _systemIsDark = ReadSystemDarkSafely();
        }

        // 显示效果先应用。即使配置文件暂时不可写，也要保留用户当前选择并允许重试。
        ApplyTheme();

        try
        {
            if (_preferenceStore.TrySave(preference, out var error))
            {
                return new AppearanceChangeResult(true, null);
            }

            var detail = string.IsNullOrWhiteSpace(error) ? "未知原因" : error;
            LogWarning($"外观偏好保存失败：{detail}");
            return new AppearanceChangeResult(false, detail);
        }
        catch (Exception ex)
        {
            LogWarning($"外观偏好保存失败：{ex.Message}");
            return new AppearanceChangeResult(false, ex.Message);
        }
    }

    internal void RefreshSystemAppearance(bool? isDarkOverride = null)
    {
        if (_disposed || Preference != AppearancePreference.System)
        {
            return;
        }

        _systemIsDark = isDarkOverride ?? ReadSystemDarkSafely();
        ApplyTheme();
    }

    internal void ApplyWindowChrome(Window window)
    {
        if (_disposed || !window.IsLoaded)
        {
            return;
        }

        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var useDarkMode = EffectiveMode == AppearanceMode.Dark ? 1 : 0;
            var result = DwmSetWindowAttribute(
                handle,
                DwmwaUseImmersiveDarkMode,
                ref useDarkMode,
                sizeof(int));
            if (result != 0)
            {
                _ = DwmSetWindowAttribute(
                    handle,
                    LegacyDwmwaUseImmersiveDarkMode,
                    ref useDarkMode,
                    sizeof(int));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            LogWarning($"Windows 标题栏外观不可用：{ex.Message}");
        }
        catch (Exception ex)
        {
            LogWarning($"Windows 标题栏外观应用失败：{ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _disposed = true;
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (!_initialized || _disposed || Preference != AppearancePreference.System)
        {
            return;
        }

        try
        {
            _application.Dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                new Action(() => RefreshSystemAppearance()));
        }
        catch (InvalidOperationException)
        {
            // The dispatcher may already be shutting down. The saved preference remains intact.
        }
    }

    private bool ReadSystemDarkSafely()
    {
        try
        {
            return _systemDarkReader();
        }
        catch (Exception ex)
        {
            LogWarning($"系统外观读取失败，已按浅色应用：{ex.Message}");
            return false;
        }
    }

    private void ApplyTheme()
    {
        var dark = EffectiveMode == AppearanceMode.Dark;
        foreach (var token in Tokens)
        {
            var color = dark ? token.Dark : token.Light;
            var colorOwner = FindResourceOwner(_application.Resources, token.ColorKey)
                ?? _application.Resources;
            colorOwner[token.ColorKey] = color;

            var brush = FindResourceValue(_application.Resources, token.BrushKey) as SolidColorBrush;
            if (brush is null)
            {
                var brushOwner = FindResourceOwner(_application.Resources, token.BrushKey)
                    ?? _application.Resources;
                brushOwner[token.BrushKey] = new SolidColorBrush(color);
            }
            else if (brush.IsFrozen)
            {
                var replacement = brush.Clone();
                replacement.Color = color;
                var brushOwner = FindResourceOwner(_application.Resources, token.BrushKey)
                    ?? _application.Resources;
                brushOwner[token.BrushKey] = replacement;
            }
            else
            {
                brush.Color = color;
            }
        }

        foreach (Window window in _application.Windows)
        {
            ApplyWindowChrome(window);
        }

        try
        {
            Changed?.Invoke(
                this,
                new AppearanceThemeChangedEventArgs(Preference, EffectiveMode));
        }
        catch (Exception ex)
        {
            LogWarning($"外观变更通知失败：{ex.Message}");
        }
    }

    private void LogWarning(string message)
    {
        try
        {
            _warningLogger(message);
        }
        catch
        {
        }
    }

    private static ResourceDictionary? FindResourceOwner(ResourceDictionary resources, object key)
    {
        if (resources.Contains(key))
        {
            return resources;
        }

        for (var index = resources.MergedDictionaries.Count - 1; index >= 0; index--)
        {
            var owner = FindResourceOwner(resources.MergedDictionaries[index], key);
            if (owner is not null)
            {
                return owner;
            }
        }

        return null;
    }

    private static object? FindResourceValue(ResourceDictionary resources, object key)
    {
        var owner = FindResourceOwner(resources, key);
        return owner?[key];
    }

    private static bool ReadWindowsSystemDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeRegistryPath);
        var appsUseLightTheme = key?.GetValue("AppsUseLightTheme");
        if (appsUseLightTheme is int appsLight)
        {
            return appsLight == 0;
        }

        var systemUsesLightTheme = key?.GetValue("SystemUsesLightTheme");
        return systemUsesLightTheme is int systemLight && systemLight == 0;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attribute,
        ref int value,
        int valueSize);
}
