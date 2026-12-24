using RSTT.App.Services;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class UnexpectedErrorPolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OccasionalErrorsNeverEndTheApplication()
    {
        var policy = new UnexpectedErrorPolicy();

        Assert.All(
            Enumerable.Range(0, 50),
            index => Assert.True(policy.ShouldContinue(new InvalidOperationException(), Start.AddSeconds(index * 5))));
    }

    [Fact]
    public void AnErrorThatRepeatsOnEveryLayoutPassEndsTheApplication()
    {
        var policy = new UnexpectedErrorPolicy();

        var decisions = Enumerable.Range(0, 6)
            .Select(index => policy.ShouldContinue(new InvalidOperationException(), Start.AddMilliseconds(index * 16)))
            .ToArray();

        Assert.Equal([true, true, true, true, true, false], decisions);
    }

    [Fact]
    public void RunningOutOfMemoryIsNotSurvivable() =>
        Assert.False(new UnexpectedErrorPolicy().ShouldContinue(new InsufficientMemoryException(), Start));
}
