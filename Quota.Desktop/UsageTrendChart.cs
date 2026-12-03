using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;

namespace Quota.Desktop;

internal sealed record ChartResetMark(double Position, bool Early, string Label);

/// <summary>A column plot for duration, a segmented area plot for rates. Null bins have no mark.</summary>
public sealed class UsageTrendChart : FrameworkElement
{
    private double?[] values = [];
    private string[] labels = [];
    private string unit = "";
    private bool columns;
    private int selected = -1;
    private ChartResetMark[] resets = [];
    private const double Left = 39, Right = 14, Top = 10, Bottom = 23;
    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(nameof(Ink), typeof(Brush),
        typeof(UsageTrendChart), new FrameworkPropertyMetadata(Brushes.Teal, FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush Ink { get => (Brush)GetValue(InkProperty); set => SetValue(InkProperty, value); }
    private Brush Resource(string key) => (Brush)FindResource(key);

    public UsageTrendChart()
    {
        Focusable = true;
        MouseMove += (_, e) =>
        {
            var x = e.GetPosition(this).X;
            Pick(IndexAt(x));
            if (resets.Length == 0) return;
            var near = resets.MinBy(mark => Math.Abs(MarkX(mark) - x))!;
            ToolTip = Math.Abs(MarkX(near) - x) <= 5 ? near.Label : null;
        };
        MouseLeave += (_, _) => { if (!IsKeyboardFocused) Pick(-1); };
        MouseLeftButtonDown += (_, e) => { Focus(); Pick(IndexAt(e.GetPosition(this).X)); };
        GotKeyboardFocus += (_, _) => { if (selected < 0) Pick(0); };
        LostKeyboardFocus += (_, _) => Pick(-1);
        KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Left or Key.Right or Key.Home or Key.End) || values.Length == 0) return;
            Pick(e.Key switch { Key.Home => 0, Key.End => values.Length - 1, Key.Left => Math.Max(0, selected - 1),
                _ => Math.Min(values.Length - 1, selected + 1) }); e.Handled = true;
        };
    }

    internal void SetSeries(double?[] data, string[] ticks, bool bars, string units, string color, ChartResetMark[]? marks = null)
    {
        if (data.Length != values.Length) selected = -1;
        values = data; labels = ticks; columns = bars; unit = units;
        resets = marks ?? []; ToolTip = null;
        SetResourceReference(InkProperty, color);
        AutomationProperties.SetHelpText(this, L.F("使用左右方向键逐项查看。", "Use the arrow keys to inspect each period."));
        UpdateName(); InvalidateVisual();
    }
    private void Pick(int next)
    {
        if (next == selected) return;
        selected = next; UpdateName(); InvalidateVisual();
    }
    private string Readout(int i) => labels[i] + "  ·  " + (values[i] is { } v
        ? $"{StatisticsDashboard.FormatValue(v)} {unit}" : L.F("无采样", "No sample"));
    private void UpdateName()
    {
        var name = selected >= 0 && selected < values.Length
            ? string.Join(" · ", new[] { Readout(selected) }.Concat(resets.Where(m => (int)(m.Position * values.Length) == selected).Select(m => m.Label)))
            : L.F("趋势图", "Trend chart");
        AutomationProperties.SetName(this, name);
    }
    private int IndexAt(double x) => values.Length == 0 || x < Left || x > ActualWidth - Right ? -1
        : Math.Min(values.Length - 1, (int)((x - Left) * values.Length / Math.Max(1, ActualWidth - Left - Right)));
    private double MarkX(ChartResetMark mark) => Left + mark.Position * (ActualWidth - Left - Right);
    private FormattedText Text(string s, Brush ink, double size = 11) => new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface("Segoe UI, Microsoft YaHei UI"), size, ink, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth - Left - Right; var height = ActualHeight - Top - Bottom;
        if (width < 1 || height < 1 || values.Length == 0) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var peak = values.Max() ?? 0;
        var magnitude = peak > 0 ? Math.Pow(10, Math.Floor(Math.Log10(peak))) : 1;
        var norm = peak / magnitude;
        var scale = magnitude * (norm <= 1 ? 1 : norm <= 2 ? 2 : norm <= 4 ? 4 : norm <= 6 ? 6 : 10);
        var baseline = Top + height;
        var step = width / values.Length;
        var muted = Resource("Muted"); var grid = new Pen(Resource("BorderBrush"), 1);
        double X(int i) => Left + step * (i + .5);
        double Y(double v) => baseline - height * v / scale;
        for (int n = 0; n <= 2; n++)
        {
            var v = scale * n / 2;
            if (peak > 0 || n == 0)
            {
                var label = Text(v.ToString("0.###"), muted);
                dc.DrawText(label, new(Math.Max(0, Left - label.Width - 8), Y(v) - label.Height / 2));
            }
            dc.DrawLine(grid, new(Left, Y(v)), new(Left + width, Y(v)));
        }
        var ticks = Math.Min(values.Length, width < 350 ? 4 : 7);
        for (int t = 0; t < ticks; t++)
        {
            var i = (int)Math.Round(t * (values.Length - 1d) / (ticks - 1));
            var label = Text(labels[i], muted);
            dc.DrawText(label, new(Math.Clamp(X(i) - label.Width / 2, 0, ActualWidth - label.Width), baseline + 5));
        }
        if (columns)
        {
            var bar = Math.Min(49, step * .64);
            for (int i = 0; i < values.Length; i++)
                if (values[i] is { } v)
                {
                    var h = Math.Max(2, baseline - Y(v));
                    dc.DrawRoundedRectangle(Ink, null, new(X(i) - bar / 2, baseline - h, bar, h), 2.5, 2.5);
                }
        }
        else
        {
            // Start a new path after every missing period instead of implying continuous measurement.
            var pen = new Pen(Ink, 2.3) { LineJoin = PenLineJoin.Round };
            for (int i = 0; i < values.Length;)
            {
                if (values[i] is null) { i++; continue; }
                var start = i;
                while (i + 1 < values.Length && values[i + 1].HasValue) i++;
                var path = new StreamGeometry();
                using (var g = path.Open())
                {
                    g.BeginFigure(new(X(start), baseline), true, true);
                    for (int j = start; j <= i; j++) g.LineTo(new(X(j), Y(values[j]!.Value)), true, false);
                    g.LineTo(new(X(i), baseline), true, false);
                }
                dc.PushOpacity(.12); dc.DrawGeometry(Ink, null, path); dc.Pop();
                for (int j = start; j <= i; j++)
                {
                    var p = new Point(X(j), Y(values[j]!.Value));
                    if (j > start) dc.DrawLine(pen, new(X(j - 1), Y(values[j - 1]!.Value)), p);
                    dc.DrawEllipse(Ink, null, p, 2.8, 2.8);
                }
                i++;
            }
        }
        foreach (var mark in resets)
        {
            var x = MarkX(mark); var ink = Resource(mark.Early ? "DataAmber" : "DataBlue");
            var y = mark.Early ? Top + 7 : Top;
            dc.PushOpacity(mark.Early ? .85 : .38);
            dc.DrawLine(new Pen(ink, 1) { DashStyle = mark.Early ? DashStyles.Dash : DashStyles.Dot }, new(x, y), new(x, baseline));
            dc.Pop();
            if (mark.Early)
            {
                dc.PushTransform(new RotateTransform(45, x, y)); dc.DrawRectangle(ink, null, new(x-2.8, y-2.8, 5.6, 5.6)); dc.Pop();
            }
            else dc.DrawEllipse(Resource("InputFill"), new Pen(ink, 1.3), new(x, y), 2.5, 2.5);
        }
        if (selected >= 0 && selected < values.Length)
        {
            var x = X(selected);
            dc.DrawLine(new Pen(muted, 1) { DashStyle = DashStyles.Dot }, new(x, Top), new(x, baseline));
            var label = Text(Readout(selected), Resource("Text"), 12);
            var left = Math.Clamp(x - label.Width / 2 - 7, 0, Math.Max(0, ActualWidth - label.Width - 14));
            dc.DrawRoundedRectangle(Resource("InputFill"), grid, new(left, 0, label.Width + 14, label.Height + 6), 5, 5);
            dc.DrawText(label, new(left + 7, 3));
        }
    }
}
