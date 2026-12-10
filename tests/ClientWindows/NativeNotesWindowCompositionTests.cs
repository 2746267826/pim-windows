using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Border = System.Windows.Controls.Border;
using Button = System.Windows.Controls.Button;
using Expander = System.Windows.Controls.Expander;
using Point = System.Windows.Point;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using WrapPanel = System.Windows.Controls.WrapPanel;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNotesWindowCompositionTests(WpfApplicationFixture wpf)
{
    /// <summary>
    /// Uses the daemon's real <see cref="Startup.ConfigureServices"/> graph so a
    /// missing production registration fails here instead of only in the app.
    /// </summary>
    [Fact]
    public async Task RealStartupGraphCanOpenTheNotesWindow()
    {
        var provider = Startup.ConfigureServices();
        await using var asyncDisposable = Assert.IsAssignableFrom<IAsyncDisposable>(provider);
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                Assert.NotNull(provider.GetRequiredService<ApiClient>());
                Assert.NotNull(provider.GetRequiredService<LocalNoteStore>());
                Assert.NotNull(provider.GetRequiredService<CloudNoteMaterialService>());
                Assert.NotNull(provider.GetRequiredService<WindowsRecordingService>());

                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    Assert.True(window.IsLoaded);
                    await window.AwaitInitializationForTestAsync();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    var list = Assert.IsType<System.Windows.Controls.ListBox>(
                        window.FindName("NotesList"));
                    Assert.NotNull(list);
                    var searchButton = Assert.IsType<System.Windows.Controls.Button>(
                        window.FindName("ServerSearchButton"));
                    Assert.True(searchButton.IsEnabled);

                    var library = Assert.IsType<Border>(window.FindName("NoteLibraryPanel"));
                    var libraryToggle = Assert.IsType<Button>(window.FindName("LibraryToggleButton"));
                    var libraryClicks = 0;
                    var stableTicks = 0;
                    for (var attempt = 0; attempt < 200; attempt++)
                    {
                        await window.Dispatcher.InvokeAsync(
                            () => { },
                            DispatcherPriority.ApplicationIdle);
                        if (library.Visibility != Visibility.Visible)
                        {
                            libraryToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            libraryClicks++;
                        }
                        window.UpdateLayout();
                        stableTicks = library.IsVisible ? stableTicks + 1 : 0;
                        if (stableTicks >= 60)
                        {
                            break;
                        }

                        await Task.Delay(50);
                    }
                    Assert.True(
                        library.IsVisible && stableTicks >= 60,
                        $"显示笔记列表：window={window.IsVisible}/{window.Visibility} "
                        + $"library={library.IsVisible}/{library.Visibility} "
                        + $"clicks={libraryClicks} stable={stableTicks} "
                        + $"size={window.ActualWidth}x{window.ActualHeight}");
                    var expander = Assert.IsType<Expander>(window.FindName("ServerSearchExpander"));
                    expander.IsExpanded = true;
                    library.Width = 224;
                    var input = Assert.IsType<TextBox>(window.FindName("ServerSearchBox"));
                    var prompt = Assert.IsType<TextBlock>(window.FindName("ServerSearchPrompt"));
                    input.Clear();
                    await WaitForAsync(
                        window,
                        () => prompt.IsVisible,
                        () => $"显示全文搜索占位：window={window.IsVisible}/{window.Visibility} "
                            + $"active={window.IsActive} state={window.WindowState} "
                            + $"library={library.IsVisible}/{library.Visibility} "
                            + $"expander={expander.IsExpanded}/{expander.IsVisible}/{expander.Visibility} "
                            + $"input={(input.Text is null ? "<null>" : input.Text.Length.ToString())} "
                            + $"prompt={prompt.Visibility}/{prompt.IsVisible} "
                            + $"parent={prompt.Parent?.GetType().Name ?? "<null>"} "
                            + $"templated={prompt.TemplatedParent?.GetType().Name ?? "<null>"} "
                            + $"size={window.ActualWidth}x{window.ActualHeight}");
                    Assert.Contains("空格", prompt.Text, StringComparison.Ordinal);
                    input.Text = "梯度";
                    Assert.Equal(Visibility.Collapsed, prompt.Visibility);
                    input.Clear();
                    Assert.Equal(Visibility.Visible, prompt.Visibility);

                    var filters = Assert.IsType<WrapPanel>(window.FindName("ServerSearchControls"));
                    var match = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("ServerSearchMatchBox"));
                    var sort = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("ServerSearchSortBox"));
                    Assert.Same(match.Style, sort.Style);
                    var matchTop = match.TranslatePoint(new Point(), filters).Y;
                    var searchTop = searchButton.TranslatePoint(new Point(), filters).Y;
                    Assert.True(searchTop > matchTop);
                    foreach (var control in new[] { match, sort, searchButton })
                    {
                        var left = control.TranslatePoint(new Point(), filters).X;
                        Assert.True(left >= 0 && left + control.ActualWidth <= filters.ActualWidth + 0.5);
                    }
                    IsolatedApiEnvironment.Trace("[SEARCH-TOOLBAR] 搜索词占位随输入隐藏，筛选与搜索在窄侧栏内换行");
                }
                finally
                {
                    typeof(NativeNotesWindow)
                        .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    window.Close();
                }
            });
        }
        finally
        {
            SwapServices(previous);
        }
    }

    private static async Task WaitForAsync(
        NativeNotesWindow window,
        Func<bool> condition,
        Func<string> describe)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException($"等待超时：{describe()}。");
    }

    private static IServiceProvider? SwapServices(IServiceProvider? provider)
    {
        var property = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)property.GetValue(null);
        property.SetValue(null, provider);
        return previous;
    }
}
