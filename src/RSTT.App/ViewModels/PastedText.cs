namespace RSTT.App.ViewModels;

/// <summary>Text that was pasted into another program. Kept in memory only.</summary>
public sealed record PastedText(string Text, DateTimeOffset PastedAt)
{
    public string Time => PastedAt.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
}
