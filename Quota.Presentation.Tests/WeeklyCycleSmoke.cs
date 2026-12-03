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
        var accountToggle = FindToggle(dialog);
        Check(accountToggle.IsVisible && accountToggle.IsChecked == false && !store.LoadSettings().AutoStartWeeklyCycle,
            "The Accounts toggle is visible and defaults off");
        accountToggle.IsChecked = true;
        Check(store.LoadSettings().AutoStartWeeklyCycle, "The Accounts toggle saves the shared setting");
        var capture = Array.IndexOf(args, "--preview-dir");
        if (capture >= 0)
        {
            Directory.CreateDirectory(args[capture + 1]);
            ProductScreenshotSmoke.Capture(dialog, args[capture + 1], "weekly-cycle-accounts.png");
        }
        await SelectPage("额度监测");
        var monitoringToggle = FindToggle(dialog);
        Check(monitoringToggle.IsVisible && monitoringToggle.IsChecked == true,
            "Quota monitoring reflects the opt-in from Accounts");
        if (capture >= 0) ProductScreenshotSmoke.Capture(dialog, args[capture + 1], "weekly-cycle-settings.png");

        SetQuota(home, 0, DateTimeOffset.UtcNow.AddDays(7));
        await main.RefreshFromWidgetAsync();
        var timeout = Stopwatch.StartNew();
        while (!main.Inbox.Entries.Any(entry => entry.Title == "已发送周额度计时消息") && timeout.Elapsed < TimeSpan.FromSeconds(6))
            await Task.Delay(30);
        Check(main.Inbox.Entries.Any(entry => entry.Title == "已发送周额度计时消息")
            && File.Exists(messages) && File.ReadAllLines(messages).SequenceEqual(["回复“你好”"]),
            "The main refresh pipeline sends one temporary greeting and reports completion");
        SetQuota(home, 0, DateTimeOffset.UtcNow.AddDays(7));
        await main.RefreshFromWidgetAsync();
        Check(File.ReadAllLines(messages).Length == 1, "Repeated readings do not send again");
        monitoringToggle.IsChecked = false;
        Check(!store.LoadSettings().AutoStartWeeklyCycle, "The Quota monitoring toggle turns off the shared setting");
        await SelectPage("账号");
        Check(FindToggle(dialog).IsChecked == false, "Accounts reflects the opt-out from Quota monitoring");
        dialog.Close();
        Console.WriteLine("PASS Accounts and Quota monitoring share one weekly quota setting; polling sends one temporary greeting");

        async Task SelectPage(string page)
        {
            Controls<RadioButton>(dialog).Single(tab => tab.GroupName == "settings-pages" && Equals(tab.Tag, page)).IsChecked = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            dialog.UpdateLayout();
        }
    }

    private static void SetQuota(string home, int used, DateTimeOffset end)
    {
        File.WriteAllText(Path.Combine(home, ".quota-test-used-percent"), used.ToString());
        File.WriteAllText(Path.Combine(home, ".quota-test-resets-at"), end.ToUnixTimeSeconds().ToString());
    }

    private static CheckBox FindToggle(DependencyObject root)
        => Controls<CheckBox>(root).Single(box => AutomationProperties.GetName(box) == "周额度恢复后自动开始计时");

    private static IEnumerable<T> Controls<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T control) yield return control;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Controls<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
