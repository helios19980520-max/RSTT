using RSTT.Core.Transcription;
using Xunit;

namespace RSTT.Core.Tests;

public sealed class PasteFormattingTests
{
    [Theory]
    [InlineData("your country can", "your country can ")]
    [InlineData("It is over.", "It is over. ")]
    [InlineData(". Ask what", "Ask what ")]
    [InlineData(", which ran", "which ran ")]
    [InlineData("... and then", "and then ")]
    [InlineData(".NET is", ".NET is ")]
    [InlineData(".5 percent", ".5 percent ")]
    [InlineData("(quietly) yes", "(quietly) yes ")]
    [InlineData(".", "")]
    [InlineData("", "")]
    [InlineData("我们去学校", "我们去学校")]
    [InlineData("我们去学校。", "我们去学校。")]
    [InlineData("สวัสดี", "สวัสดี")]
    [InlineData("안녕하세요", "안녕하세요 ")]
    public void EveryPasteIsReadyToBeContinued(string pending, string expected) =>
        Assert.Equal(expected, PasteFormatting.ForPaste(pending));
}
