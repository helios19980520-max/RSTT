using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace RSTT.App.Infrastructure;

/// <summary>Shows an element while the bound value equals the parameter.</summary>
public sealed class EqualToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Equals(value, parameter) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}
