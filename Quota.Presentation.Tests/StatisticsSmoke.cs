using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class StatisticsSmoke
{
    private static double previousLoss;
    public static async Task Collect(MainWindow main, AccountStore store)
    {
        var startup = (Task?)typeof(MainWindow).GetField("startupRefresh", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(main);
        if (startup != null) await startup;
        previousLoss = UsageStatistics.Load(store, DateTimeOffset.Now).Report(DateTimeOffset.Now, 7).Total.ShortLoss;
        File.WriteAllText(Path.Combine(store.Root, "current-home", ".quota-test-used-percent"), "23");
        // Collect without ever opening the statistics window.
        await main.RefreshFromWidgetAsync();
    }
    public static void CheckSaved(AccountStore store)
    {
        var totals = UsageStatistics.Load(store, DateTimeOffset.Now).Report(DateTimeOffset.Now, 7).Total;
        Check(Math.Abs(totals.ShortLoss - previousLoss - 3) < .00001 && totals.ShortSeconds > 0 && totals.WeekPace == null,
            "fresh local quota changes are recorded in the background, flushed at shutdown and readable on restart");
        Console.WriteLine("PASS background collector persisted three measured percentage points without opening the dashboard");
    }

    public static async Task Run(MainWindow main, AccountStore store, string[] args)
    {
        var index = Array.IndexOf(args, "--preview-dir");
        var output = index >= 0 ? Directory.CreateDirectory(args[index + 1]).FullName : null;
        ThemeService.Apply("light"); L.Apply("zh-CN");
        ((Button)main.FindName("StatisticsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var window = Application.Current.Windows.OfType<StatisticsWindow>().Single();
        var menu = main.CreateWidgetMenu().Items.OfType<MenuItem>().Single(i => AutomationProperties.GetName(i) == "使用统计");
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Settle(window);
        Check(window.IsVisible && Application.Current.Windows.OfType<StatisticsWindow>().Single() == window, "reopening reuses the window");
        Check(window.Week.IsChecked == true && window.HeatGrid.RowDefinitions.Count == 8 && !window.NoTrend.IsVisible, "week opens with totals and the full heatmap");
        if (output != null) ProductScreenshotSmoke.Capture(window, output, "statistics.png");
        var cards = window.MetricPicker.Children.OfType<RadioButton>().ToArray();
        cards[1].IsChecked = true; window.Month.IsChecked = true;
        Check(window.TrendTitle.Text.Contains("TPS") && window.TrendUnit.Text == "token/s" && window.PeakTime.Text.Contains("最活跃"), "30-day TPS selection also refreshes the habit profile");
        window.Trend.Focus();
        window.Trend.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 1, Key.End) { RoutedEvent = Keyboard.KeyDownEvent });
        Check(AutomationProperties.GetName(window.Trend).Contains(DateTime.Today.ToString("MM/dd")), "keyboard inspection reaches the last date");
        cards[2].IsChecked = true; window.Week.IsChecked = true; L.Apply("en"); ThemeService.Apply("dark");
        window.Week.Focus(); await Settle(window);
        Check(window.Title == "Usage statistics" && window.TrendTitle.Text.Contains("5-hour") && window.TrendUnit.Text == "pp/h", "open window follows language and metric");
        if (output != null) ProductScreenshotSmoke.Capture(window, output, "statistics-en.png");
        window.Today.IsChecked = true; cards[3].IsChecked = true;
        Check(window.HeatGrid.RowDefinitions.Count == 2 && window.TrendTitle.Text == "Weekly quota loss by hour", "today uses hourly trend and relevant heat row");
        window.Close();
        Check(!File.Exists(Path.Combine(store.Root, "usage-hours.json")), "demo records never reach the real sampler");

        var empty = new StatisticsWindow(new UsageStatistics(), false, () => false, () => true);
        empty.Show(); await Settle(empty);
        Check(empty.NoTrend.IsVisible && empty.PeakTime.Text == "" && empty.StorageNote.Text.Contains("retried"), "unobserved history and disk errors are visible");
        var tps = (RadioButton)empty.MetricPicker.Children[1]; tps.IsChecked = true;
        Check(empty.NoTrend.Text.Contains("Turn on") && AutomationProperties.GetName(tps).Contains("—"), "disabled TPS is missing rather than zero");
        empty.Close();
        Console.WriteLine("PASS statistics dashboard: navigation, ranges, metric selection, keyboard inspection, languages, empty history, persistence warning and demo isolation");
    }
    private static async Task Settle(Window w) { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); w.UpdateLayout(); }
    private static void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
}
