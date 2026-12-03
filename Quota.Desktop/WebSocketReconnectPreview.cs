using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Quota.Desktop;

internal sealed class WebSocketReconnectPreview : StackPanel
{
    private const int LastRetry = 5;
    private const int HttpsFallback = 6;
    private const int ProxyConnected = 7;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(540) };
    private readonly TextBlock status = DialogLayout.Text("", 20);
    private readonly TextBlock route = DialogLayout.Text("", 12, muted: true);
    private readonly AppIcon wifi = new() { Kind = "wifi", Width = 27, Height = 27 };
    private readonly Border[] steps = new Border[LastRetry];
    private int frame = 1;

    internal WebSocketReconnectPreview()
    {
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var replayLabel = L.F("重播连接演示", "Replay connection demo");
        var replay = new Button
        {
            Content = new AppIcon { Kind = "rotate-cw", Width = 14, Height = 14 },
            Style = (Style)Application.Current.FindResource("IconButton"), Width = 28, Height = 28,
            ToolTip = replayLabel, Visibility = SystemParameters.ClientAreaAnimation ? Visibility.Visible : Visibility.Collapsed
        };
        AutomationProperties.SetName(replay, replayLabel);
        replay.Click += (_, _) => Play();
        DockPanel.SetDock(replay, Dock.Right); top.Children.Add(replay);
        var label = DialogLayout.Text(L.F("连接演示", "CONNECTION DEMO"), 11, muted: true);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.FontWeight = FontWeights.SemiBold; label.Margin = new Thickness(0);
        top.Children.Add(label); Children.Add(top);

        var row = new Grid();
        row.ColumnDefinitions.Add(new() { Width = new GridLength(58) });
        row.ColumnDefinitions.Add(new());
        var icon = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(12), Child = wifi,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(Border.BackgroundProperty, "SidebarFill");
        row.Children.Add(icon);
        var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        status.FontWeight = FontWeights.SemiBold; status.Margin = new Thickness(0, 0, 0, 3);
        route.Margin = new Thickness(0);
        details.Children.Add(status); details.Children.Add(route);
        Grid.SetColumn(details, 1); row.Children.Add(details); Children.Add(row);

        var progress = new UniformGrid { Columns = LastRetry, Margin = new Thickness(0, 13, -4, 0), IsHitTestVisible = false };
        for (var i = 0; i < steps.Length; i++)
        {
            steps[i] = new Border { Height = 3, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 4, 0) };
            progress.Children.Add(steps[i]);
        }
        Children.Add(progress);
        timer.Tick += (_, _) =>
        {
            ShowFrame(frame + 1, pulse: true);
            if (frame == ProxyConnected) timer.Stop();
            else if (frame == HttpsFallback) timer.Interval = TimeSpan.FromMilliseconds(950);
        };
        Loaded += (_, _) => { if (IsVisible) Play(); };
        Unloaded += (_, _) => timer.Stop();
        IsVisibleChanged += (_, _) => { if (!IsVisible) timer.Stop(); };
        ShowFrame(1);
    }

    private void Play()
    {
        timer.Stop();
        ShowFrame(1);
        if (!SystemParameters.ClientAreaAnimation || !IsVisible) return;
        timer.Interval = TimeSpan.FromMilliseconds(540);
        timer.Start();
    }

    internal void ShowFrame(int value, bool pulse = false)
    {
        frame = Math.Clamp(value, 1, ProxyConnected);
        var connected = frame == ProxyConnected;
        status.Text = frame switch
        {
            HttpsFallback => L.F("已回退到 HTTPS", "Fell back to HTTPS"),
            ProxyConnected => L.F("WebSocket 已连接", "WebSocket connected"),
            _ => L.F("正在重连 {0}/5", "Reconnecting… {0}/5", frame)
        };
        route.Text = frame switch
        {
            HttpsFallback => L.F("WebSocket 重试用尽", "WebSocket retries exhausted"),
            ProxyConnected => L.F("连接已通过代理", "Connected through the proxy"),
            _ => L.F("WebSocket 未走代理", "WebSocket is bypassing the proxy")
        };
        wifi.SetResourceReference(AppIcon.ForegroundProperty, connected ? "DataTeal" : "Warning");
        wifi.BeginAnimation(OpacityProperty, pulse && SystemParameters.ClientAreaAnimation
            ? new DoubleAnimation(.4, 1, TimeSpan.FromMilliseconds(330)) { FillBehavior = FillBehavior.Stop } : null);
        for (var i = 0; i < steps.Length; i++)
            steps[i].SetResourceReference(Border.BackgroundProperty, connected ? "DataTeal" : i < frame ? "Warning" : "BorderBrush");
    }
}
