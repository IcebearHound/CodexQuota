using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class AccountHoverSmoke
{
    public static async Task Run(MainWindow main, string[] args)
    {
        var now = DateTimeOffset.Now;
        var subscription = new AccountViewModel(new() { Id = "current", Name = "工作账号" });
        // Only the single-gauge card has a shared line for cycle and global resets.
        subscription.SetSnapshot(new()
        {
            ResetCreditAvailableCount = 1, ResetCreditDetailsKnown = true,
            ResetCredits = [new() { Id = "test-card", ExpiryKnown = true, ExpiresAt = now.AddDays(10).ToUnixTimeSeconds() }],
            Buckets = [new() { Plan = "pro", Windows = [
                new() { UsedPercent = 37, DurationMinutes = 10080, ResetsAt = now.AddDays(4).AddHours(16).AddMinutes(15).ToUnixTimeSeconds() },
                new() { UsedPercent = 23, DurationMinutes = 300, ResetsAt = now.AddHours(2).ToUnixTimeSeconds() }
            ] }]
        });
        var api = new AccountViewModel(new() { Name = "赠送额度账号", ApiOrganizationId = "org-fixture", ApiCycleAllowanceUsd = 100 });
        api.SetSnapshot(new ApiCreditReading(53, 80, DateOnly.FromDateTime(now.AddDays(2).Date), 17).ToSnapshot("org-fixture"));
        var forecast = new PromotionalReset("hover-fixture", PromotionalResetKind.Global, now, now.AddMinutes(85), null);
        var reset = new ResetStatusViewModel();
        reset.Update(forecast, now);
        var groups = new ObservableCollection<AccountGroupViewModel>(AccountGroupViewModel.Build([subscription, api], reset));
        var strip = new TaskbarWidget(main, groups, null);
        var flyout = new TaskbarFlyout(strip, main, groups) { Left = SystemParameters.WorkArea.Left + 30, Top = SystemParameters.WorkArea.Top + 30 };
        var settings = (WidgetSettings)typeof(MainWindow).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
        var detailed = settings.DetailedTaskbar;
        Check(GetCursorPos(out var previous), "native hover smoke requires an interactive pointer");
        try
        {
            flyout.Show();
            foreach (var bar in new[] { false, true })
            {
                flyout.SetAccountLayout(bar);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                flyout.UpdateLayout();
                var cards = Descendants<Border>(flyout).Where(border => border.Name == "FlyoutAccountCard").ToArray();
                Check(cards.Length == 2, "both subscription and API cards rendered");
                var card = cards[0];
                var resetName = bar ? "BarReset" : "RingReset";
                var resetArea = Descendants<ContentControl>(card).Single(control => control.Name == resetName);
                var resetLine = Descendants<TextBlock>(resetArea).Single(text => text.Name == "CardResetLabel");
                var apiLine = Descendants<TextBlock>(cards[1]).Single(text => text.Name == "CardResetLabel");
                var originalText = "";
                foreach (var language in new[] { "en", "zh-CN" })
                {
                    L.Apply(language);
                    reset.Update(null, now);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    flyout.UpdateLayout();
                    var originalSize = (card.ActualHeight, flyout.ActualHeight, resetArea.ActualHeight);
                    originalText = resetLine.Text;
                    var originalApiText = apiLine.Text;
                    Check(originalText == groups[0].FocusWindow!.ResetText, "the single scheduled reset retains its original text");
                    reset.Update(forecast, now);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    flyout.UpdateLayout();
                    var expected = L.F("自然 4d16h · 全局 ≈1h", "Cycle 4d16h · Global ≈1h");
                    Check(resetLine.Text.StartsWith(expected) && apiLine.Text == originalApiText
                        && resetLine.TextWrapping == TextWrapping.NoWrap,
                        $"the same line labels both countdowns without changing API expiry ({resetLine.Text}; API: {apiLine.Text})");
                    Check(originalSize == (card.ActualHeight, flyout.ActualHeight, resetArea.ActualHeight),
                        $"the forecast leaves the original card, panel and reset line height unchanged ({language}, bar: {bar})");
                    var text = new FormattedText(resetLine.Text, CultureInfo.GetCultureInfo(language), resetLine.FlowDirection,
                        new Typeface(resetLine.FontFamily, resetLine.FontStyle, resetLine.FontWeight, resetLine.FontStretch),
                        resetLine.FontSize, resetLine.Foreground, VisualTreeHelper.GetDpi(resetLine).PixelsPerDip);
                    var rendered = resetLine.TransformToAncestor(resetArea).TransformBounds(new Rect(0, 0, text.Width, text.Height));
                    Check(text.Width <= resetLine.ActualWidth + 1 && rendered.Right <= resetArea.ActualWidth + 1
                        && rendered.Bottom <= resetArea.ActualHeight + 1,
                        $"both countdowns fit without clipping: {resetLine.Text} ({rendered} in {resetArea.ActualWidth:0.#}×{resetArea.ActualHeight:0.#})");
                }
                Capture(card, args, bar ? "flyout-bar-reset-times.png" : "flyout-ring-reset-times.png");
                settings.DetailedTaskbar = bar;
                strip.RefreshApiVisibility();
                var widgetBody = (Border)strip.Content;
                var width = bar ? 200 : 44;
                widgetBody.Background = new SolidColorBrush(Color.FromRgb(28, 30, 34));
                widgetBody.Measure(new Size(width, 40));
                widgetBody.Arrange(new Rect(0, 0, width, 40));
                widgetBody.UpdateLayout();
                var timer = (TextBlock)strip.FindName(bar ? "FullResetText" : "ResetText");
                var compactMark = (AppIcon)strip.FindName("CompactGlobalResetIcon");
                var detailedMark = (AppIcon)strip.FindName("DetailedResetIcon");
                Check(bar ? timer.Text.StartsWith("全局 1h") && detailedMark.Kind == "globe"
                    : timer.Text.StartsWith("1h") && compactMark.Visibility == Visibility.Visible
                        && AutomationProperties.GetName(timer).StartsWith("全局 1h"),
                    "a nearer global reset is counted down and marked in both widget layouts");
                Capture(widgetBody, args, bar ? "widget-detailed-global-reset.png" : "widget-compact-global-reset.png");
                reset.Update(forecast with { ExpectedAt = now.AddDays(6) }, now);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(timer.Text.StartsWith("4d16h") && resetLine.Text.Contains("全局 ≈")
                    && (bar ? detailedMark.Kind == "rotate-cw" : compactMark.Visibility == Visibility.Collapsed),
                    "a nearer scheduled reset wins on the widget while both rows stay visible in the panel");
                reset.Update(forecast, now);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var tip = (ToolTip)card.ToolTip;
                void MoveTo(FrameworkElement element, Point point)
                {
                    var screen = element.PointToScreen(point);
                    Check(SetCursorPos((int)Math.Round(screen.X), (int)Math.Round(screen.Y)), "moved to the rendered hover point");
                }
                FrameworkElement Named(string name) => Descendants<FrameworkElement>(card).Single(element => element.Name == name);
                var header = (FrameworkElement)flyout.FindName("FlyoutBody");
                var positions = bar
                    ? new[] { new Point(5, card.ActualHeight / 2), Center(Named("BarAccountName"), card), Center(Named("BarMetric"), card) }
                    : [new Point(5, card.ActualHeight / 2), Center(Named("RingAccountName"), card), Center(Named("RingMetric"), card),
                        Center(Named("RingReset"), card), Center(Named("RingStatus"), card), Center(Named("RingSwitch"), card)];
                foreach (var point in positions)
                {
                    MoveTo(header, new(10, 12));
                    await WaitFor(() => header.IsMouseOver && !card.IsMouseOver && !tip.IsOpen, "leaving the card closes its tooltip");
                    MoveTo(card, point);
                    await WaitFor(() => card.IsMouseOver, $"the pointer reaches the card at {point}");
                    await WaitFor(() => tip.IsOpen && tip.ActualHeight > 0, $"card tooltip opens at {point}");
                    var text = Text(tip);
                    Check(text.Contains("工作账号") && text.Contains(groups[0].Status)
                        && text.Contains("63%") && text.Contains("77%") && text.Contains(groups[0].ResetCardSummary)
                        && text.Contains(reset.UpcomingGlobalReset!)
                        && text.Contains(groups[0].FocusWindow!.FlyoutResetTime) && text.Contains(groups[0].SourceSummary),
                        $"the same details appear at {point}, got: {text}");
                    Check(!text.Contains("后重置") && !text.Contains(groups[0].Identity) && !text.Split('\n').Contains("CODEX"),
                        "a single standard bucket omits the redundant heading, countdown and identity description");
                }

                if (!bar)
                {
                    var closed = false;
                    RoutedEventHandler onClosed = (_, _) => closed = true;
                    tip.Closed += onClosed;
                    try
                    {
                        foreach (var point in positions)
                        {
                            MoveTo(card, point);
                            await Task.Delay(75);
                        }
                        Check(!closed && tip.IsOpen, "crossing child controls keeps one open tooltip");
                    }
                    finally { tip.Closed -= onClosed; }
                    Check(AutomationProperties.GetName(Named("RingSwitch")) == L.T("切换账号"), "switch retains its accessible name");
                    Capture(tip, args, "taskbar-account-details.png");
                    var upcoming = reset.UpcomingGlobalReset!;
                    reset.Update(forecast, forecast.ExpectedAt);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Check(resetLine.Text == originalText && !Text(tip).Contains(upcoming) && Text(tip).Contains(groups[0].ResetCardSummary),
                        "a passed forecast restores the original card line without hiding reset card details");
                    reset.Update(forecast, now);
                }

                MoveTo(cards[1], new(5, cards[1].ActualHeight / 2));
                var apiTip = (ToolTip)cards[1].ToolTip;
                await WaitFor(() => !tip.IsOpen && apiTip.IsOpen && apiTip.ActualHeight > 0, "moving to a second card changes the tooltip owner");
                var apiText = Text(apiTip);
                Check(apiText.Contains("赠送额度账号") && apiText.Contains("$53.00") && apiText.Contains("US$17.00")
                    && apiText.Contains(groups[1].FocusWindow!.ApiCycleTooltip!) && !apiText.Contains(groups[0].DisplayName)
                    && !apiText.Contains(reset.UpcomingGlobalReset!),
                    $"API allowance and expiring amount belong to the hovered account, got: {apiText}");
                Check(!apiText.Contains(groups[1].FocusWindow!.ResetText), "API expiry does not repeat underneath the balance");
                if (!bar) Capture(apiTip, args, "taskbar-api-details.png");
            }
            Console.WriteLine("PASS both reset countdowns fit on one line at the original card height, and widgets mark the earlier reset");
        }
        finally
        {
            settings.DetailedTaskbar = detailed;
            flyout.Close(); strip.Close(); SetCursorPos(previous.X, previous.Y);
            foreach (var group in groups) group.Dispose();
        }
    }

    private static Point Center(FrameworkElement element, Visual card) =>
        element.TransformToAncestor(card).Transform(new Point(element.ActualWidth / 2, element.ActualHeight / 2));
    private static void Capture(FrameworkElement surface, string[] args, string name)
    {
        var index = Array.IndexOf(args, "--preview-dir");
        if (index < 0 || index + 1 >= args.Length) return;
        Directory.CreateDirectory(args[index + 1]);
        ProductScreenshotSmoke.Capture(surface, args[index + 1], name);
    }
    private static async Task WaitFor(Func<bool> predicate, string message)
    {
        var deadline = Environment.TickCount64 + 2000;
        while (Environment.TickCount64 < deadline && !predicate()) await Task.Delay(25);
        Check(predicate(), message);
    }
    private static string Text(DependencyObject root) => string.Join("\n", Descendants<TextBlock>(root).Where(block => block.IsVisible)
        .Select(block => new TextRange(block.ContentStart, block.ContentEnd).Text));
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    [StructLayout(LayoutKind.Sequential)] private struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
}
