using RSTT.Input;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class ClipboardTextTests
{
    [Fact]
    public async Task AClipboardThatIsBusyForAMomentIsTriedAgain()
    {
        var attempts = 0;

        Assert.True(await ClipboardText.TryCopyAsync("text", text => text == "text" && ++attempts == 4, TimeSpan.Zero));

        Assert.Equal(4, attempts);
    }

    [Fact]
    public async Task AClipboardThatStaysBusyIsReportedInsteadOfThrowing()
    {
        var attempts = 0;

        Assert.False(await ClipboardText.TryCopyAsync("text", _ => { attempts++; return false; }, TimeSpan.Zero));

        Assert.InRange(attempts, 2, 100);
    }

    [Fact]
    public void WaitingForTheClipboardDoesNotBlockTheCaller()
    {
        var copy = ClipboardText.TryCopyAsync("text", _ => false, TimeSpan.FromSeconds(5));

        Assert.False(copy.IsCompleted);
    }
}
