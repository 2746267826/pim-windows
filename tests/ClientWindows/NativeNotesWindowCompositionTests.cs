using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;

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
