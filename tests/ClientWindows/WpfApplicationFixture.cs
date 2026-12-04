using System.Windows;
using System.Windows.Threading;
using Xunit;
using WpfApplication = System.Windows.Application;

namespace Pim.Client.App.Tests;

[CollectionDefinition(Name)]
public sealed class WpfApplicationCollection : ICollectionFixture<WpfApplicationFixture>
{
    public const string Name = "WPF application lifetime";
}

public sealed class WpfApplicationFixture : IDisposable
{
    private readonly Thread _thread;
    private readonly TaskCompletionSource<Dispatcher> _dispatcherReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WpfApplicationFixture()
    {
        _thread = new Thread(RunDispatcher)
        {
            IsBackground = true,
            Name = "WPF test application",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _dispatcherReady.Task.GetAwaiter().GetResult();
    }

    public void Run(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _dispatcherReady.Task.GetAwaiter().GetResult().Invoke(action);
    }

    public Task RunAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcherReady.Task.GetAwaiter().GetResult().InvokeAsync(async () =>
        {
            try
            {
                await action();
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        return completion.Task;
    }

    public void Dispose()
    {
        var dispatcher = _dispatcherReady.Task.GetAwaiter().GetResult();
        var windows = new List<string>();
        try
        {
            var close = dispatcher.InvokeAsync(
                () =>
                {
                    foreach (Window window in WpfApplication.Current.Windows)
                    {
                        windows.Add(
                            $"{window.GetType().Name}:{window.Title}:visible={window.IsVisible}");
                        window.Close();
                    }

                    WpfApplication.Current.Shutdown();
                },
                DispatcherPriority.Send);
            if (!close.Task.Wait(TimeSpan.FromSeconds(10)))
            {
                Console.WriteLine(
                    "[WPF-FIXTURE] dispatcher did not process UI teardown within 10s; "
                    + $"thread={dispatcher.Thread.ThreadState}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WPF-FIXTURE] UI teardown failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"[WPF-FIXTURE] dispatcher shutdown request failed: {ex.GetType().Name}: {ex.Message}");
        }
        if (!_stopped.Task.Wait(TimeSpan.FromSeconds(20)))
        {
            Console.WriteLine(
                "[WPF-FIXTURE-HANG] dispatcher did not stop within 20s; "
                + $"thread={dispatcher.Thread.ThreadState} "
                + $"shutdownStarted={dispatcher.HasShutdownStarted} "
                + $"shutdownFinished={dispatcher.HasShutdownFinished} "
                + $"windows=[{string.Join("; ", windows)}]");
            return;
        }

        _thread.Join(TimeSpan.FromSeconds(5));
    }

    private void RunDispatcher()
    {
        try
        {
            var application = new WpfApplication
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown,
            };
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Pim.Client.App;component/Styles/Theme.xaml"),
            });
            _dispatcherReady.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }
        catch (Exception exception)
        {
            _dispatcherReady.TrySetException(exception);
        }
        finally
        {
            _stopped.TrySetResult();
        }
    }
}
