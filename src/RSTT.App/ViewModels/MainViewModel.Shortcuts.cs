using RSTT.App.Infrastructure;
using RSTT.App.Services;

namespace RSTT.App.ViewModels;

public sealed partial class MainViewModel
{
    public ShortcutItem ListenShortcut { get; } = new(
        RsttHotkey.ToggleListening, "\uE768", "Start or stop listening", "Works from any program.");

    public ShortcutItem PasteShortcut { get; } = new(
        RsttHotkey.PasteRecognizedSentences, "\uE77F", "Paste recognized text",
        "Pastes everything in the live transcript at the cursor of the program you are using.");

    public ShortcutItem CaptionShortcut { get; } = new(
        RsttHotkey.ToggleCaptionOverlay, "\uE7F0", "Show or hide captions", "Turns the floating captions on and off.");

    public IReadOnlyList<ShortcutItem> Shortcuts { get; private set; } = [];

    public int ActiveShortcutCount => Shortcuts.Count(shortcut => shortcut.IsWorking);

    /// <summary>The window owns the registered shortcuts, so it carries out the change.</summary>
    public event EventHandler<ShortcutChangeEventArgs>? ShortcutChangeRequested;

    public ParameterRelayCommand RecordShortcutCommand { get; private set; } = null!;

    public ParameterRelayCommand ResetShortcutCommand { get; private set; } = null!;

    public ParameterRelayCommand TurnOffShortcutCommand { get; private set; } = null!;

    private void InitializeShortcuts()
    {
        Shortcuts = [ListenShortcut, PasteShortcut, CaptionShortcut];
        RecordShortcutCommand = Request(ShortcutChange.Record);
        ResetShortcutCommand = Request(ShortcutChange.Reset);
        TurnOffShortcutCommand = Request(ShortcutChange.TurnOff);

        ParameterRelayCommand Request(ShortcutChange change) => new(parameter =>
            ShortcutChangeRequested?.Invoke(this, new ShortcutChangeEventArgs(((ShortcutItem)parameter!).Action, change)));
    }

    /// <summary>Shows the saved shortcut, whether it works and, after a failure, why.</summary>
    public void ShowHotkey(RsttHotkey hotkey, bool isRegistered, string error)
    {
        var shortcut = Shortcuts.Single(item => item.Action == hotkey);
        shortcut.Show(ConfiguredHotkeys.GetSaved(_settings.Current, hotkey), isRegistered, error);
        OnPropertyChanged(nameof(ActiveShortcutCount));
        if (error.Length > 0)
        {
            ReportProblem($"{shortcut.Name}: {error}");
            return;
        }

        PersistSettings();
    }

    /// <summary>Confirms a change the user made, which registration at startup does not need.</summary>
    public void ConfirmShortcutChange(RsttHotkey hotkey)
    {
        var shortcut = Shortcuts.Single(item => item.Action == hotkey);
        if (shortcut.Error.Length == 0)
        {
            ActionMessage = shortcut.IsAssigned
                ? $"{shortcut.Name}: {string.Join(" + ", shortcut.Keys)} is ready to use."
                : $"{shortcut.Name}: the shortcut is off.";
        }
    }
}
