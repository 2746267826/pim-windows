using System.IO;
using System.Text.Json;
using System.Windows.Media;
using DrawingColor = System.Drawing.Color;
using Forms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;
using WpfColor = System.Windows.Media.Color;
using Pim.Client.App;
using Xunit;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class AppearanceThemeTests(WpfApplicationFixture wpf)
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unsupported")]
    public void MissingOrInvalidPreferenceDefaultsToSystem(string? value)
    {
        Assert.Equal(
            AppearancePreference.System,
            AppearancePreferenceValues.Parse(value));
    }

    [Fact]
    public void OlderConfigWithoutAppearanceFieldKeepsSystemDefault()
    {
        var config = JsonSerializer.Deserialize<DaemonConfig>("{}");

        Assert.NotNull(config);
        Assert.Equal("System", config!.AppearancePreference);
    }

    [Fact]
    public void DarkPreferenceUsesPureBlackSurfacesAndPersistsLocally()
    {
        wpf.Run(() =>
        {
            var store = new MemoryAppearanceStore();
            using var theme = CreateTheme(store, systemIsDark: false);
            try
            {
                theme.Initialize();
                Assert.Equal(
                    WpfColor.FromRgb(0x64, 0x74, 0x8B),
                    Brush("PimMutedTextBrush").Color);

                var result = theme.TrySetPreference(AppearancePreference.Dark);

                Assert.True(result.Saved);
                Assert.Equal(AppearancePreference.Dark, store.SavedPreference);
                Assert.Equal(AppearanceMode.Dark, theme.EffectiveMode);
                Assert.Equal(Colors.Black, Brush("PimSurfaceBrush").Color);
                Assert.Equal(Colors.Black, Brush("PimMutedSurfaceBrush").Color);
                Assert.Equal(
                    WpfColor.FromRgb(0xF8, 0xFA, 0xFC),
                    Brush("PimTextBrush").Color);
                Assert.Equal(
                    WpfColor.FromRgb(0x94, 0xA3, 0xB8),
                    Brush("PimMutedTextBrush").Color);
            }
            finally
            {
                theme.TrySetPreference(AppearancePreference.Light);
            }
        });
    }

    [Fact]
    public void ThemeSwitchMutatesSharedSurfaceBrushWithoutReplacingIt()
    {
        wpf.Run(() =>
        {
            var surfaceBrush = Brush("PimSurfaceBrush");
            var store = new MemoryAppearanceStore();
            using var theme = CreateTheme(store, systemIsDark: false);
            try
            {
                theme.Initialize();
                theme.TrySetPreference(AppearancePreference.Dark);

                Assert.Same(surfaceBrush, Brush("PimSurfaceBrush"));
                Assert.Equal(Colors.Black, surfaceBrush.Color);
            }
            finally
            {
                theme.TrySetPreference(AppearancePreference.Light);
            }
        });
    }

    [Fact]
    public void SystemPreferenceFollowsSystemChangesAndManualPreferenceIgnoresThem()
    {
        wpf.Run(() =>
        {
            var systemIsDark = false;
            var store = new MemoryAppearanceStore();
            using var theme = CreateTheme(store, () => systemIsDark);
            try
            {
                theme.Initialize();
                Assert.Equal(AppearanceMode.Light, theme.EffectiveMode);
                systemIsDark = true;
                theme.RefreshSystemAppearance();
                Assert.Equal(AppearanceMode.Dark, theme.EffectiveMode);
                Assert.Equal(0, store.SaveCount);

                theme.TrySetPreference(AppearancePreference.Light);
                systemIsDark = false;
                theme.RefreshSystemAppearance();
                Assert.Equal(AppearanceMode.Light, theme.EffectiveMode);
                systemIsDark = true;
                theme.RefreshSystemAppearance();
                Assert.Equal(AppearanceMode.Light, theme.EffectiveMode);
            }
            finally
            {
                theme.TrySetPreference(AppearancePreference.Light);
            }
        });
    }

    [Fact]
    public void SaveFailureKeepsAppliedThemeAndExposesRetryReason()
    {
        wpf.Run(() =>
        {
            var store = new MemoryAppearanceStore { FailSave = true };
            var warnings = new List<string>();
            using var theme = new AppearanceThemeService(
                WpfApplication.Current,
                store,
                () => false,
                warnings.Add);
            try
            {
                theme.Initialize();
                var failed = theme.TrySetPreference(AppearancePreference.Dark);

                Assert.False(failed.Saved);
                Assert.Equal("synthetic config write failure", failed.Error);
                Assert.Equal(AppearancePreference.Dark, theme.Preference);
                Assert.Equal(AppearanceMode.Dark, theme.EffectiveMode);
                Assert.Equal(Colors.Black, Brush("PimSurfaceBrush").Color);
                Assert.Contains(
                    warnings,
                    warning => warning.Contains("synthetic config write failure", StringComparison.Ordinal));

                store.FailSave = false;
                var retried = theme.TrySetPreference(AppearancePreference.Dark);

                Assert.True(retried.Saved);
                Assert.Equal(AppearancePreference.Dark, store.SavedPreference);
            }
            finally
            {
                theme.TrySetPreference(AppearancePreference.Light);
            }
        });
    }

    [Fact]
    public void SettingsPageExposesAppearanceChoicesAndRetryAction()
    {
        var xaml = File.ReadAllText(RepoPath(
            "src", "client-windows", "Pim.Client.App", "StatusWindow.xaml"));

        Assert.Contains("跟随系统", xaml);
        Assert.Contains("Tag=\"System\"", xaml);
        Assert.Contains("Tag=\"Light\"", xaml);
        Assert.Contains("Tag=\"Dark\"", xaml);
        Assert.Contains("重试保存", xaml);
        Assert.Contains("纯黑表面", xaml);
    }

    [Fact]
    public void TrayRecordingMenuUsesTheSelectedSurfaceAndStateColors()
    {
        using var menu = new Forms.ContextMenuStrip();
        var enabled = menu.Items.Add("录音操作");
        var disabled = menu.Items.Add("录音状态");
        disabled.Enabled = false;

        TrayIcon.ApplyContextMenuTheme(menu, AppearanceMode.Dark);

        Assert.Equal(DrawingColor.Black, menu.BackColor);
        Assert.Equal(DrawingColor.FromArgb(0xF8, 0xFA, 0xFC), menu.ForeColor);
        Assert.Equal(DrawingColor.FromArgb(0xF8, 0xFA, 0xFC), enabled.ForeColor);
        Assert.Equal(DrawingColor.FromArgb(0x64, 0x74, 0x8B), disabled.ForeColor);

        TrayIcon.ApplyContextMenuTheme(menu, AppearanceMode.Light);
        Assert.Equal(DrawingColor.White, menu.BackColor);
        Assert.Equal(DrawingColor.FromArgb(0x0F, 0x17, 0x2A), menu.ForeColor);
    }

    private static AppearanceThemeService CreateTheme(
        MemoryAppearanceStore store,
        bool systemIsDark)
        => CreateTheme(store, () => systemIsDark);

    private static AppearanceThemeService CreateTheme(
        MemoryAppearanceStore store,
        Func<bool> systemDarkReader)
        => new(WpfApplication.Current, store, systemDarkReader);

    private static SolidColorBrush Brush(string key)
        => Assert.IsType<SolidColorBrush>(WpfApplication.Current.FindResource(key));

    private static string RepoPath(params string[] parts)
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var candidate = Path.Combine(new[] { current }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = Directory.GetParent(current)?.FullName;
        }

        throw new FileNotFoundException(Path.Combine(parts));
    }

    private sealed class MemoryAppearanceStore : IAppearancePreferenceStore
    {
        public AppearancePreference SavedPreference { get; private set; } = AppearancePreference.System;

        public bool FailSave { get; set; }

        public int SaveCount { get; private set; }

        public AppearancePreference Load() => SavedPreference;

        public bool TrySave(AppearancePreference preference, out string? error)
        {
            SaveCount++;
            if (FailSave)
            {
                error = "synthetic config write failure";
                return false;
            }

            SavedPreference = preference;
            error = null;
            return true;
        }
    }
}
