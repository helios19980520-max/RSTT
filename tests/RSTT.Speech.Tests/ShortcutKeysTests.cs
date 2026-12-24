using RSTT.App.Services;
using RSTT.App.ViewModels;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class ShortcutKeysTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("MMB", "Middle click")]
    [InlineData("Ctrl+Alt+Shift+R", "Ctrl|Alt|Shift|R")]
    [InlineData("NumPadAdd", "Num +")]
    [InlineData("Ctrl+NumPad7", "Ctrl|Num 7")]
    [InlineData("Ctrl+Plus", "Ctrl|+")]
    [InlineData("PageDown", "Page Down")]
    public void GesturesReadLikeTheKeysOnAKeyboard(string gesture, string keys) =>
        Assert.Equal(keys, string.Join('|', ShortcutKeys.Describe(gesture)));

    [Fact]
    public void AShortcutTellsWhetherItWorks()
    {
        var item = new ShortcutItem(RsttHotkey.ToggleListening, "", "Start", "");
        Assert.Equal("Off", item.StatusText);

        item.Show("Ctrl+F5", isRegistered: true, "");
        Assert.Equal("Active", item.StatusText);

        item.Show("Ctrl+F5", isRegistered: false, "Another program uses it.");
        Assert.Equal("Not working", item.StatusText);
        Assert.False(item.IsWorking);
        Assert.Equal(["Ctrl", "F5"], item.Keys);
    }
}
