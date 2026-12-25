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
        typeof(NotificationGlyph), new PropertyMetadata("bell-compact", (target, _) => ((NotificationGlyph)target).UpdateIcon()));
    public string Kind { get => (string)GetValue(KindProperty); set => SetValue(KindProperty, value); }

    // Set the state on the shortcut so its glyph and accessible status share one binding.
    public static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached("State", typeof(NotificationBadge),
        typeof(NotificationGlyph), new FrameworkPropertyMetadata(NotificationBadge.None, FrameworkPropertyMetadataOptions.Inherits, StateChanged));
    public static NotificationBadge GetState(DependencyObject target) => (NotificationBadge)target.GetValue(StateProperty);
    public static void SetState(DependencyObject target, NotificationBadge value) => target.SetValue(StateProperty, value);

    private readonly AppIcon icon = new() { Width = double.NaN, Height = double.NaN,
        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
    private readonly Ellipse dot = new() { Width = 5, Height = 5, Visibility = Visibility.Collapsed };
    private readonly Polygon diamond = new() { Points = new() { new(4, 0), new(8, 4), new(4, 8), new(0, 4) },
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Width = 7, Height = 7, Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
    private readonly Ellipse halo = new() { StrokeThickness = 1.5, Opacity = 0, RenderTransform = new ScaleTransform(1.45, 1.45, 4, 4) };

    public NotificationGlyph()
    {
        Width = Height = 16;
        IsHitTestVisible = false;
        Children.Add(icon);
        dot.SetResourceReference(Shape.FillProperty, "Accent");
        diamond.SetResourceReference(Shape.FillProperty, "Warning");
        halo.SetResourceReference(Shape.StrokeProperty, "Warning");
        var badge = new Grid { Width = 8, Height = 8, Margin = new Thickness(0, -3, -3, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        badge.Children.Add(halo); badge.Children.Add(dot); badge.Children.Add(diamond);
        Children.Add(badge);
        UpdateIcon();
        Loaded += (_, _) => SystemParameters.StaticPropertyChanged += MotionPreferenceChanged;
        Unloaded += (_, _) => { SystemParameters.StaticPropertyChanged -= MotionPreferenceChanged; StopPulse(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) StopPulse(); };
    }

    private void UpdateIcon()
    {
        var state = GetState(this);
        icon.Kind = Kind;
        icon.Filled = Kind == "bell-compact" && state != NotificationBadge.None;
        if (icon.Filled)
            icon.SetResourceReference(AppIcon.ForegroundProperty, state == NotificationBadge.Important ? "Warning" : "Accent");
        else icon.ClearValue(AppIcon.ForegroundProperty);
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
        UpdateIcon();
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
