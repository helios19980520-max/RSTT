using RSTT.Core.Models;
using RSTT.Core.Transcription;
using Xunit;

namespace RSTT.Core.Tests;

public sealed class MidWordPasteTests
{
    [Theory]
    [InlineData("the cat", "the cats ran", "ran")]
    [InlineData("I don", "I don't know", "know")]
    [InlineData("about 3", "about 3.5 million", "million")]
    [InlineData("the cat", "the cat ran", "ran")]
    [InlineData("the cat", "the cat. It ran", ". It ran")]
    [InlineData("the cat", "the cat, which ran", ", which ran")]
    [InlineData("你好", "你好世界", "世界")]
    public void TextAfterAPasteNeverStartsInsideAWord(string pasted, string revised, string expected)
    {
        var session = new Session();
        session.Hear(pasted);
        session.Paste(pasted);

        session.Hear(revised, final: true);

        Assert.Equal(expected, session.Buffer.Snapshot().Text);
    }

    [Fact]
    public void RevisingThePastedWordDoesNotRepeatTheWholeSession()
    {
        var session = new Session();
        session.Hear("the dog saw a bird near the");
        session.Paste("the dog saw a bird near the");

        session.Hear("the dog saw a bird near a tree by the house", final: true);

        Assert.Equal("tree by the house", session.Buffer.Snapshot().Text);
    }

    [Fact]
    public void EveryLaterPasteContinuesWhereTheLastOneEnded()
    {
        var session = new Session();
        session.Hear("we ran");
        session.Paste("we ran");
        session.Hear("we rang the bell and ran");
        session.Paste("the bell and ran");

        session.Hear("we rang the bell and ran home", final: true);

        Assert.Equal("home", session.Buffer.Snapshot().Text);
    }

    [Theory]
    [InlineData("jumped over the la", "jumped over the", "la")]
    [InlineData("I said don't", "I said", "don't")]
    [InlineData("It is over.", "It is over.", "")]
    [InlineData("我们去学校", "我们去学校", "")]
    public void APasteDuringSpeechLeavesAnUnfinishedWordPending(string heard, string pasted, string left)
    {
        var session = new Session();
        session.Hear(heard);

        session.Paste(pasted, duringSpeech: true);

        Assert.Equal(left, session.Buffer.Snapshot().Partial);
    }

    [Fact]
    public void AWordLeftPendingIsPastedWholeNextTime()
    {
        var session = new Session();
        session.Hear("jumped over the la");
        session.Paste("jumped over the", duringSpeech: true);

        session.Hear("jumped over the lazy dog", final: true);

        Assert.Equal("lazy dog", session.Buffer.Snapshot().Text);
    }

    private sealed class Session
    {
        private readonly TranscriptStabilizer _stabilizer = new(new TextFormattingPolicy(), new FinalOnlyCommitPolicy());

        public PendingPasteBuffer Buffer { get; } = new();

        public void Hear(string text, bool final = false) => Buffer.Apply(_stabilizer.Process(
            new RecognitionHypothesis(new SessionGenerationId(1), 1, text, final, DateTimeOffset.UtcNow, "en", "test")));

        public void Paste(string expected, bool duringSpeech = false)
        {
            Buffer.Apply(_stabilizer.CommitPending(duringSpeech)!);
            var batch = Buffer.Snapshot();
            Assert.Equal(expected, batch.Text);
            Buffer.Consume(batch.ThroughId);
        }
    }
}
