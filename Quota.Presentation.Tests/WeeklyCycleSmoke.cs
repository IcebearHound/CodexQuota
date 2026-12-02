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
        type.GetMethod("ShowSettingsPage", flags)!.Invoke(main, ["额度监测"]);
        var dialog = (Window)type.GetField("settingsWindow", flags)!.GetValue(main)!;
        dialog.Width = 560;
        dialog.Height = 700;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        dialog.UpdateLayout();
        var toggle = FindToggle(dialog);
        Check(toggle.IsVisible && toggle.IsChecked == false && !store.LoadSettings().AutoStartWeeklyCycle,
            "The control is visible and defaults off");
        toggle.IsChecked = true;
        Check(store.LoadSettings().AutoStartWeeklyCycle, "The control saves the chosen state");
        var capture = Array.IndexOf(args, "--preview-dir");
        if (capture >= 0)
        {
            Directory.CreateDirectory(args[capture + 1]);
            ProductScreenshotSmoke.Capture(dialog, args[capture + 1], "weekly-cycle-settings.png");
        }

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
        toggle.IsChecked = false;
        Check(!store.LoadSettings().AutoStartWeeklyCycle, "The control can be turned back off");
        dialog.Close();
        Console.WriteLine("PASS weekly quota recovery starts one ephemeral greeting via polling and persists the opt-in");
    }

    private static void SetQuota(string home, int used, DateTimeOffset end)
    {
        File.WriteAllText(Path.Combine(home, ".quota-test-used-percent"), used.ToString());
        File.WriteAllText(Path.Combine(home, ".quota-test-resets-at"), end.ToUnixTimeSeconds().ToString());
    }

    private static CheckBox FindToggle(DependencyObject root)
    {
        IEnumerable<CheckBox> Controls(DependencyObject item)
        {
            if (item is CheckBox box) yield return box;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
                foreach (var child in Controls(VisualTreeHelper.GetChild(item, i))) yield return child;
        }
        return Controls(root).Single(box => AutomationProperties.GetName(box) == "周额度恢复后自动开始计时");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
