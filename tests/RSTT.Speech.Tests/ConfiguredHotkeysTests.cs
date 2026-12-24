using RSTT.App.Services;
using RSTT.Core.Abstractions;
using RSTT.Core.Settings;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class ConfiguredHotkeysTests : IDisposable
{
    private readonly FakeHotkeys _windows = new();
    private readonly FakeSettings _settings = new();
    private readonly ConfiguredHotkeys _hotkeys;

    public ConfiguredHotkeysTests()
    {
        _settings.Current.ToggleListeningHotkey = "F20";
        _settings.Current.ToggleCaptionsHotkey = "F22";
        _hotkeys = new ConfiguredHotkeys(_windows, _settings);
    }

    public void Dispose() => _windows.Dispose();

    [Fact]
    public void AShortcutThatIsTakenAtStartupStaysSaved()
    {
        _windows.Taken.Add("F20");

        Assert.False(_hotkeys.TryRegisterSaved(RsttHotkey.ToggleListening, out var error));
        Assert.Equal("taken", error);
        Assert.True(_hotkeys.TryChange(RsttHotkey.ToggleCaptionOverlay, "F23", out _));

        Assert.Equal("F20", _settings.Current.ToggleListeningHotkey);
        Assert.Equal("F23", _settings.Current.ToggleCaptionsHotkey);

        _windows.Taken.Clear();
        Assert.True(_hotkeys.TryRegisterSaved(RsttHotkey.ToggleListening, out _));
        Assert.Equal("F20", _windows.GetGesture(RsttHotkey.ToggleListening));
    }

    [Fact]
    public void ARejectedChangeKeepsTheSavedAndTheRegisteredShortcut()
    {
        _hotkeys.TryRegisterSaved(RsttHotkey.ToggleListening, out _);
        _windows.Taken.Add("F21");

        Assert.False(_hotkeys.TryChange(RsttHotkey.ToggleListening, "F21", out _));

        Assert.Equal("F20", _settings.Current.ToggleListeningHotkey);
        Assert.Equal("F20", _windows.GetGesture(RsttHotkey.ToggleListening));
    }

    [Fact]
    public void ClearingAShortcutIsSavedEvenWhileItIsTaken()
    {
        _windows.Taken.Add("F20");
        _hotkeys.TryRegisterSaved(RsttHotkey.ToggleListening, out _);

        Assert.True(_hotkeys.TryChange(RsttHotkey.ToggleListening, string.Empty, out _));

        Assert.Empty(_settings.Current.ToggleListeningHotkey);
    }

    [Theory]
    [InlineData(RsttHotkey.ToggleListening)]
    [InlineData(RsttHotkey.PasteRecognizedSentences)]
    [InlineData(RsttHotkey.ToggleCaptionOverlay)]
    public void EveryActionSavesItsOwnShortcut(RsttHotkey hotkey)
    {
        Assert.True(_hotkeys.TryChange(hotkey, "F24", out _));

        Assert.Equal("F24", ConfiguredHotkeys.GetSaved(_settings.Current, hotkey));
        Assert.Single(Enum.GetValues<RsttHotkey>(),
            item => ConfiguredHotkeys.GetSaved(_settings.Current, item) == "F24");
    }

    private sealed class FakeHotkeys : IGlobalHotkeyService
    {
        private readonly Dictionary<RsttHotkey, string> _registered = [];

        public HashSet<string> Taken { get; } = [];

        public bool IsInitialized => true;

        public event EventHandler<RsttHotkey>? HotkeyPressed { add { } remove { } }

        public event EventHandler<HotkeyRegistrationFailedEventArgs>? RegistrationFailed { add { } remove { } }

        public string GetGesture(RsttHotkey hotkey) => _registered.GetValueOrDefault(hotkey, string.Empty);

        public bool TryReplace(RsttHotkey hotkey, string gesture, out string failureMessage)
        {
            failureMessage = Taken.Contains(gesture) ? "taken" : string.Empty;
            if (failureMessage.Length == 0)
            {
                _registered[hotkey] = gesture;
            }

            return failureMessage.Length == 0;
        }

        public bool ResetDefaults() => true;

        public void Dispose()
        {
        }
    }

    private sealed class FakeSettings : ISettingsService
    {
        public AppSettings Current { get; } = new();

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
