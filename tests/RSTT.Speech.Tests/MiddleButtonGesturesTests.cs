using RSTT.App.Services;
using RSTT.Core.Hotkeys;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class MiddleButtonGesturesTests
{
    private const HotkeyModifiers None = HotkeyModifiers.NoRepeat;
    private const uint KeyB = 0x42;
    private readonly Dictionary<RsttHotkey, HotkeyGesture> _shortcuts = [];
    private readonly MiddleButtonGestures _button;
    private bool _hasText = true;

    public MiddleButtonGesturesTests() => _button = new MiddleButtonGestures(() =>
        _shortcuts.Where(item => item.Key != RsttHotkey.PasteRecognizedSentences || _hasText));

    [Fact]
    public void AClickWithNothingToPasteReachesTheOtherProgram()
    {
        Assign(RsttHotkey.PasteRecognizedSentences, "MMB");
        _hasText = false;

        Assert.False(Press());
        // Text that arrives during the click must not split it into half a click.
        _hasText = true;
        Assert.Equal(MiddleButtonRelease.PassThrough, _button.Release(0, 0, out var hotkey));
        Assert.Null(hotkey);
    }

    [Fact]
    public void AClickWithTextWaitingPastesAndStaysHidden()
    {
        Assign(RsttHotkey.PasteRecognizedSentences, "MMB");

        Assert.True(Press());
        Assert.Equal(MiddleButtonRelease.Swallow, _button.Release(300, 0, out var hotkey));
        Assert.Equal(RsttHotkey.PasteRecognizedSentences, hotkey);
    }

    [Fact]
    public void OtherActionsNeedNoText()
    {
        Assign(RsttHotkey.ToggleListening, "Ctrl+MMB");
        _hasText = false;

        Assert.False(Press());
        _button.Release(0, 0, out _);
        Assert.True(Press(None | HotkeyModifiers.Control));
        _button.Release(0, 0, out var hotkey);
        Assert.Equal(RsttHotkey.ToggleListening, hotkey);
    }

    [Fact]
    public void APlainClickIsRepeatedWhenOnlyALongerShortcutUsesTheButton()
    {
        Assign(RsttHotkey.PasteRecognizedSentences, "MMB+B");

        Assert.True(Press());
        Assert.Equal(MiddleButtonRelease.Replay, _button.Release(2, 1, out var hotkey));
        Assert.Null(hotkey);

        // A drag ends somewhere else, where a click was never meant.
        Assert.True(Press());
        Assert.Equal(MiddleButtonRelease.Swallow, _button.Release(80, 0, out _));
    }

    [Fact]
    public void ALongerShortcutRunsOnceAndItsReleaseStaysHidden()
    {
        Assign(RsttHotkey.PasteRecognizedSentences, "MMB+B");
        Press();

        Assert.Equal(RsttHotkey.PasteRecognizedSentences, _button.KeyDown(None, KeyB));
        Assert.Null(_button.KeyDown(None, KeyB));
        Assert.Equal(MiddleButtonRelease.Swallow, _button.Release(0, 0, out var hotkey));
        Assert.Null(hotkey);
        Assert.Null(_button.KeyDown(None, KeyB));
    }

    [Fact]
    public void AnotherKeyDuringTheClickDoesNotPaste()
    {
        Assign(RsttHotkey.PasteRecognizedSentences, "MMB");
        Press();

        Assert.Null(_button.KeyDown(None, KeyB));
        Assert.Equal(MiddleButtonRelease.Swallow, _button.Release(0, 0, out var hotkey));
        Assert.Null(hotkey);
    }

    [Fact]
    public void RecordingKeepsClicksAndLeavesNothingBehind()
    {
        Assign(RsttHotkey.PasteRecognizedSentences, "MMB");

        Assert.True(_button.Press(None, 0, 0, recording: true));
        Assert.True(_button.IsDown);
        _button.Cancel();
        Assert.Equal(MiddleButtonRelease.Swallow, _button.Release(0, 0, out var hotkey));
        Assert.Null(hotkey);
    }

    private bool Press(HotkeyModifiers modifiers = None) => _button.Press(modifiers, 0, 0, recording: false);

    private void Assign(RsttHotkey hotkey, string gesture)
    {
        Assert.True(HotkeyGestureParser.TryParse(gesture, out var parsed, out var error), error);
        _shortcuts[hotkey] = parsed;
    }
}
