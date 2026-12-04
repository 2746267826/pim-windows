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
                    var list = Assert.IsType<System.Windows.Controls.ListBox>(
                        window.FindName("NotesList"));
                    Assert.NotNull(list);
                    var searchButton = Assert.IsType<System.Windows.Controls.Button>(
                        window.FindName("ServerSearchButton"));
                    Assert.True(searchButton.IsEnabled);

                    var library = Assert.IsType<Border>(window.FindName("NoteLibraryPanel"));
                    if (!library.IsVisible)
                    {
                        Assert.IsType<Button>(window.FindName("LibraryToggleButton"))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    Assert.IsType<Expander>(window.FindName("ServerSearchExpander")).IsExpanded = true;
                    library.Width = 224;
                    await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                    var input = Assert.IsType<TextBox>(window.FindName("ServerSearchBox"));
                    var prompt = Assert.IsType<TextBlock>(window.FindName("ServerSearchPrompt"));
                    Assert.True(prompt.IsVisible);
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
