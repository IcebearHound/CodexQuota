using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class WeeklyCycleSmoke
{
    internal static void Prepare(AccountStore store)
    {
        var home = Directory.CreateDirectory(Path.Combine(store.Root, "current-home")).FullName;
        Environment.SetEnvironmentVariable("CODEX_HOME", home);
        Environment.SetEnvironmentVariable("CODEX_API_KEY", "fixture-not-a-token");
        File.WriteAllText(Path.Combine(home, ".quota-test-scenario"), "weekly-fixture");
        SetQuota(home, 100, DateTimeOffset.UtcNow.AddHours(3));
    }

    internal static async Task Run(MainWindow main, AccountStore store, string[] args)
    {
        const string idleLabel = "自动切换账号并启动周计时";
        const string weeklyLabel = "周额度恢复后自动开始计时";
        const string scheduledLabel = "自然重置后自动刷新额度";
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainWindow);
        await (Task)type.GetField("startupRefresh", flags)!.GetValue(main)!;
        var home = Environment.GetEnvironmentVariable("CODEX_HOME")!;
        var messages = Path.Combine(home, ".quota-test-weekly-prompts");
        Check(!File.Exists(messages), "Opening with a baseline must not send a prompt");
        type.GetMethod("SetGuideLanguage", flags)!.Invoke(main, ["zh-CN"]);
        type.GetMethod("ShowSettingsPage", flags)!.Invoke(main, ["账号"]);
        var dialog = (Window)type.GetField("settingsWindow", flags)!.GetValue(main)!;
        dialog.Width = 560;
        dialog.Height = 700;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        dialog.UpdateLayout();
        var automation = Controls<Expander>(dialog).Single(item => AutomationProperties.GetName(item) == "额度自动化");
        automation.IsExpanded = true;
        dialog.UpdateLayout();
        automation.BringIntoView();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var accountToggle = FindToggle(dialog, weeklyLabel);
        Check(accountToggle.IsVisible && accountToggle.IsChecked == false && !store.LoadSettings().AutoStartWeeklyCycle,
            "The Accounts toggle is visible and defaults off");
        Check(FindToggle(dialog, scheduledLabel) is { IsVisible: true, IsChecked: false } && !store.LoadSettings().AutoRefreshScheduledReset,
            "Scheduled reset refreshing has its own opt-in and defaults off");
        Check(FindToggle(dialog, idleLabel) is { IsVisible: true, IsChecked: false } && !store.LoadSettings().AutoSwitchForIdleWeek,
            "Switching for idle weeks is separately opt-in");
        accountToggle.IsChecked = true;
        Check(store.LoadSettings() is { AutoStartWeeklyCycle: true, AutoRefreshScheduledReset: false },
            "Opting into weekly recovery leaves scheduled refresh off");
        var capture = Array.IndexOf(args, "--preview-dir");
        if (capture >= 0)
        {
            Directory.CreateDirectory(args[capture + 1]);
            ProductScreenshotSmoke.Capture((FrameworkElement)dialog.Content, args[capture + 1], "weekly-cycle-accounts.png");
        }
        await SelectPage("额度监测");
        var monitoringToggle = FindToggle(dialog, weeklyLabel);
        Check(monitoringToggle.IsVisible && monitoringToggle.IsChecked == true,
            "Quota monitoring reflects the opt-in from Accounts");
        if (capture >= 0) ProductScreenshotSmoke.Capture((FrameworkElement)dialog.Content, args[capture + 1], "weekly-cycle-settings.png");

        SetQuota(home, 0, DateTimeOffset.UtcNow.AddDays(7));
        await main.RefreshFromWidgetAsync();
        var timeout = Stopwatch.StartNew();
        while (!main.Inbox.Entries.Any(entry => entry.Title == "已发送周额度计时消息") && timeout.Elapsed < TimeSpan.FromSeconds(20))
            await Task.Delay(30);
        Check(main.Inbox.Entries.Any(entry => entry.Title == "已发送周额度计时消息")
            && File.Exists(messages) && File.ReadAllLines(messages).SequenceEqual(["回我\"1\""]),
            "The main refresh pipeline sends one temporary prompt and reports completion");
        SetQuota(home, 0, DateTimeOffset.UtcNow.AddDays(7));
        await main.RefreshFromWidgetAsync();
        Check(File.ReadAllLines(messages).Length == 1, "Repeated readings do not send again");
        monitoringToggle.IsChecked = false;
        Check(!store.LoadSettings().AutoStartWeeklyCycle, "The Quota monitoring toggle turns off the shared setting");
        FindToggle(dialog, scheduledLabel).IsChecked = true;
        Check(store.LoadSettings() is { AutoStartWeeklyCycle: false, AutoRefreshScheduledReset: true },
            "Scheduled refresh is saved without enabling weekly recovery");
        await SelectPage("账号");
        Check(FindToggle(dialog, weeklyLabel).IsChecked == false && FindToggle(dialog, scheduledLabel).IsChecked == true,
            "Accounts reflects both independent settings from Quota monitoring");
        if (capture >= 0)
        {
            await Task.Delay(200);
            ProductScreenshotSmoke.Capture((FrameworkElement)dialog.Content, args[capture + 1], "scheduled-reset-accounts.png");
        }

        var due = DateTimeOffset.UtcNow.AddSeconds(4).ToUnixTimeSeconds();
        File.WriteAllLines(Path.Combine(home, ".quota-test-short-window"), ["100", due.ToString()]);
        await main.RefreshFromWidgetAsync();
        Check(ShortWindow() is { UsedPercent: 100 } && DateTimeOffset.UtcNow.ToUnixTimeSeconds() < due && File.ReadAllLines(messages).Length == 1,
            "A live exhausted short window is observed before its reset without sending");
        while (DateTimeOffset.UtcNow.ToUnixTimeSeconds() < due) await Task.Delay(40);
        await main.RefreshFromWidgetAsync();
        timeout.Restart();
        while (ShortWindow() is not { UsedPercent: 1 } && timeout.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(30);
        Check(ShortWindow() is { UsedPercent: 1, ResetsAt: var nextEnd } && nextEnd > due
            && main.Inbox.Entries.Count(entry => entry.Title == "已发送自然重置刷新消息") == 1
            && File.ReadAllLines(messages).SequenceEqual(["回我\"1\"", "回我\"1\""]),
            "An expired, still-exhausted short window sends once and immediately refreshes the updated quota");
        await main.RefreshFromWidgetAsync();
        Check(File.ReadAllLines(messages).Length == 2, "Polling the updated short window does not send again");
        FindToggle(dialog, scheduledLabel).IsChecked = false;
        var record = new AccountRecord { Name = "备用账号" };
        var profile = store.CreateProfile(record.Id);
        SwitchingSmoke.WriteAuthentication(profile, "idle-account");
        SwitchingSmoke.WriteAuthentication(home, "weekly-account");
        File.WriteAllText(Path.Combine(profile, ".quota-test-scenario"), "weekly-idle-fixture");
        SetQuota(home, 30, DateTimeOffset.UtcNow.AddDays(7));
        SetQuota(profile, 0, DateTimeOffset.UtcNow.AddDays(7));
        var accounts = (ICollection<AccountViewModel>)type.GetField("accounts", flags)!.GetValue(main)!;
        var target = new AccountViewModel(record);
        accounts.Add(target);
        var busy = true;
        var restarts = 0;
        Func<CancellationToken, Task<CodexActivitySnapshot>> reader = _ => Task.FromResult(busy
            ? new CodexActivitySnapshot(CodexActivityKind.Working, Running: 1) : new(CodexActivityKind.Idle));
        type.GetField("frenzyActivityReader", flags)!.SetValue(main, reader);
        Func<Func<CancellationToken, Task<string?>>?, Func<CancellationToken, Task>?, bool, CancellationToken, Task<CodexRestartOutcome>> restart =
            async (captureSession, commit, force, token) =>
            {
                Check(!force && AccountSwitcher.IsCurrentAccount("weekly-account"), "Never force restart or switch early");
                await captureSession!(token);
                restarts++;
                await commit!(token);
                Check(AccountSwitcher.IsCurrentAccount("idle-account"), "Switch only to the verified idle account");
                File.WriteAllText(Path.Combine(home, ".quota-test-scenario"), "weekly-idle-fixture");
                SetQuota(home, 0, DateTimeOffset.UtcNow.AddDays(7));
                return CodexRestartOutcome.Restarted;
            };
        type.GetField("restartCodex", flags)!.SetValue(main, restart);
        var settings = (WidgetSettings)type.GetField("settings", flags)!.GetValue(main)!;
        settings.SyncSidebarProjectGroups = false;
        await main.RefreshFromWidgetAsync();
        Check(!target.WeeklyTimerPending, "A lone full week is not enough");
        await Task.Delay(10100);
        await main.RefreshFromWidgetAsync();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var groups = (IEnumerable<AccountGroupViewModel>)type.GetField("visibleAccounts", flags)!.GetValue(main)!;
        var group = groups.Single(g => g.Sources.Contains(target));
        Check(group.PanelResetText == "周额度待计时" && group.ResetColor == ThemeService.WarningColor
            && group.CardResetText == group.LabeledWidgetResetText && group.ResetTimeTooltip!.Contains("顺延")
            && restarts == 0 && File.ReadAllLines(messages).Length == 2,
            "Rolling deadlines show an amber hint without opting in to switching");
        if (capture >= 0) ProductScreenshotSmoke.Capture((FrameworkElement)main.Content, args[capture + 1], "idle-week.png");
        FindToggle(dialog, idleLabel).IsChecked = true;
        await SelectPage("额度监测");
        Check(FindToggle(dialog, idleLabel).IsChecked == true && store.LoadSettings() is
            { AutoSwitchForIdleWeek: true, AutoStartWeeklyCycle: false, AutoRefreshScheduledReset: false }, "Both pages share the idle-week switch");
        await main.RefreshFromWidgetAsync();
        Check(restarts == 0 && File.ReadAllLines(messages).Length == 2, "Running tasks defer switching");
        busy = false;
        await main.RefreshFromWidgetAsync();
        Check(restarts == 1 && File.ReadAllLines(messages).SequenceEqual(["回我\"1\"", "回我\"1\"", "回我\"1\""])
            && store.LoadCache("current")?.AccountId == "idle-account" && !groups.Single(g => g.IsCurrent).WeeklyTimerPending,
            "Commit the verified account, send once in the new login and refresh the active reading");
        SetQuota(profile, 1, DateTimeOffset.UtcNow.AddDays(7));
        await main.RefreshFromWidgetAsync();
        Check(restarts == 1 && File.ReadAllLines(messages).Length == 3, "No duplicate switch or prompt for the merged account");
        dialog.Close();
        Console.WriteLine("PASS idle week reminder and opt-in idle-only switch with one temporary turn");
        Console.WriteLine("PASS independent weekly and scheduled options in both settings pages; natural reset sends once and refreshes quota");

        QuotaWindow? ShortWindow() => store.LoadCache("current")?.Buckets.SelectMany(bucket => bucket.Windows)
            .SingleOrDefault(window => window.DurationMinutes == 300);

        async Task SelectPage(string page)
        {
            Controls<System.Windows.Controls.Primitives.ToggleButton>(dialog).Single(button => button.Name == "SettingsPagePicker").IsChecked = true;
            dialog.UpdateLayout();
            var tab = Controls<RadioButton>(dialog).Single(tab => tab.GroupName == "settings-pages" && Equals(tab.Tag, page));
            tab.IsChecked = true;
            tab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            dialog.UpdateLayout();
        }
    }

    private static void SetQuota(string home, int used, DateTimeOffset end)
    {
        File.WriteAllText(Path.Combine(home, ".quota-test-used-percent"), used.ToString());
        File.WriteAllText(Path.Combine(home, ".quota-test-resets-at"), end.ToUnixTimeSeconds().ToString());
    }

    private static CheckBox FindToggle(DependencyObject root, string label)
        => Controls<CheckBox>(root).Single(box => AutomationProperties.GetName(box) == label);

    private static IEnumerable<T> Controls<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T control) yield return control;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Controls<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
