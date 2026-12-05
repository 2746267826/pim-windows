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
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(180);
    private readonly Thread _thread;
    private readonly TaskCompletionSource<Dispatcher> _dispatcherReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception> _dispatcherUnhandled =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _dispatcherBlocked;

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
        ThrowIfDispatcherBlocked();
        ArgumentNullException.ThrowIfNull(action);
        var dispatcher = _dispatcherReady.Task.GetAwaiter().GetResult();
        var operation = dispatcher.InvokeAsync(action, DispatcherPriority.Send).Task;
        AwaitBoundedAsync(operation, dispatcher, "Run action").GetAwaiter().GetResult();
    }

    public Task RunAsync(Func<Task> action)
    {
        ThrowIfDispatcherBlocked();
        ArgumentNullException.ThrowIfNull(action);
        var dispatcher = _dispatcherReady.Task.GetAwaiter().GetResult();
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.InvokeAsync(async () =>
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
        return AwaitBoundedAsync(completion.Task, dispatcher, "RunAsync action");
    }

    private async Task AwaitBoundedAsync(
        Task operation,
        Dispatcher dispatcher,
        string operationName)
    {
        var timeout = Task.Delay(OperationTimeout);
        await Task.WhenAny(operation, _dispatcherUnhandled.Task, timeout)
            .ConfigureAwait(false);
        if (_dispatcherUnhandled.Task.IsCompleted)
        {
            var exception = await _dispatcherUnhandled.Task.ConfigureAwait(false);
            _dispatcherBlocked = true;
            throw new InvalidOperationException(
                $"[WPF-FIXTURE-UNHANDLED] dispatcher reported an unhandled exception "
                + $"during {operationName}; "
                + $"thread={dispatcher.Thread.ThreadState} "
                + $"shutdownStarted={dispatcher.HasShutdownStarted}: {exception}",
                exception);
        }
        if (!operation.IsCompleted)
        {
            _dispatcherBlocked = true;
            throw new TimeoutException(
                $"[WPF-FIXTURE-HANG] dispatcher {operationName} did not complete within "
                + $"{OperationTimeout.TotalSeconds:F0}s; "
                + $"thread={dispatcher.Thread.ThreadState} "
                + $"shutdownStarted={dispatcher.HasShutdownStarted}");
        }
        await operation.ConfigureAwait(false);
    }

    private void ThrowIfDispatcherBlocked()
    {
        if (_dispatcherBlocked)
        {
            throw new TimeoutException(
                "[WPF-FIXTURE-HANG] a previous dispatcher operation timed out; "
                + "failing fast instead of queueing behind a blocked STA thread");
        }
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
            application.DispatcherUnhandledException += (_, args) =>
            {
                Console.WriteLine(
                    $"[WPF-FIXTURE-UNHANDLED] {args.Exception}");
                _dispatcherUnhandled.TrySetResult(args.Exception);
            };
            application.Exit += (_, args) =>
            {
                Console.WriteLine(
                    $"[WPF-FIXTURE-EXIT] application exit requested "
                    + $"(code={args.ApplicationExitCode})");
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
            Console.WriteLine(
                $"[WPF-FIXTURE-DISPATCHER-EXCEPTION] {exception}");
            _dispatcherReady.TrySetException(exception);
        }
        finally
        {
            Console.WriteLine(
                "[WPF-FIXTURE] Dispatcher.Run returned "
                + $"shutdownStarted={Dispatcher.CurrentDispatcher.HasShutdownStarted} "
                + $"shutdownFinished={Dispatcher.CurrentDispatcher.HasShutdownFinished}");
            _stopped.TrySetResult();
        }
    }
}
