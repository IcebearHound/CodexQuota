using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Quota.Desktop;

// Both the pace scale and the window comparisons use the same coordinates for the
// bar and its reference tick. Only the pace scale has a moving pointer.
public sealed class QuotaMeter : Control
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value),
        typeof(double), typeof(QuotaMeter), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ReferenceProperty = DependencyProperty.Register(nameof(Reference),
        typeof(double), typeof(QuotaMeter), new FrameworkPropertyMetadata(100d, FrameworkPropertyMetadataOptions.AffectsRender));
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Reference { get => (double)GetValue(ReferenceProperty); set => SetValue(ReferenceProperty, value); }
    public bool IsPace { get; set; }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var inset = IsPace ? 5 : 1;
        var width = ActualWidth - 2 * inset;
        if (width <= 0 || ActualHeight < 10) return;
        var y = ActualHeight / 2;
        double X(double value) => inset + width * Math.Clamp(value / (IsPace ? 200 : 100), 0, 1);
        var end = X(Value);
        var tick = X(Reference);
        var half = IsPace ? 2.5 : 3.5;
        var track = new Rect(inset, y - half, width, half * 2);
        dc.DrawRoundedRectangle(Background, null, track, half, half);
        if (end > inset)
            dc.DrawRoundedRectangle(Foreground, null, new Rect(inset, track.Y, end - inset, track.Height), half, half);
        dc.DrawRoundedRectangle(BorderBrush, null, new Rect(tick - 1, 0, 2, ActualHeight), 1, 1);
        if (IsPace)
        {
            var center = new Point(end, y);
            dc.DrawEllipse(Foreground, null, center, 5, 5);
            dc.DrawEllipse((Brush)FindResource("Surface"), null, center, 2.5, 2.5);
        }
    }
}
