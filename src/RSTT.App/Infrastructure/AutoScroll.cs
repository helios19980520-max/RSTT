using System.Windows;
using System.Windows.Controls;

namespace RSTT.App.Infrastructure;

/// <summary>Keeps a list at its end while it grows, unless the user scrolled up to read.</summary>
public static class AutoScroll
{
    public static readonly DependencyProperty FollowEndProperty = DependencyProperty.RegisterAttached(
        "FollowEnd", typeof(bool), typeof(AutoScroll), new PropertyMetadata(false, OnFollowEndChanged));

    public static bool GetFollowEnd(DependencyObject element) => (bool)element.GetValue(FollowEndProperty);

    public static void SetFollowEnd(DependencyObject element, bool value) => element.SetValue(FollowEndProperty, value);

    private static void OnFollowEndChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is ScrollViewer viewer && eventArgs.NewValue is true)
        {
            viewer.ScrollChanged += OnScrollChanged;
        }
    }

    private static void OnScrollChanged(object sender, ScrollChangedEventArgs eventArgs)
    {
        if (eventArgs.ExtentHeightChange == 0 && eventArgs.ViewportHeightChange == 0)
        {
            return;
        }

        var viewer = (ScrollViewer)sender;
        var previousEnd = eventArgs.ExtentHeight - eventArgs.ExtentHeightChange
            - (eventArgs.ViewportHeight - eventArgs.ViewportHeightChange);
        var previousOffset = eventArgs.VerticalOffset - eventArgs.VerticalChange;
        if (previousOffset >= previousEnd - 24)
        {
            viewer.ScrollToEnd();
        }
    }
}
