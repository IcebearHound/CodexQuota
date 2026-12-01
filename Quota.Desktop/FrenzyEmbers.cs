using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Quota.Desktop;

public sealed class FrenzyEmbers : FrameworkElement
{
    private readonly record struct Ember(double X, double Y, double Rise, double Drift, double Radius, double Seconds, double Phase, bool Gold = false);

    // The hottest flecks rise beside the icon; smaller sparks drift along the edges of the wordmark.
    private static readonly Ember[] Sparks =
    [
        new(.03, .76, .55,  .05, .73, 1.75, .58, true),
        new(.19, .72, .56, -.04, .88, 2.03, .74),
        new(.12, .58, .53,  .02, .50, 1.67, .55),
        new(.23, .28, .22,  .06, .70, 2.32, .44, true),
        new(.42, .25, .21,  .07, .55, 2.65, .63),
        new(.68, .27, .20,  .05, .64, 2.43, .74, true),
        new(.89, .25, .19,  .06, .44, 2.80, .34),
        new(.40, .97, .16,  .07, .52, 2.46, .35),
        new(.77, .97, .16,  .05, .70, 2.26, .56, true)
    ];
    private static readonly Brush Copper = FrozenBrush(Color.FromRgb(219, 76, 53));
    private static readonly Brush Gold = FrozenBrush(Color.FromRgb(241, 151, 67));
    private readonly DrawingVisual embers = new();
    private readonly Stopwatch clock = new();
    private readonly DispatcherTimer frames = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(42) };

    internal bool IsAnimating => frames.IsEnabled;

    public FrenzyEmbers()
    {
        AddVisualChild(embers);
        ClipToBounds = true;
        IsHitTestVisible = false;
        frames.Tick += (_, _) => DrawSparks();
        Loaded += (_, _) => { SystemParameters.StaticPropertyChanged += SystemSettingsChanged; UpdatePlayback(); };
        Unloaded += (_, _) => { SystemParameters.StaticPropertyChanged -= SystemSettingsChanged; UpdatePlayback(); };
        IsVisibleChanged += (_, _) => UpdatePlayback();
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? embers : throw new ArgumentOutOfRangeException(nameof(index));

    private void SystemSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast)) UpdatePlayback();
    }

    private void UpdatePlayback()
    {
        var show = IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
        if (show == frames.IsEnabled) return;
        if (show) { clock.Restart(); DrawSparks(); frames.Start(); }
        else { frames.Stop(); clock.Reset(); using var drawing = embers.RenderOpen(); }
    }

    private void DrawSparks()
    {
        using var drawing = embers.RenderOpen();
        var time = clock.Elapsed.TotalSeconds;
        foreach (var spark in Sparks)
        {
            var progress = (time / spark.Seconds + spark.Phase) % 1;
            var fade = Math.Sin(progress * Math.PI);
            var center = new Point(
                (spark.X + spark.Drift * progress) * ActualWidth + 1.3 * Math.Sin(progress * 2 * Math.PI),
                (spark.Y - spark.Rise * progress) * ActualHeight);
            var radius = spark.Radius * (1 - 0.32 * progress);
            var brush = spark.Gold ? Gold : Copper;
            drawing.PushOpacity(0.15 * fade);
            drawing.DrawEllipse(brush, null, center, radius * 2.25, radius * 2.25);
            drawing.Pop();
            drawing.PushOpacity(0.76 * fade);
            drawing.DrawEllipse(brush, null, center, radius, radius * 1.25);
            drawing.Pop();
        }
    }

    private static Brush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
