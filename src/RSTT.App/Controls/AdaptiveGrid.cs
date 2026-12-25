using System.Windows;
using System.Windows.Controls.Primitives;

namespace RSTT.App.Controls;

/// <summary>A grid of equal cells that uses as many columns as fit.</summary>
public sealed class AdaptiveGrid : UniformGrid
{
    public static readonly DependencyProperty MinimumColumnWidthProperty = DependencyProperty.Register(
        nameof(MinimumColumnWidth), typeof(double), typeof(AdaptiveGrid),
        new FrameworkPropertyMetadata(280d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double MinimumColumnWidth
    {
        get => (double)GetValue(MinimumColumnWidthProperty);
        set => SetValue(MinimumColumnWidthProperty, value);
    }

    protected override System.Windows.Size MeasureOverride(System.Windows.Size constraint)
    {
        if (!double.IsInfinity(constraint.Width))
        {
            Columns = Math.Max(1, (int)(constraint.Width / MinimumColumnWidth));
        }

        return base.MeasureOverride(constraint);
    }
}
