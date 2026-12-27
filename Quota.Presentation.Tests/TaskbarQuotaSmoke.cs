using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class TaskbarQuotaSmoke
{
    public static async Task Run(MainWindow main, AccountStore store, string[] args)
    {
        var now = DateTimeOffset.UtcNow;
        UsageSnapshot Snapshot(string workspace, string email, double used, int hours, int minutes = 10080) => new()
        {
            AccountId = workspace, Email = email, FetchedAt = now,
            Buckets = [new() { Windows = [new() { DurationMinutes = minutes, UsedPercent = used, ResetsAt = now.AddHours(hours).ToUnixTimeSeconds() }] }]
        };
        var current = new AccountViewModel(new() { Id = "current", Name = "Current login" });
        var shared = new AccountViewModel(new() { Name = "Same email, different workspace" });
        var other = new AccountViewModel(new() { Name = "Exhausted backup" });
        var currentQuota = Snapshot("active", "shared@example.test", 79, 5);
        current.SetSnapshot(currentQuota);
        shared.SetSnapshot(Snapshot("same-email", "shared@example.test", 100, 1, minutes: 300));
        other.SetSnapshot(Snapshot("other", "backup@example.test", 100, 3));
        var reset = new ResetStatusViewModel();
        reset.Update(new PromotionalReset("fixture", PromotionalResetKind.Global, now, now.AddMinutes(90), null), now);
        var all = AccountGroupViewModel.Build([other, current, shared], reset);
        var loginGroup = all.Single(group => group.HasCurrentLogin);
        Check(loginGroup.Sources.Count == 2 && loginGroup.FocusWindow?.Remaining == 0, "the fixture includes two workspaces under one email");
        var groups = new ObservableCollection<AccountGroupViewModel>([all[0]]);
        var strip = new TaskbarWidget(main, groups, null);
        var flyout = new TaskbarFlyout(strip, main, groups) { Topmost = false };
        var settings = main.GuideSettings;
        var previousLayout = settings.DetailedTaskbar;
        var previewIndex = Array.IndexOf(args, "--preview-dir");
        var preview = previewIndex >= 0 ? args[previewIndex + 1] : null;
        if (preview is not null) Directory.CreateDirectory(preview);
        try
        {
            strip.RefreshApiVisibility();
            await Settle(strip);
            Check(Percent(false) == "—" && strip.DataContext is null, "a backup alone never fills in for the current login");
            groups.Add(loginGroup);
            flyout.Show();
            foreach (var bar in new[] { false, true })
            {
                settings.DetailedTaskbar = bar;
                strip.RefreshApiVisibility();
                flyout.SetAccountLayout(bar);
                await Settle(strip); await Settle(flyout);
                var budget = QuotaBudgetView.Create(groups, now, 5);
                main.BudgetSummary.Content = budget;
                await Settle(flyout);
                Check(!main.TaskbarBudgetRequested && flyout.FlyoutBudget.IsVisible &&
                    ReferenceEquals(flyout.FlyoutBudget.Content, budget) && strip.StripPaceValue.Text == budget.Pace &&
                    strip.StripBudget.ToolTip as string == budget.StripHint && flyout.FlyoutBudget.ToolTip as string == budget.Hint,
                    "the shared budget still updates and is visible in the flyout with strip recommendations off");
                Check(budget.MeterResetOwner?.StartsWith(L.F("工作区 2", "workspace 2")) == true && budget.PriorityName.StartsWith(L.F("工作区 1", "workspace 1"))
                    && Descendants<TextBlock>(main.BudgetSummary).Any(t => t.IsVisible && t.Text == budget.MeterResetOwner)
                    && Descendants<TextBlock>(flyout.FlyoutBudget).Any(t => t.IsVisible && t.Text == budget.FlyoutDetail),
                    "both summaries identify the exhausted workspace that resets before the recommended workspace");
                foreach (var summary in new[] { main.BudgetSummary, flyout.FlyoutBudget })
                    Check(Descendants<TextBlock>(summary).Any(t => t.IsVisible && t.Text == "5h" && t.ActualWidth > 0),
                        "the 5h window marker stays visible independently of the workspace name and countdown");
                if (preview is not null && !bar)
                {
                    ProductScreenshotSmoke.Capture(main.BudgetSummary, preview, "budget-workspaces.png", main);
                    ProductScreenshotSmoke.Capture(flyout.FlyoutBudget, preview, "budget-workspaces-flyout.png", flyout.Body);
                }
                Check(Percent(bar) == "21%" && ReferenceEquals(strip.DataContext, loginGroup), "the strip reads the local workspace, not the same-email 0% workspace");
                var resetLabel = (TextBlock)strip.FindName(bar ? "FullResetText" : "ResetText");
                var layout = (Grid)strip.FindName(bar ? "FullPanel" : "CompactPanel");
                Check(loginGroup.LabeledTaskbarResetText!.Contains(L.F("全局", "Global")) && resetLabel.Text.Contains("1h")
                    && layout.ToolTip is string hint && hint.Contains("21%") && !hint.Contains(" 0%"), "countdown and tooltip use the same login's quota window");
                var surface = (UIElement)strip.Content;
                foreach (var delta in new[] { -120, 120 })
                    surface.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.MouseWheelEvent });
                Check(Percent(bar) == "21%", "scrolling the Codex part of the strip does not rotate accounts");
                var backupCard = Descendants<Border>(flyout).Single(card => card.Name == "FlyoutAccountCard" && ReferenceEquals(card.DataContext, all[0]));
                var metric = Descendants<ContentControl>(backupCard).Single(control => control.Name == (bar ? "BarAccountName" : "RingMetric"));
                Check(!metric.Focusable && !Descendants<Button>(metric).Any(), "Codex quota cards no longer have a persistent display-selection action");
                Check(Descendants<TextBlock>(backupCard).Any(text => text.Text == "0%"), "the exhausted backup remains visible in the flyout");

                current.SetSnapshot(currentQuota, fromCache: true);
                await Settle(strip);
                Check(Percent(bar) == "—", "a cached but unverified login displays unknown, not the backup or old quota");
                current.ClearSnapshot();
                await Settle(strip);
                Check(Percent(bar) == "—", "a missing login reading remains unknown");
                current.SetSnapshot(currentQuota);
                current.SetError("Quota read failed", timedOut: true);
                await Settle(strip);
                Check(Percent(bar) == "—", "a failed sync does not fill in with the backup reading");

                current.SetSnapshot(Snapshot("new-login", "new@example.test", 35, 6));
                await Settle(strip);
                Check(Percent(bar) == "65%", "a verified new login updates the strip without a display selection");
                current.SetSnapshot(Snapshot("new-login", "new@example.test", 100, 6));
                await Settle(strip);
                Check(Percent(bar) == "0%", "genuinely exhausted current quota still shows zero");
                current.SetSnapshot(currentQuota);
            }
            flyout.FlyoutBudget.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Settle(main);
            var dashboard = Application.Current.Windows.OfType<Window>().SelectMany(Descendants<StatisticsDashboard>).Single();
            Check(dashboard.AccountsTab.IsChecked == true && dashboard.BudgetPanel.IsVisible, "the expanded budget opens account comparisons");
            Window.GetWindow(dashboard).Close();

            main.OpenTaskbarSettings();
            var preferences = (Window)typeof(MainWindow).GetField("settingsWindow", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
            await Settle(preferences);
            var toggle = Descendants<CheckBox>(preferences).Single(box => AutomationProperties.GetName(box) == L.F("显示总额度节奏", "Show overall quota pace"));
            Check(toggle.IsChecked == false && !main.TaskbarBudgetRequested, "taskbar advice is off by default");
            toggle.BringIntoView(); await Settle(preferences);
            if (preview is not null) ProductScreenshotSmoke.Capture(preferences, preview, "taskbar-advice-settings.png");
            toggle.IsChecked = true;
            Check(store.LoadSettings().ShowTaskbarBudget && main.TaskbarBudgetRequested, "opting in requests the advice slot and persists");
            toggle.IsChecked = false;
            Check(!store.LoadSettings().ShowTaskbarBudget && !main.TaskbarBudgetRequested, "opting out removes the advice slot and persists");
            preferences.Close();
            Console.WriteLine("PASS Widgets preference keeps advice off by default and persists both states");

            var plus = Snapshot("active", "shared@example.test", 65, 90);
            plus.ResetCreditAvailableCount = 2;
            plus.Buckets[0].Plan = "plus";
            plus.Buckets[0].Windows.Insert(0, new() { DurationMinutes = 300, UsedPercent = 28, ResetsAt = now.AddMinutes(45).ToUnixTimeSeconds() });
            plus.Buckets.Add(new() { LimitId = "additional", Plan = "plus", Windows = [new() { DurationMinutes = 300, UsedPercent = 100 }] });
            current.SetSnapshot(plus);
            Check(loginGroup.CurrentTaskbarPair is { Short.Window.Percent: "72%", Weekly.Window.Percent: "35%" } pair &&
                !pair.Short.Reset.StartsWith('≈') && pair.Weekly.Reset.StartsWith('≈'), "the verified Plus workspace supplies two independent readings and deadlines");
            var host = typeof(TaskbarWidget).GetField("host", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(strip)!;
            Check(Percent(false) == "72%" && Percent(true) == "72%" && loginGroup.TaskbarResetText == loginGroup.CurrentTaskbarPair!.Short.Reset,
                "a narrow strip keeps the 5-hour value and its own countdown, not the lower weekly or additional quota");
            host.GetType().GetProperty("ShowsQuotaPair")!.SetValue(host, true);
            host.GetType().GetProperty("ShowsBudget")!.SetValue(host, true);
            main.BudgetSummary.Content = QuotaBudgetView.Create(groups, now, 5, reset.Current);
            await Settle(strip);
            Check(strip.StripPaceGauge.Value is >= 160 and < 161, "without an expiring card the gauge tracks the unsaturated pace");
            plus.ResetCredits = [new() { Id = "expiring", ExpiryKnown = true, ExpiresAt = now.AddMinutes(30).ToUnixTimeSeconds() }];
            var overall = QuotaBudgetView.Create(groups, now, 5, reset.Current);
            main.BudgetSummary.Content = overall;
            var notice = main.Inbox.Record("Fixture", "Unread quota warning", NotificationCategory.Quota, NotificationTone.Warning);
            foreach (var bar in new[] { false, true })
            {
                settings.DetailedTaskbar = bar;
                strip.RefreshApiVisibility(); flyout.SetAccountLayout(bar);
                var stripPair = (Grid)strip.FindName(bar ? "FullQuotaPair" : "CompactQuotaPair");
                var body = (Border)strip.Content;
                var width = (bar ? TaskbarLayout.WidgetQuotaPairBarWidth : TaskbarLayout.WidgetQuotaPairRingWidth) + TaskbarLayout.WidgetBudgetWidth;
                strip.Width = width; strip.Height = 48;
                body.Background = new SolidColorBrush(Color.FromRgb(24, 31, 43));
                await Settle(flyout);
                body.Measure(new Size(width, 48)); body.Arrange(new Rect(0, 0, width, 48)); body.UpdateLayout();
                Check(strip.StripPaceGauge.Maximum == 200 && overall.PaceValue is > 382 and < 383 && strip.StripPaceGauge.Value == 200 &&
                    strip.StripPaceValue.Text == overall.Pace && !Descendants<TextBlock>(strip.StripBudget).Any(t => t.Text.Contains(overall.PriorityName)),
                    "the compact gauge uses the overall pace, separate from both current-account cycles");
                CheckVerticalFill(strip.StripPaceGauge);
                CheckVerticalFill(Descendants<ProgressBar>(flyout.FlyoutBudget).Single());
                var labels = Descendants<TextBlock>(flyout.FlyoutBudget).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
                Check(labels.Contains(overall.Countdown) && overall.Countdown.Contains("(5h)") && !labels.Contains("5h"),
                    $"only the natural clock is marked 5h: expected {overall.Countdown}, visible={flyout.IsVisible}, labels={string.Join(" | ", labels)}");
                Check(labels.Contains(overall.CardLabel) && labels.Contains(overall.ActualBalance) && labels.Contains(overall.CompactCardBalance)
                    && overall.IncludesCards && overall.Pace.StartsWith('≈'), $"flyout shows the projected balance: {string.Join(" | ", labels)}");
                Check(strip.StripBudget.ToolTip as string == overall.StripHint, "strip shares the forecast and manual card count");
                var card = Descendants<Border>(flyout).Single(b => b.Name == "FlyoutAccountCard" && ReferenceEquals(b.DataContext, loginGroup));
                var cardPair = Descendants<StackPanel>(card).Single(p => p.Name == (bar ? "FlyoutPairBars" : "FlyoutPairRings"));
                Check(stripPair.Visibility == Visibility.Visible && cardPair.IsVisible, "both taskbar surfaces show the Plus pair in the selected layout");
                var light = bar ? strip.PairBarStatus : strip.PairRingStatus;
                Check(light.Content is StatusLamp && NotificationGlyph.GetState(light) == NotificationBadge.Important
                    && light.Template.FindName("UnreadRing", light) is System.Windows.Shapes.Ellipse { Stroke: not null },
                    "Dual quotas retain the unread ring around the live status light");
                foreach (var pairSurface in new FrameworkElement[] { stripPair, cardPair })
                {
                    Check(Descendants<TextBlock>(pairSurface).All(t => t.FontFamily.Equals(main.FontFamily)),
                        "both quota cycles use the main panel font in the strip and flyout");
                    CheckPair(pairSurface, bar, loginGroup.CurrentTaskbarPair!);
                }
                var tip = (ToolTip)card.ToolTip;
                tip.PlacementTarget = card;
                tip.IsOpen = true;
                try
                {
                    await Settle(flyout);
                    var details = string.Join(" ", Descendants<TextBlock>(tip).Select(t =>
                        new System.Windows.Documents.TextRange(t.ContentStart, t.ContentEnd).Text));
                    Check(details.Contains("72%") && details.Contains("35%"), $"the account tooltip still details both cycles: {details}");
                }
                finally { tip.IsOpen = false; }
                if (preview is not null)
                {
                    ProductScreenshotSmoke.Capture(body, preview, bar ? "plus-taskbar-bars.png" : "plus-taskbar-rings.png");
                    ProductScreenshotSmoke.Capture(flyout.Body, preview, bar ? "plus-flyout-bars.png" : "plus-flyout-rings.png");
                }
                // At the minimum supported height both gauges still need to fit in the same slot.
                body.Measure(new Size(width, 36)); body.Arrange(new Rect(0, 0, width, 36)); body.UpdateLayout();
                CheckPair(stripPair, bar, loginGroup.CurrentTaskbarPair!);
                if (preview is not null)
                    ProductScreenshotSmoke.Capture(body, preview, bar ? "plus-small-bars.png" : "plus-small-rings.png");
            }
            main.Inbox.MarkRead(notice.Id);
            // The gauge saturates at twice the even pace, but the actual reading stays visible.
            main.BudgetSummary.Content = new QuotaBudgetView(new QuotaBudget([
                new AccountBudget("Surplus", [new WindowBudget(300, 90, TimeSpan.FromMinutes(100))], null)
            ]), now);
            await Settle(strip);
            Check(strip.StripPaceValue.Text == "270%" && strip.StripPaceGauge.Value == 200, "keep the true pace above the visual scale");
            CheckVerticalFill(strip.StripPaceGauge);
            main.BudgetSummary.Content = new QuotaBudgetView(new QuotaBudget([]), now);
            await Settle(strip);
            Check(strip.StripPaceValue.Text == "—" && strip.StripPaceGauge.Value == 0, "missing readings clear the fill and show a dash");
            CheckVerticalFill(strip.StripPaceGauge);
            loginGroup.ShowUsed = true;
            Check(loginGroup.CurrentTaskbarPair is { Short.Window.Percent: "28%", Weekly.Window.Percent: "65%" }, "show-used changes both Plus windows together");
            current.SetSnapshot(plus, fromCache: true);
            Check(loginGroup.CurrentTaskbarPair is null && strip.FullQuotaPair.Visibility == Visibility.Collapsed, "unverified login clears the pair even when the previous layout had room");
            Console.WriteLine("PASS Plus displays its verified 5-hour and weekly quota in both taskbar and flyout layouts");
        }
        finally
        {
            settings.DetailedTaskbar = previousLayout;
            flyout.Close(); strip.Close();
            foreach (var group in all) group.Dispose();
        }
        Console.WriteLine("PASS taskbar follows the current login in both layouts, with no fallback to backup or grouped-workspace quota");

        string Percent(bool bar) => ((TextBlock)strip.FindName(bar ? "FullPercentText" : "PercentText")).Text;
    }

    private static void CheckPair(FrameworkElement surface, bool bar, TaskbarQuotaPair pair)
    {
        Rect Bounds(FrameworkElement element) => element.TransformToAncestor(surface).TransformBounds(new Rect(element.RenderSize));
        var labels = Descendants<TextBlock>(surface).ToArray();
        Check(labels.Any(t => t.Text == pair.Short.Reset) && labels.Any(t => t.Text == pair.Weekly.Reset),
            "both reset times stay visible");
        var primary = labels.Single(t => t.Text == pair.Short.Window.Percent);
        var available = new Rect(surface.RenderSize);
        available.Inflate(1, 1);
        Check(labels.All(t => available.Contains(Bounds(t))), "the cycle labels fit inside the pair");
        Check(labels.Any(t => t.Text == pair.Weekly.Window.Percent) == bar, "only bar mode adds a second percentage");
        if (bar)
        {
            var gauges = Descendants<ProgressBar>(surface).ToArray();
            Check(gauges.Select(g => g.Value).SequenceEqual([72d, 35d]), "the pair starts with the 5-hour bar");
            foreach (var gauge in gauges) CheckVerticalFill(gauge);
            var left = Bounds(gauges[0]);
            var right = Bounds(gauges[1]);
            Check(right.Left - left.Right is > 0 and <= 4 && Math.Abs(left.Bottom - right.Bottom) < 1,
                "both bars share a baseline with only a small gap");
        }
        else
        {
            var gauges = Descendants<QuotaRing>(surface).ToArray();
            Check(gauges.Select(g => g.Value).SequenceEqual([72d, 35d]), "the outer ring shows the 5-hour quota");
            var outer = Bounds(gauges[0]);
            var inner = Bounds(gauges[1]);
            Point Center(Rect rect) => new(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
            Check(available.Contains(outer) && outer.Width > inner.Width && gauges[0].StrokeThickness > gauges[1].StrokeThickness &&
                (Center(outer) - Center(inner)).Length < 1 && (Center(outer) - Center(Bounds(primary))).Length < 1,
                "the weekly ring and 5-hour percentage are centered inside the heavier 5-hour ring");
        }
    }

    internal static void CheckVerticalFill(ProgressBar gauge)
    {
        var indicator = (FrameworkElement)gauge.Template.FindName("PART_Indicator", gauge);
        var fill = indicator.TransformToAncestor(gauge).TransformBounds(new Rect(indicator.RenderSize));
        var tick = (FrameworkElement)gauge.Template.FindName("EvenPace", gauge);
        Check((tick.Visibility == Visibility.Visible) == (gauge.Maximum == 200), "only the overall pace has an even-pace tick");
        Check(gauge.Orientation == Orientation.Vertical && gauge.ActualHeight >= 24 && gauge.ActualWidth < 10 &&
            Math.Abs(fill.Bottom - gauge.ActualHeight) <= 1 && Math.Abs(fill.Height - gauge.ActualHeight * gauge.Value / gauge.Maximum) <= 1,
            $"vertical fill grows from the bottom at {gauge.Value}/{gauge.Maximum}, got {fill} in {gauge.RenderSize}");
    }

    private static async Task Settle(Window window) { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout(); }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
