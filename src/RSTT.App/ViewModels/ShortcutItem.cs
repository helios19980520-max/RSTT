using RSTT.App.Infrastructure;
using RSTT.App.Services;

namespace RSTT.App.ViewModels;

/// <summary>One global shortcut as the user sees it.</summary>
public sealed class ShortcutItem(RsttHotkey action, string icon, string name, string description) : ObservableObject
{
    private string _gesture = string.Empty;
    private string _error = string.Empty;
    private bool _isRegistered;

    public RsttHotkey Action { get; } = action;

    public string Icon { get; } = icon;

    public string Name { get; } = name;

    public string Description { get; } = description;

    public string Gesture => _gesture;

    /// <summary>Why the shortcut or the last change to it did not work, or empty.</summary>
    public string Error => _error;

    public IReadOnlyList<string> Keys => ShortcutKeys.Describe(_gesture);

    public bool IsAssigned => _gesture.Length > 0;

    public bool IsWorking => IsAssigned && _isRegistered;

    public string StatusText => !IsAssigned ? "Off" : _isRegistered ? "Active" : "Not working";

    public void Show(string gesture, bool isRegistered, string error)
    {
        _isRegistered = isRegistered;
        _gesture = gesture;
        _error = error;
        OnPropertyChanged(string.Empty);
    }
}

public enum ShortcutChange
{
    Record,
    Reset,
    TurnOff,
}

public sealed class ShortcutChangeEventArgs(RsttHotkey action, ShortcutChange change) : EventArgs
{
    public RsttHotkey Action { get; } = action;

    public ShortcutChange Change { get; } = change;
}
