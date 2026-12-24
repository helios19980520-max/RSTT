using System.Windows;
using System.Windows.Threading;

namespace RSTT.Speech.Tests;

/// <summary>
/// The one WPF application a test process may create, with the styles of the real app.
/// Its thread stays alive, because WPF cannot start a second application afterwards.
/// </summary>
internal static class TestApplication
{
    private static readonly Lazy<Dispatcher> Host = new(Start);

    public static Task RunAsync(Action action) => Host.Value.InvokeAsync(action).Task;

    public static Task RunAsync(Func<Task> action) => Host.Value.InvokeAsync(action).Task.Unwrap();

    /// <summary>Lets bindings, layout and rendering catch up.</summary>
    public static async Task SettleAsync() =>
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);

    private static Dispatcher Start()
    {
        var started = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                application.Resources = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/RSTT.App;component/Themes/Controls.xaml"),
                };
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(application.Dispatcher));
                started.SetResult(application.Dispatcher);
            }
            catch (Exception exception)
            {
                started.SetException(exception);
                return;
            }

            Dispatcher.Run();
        })
        {
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return started.Task.GetAwaiter().GetResult();
    }
}
