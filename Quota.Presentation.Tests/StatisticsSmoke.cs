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
        previousLoss = UsageStatistics.Load(store, DateTimeOffset.Now).Report(DateTimeOffset.Now, 7).Total.ShortLoss;
        var history = AccountQuotaHistory.Load(store, DateTimeOffset.Now);
        previousBackup = AccountLoss(history, "standby"); previousActive = AccountLoss(history, "old-current");
        File.WriteAllText(Path.Combine(store.Root, "current-home", ".quota-test-used-percent"), "23");
        File.WriteAllText(Path.Combine(store.ProfilePath(Backup), ".quota-test-used-percent"), "27");
        File.WriteAllText(Path.Combine(store.ProfilePath(Mirror), ".quota-test-used-percent"), "48");
        // Collect without ever opening the statistics window.
        await main.RefreshFromWidgetAsync();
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
        window.AccountsTab.IsChecked = true; window.Week.IsChecked = true; window.LongWindow.IsChecked = true;
        await Settle(host);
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
        if (output != null) ProductScreenshotSmoke.Capture(host, output, "statistics-accounts.png");
        host.Close();
        Check(!File.Exists(Path.Combine(store.Root, "usage-hours.json")), "demo records never reach the real sampler");

        L.Apply("en"); var empty = new StatisticsDashboard(new UsageStatistics(), false, () => false, () => true);
        var emptyHost = new Window { Content = empty, Width = 600, Height = 640 };
        emptyHost.Show(); await Settle(emptyHost);
        Check(empty.NoTrend.IsVisible && empty.PeakTime.Text == "" && empty.StorageNote.Text.Contains("retried"), "unobserved history and disk errors are visible");
        var tps = (RadioButton)empty.MetricPicker.Children[1]; tps.IsChecked = true;
        Check(empty.NoTrend.Text.Contains("Turn on") && AutomationProperties.GetName(tps).Contains("—"), "disabled TPS is missing rather than zero");
        empty.AccountsTab.IsChecked = true;
        Check(empty.AccountsEmpty.IsVisible && !empty.AccountDetail.IsVisible, "no invented account rows on an empty device");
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
