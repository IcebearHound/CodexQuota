using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Quota.Desktop;

public sealed class RefreshStatusViewModel : Observable
{
    public bool IsBusy { get; private set; }
    internal void Update(bool busy)
    {
        if (IsBusy == busy) return;
        IsBusy = busy;
        Raise(nameof(IsBusy));
    }
}

public sealed class RefreshGlyph : Decorator
{
    public static readonly DependencyProperty IsBusyProperty = DependencyProperty.Register(nameof(IsBusy), typeof(bool),
        typeof(RefreshGlyph), new PropertyMetadata(false, (item, _) => ((RefreshGlyph)item).UpdatePlayback()));
    public bool IsBusy { get => (bool)GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }

    private readonly RotateTransform rotation = new();
    private readonly AppIcon icon = new() { Kind = "refresh-cw", Width = 14, Height = 14, RenderTransformOrigin = new Point(.5, .5) };

    public RefreshGlyph()
    {
        Child = icon;
        icon.RenderTransform = rotation;
        Loaded += (_, _) => { SystemParameters.StaticPropertyChanged += AnimationChanged; UpdatePlayback(); };
        Unloaded += (_, _) => { SystemParameters.StaticPropertyChanged -= AnimationChanged; UpdatePlayback(); };
        IsVisibleChanged += (_, _) => UpdatePlayback();
    }

    private void AnimationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) UpdatePlayback();
    }

    private void UpdatePlayback()
    {
        icon.Kind = IsBusy ? "loader-circle" : "refresh-cw";
        rotation.BeginAnimation(RotateTransform.AngleProperty, IsBusy && IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation
            ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever }
            : null);
    }
}
