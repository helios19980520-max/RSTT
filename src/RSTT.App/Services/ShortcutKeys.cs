namespace RSTT.App.Services;

/// <summary>Turns a saved shortcut such as "Ctrl+NumPadAdd" into the names printed on the keys.</summary>
public static class ShortcutKeys
{
    public static IReadOnlyList<string> Describe(string gesture)
    {
        ArgumentNullException.ThrowIfNull(gesture);
        return gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Name)
            .ToArray();
    }

    private static string Name(string key) => key switch
    {
        "MMB" => "Middle click",
        "Plus" => "+",
        "PageUp" => "Page Up",
        "PageDown" => "Page Down",
        "NumPadAdd" => "Num +",
        "NumPadSubtract" => "Num \u2212",
        "NumPadMultiply" => "Num \u00D7",
        "NumPadDivide" => "Num \u00F7",
        "NumPadDecimal" => "Num .",
        "NumPadSeparator" => "Num ,",
        _ => key.StartsWith("NumPad", StringComparison.Ordinal) ? $"Num {key["NumPad".Length..]}" : key,
    };
}
