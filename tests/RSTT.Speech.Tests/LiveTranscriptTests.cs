using RSTT.App.ViewModels;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class LiveTranscriptTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ASentenceKeepsItsStartTimeWhileItIsRevised()
    {
        var transcript = new LiveTranscript();
        transcript.Show("Ask what", mayChange: true, Start);
        var first = Assert.Single(transcript.Lines);
        Assert.True(first.IsUnfinished);

        transcript.Show("Ask what you can do. For your", mayChange: true, Start.AddSeconds(5));

        Assert.Same(first, transcript.Lines[0]);
        Assert.Equal("Ask what you can do.", first.Text);
        Assert.False(first.IsUnfinished);
        Assert.Equal(Start.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), first.Time);
        Assert.NotEqual(first.Time, transcript.Lines[1].Time);
        Assert.True(transcript.Lines[1].IsUnfinished);
    }

    [Fact]
    public void SentencesThatDisappearAreRemoved()
    {
        var transcript = new LiveTranscript();
        transcript.Show("One. Two. Three.", mayChange: false, Start);
        transcript.Show("One.", mayChange: false, Start);
        Assert.Equal("One.", Assert.Single(transcript.Lines).Text);
        transcript.Show("", mayChange: false, Start);
        Assert.Empty(transcript.Lines);
    }
}
