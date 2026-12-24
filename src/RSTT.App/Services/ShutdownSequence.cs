using System.Windows.Threading;

namespace RSTT.App.Services;

/// <summary>
/// Runs asynchronous clean-up to completion while the application exits. WPF ends
/// the process as soon as OnExit returns, so an awaiting OnExit silently loses
/// everything after its first incomplete await.
/// </summary>
public static class ShutdownSequence
{
    /// <summary>
    /// Blocks the caller until <paramref name="work"/> completes or the limit passes.
    /// The dispatcher keeps running meanwhile, so work that returns to the UI thread
    /// cannot deadlock. Failures are reported, never thrown, so later steps still run.
    /// </summary>
    public static bool Run(Func<Task> work, TimeSpan limit, Action<Exception> onFailure)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(onFailure);
        try
        {
            var task = work();
            if (!task.IsCompleted)
            {
                var frame = new DispatcherFrame(exitWhenRequested: false);
                using var timer = new System.Threading.Timer(
                    _ => frame.Continue = false,
                    null,
                    limit,
                    Timeout.InfiniteTimeSpan);
                _ = task.ContinueWith(
                    _ => frame.Continue = false,
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
            }

            if (!task.IsCompleted)
            {
                throw new TimeoutException($"Not finished after {limit.TotalSeconds:N0} seconds.");
            }

            task.GetAwaiter().GetResult();
            return true;
        }
        catch (Exception exception)
        {
            onFailure(exception);
            return false;
        }
    }
}
