namespace RSTT.App.ViewModels;

/// <summary>A setting's value together with the name the user sees.</summary>
public sealed record Choice<T>(T Value, string Name);
