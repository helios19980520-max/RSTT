using System.Windows;

namespace RSTT.App.Infrastructure;

/// <summary>Extra texts that the shared control styles show next to a control's content.</summary>
public static class Ui
{
    /// <summary>A symbol from the Windows icon font, shown before the content.</summary>
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached(
        "Icon", typeof(string), typeof(Ui), new PropertyMetadata(string.Empty));

    /// <summary>A quieter second line below the content.</summary>
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.RegisterAttached(
        "Description", typeof(string), typeof(Ui), new PropertyMetadata(string.Empty));

    /// <summary>What an empty text box asks for.</summary>
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(Ui), new PropertyMetadata(string.Empty));

    public static string GetIcon(DependencyObject element) => (string)element.GetValue(IconProperty);

    public static void SetIcon(DependencyObject element, string value) => element.SetValue(IconProperty, value);

    public static string GetDescription(DependencyObject element) => (string)element.GetValue(DescriptionProperty);

    public static void SetDescription(DependencyObject element, string value) => element.SetValue(DescriptionProperty, value);

    public static string GetPlaceholder(DependencyObject element) => (string)element.GetValue(PlaceholderProperty);

    public static void SetPlaceholder(DependencyObject element, string value) => element.SetValue(PlaceholderProperty, value);
}
