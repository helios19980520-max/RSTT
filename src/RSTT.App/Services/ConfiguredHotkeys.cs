using RSTT.Core.Abstractions;
using RSTT.Core.Settings;

namespace RSTT.App.Services;

/// <summary>
/// Connects the saved shortcuts to the registered ones. Only a change that Windows accepted
/// is saved, so a shortcut that another program holds stays saved for the next start.
/// </summary>
public sealed class ConfiguredHotkeys(IGlobalHotkeyService hotkeys, ISettingsService settings)
{
    public static string GetSaved(AppSettings settings, RsttHotkey hotkey)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return hotkey switch
        {
            RsttHotkey.ToggleListening => settings.ToggleListeningHotkey,
            RsttHotkey.PasteRecognizedSentences => settings.PasteRecognizedSentencesHotkey,
            RsttHotkey.ToggleCaptionOverlay => settings.ToggleCaptionsHotkey,
            _ => throw new ArgumentOutOfRangeException(nameof(hotkey)),
        };
    }

    /// <summary>Registers a saved shortcut, which stays saved if it cannot be registered.</summary>
    public bool TryRegisterSaved(RsttHotkey hotkey, out string error) =>
        TryChange(hotkey, GetSaved(settings.Current, hotkey), out error);

    /// <summary>Registers and saves a new shortcut; an empty one turns the shortcut off.</summary>
    public bool TryChange(RsttHotkey hotkey, string gesture, out string error)
    {
        if (!hotkeys.TryReplace(hotkey, gesture, out error))
        {
            return false;
        }

        var registered = hotkeys.GetGesture(hotkey);
        switch (hotkey)
        {
            case RsttHotkey.ToggleListening:
                settings.Current.ToggleListeningHotkey = registered;
                break;
            case RsttHotkey.PasteRecognizedSentences:
                settings.Current.PasteRecognizedSentencesHotkey = registered;
                break;
            case RsttHotkey.ToggleCaptionOverlay:
                settings.Current.ToggleCaptionsHotkey = registered;
                break;
        }

        return true;
    }
}
