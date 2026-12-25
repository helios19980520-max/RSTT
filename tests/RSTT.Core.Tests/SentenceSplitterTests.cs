using RSTT.Core.Transcription;
using Xunit;

namespace RSTT.Core.Tests;

public sealed class SentenceSplitterTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("still speaking", "still speaking")]
    [InlineData("Ask not. Ask what you can do! Why? Because", "Ask not.|Ask what you can do!|Why?|Because")]
    [InlineData("She said \"Go.\" Then left.", "She said \"Go.\"|Then left.")]
    [InlineData("Dr. Smith met J. F. Kennedy. They spoke.", "Dr. Smith met J. F. Kennedy.|They spoke.")]
    [InlineData("So do I. You too.", "So do I.|You too.")]
    [InlineData("It costs 3.50 today. Yes.", "It costs 3.50 today.|Yes.")]
    [InlineData("\u4F60\u597D\u3002\u518D\u89C1\u3002", "\u4F60\u597D\u3002|\u518D\u89C1\u3002")]
    public void SplitsWhereASentenceEnds(string text, string sentences) =>
        Assert.Equal(sentences, string.Join('|', SentenceSplitter.Split(text)));

    [Fact]
    public void TextWithoutPunctuationIsBrokenBetweenWords()
    {
        var text = string.Join(' ', Enumerable.Repeat("word", 200));
        var lines = SentenceSplitter.Split(text);
        Assert.True(lines.Count > 1);
        Assert.Equal(text, string.Join(' ', lines));
        Assert.All(lines, line => Assert.True(line.Length <= 240));
    }

    [Theory]
    [InlineData("One. Two. Three", 5, "One. Two. Three")]
    [InlineData("One. Two. Three", 2, "Two. Three")]
    [InlineData("Yes. Yes. Yes. ", 2, "Yes. Yes. ")]
    [InlineData("", 1, "")]
    public void KeepsTheLastSentences(string text, int count, string kept) =>
        Assert.Equal(kept, SentenceSplitter.KeepLast(text, count));

    [Theory]
    [InlineData("", 0)]
    [InlineData("Don't stop, it's fine.", 4)]
    [InlineData("a - b", 2)]
    [InlineData("\u4F60\u597D\u3002", 2)]
    public void CountsWords(string text, int words) => Assert.Equal(words, SentenceSplitter.CountWords(text));
}
