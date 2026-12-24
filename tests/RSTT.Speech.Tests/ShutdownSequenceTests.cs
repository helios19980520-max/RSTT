using System.Windows.Threading;
using RSTT.App.Services;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class ShutdownSequenceTests
{
    [Fact]
    public Task WorkThatReturnsToTheUiThreadFinishesBeforeTheCallerContinues() => RunSta(() =>
    {
        var steps = new List<string>();
        var ui = Dispatcher.CurrentDispatcher;
        var completed = ShutdownSequence.Run(
            async () =>
            {
                await Task.Delay(50).ConfigureAwait(false);
                steps.Add("saved");
                await ui.InvokeAsync(() => steps.Add("ui"));
                await Task.Delay(50).ConfigureAwait(false);
                steps.Add("released");
            },
            TimeSpan.FromSeconds(5),
            exception => steps.Add(exception.Message));
        steps.Add("exit");

        Assert.True(completed);
        Assert.Equal(["saved", "ui", "released", "exit"], steps);
    });

    [Fact]
    public Task StuckOrFailingWorkIsReportedAndDoesNotBlockExit() => RunSta(() =>
    {
        var failures = new List<Exception>();

        Assert.False(ShutdownSequence.Run(
            () => Task.Delay(Timeout.Infinite), TimeSpan.FromMilliseconds(100), failures.Add));
        Assert.False(ShutdownSequence.Run(
            () => throw new InvalidOperationException("before the first await"), TimeSpan.FromSeconds(5), failures.Add));
        Assert.False(ShutdownSequence.Run(
            async () => { await Task.Delay(10); throw new IOException("disk full"); }, TimeSpan.FromSeconds(5), failures.Add));

        Assert.Collection(
            failures,
            failure => Assert.IsType<TimeoutException>(failure),
            failure => Assert.IsType<InvalidOperationException>(failure),
            failure => Assert.IsType<IOException>(failure));
    });

    private static Task RunSta(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); completion.SetResult(); }
            catch (Exception exception) { completion.SetException(exception); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
