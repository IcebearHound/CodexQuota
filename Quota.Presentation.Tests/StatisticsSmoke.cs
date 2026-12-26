using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class StatisticsSmoke
{
    private static double previousLoss, previousActive, previousBackup;
    private const string Backup = "ba000000000000000000000000000001", Mirror = "ba000000000000000000000000000002";
    public static void PrepareBackups(AccountStore store, string currentHome)
    {
        var backups = new[] { new AccountRecord { Id = Backup, Name = "Backup" }, new AccountRecord { Id = Mirror, Name = "Mirror" } };
        foreach (var b in backups)
        {
            var home = store.CreateProfile(b.Id);
            SwitchingSmoke.WriteAuthentication(home, b.Id == Mirror ? "old-current" : "standby");
            File.WriteAllText(Path.Combine(home, ".quota-test-scenario"), "switch-race");
            File.WriteAllText(Path.Combine(home, ".quota-test-used-percent"), "20");
            File.Copy(Path.Combine(currentHome, ".quota-test-resets-at"), Path.Combine(home, ".quota-test-resets-at"), true);
        }
        store.SaveAccounts(backups);
    }
    private static double AccountLoss(AccountQuotaHistory history, string id)
        => history.Report(AccountQuotaHistory.KeyFor("fixture", new() { AccountId = id, Email = id + "@example.com" })!, DateTimeOffset.Now, 7).Total.ShortLoss;
    public static async Task Collect(MainWindow main, AccountStore store)
    {
        var startup = (Task?)typeof(MainWindow).GetField("startupRefresh", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(main);
        if (startup != null) await startup;
        var initial = (QuotaBudgetView)main.BudgetSummary.Content;
        Check(initial.Remaining == "80%" && initial.Coverage == "", "live quota is visible before opening statistics");
        previousLoss = UsageStatistics.Load(store, DateTimeOffset.Now).Report(DateTimeOffset.Now, 7).Total.ShortLoss;
        var history = AccountQuotaHistory.Load(store, DateTimeOffset.Now);
        previousBackup = AccountLoss(history, "standby"); previousActive = AccountLoss(history, "old-current");
        File.WriteAllText(Path.Combine(store.Root, "current-home", ".quota-test-used-percent"), "23");
        File.WriteAllText(Path.Combine(store.ProfilePath(Backup), ".quota-test-used-percent"), "27");
        File.WriteAllText(Path.Combine(store.ProfilePath(Mirror), ".quota-test-used-percent"), "48");
        // Collect without ever opening the statistics window.
        await main.RefreshFromWidgetAsync();
        var updated = (QuotaBudgetView)main.BudgetSummary.Content;
        Check(updated.Remaining != initial.Remaining && updated.Pace != initial.Pace && updated.Coverage == "",
            "a widget refresh updates both panel values without waiting for the clock");
    }
    public static void CheckSaved(AccountStore store)
    {
        var totals = UsageStatistics.Load(store, DateTimeOffset.Now).Report(DateTimeOffset.Now, 7).Total;
        Check(Math.Abs(totals.ShortLoss - previousLoss - 3) < .00001 && totals.ShortSeconds > 0 && totals.WeekPace == null,
            "fresh local quota changes are recorded in the background, flushed at shutdown and readable on restart");
        Console.WriteLine("PASS background collector persisted three measured percentage points without opening the dashboard");
        var accounts = AccountQuotaHistory.Load(store, DateTimeOffset.Now);
        Check(accounts.Keys.Count() == 2 && Math.Abs(AccountLoss(accounts, "standby") - previousBackup - 7) < .00001 &&
            Math.Abs(AccountLoss(accounts, "old-current") - previousActive - 3) < .00001,
            "current and standby losses persist separately; conflicting duplicate source does not inflate either series");
    }

    public static async Task Run(MainWindow main, AccountStore store, string[] args)
    {
        var index = Array.IndexOf(args, "--preview-dir");
        var output = index >= 0 ? Directory.CreateDirectory(args[index + 1]).FullName : null;
        ThemeService.Apply("light"); L.Apply("zh-CN");
        Check(main.BudgetSummary.Content is QuotaBudgetView { Remaining: "23%", Pace: "46%" },
            "main panel excludes the timed-out account and shows pace independently of remaining quota");
        ((Button)main.FindName("StatisticsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var host = Application.Current.Windows.OfType<Window>().Single(item => item.Title == L.T("设置"));
        await Settle(host);
        var window = FindDashboard(host)!;
        var menu = main.CreateWidgetMenu().Items.OfType<MenuItem>().Single(i => AutomationProperties.GetName(i) == "使用统计");
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Settle(host);
        Check(window.IsVisible && FindDashboard(host) == window, "the shortcuts open the same settings page");
        Check(window.Week.IsChecked == true && window.HeatGrid.RowDefinitions.Count == 8 && !window.NoTrend.IsVisible, "week opens with totals and the full heatmap");
        if (output != null) ProductScreenshotSmoke.Capture(host, output, "statistics.png");
        var cards = window.MetricPicker.Children.OfType<RadioButton>().ToArray();
        cards[1].IsChecked = true; window.Month.IsChecked = true;
        Check(window.TrendTitle.Text.Contains("TPS") && window.TrendUnit.Text == "token/s" && window.PeakTime.Text.Contains("最活跃"), "30-day TPS selection also refreshes the habit profile");
        window.Trend.Focus();
        window.Trend.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 1, Key.End) { RoutedEvent = Keyboard.KeyDownEvent });
        Check(AutomationProperties.GetName(window.Trend).Contains(DateTime.Today.ToString("MM/dd")), "keyboard inspection reaches the last date");
        cards[2].IsChecked = true; window.Week.IsChecked = true; L.Apply("en"); ThemeService.Apply("dark");
        window.Week.Focus(); await Settle(host);
        Check(window.OverviewTitle.Text == "Usage statistics" && window.TrendTitle.Text.Contains("5-hour") && window.TrendUnit.Text == "pp/h", "open window follows language and metric");
        if (output != null) ProductScreenshotSmoke.Capture(host, output, "statistics-en.png");
        window.Today.IsChecked = true; cards[3].IsChecked = true;
        Check(window.HeatGrid.RowDefinitions.Count == 2 && window.TrendTitle.Text == "Weekly quota loss by hour", "today uses hourly trend and relevant heat row");
        main.BudgetSummary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle(host);
        Check(window.AccountsTab.IsChecked == true && window.BudgetPanel.IsVisible && window.Today.IsChecked == true,
            "clicking the pace strip opens live account details and preserves the selected range");
        window.Week.IsChecked = true; window.LongWindow.IsChecked = true;
        await Settle(host);
        Check(window.BudgetPanel.IsVisible && window.BudgetPanel.DataContext is QuotaBudgetView
            { Coverage: "3/4 counted", Pace: "46%", Action: "Slow down" } budget && budget.Explanation.Contains("keep at least"),
            "live budget includes a reserve until the next reset and is independent of historical range");
        Check(window.BudgetWindows.Items.OfType<QuotaBudgetView.WindowComparison>().ToArray() is
            [{ Label: "5-hour", QuotaText: "78%", TimeText: "50%" }, { Label: "Weekly", QuotaText: "53%", TimeText: "50%" }],
            "the suggested account compares both balances to the time left, independently of the trend picker");
        Check(window.AccountRows.Items.Count == 4 && window.ResetLedger.Items.Count >= 2 && window.AccountTrendTitle.Text.Contains("Weekly"),
            "account tab shows all demo subscriptions, weekly readings and original schedules");
        Check(window.AccountTrend.ToolTip == null && window.ResetLedger.Items.Cast<object>().Any(r => r.ToString()!.Contains("◆")), "early reset time appears next to its original deadline");
        window.AccountTrend.Focus();
        void Inspect(Key key) => window.AccountTrend.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 1, key) { RoutedEvent = Keyboard.KeyDownEvent });
        Inspect(Key.Home); var descriptions = new List<string>();
        for (var i = 0; i < 7; i++) { descriptions.Add(AutomationProperties.GetName(window.AccountTrend)); Inspect(Key.Right); }
        Check(descriptions.Any(s => s.Contains("Scheduled reset")) && descriptions.Any(s => s.Contains("Early reset")),
            "both reset times are plotted at their own date and available to keyboard inspection");
        window.LongWindow.Focus();
        if (output != null) ProductScreenshotSmoke.Capture(host, output, "statistics-accounts-en.png");
        var firstKey = window.AccountRows.SelectedValue;
        window.AccountRows.SelectedIndex = 1; var selected = window.AccountRows.SelectedValue;
        window.ShortWindow.IsChecked = true; window.Month.IsChecked = true;
        Check(!Equals(firstKey, selected) && Equals(window.AccountRows.SelectedValue, selected) && window.AccountTrendTitle.Text.Contains("5-hour"), "account and quota window can be inspected independently across date ranges");
        L.Apply("zh-CN"); ThemeService.Apply("light"); window.Week.IsChecked = true; window.LongWindow.IsChecked = true;
        await Settle(host);
        Check(window.BudgetPanel.DataContext is QuotaBudgetView { Action: "放慢使用", Coverage: "计入 3/4" },
            "the open budget follows the selected language");
        if (output != null) ProductScreenshotSmoke.Capture(host, output, "statistics-accounts.png");
        var current = main.AccountList.Items.OfType<AccountGroupViewModel>().SelectMany(g => g.Workspaces).Single(a => a.Record.IsCurrent).Snapshot!;
        var now = DateTimeOffset.UtcNow;
        current.ResetCreditAvailableCount = 2;
        current.ResetCredits = [new() { Id = "first", ExpiryKnown = true, ExpiresAt = now.AddDays(2).ToUnixTimeSeconds() }];
        main.ResetStatus.Update(new("forecast", PromotionalResetKind.Global, now, now.AddMinutes(90), null), now);
        await Settle(host);
        Check(main.BudgetSummary.Content is QuotaBudgetView revised && ReferenceEquals(revised, window.BudgetPanel.DataContext)
            && revised.Pace.StartsWith('≈') && revised.Remaining == "23%" && revised.Countdown.StartsWith("全局 ≈")
            && revised.Countdown.Contains("自然") && revised.CardLabel == "重置卡 ×2" && revised.Hint.Contains("到期")
            && revised.Comparisons.All(w => w.TimeText.StartsWith('≈')), "a live announcement updates the main and open detail views together");
        current.ResetCredits.Add(new() { Id = "expiring", ExpiryKnown = true, ExpiresAt = now.AddHours(1).ToUnixTimeSeconds() });
        main.ResetStatus.Update(new("forecast", PromotionalResetKind.Global, now, now.AddMinutes(110), null), now);
        await Settle(host);
        var withCards = (QuotaBudgetView)main.BudgetSummary.Content;
        Check(withCards is { IncludesCards: true, Remaining: "23%", PaceValue: > 175 and < 180 }
            && withCards.CardBalance.Contains("1 张临期卡") && withCards.Balance.Contains("≈56%")
            && withCards.Guidance.Contains("≈178%") && withCards.Guidance.Contains("≈153%")
            && ReferenceEquals(window.BudgetPanel.DataContext, withCards), "only the card before the forecast affects cumulative pace and balance");
        if (output != null)
        {
            ProductScreenshotSmoke.Capture(main, output, "budget-resets.png");
            ProductScreenshotSmoke.Capture(window.BudgetPanel, output, "budget-resets-detail.png");
        }
        Check(main.CompactPanel.ScrollableHeight == 0, "the projected balance and four accounts fit together");
        double CenterY(FrameworkElement e) => e.TranslatePoint(new Point(0, e.ActualHeight / 2), main).Y;
        Check(main.Summary.Text is "4 个账号" or "4 accounts" && main.SummaryButton.ToolTip is string status && status.Contains(main.Summary.Text)
            && Math.Abs(CenterY(main.Summary) - CenterY((TextBlock)main.DemoBadge.Child)) <= 1
            && Math.Abs(CenterY(main.StatisticsButton) - CenterY(main.NotificationButton)) <= 1,
            "the complete count, demo label and toolbar buttons share a centerline during a forecast");
        Check(withCards.ResetIcon == "globe" && withCards.MeterDetail == "实际 23%" && withCards.MeterCards.Contains("≈56%")
            && withCards.Hint.Contains(withCards.Countdown) && withCards.Hint.Contains(withCards.Priority),
            "the short row keeps both balances and the earlier reset; hover retains both clocks and the recommended account");
        current.ResetCreditAvailableCount = null;
        current.ResetCredits.Clear();
        main.ResetStatus.Update(null);
        Check(main.BudgetSummary.Content is QuotaBudgetView { Pace: "46%", HasCardLabel: false }, "withdrawn forecasts restore natural pace");
        window.ConsumptionTab.IsChecked = true;
        await Settle(host);
        Check(window.ConsumptionPage.IsVisible && !window.OverviewPage.IsVisible && !window.AccountsPage.IsVisible &&
            window.ByTask.IsChecked == true && window.ConsumptionRows.Items.Count >= 6 &&
            window.UnattributedRow.IsVisible && window.UnattributedUsage.Content.ToString()!.Contains("未归因额度") &&
            window.TokenTotalValue.Text != "—" && window.ShortTotalValue.Text.EndsWith("点") && window.WeekTotalValue.Text.EndsWith("点"),
            "breakdown opens with task rows, token totals, both quota windows, and an unattributed row");
        if (output != null) ProductScreenshotSmoke.Capture(host, output, "statistics-consumption.png");
        var tokenTotal = window.TokenTotalValue.Text;
        window.ByProject.IsChecked = true;
        Check(window.ConsumptionRows.Items.Count == 3 && window.GroupHeader.Text == "项目目录" && window.TokenTotalValue.Text == tokenTotal,
            "by project rolls up the same total");
        window.ByModel.IsChecked = true;
        Check(window.ConsumptionRows.Items.Count == 3 && window.UnattributedRow.IsVisible && window.ConsumptionRows.Items.Cast<object>().Any(r => r.ToString()!.Contains("gpt-")),
            "by model lists model IDs and preserves unassigned quota");
        window.ByTime.IsChecked = true;
        Check(window.GroupHeader.Text == "本地日期" && window.ConsumptionRows.Items.Count == 7 && !window.UnattributedRow.IsVisible,
            "time view shows observed readings per day without an attribution footer");
        window.Month.IsChecked = true;
        Check(window.ConsumptionRows.Items.Count == 30, "the selected date range also controls the breakdown");
        window.Today.IsChecked = true;
        Check(window.GroupHeader.Text == "本地小时" && window.ConsumptionRows.Items.Count <= 24, "today groups by elapsed local hours");
        L.Apply("en"); ThemeService.Apply("dark"); window.Week.IsChecked = true; window.ByModel.IsChecked = true;
        await Settle(host);
        Check(window.ConsumptionTab.Content as string == "Usage breakdown" && window.ConsumptionHint.Text.Contains("percentage points"), "breakdown localizes units and attribution");
        if (output != null)
        {
            ProductScreenshotSmoke.Capture(host, output, "statistics-consumption-en.png");
            window.AccountsTab.IsChecked = true;
            host.Width = host.MinWidth; await Settle(host);
            ProductScreenshotSmoke.Capture(window.BudgetPanel, output, "budget-narrow.png");
        }
        host.Close();
        Check(!File.Exists(Path.Combine(store.Root, "usage-hours.json")), "demo records never reach the real sampler");

        var pending = new TaskCompletionSource<LocalTokenHistory>();
        IProgress<int>? reading = null;
        L.Apply("en"); var empty = new StatisticsDashboard(new UsageStatistics(), false, () => false, () => true, readTokenHistory: progress =>
        {
            reading = progress;
            return pending.Task;
        });
        var emptyHost = new Window { Content = empty, Width = 600, Height = 640 };
        emptyHost.Show(); await Settle(emptyHost);
        Check(empty.NoTrend.IsVisible && empty.PeakTime.Text == "" && empty.StorageNote.Text.Contains("retried"), "unobserved history and disk errors are visible");
        var tps = (RadioButton)empty.MetricPicker.Children[1]; tps.IsChecked = true;
        Check(empty.NoTrend.Text.Contains("Turn on") && AutomationProperties.GetName(tps).Contains("—"), "disabled TPS is missing rather than zero");
        empty.AccountsTab.IsChecked = true;
        Check(empty.AccountsEmpty.IsVisible && !empty.AccountDetail.IsVisible, "no invented account rows on an empty device");
        empty.ConsumptionTab.IsChecked = true;
        Check(empty.ConsumptionStatus.Text.Contains("Reading") && empty.TokenTotalValue.Text == "—", "first read leaves missing values blank");
        reading!.Report(62); reading.Report(59);
        await Settle(emptyHost);
        Check(empty.ConsumptionStatus.Text.Contains("62%") && !empty.UnattributedRow.IsVisible, "index progress never goes backwards or assigns loss before logs arrive");
        pending.SetResult(LocalTokenHistory.Empty);
        await Settle(emptyHost);
        Check(empty.ConsumptionStatus.Text.Contains("No local token") && !empty.ConsumptionRows.IsVisible, "empty logs do not create fake usage");
        emptyHost.Close();
        Console.WriteLine("PASS statistics dashboard: navigation, ranges, metric selection, keyboard inspection, languages, empty history, persistence warning and demo isolation");
    }
    private static StatisticsDashboard? FindDashboard(DependencyObject root)
    {
        if (root is StatisticsDashboard page) return page;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindDashboard(VisualTreeHelper.GetChild(root, i)) is { } result) return result;
        return null;
    }

    private static async Task Settle(Window w) { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); w.UpdateLayout(); }
    private static void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
}
