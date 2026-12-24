using RSTT.Core.Hotkeys;

namespace RSTT.App.Services;

public enum MiddleButtonRelease
{
    /// <summary>RSTT let the press through, so the release belongs to the other program too.</summary>
    PassThrough,

    /// <summary>The press was RSTT's.</summary>
    Swallow,

    /// <summary>The press was held back for a longer shortcut that never came: repeat the click.</summary>
    Replay,
}

/// <summary>
/// Decides which middle clicks belong to RSTT. A click is only taken from other programs
/// when it can start a shortcut that has something to do right now.
/// </summary>
public sealed class MiddleButtonGestures(
    Func<IEnumerable<KeyValuePair<RsttHotkey, HotkeyGesture>>> usableShortcuts)
{
    // A longer movement was a drag, and repeating it as a click would hit another target.
    private const int ClickTolerance = 4;
    private HotkeyModifiers _modifiers;
    private int _x;
    private int _y;
    private bool _used;
    private bool _swallowing;

    public bool IsDown { get; private set; }

    /// <summary>Returns whether to keep the press from other programs.</summary>
    public bool Press(HotkeyModifiers modifiers, int x, int y, bool recording)
    {
        IsDown = true;
        _used = recording;
        _modifiers = modifiers;
        _x = x;
        _y = y;
        _swallowing = recording || usableShortcuts().Any(item =>
            item.Value.MiddleMouse && item.Value.Modifiers == modifiers);
        return _swallowing;
    }

    /// <summary>Returns the shortcut that a key completes while the button is held.</summary>
    public RsttHotkey? KeyDown(HotkeyModifiers modifiers, uint virtualKey)
    {
        if (!IsDown || _used)
        {
            return null;
        }

        // Even an unmatched key ends the click: its release must not paste.
        _used = true;
        return Find(new HotkeyGesture(modifiers, virtualKey, true));
    }

    public MiddleButtonRelease Release(int x, int y, out RsttHotkey? hotkey)
    {
        hotkey = null;
        IsDown = false;
        if (!_swallowing)
        {
            return MiddleButtonRelease.PassThrough;
        }

        _swallowing = false;
        if (_used)
        {
            return MiddleButtonRelease.Swallow;
        }

        hotkey = Find(new HotkeyGesture(_modifiers, 0, true));
        var moved = Math.Abs(x - _x) > ClickTolerance || Math.Abs(y - _y) > ClickTolerance;
        return hotkey is not null || moved ? MiddleButtonRelease.Swallow : MiddleButtonRelease.Replay;
    }

    /// <summary>Forgets a held button, so that its release does nothing.</summary>
    public void Cancel()
    {
        IsDown = false;
        _used = true;
    }

    private RsttHotkey? Find(HotkeyGesture gesture)
    {
        foreach (var item in usableShortcuts())
        {
            if (item.Value == gesture)
            {
                return item.Key;
            }
        }

        return null;
    }
}
