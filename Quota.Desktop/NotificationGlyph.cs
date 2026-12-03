using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Quota.Desktop;

public sealed class NotificationGlyph : Grid
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(string),
        typeof(NotificationGlyph), new PropertyMetadata("bell", (target, args) => ((NotificationGlyph)target).icon.Kind = (string)args.NewValue));
    public string Kind { get => (string)GetValue(KindProperty); set => SetValue(KindProperty, value); }

    public static readonly DependencyProperty CompactProperty = DependencyProperty.Register(nameof(Compact), typeof(bool),
        typeof(NotificationGlyph), new PropertyMetadata(false, (target, _) => ((NotificationGlyph)target).ArrangeBadge()));
    public bool Compact { get => (bool)GetValue(CompactProperty); set => SetValue(CompactProperty, value); }

    // Set the state on the shortcut so its glyph and accessible status share one binding.
    public static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached("State", typeof(NotificationBadge),
        typeof(NotificationGlyph), new FrameworkPropertyMetadata(NotificationBadge.None, FrameworkPropertyMetadataOptions.Inherits, StateChanged));
    public static NotificationBadge GetState(DependencyObject target) => (NotificationBadge)target.GetValue(StateProperty);
    public static void SetState(DependencyObject target, NotificationBadge value) => target.SetValue(StateProperty, value);

    private readonly AppIcon icon = new() { Kind = "bell", Width = double.NaN, Height = double.NaN,
        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
    private readonly Ellipse dot = new() { Width = 5, Height = 5, Visibility = Visibility.Collapsed };
    private readonly Polygon diamond = new() { Points = new() { new(4, 0), new(8, 4), new(4, 8), new(0, 4) },
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
    private readonly Ellipse halo = new() { StrokeThickness = 1.5, Opacity = 0 };
    private readonly Grid badge = new() { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };

    public NotificationGlyph()
    {
        Width = Height = 14;
        IsHitTestVisible = false;
        Children.Add(icon);
        dot.SetResourceReference(Shape.FillProperty, "Accent");
        diamond.SetResourceReference(Shape.FillProperty, "Warning");
        halo.SetResourceReference(Shape.StrokeProperty, "Warning");
        badge.Children.Add(halo); badge.Children.Add(dot); badge.Children.Add(diamond);
        Children.Add(badge);
        ArrangeBadge();
        Loaded += (_, _) => SystemParameters.StaticPropertyChanged += MotionPreferenceChanged;
        Unloaded += (_, _) => { SystemParameters.StaticPropertyChanged -= MotionPreferenceChanged; StopPulse(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) StopPulse(); };
    }

    private void ArrangeBadge()
    {
        icon.Width = icon.Height = Compact ? 12 : double.NaN;
        icon.HorizontalAlignment = Compact ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        icon.VerticalAlignment = Compact ? VerticalAlignment.Bottom : VerticalAlignment.Stretch;
        icon.Margin = Compact ? new Thickness(0, 0, 0, 1) : new Thickness(0);
        badge.Width = badge.Height = Compact ? 7 : 8;
        badge.Margin = Compact ? new Thickness(0, 1, 0, 0) : new Thickness(0, -3, -3, 0);
        dot.Width = dot.Height = Compact ? 4 : 5;
        diamond.Width = diamond.Height = Compact ? 6 : 7;
        halo.RenderTransform = Compact ? Transform.Identity : new ScaleTransform(1.45, 1.45, 4, 4);
    }

    private static void StateChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var state = (NotificationBadge)args.NewValue;
        if (target is NotificationGlyph glyph) glyph.UpdateBadge(state);
        else if (target is Button or MenuItem)
        {
            var shortcut = (FrameworkElement)target;
            if (state == NotificationBadge.None) shortcut.ClearValue(AutomationProperties.ItemStatusProperty);
            else shortcut.SetResourceReference(AutomationProperties.ItemStatusProperty,
                state == NotificationBadge.Important ? "Loc.有重要未读通知" : "Loc.有未读通知");
        }
    }

    private void UpdateBadge(NotificationBadge state)
    {
        dot.Visibility = state == NotificationBadge.Unread ? Visibility.Visible : Visibility.Collapsed;
        diamond.Visibility = state == NotificationBadge.Important ? Visibility.Visible : Visibility.Collapsed;
        if (state != NotificationBadge.Important || !IsLoaded || !IsVisible || !SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast)
        {
            StopPulse();
            return;
        }
        var pulse = new DoubleAnimation(0, .6, TimeSpan.FromMilliseconds(440))
        {
            AutoReverse = true, RepeatBehavior = new RepeatBehavior(2), FillBehavior = FillBehavior.Stop,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Timeline.SetDesiredFrameRate(pulse, 30);
        halo.BeginAnimation(OpacityProperty, pulse);
    }

    private void MotionPreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast)) StopPulse();
    }

    private void StopPulse() => halo.BeginAnimation(OpacityProperty, null);
}
