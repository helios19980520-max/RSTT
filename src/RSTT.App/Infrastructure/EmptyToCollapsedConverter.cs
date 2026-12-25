using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace RSTT.App.Infrastructure;

/// <summary>Hides an element while the text, list or number it shows is empty. "empty" reverses that.</summary>
public sealed class EmptyToCollapsedConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isEmpty = value switch
        {
            null => true,
            string text => string.IsNullOrWhiteSpace(text),
            int count => count == 0,
            System.Collections.ICollection items => items.Count == 0,
            _ => false,
        };
        return isEmpty == (parameter as string == "empty") ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}
