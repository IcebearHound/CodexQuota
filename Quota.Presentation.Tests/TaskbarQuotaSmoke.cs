using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class TaskbarQuotaSmoke
{
    public static async Task Run(MainWindow main)
    {
        var now = DateTimeOffset.UtcNow;
        UsageSnapshot Snapshot(string workspace, string email, double used, int hours) => new()
        {
            AccountId = workspace, Email = email, FetchedAt = now,
            Buckets = [new() { Windows = [new() { DurationMinutes = 10080, UsedPercent = used, ResetsAt = now.AddHours(hours).ToUnixTimeSeconds() }] }]
        };
        var current = new AccountViewModel(new() { Id = "current", Name = "Current login" });
        var shared = new AccountViewModel(new() { Name = "Same email, different workspace" });
        var other = new AccountViewModel(new() { Name = "Exhausted backup" });
        var currentQuota = Snapshot("active", "shared@example.test", 79, 5);
        current.SetSnapshot(currentQuota);
        shared.SetSnapshot(Snapshot("same-email", "shared@example.test", 100, 1));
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
                Check(ReferenceEquals(flyout.FlyoutBudget.Content, budget) && strip.StripPriority.Text == budget.StripPriority &&
                    strip.StripAdvice.Text == budget.StripAdvice && flyout.FlyoutBudget.ToolTip as string == budget.Hint,
                    "both taskbar surfaces follow a live change to the shared budget");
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
