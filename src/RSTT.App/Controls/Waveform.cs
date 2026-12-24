using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace RSTT.App.Controls;

/// <summary>Draws the loudness of the last few seconds as bars that move from right to left.</summary>
public sealed class Waveform : FrameworkElement
{
    private const double BarWidth = 3;
    private const double BarSpacing = 6;

    public static readonly DependencyProperty PeakProperty = DependencyProperty.Register(
        nameof(Peak), typeof(double), typeof(Waveform),
        new PropertyMetadata(0d, (element, _) => ((Waveform)element).Start()));

    public static readonly DependencyProperty BarBrushProperty = DependencyProperty.Register(
        nameof(BarBrush), typeof(System.Windows.Media.Brush), typeof(Waveform),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IdleBrushProperty = DependencyProperty.Register(
        nameof(IdleBrush), typeof(System.Windows.Media.Brush), typeof(Waveform),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly DispatcherTimer _timer;
    private readonly Queue<double> _heights = new();

    public Waveform()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(70) };
        _timer.Tick += (_, _) => Advance();
        Unloaded += (_, _) => _timer.Stop();
    }

    /// <summary>The loudest sample since the last report, from 0 to 1.</summary>
    public double Peak
    {
        get => (double)GetValue(PeakProperty);
        set => SetValue(PeakProperty, value);
    }

    public System.Windows.Media.Brush? BarBrush
    {
        get => (System.Windows.Media.Brush?)GetValue(BarBrushProperty);
        set => SetValue(BarBrushProperty, value);
    }

    public System.Windows.Media.Brush? IdleBrush
    {
        get => (System.Windows.Media.Brush?)GetValue(IdleBrushProperty);
        set => SetValue(IdleBrushProperty, value);
    }

    /// <summary>Adds the current loudness. Stops by itself once only silence is left to show.</summary>
    internal void Advance()
    {
        // The square root keeps quiet speech visible next to loud passages.
        _heights.Enqueue(Math.Sqrt(Math.Clamp(Peak, 0, 1)));
        var capacity = Math.Max(1, (int)(ActualWidth / BarSpacing));
        while (_heights.Count > capacity)
        {
            _heights.Dequeue();
        }

        if (_heights.All(height => height < 0.01))
        {
            _heights.Clear();
            _timer.Stop();
        }

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var capacity = (int)(ActualWidth / BarSpacing);
        var heights = _heights.ToArray();
        for (var index = 0; index < capacity; index++)
        {
            var position = heights.Length - capacity + index;
            var value = position >= 0 ? heights[position] : 0;
            var height = Math.Max(BarWidth, value * ActualHeight);
            drawingContext.DrawRoundedRectangle(
                value < 0.01 ? IdleBrush : BarBrush,
                null,
                new Rect(index * BarSpacing, (ActualHeight - height) / 2, BarWidth, height),
                BarWidth / 2,
                BarWidth / 2);
        }
    }

    private void Start()
    {
        if (Peak > 0 && IsVisible)
        {
            _timer.Start();
        }
    }
}
