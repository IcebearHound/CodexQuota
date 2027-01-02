using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;

public sealed class AttentionNotificationWindow : Window
{
    private readonly TextBlock heading = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock message = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 68, Margin = new Thickness(0, 5, 0, 0) };
    private readonly AppIcon icon = new() { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 12, 0) };
    private readonly DispatcherTimer dismissTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly Border body = new() { BorderThickness = new Thickness(1) };
    private readonly TextBlock sourceText = new() { FontSize = 11, Margin = new Thickness(0, 5, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button secondaryAction;
    private readonly Button openAction;
    private Action? secondaryClick;
    private Action? openContent;
    internal string NotificationKey { get; private set; } = "";
    internal event EventHandler? NotificationDismissed;

    public AttentionNotificationWindow()
    {
        Width = 332; SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false; ShowActivated = false; Topmost = true;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        SetResourceReference(BackgroundProperty, "Background");
        SetResourceReference(ForegroundProperty, "Text");
        message.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        WindowChrome.SetWindowChrome(this, new() { CaptionHeight = 0, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false });

        var row = new Grid { Margin = new Thickness(10, 10, 12, 10) };
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var content = new Grid();
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new());
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.Children.Add(icon);
        var text = new StackPanel(); text.Children.Add(heading); text.Children.Add(message);
        Grid.SetColumn(text, 1); content.Children.Add(text);
        var arrow = new AppIcon { Kind = "chevron-right", Width = 13, Height = 13, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        arrow.SetResourceReference(AppIcon.ForegroundProperty, "Muted");
        Grid.SetColumn(arrow, 2); content.Children.Add(arrow);
        openAction = new Button { Content = content, Style = (Style)FindResource("NotificationOpenButton"), Padding = new Thickness(5) };
        openAction.Click += (_, _) => OpenAndDismiss(openContent);
        row.Children.Add(openAction);
        var actions = new StackPanel { Margin = new Thickness(38, 0, 0, 3) }; actions.Children.Add(sourceText);
        secondaryAction = SettingsControls.Action(MainWindow.EnableFrenzyLabel, "flame", () => OpenAndDismiss(secondaryClick));
        secondaryAction.Margin = new Thickness(0, 7, 0, 0);
        secondaryAction.HorizontalAlignment = HorizontalAlignment.Left;
        actions.Children.Add(secondaryAction);
        Grid.SetRow(actions, 1); row.Children.Add(actions);
        var close = new Button
        {
            Content = new AppIcon { Kind = "x", Width = 14, Height = 14 },
            Style = (Style)FindResource("IconButton"), Width = 24, Height = 24,
            Padding = new Thickness(0), Margin = new Thickness(3, 0, -3, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        close.ToolTip = L.T("关闭"); AutomationProperties.SetName(close, L.T("关闭"));
        close.Click += (_, _) => Dismiss();
        Grid.SetColumn(close, 1); row.Children.Add(close);
        body.Child = row;
        body.SetResourceReference(Border.BackgroundProperty, "Background");
        body.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        Content = body;

        SourceInitialized += (_, _) => ((HwndSource)PresentationSource.FromVisual(this)).AddHook(MouseActivation);
        dismissTimer.Tick += (_, _) => Dismiss();
        MouseEnter += (_, _) => dismissTimer.Stop();
        MouseLeave += (_, _) => { if (IsVisible) dismissTimer.Start(); };
        Closed += (_, _) => dismissTimer.Stop();
    }

    internal void Present(string key, string title, string detail, string glyph, string color, Window anchor, bool atTaskbar,
        string? source, bool redBorder, Action openContent, Action? openFrenzy = null)
    {
        NotificationKey = key; Title = title; heading.Text = title; message.Text = detail;
        icon.Kind = glyph; icon.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        if (redBorder) body.BorderBrush = icon.Foreground;
        else body.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        sourceText.Inlines.Clear();
        sourceText.Visibility = source == Quota.Core.PromotionalResetFeed.Source ? Visibility.Visible : Visibility.Collapsed;
        if (sourceText.Visibility == Visibility.Visible) sourceText.Inlines.Add(ResetStatusViewModel.SourceLink());
        var profile = key is MainWindow.ProfileWarningKey or MainWindow.HangWarningKey;
        secondaryClick = profile ? openContent : openFrenzy;
        this.openContent = openContent;
        openAction.ToolTip = L.F("打开相关内容", "Open related content");
        AutomationProperties.SetName(openAction, L.F("打开相关内容：{0}", "Open related content: {0}", title));
        AutomationProperties.SetHelpText(openAction, detail);
        var caption = key == MainWindow.HangWarningKey ? L.F("查看诊断", "View diagnostics") : profile ? L.F("查看修复选项", "Review repair options") : MainWindow.EnableFrenzyLabel;
        secondaryAction.Content = SettingsControls.Label(caption, profile ? "shield-check" : "flame", 12);
        AutomationProperties.SetName(secondaryAction, caption);
        secondaryAction.Visibility = secondaryClick is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(this, title + Environment.NewLine + detail);
        var anchorHandle = new WindowInteropHelper(anchor).Handle;
        if (!MonitorGeometry.FromWindow(anchorHandle, out _, out var area)) return;
        var scale = Math.Max(1, GetDpiForWindow(anchorHandle)) / 96d;
        MaxWidth = area.Width / scale; MaxHeight = area.Height / scale;
        ((FrameworkElement)Content).Measure(new Size(Math.Min(Width, MaxWidth), MaxHeight));
        var height = Math.Max(1, ((FrameworkElement)Content).DesiredSize.Height);
        var width = Math.Min((int)Math.Ceiling(Width * scale), area.Width);
        var pixelsHigh = Math.Min((int)Math.Ceiling(height * scale), area.Height);
        var left = (int)area.Right - width - (int)(12 * scale);
        var top = (int)area.Bottom - pixelsHigh - (int)(12 * scale);
        if (atTaskbar && GetWindowRect(anchorHandle, out var bounds))
        {
            var rect = new PixelRect(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
            var target = TaskbarLayout.PlaceFlyout(rect, rect, area, scale, height);
            left = target.Left; top = target.Top; width = target.Width; pixelsHigh = target.Height;
        }
        // Position the native surface before revealing it, without activating the window.
        Opacity = 0; Show();
        if (!SetWindowPos(new WindowInteropHelper(this).Handle, -1, Math.Max(area.Left, left), Math.Max(area.Top, top), width, pixelsHigh, 0x0010 | 0x0040))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        Opacity = 1;
        dismissTimer.Stop(); if (!IsMouseOver) dismissTimer.Start();
    }

    internal void Dismiss()
    {
        dismissTimer.Stop();
        secondaryClick = null;
        openContent = null;
        if (!IsVisible) return;
        Hide();
        NotificationDismissed?.Invoke(this, EventArgs.Empty);
    }
    private void OpenAndDismiss(Action? open)
    {
        Dismiss();
        open?.Invoke();
    }
    private static nint MouseActivation(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x0021) return 0;
        handled = true; return 3; // MA_NOACTIVATE: clicks don't focus the toast itself.
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out NativeRect rectangle);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
