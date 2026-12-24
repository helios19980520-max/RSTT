using RSTT.Core.Models;
using RSTT.Core.Transcription;
using Xunit;

namespace RSTT.Core.Tests;

public sealed class StableCaptionTests
{
    private readonly TranscriptStabilizer _stabilizer = new(new TextFormattingPolicy(), new FinalOnlyCommitPolicy());
    private readonly CaptionHistory _history = new();

    [Fact]
    public void WordsBecomeStableWithoutWaitingForTheSessionToEnd()
    {
        Assert.Empty(Hear("ask what you").StablePartialText);
        Assert.Equal("ask what you", Hear("ask what you can do").StablePartialText);
        Assert.Equal("ask what you can do", Hear("ask what you can do for your count").StablePartialText);
        // "count" was only the first half of a word.
        Assert.Equal("ask what you can do for your", Hear("ask what you can do for your country now").StablePartialText);
    }

    [Fact]
    public void AddedPunctuationDoesNotTakeAStableWordAway()
    {
        Hear("it is over");
        Assert.Equal("it is over.", Hear("it is over. Next").StablePartialText);
    }

    [Fact]
    public void TextThatStopsChangingBecomesStable()
    {
        Hear("ask what you");
        Assert.False(_history.SettlePartial(TimeSpan.FromMinutes(1)));

        Assert.True(_history.SettlePartial(TimeSpan.Zero));

        Assert.Equal("ask what you", _history.Snapshot().StablePartialText);
        Assert.False(_history.SettlePartial(TimeSpan.Zero));
    }

    [Fact]
    public void AFinalResultReplacesTheStablePartial()
    {
        Hear("ask what you");
        Hear("ask what you can");

        var final = Hear("ask what you can do", isFinal: true);

        Assert.Empty(final.StablePartialText);
        Assert.Equal("ask what you can do", Assert.Single(final.FinalSegments).Text);
        Assert.False(_history.SettlePartial(TimeSpan.Zero));
    }

    private CaptionHistorySnapshot Hear(string text, bool isFinal = false) => _history.Apply(_stabilizer.Process(
        new RecognitionHypothesis(new SessionGenerationId(1), 1, text, isFinal, DateTimeOffset.UtcNow, "en", "test")));
}
