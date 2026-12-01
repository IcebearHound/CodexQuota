using System.Collections;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class FrenzySmoke
{
    public static async Task Run(MainWindow main, string[] args)
    {
        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        settings.Theme = "light";
        L.Apply("zh-CN");
        Call("ApplySettings");
        var now = DateTimeOffset.UtcNow;
        var primary = new PromotionalReset("fixture", PromotionalResetKind.Global, now.AddHours(-1), now.AddHours(10), null);
        var outIndex = Array.IndexOf(args, "--preview-dir");
        var output = outIndex < 0 ? null : args[outIndex + 1];
        var sounds = 0;
        Field("playResetSound").SetValue(main, (Action<bool>)(_ => sounds++));
        Field("promotionalReset").SetValue(main, primary);
        Field("lastResetFeedSuccess").SetValue(main, now);
        Call("UpdateFrenzyPresentation");
        await Settle(main);
        Check(main.FindName("NotificationButton") is Button { IsVisible: true } full && HasIcon(full, "bell") && full.ActualWidth > 50
            && main.FindName("FrenzyBadge") is Button { IsVisible: false }
            && main.ResetStatus.Tooltip.Contains("codex-reset.com") && main.ResetStatus.Label.Contains(primary.ExpectedAt!.Value.ToLocalTime().ToString("HH:mm")),
            "An announcement appears in the bell independently of frenzy");
        Capture(main, "frenzy-main");
        Click((Button)main.FindName("NotificationButton"));
        var center = Application.Current.Windows.OfType<NotificationCenterWindow>().Single();
        await Settle(center);
        Check(center.IsVisible && Field("settingsWindow").GetValue(main) is null, "The bell opens the notification center, not settings");
        Click((Button)center.FindName("NotificationSettings"));
        var preferences = (Window)Field("settingsWindow").GetValue(main)!;
        await Settle(preferences);
        var tabs = Descendants<RadioButton>(preferences).Where(tab => tab.GroupName == "settings-pages").ToArray();
        var noticesIndex = Array.FindIndex(tabs, tab => AutomationProperties.GetName(tab) == "通知");
        Check(noticesIndex >= 0 && tabs[noticesIndex].IsChecked == true && HasIcon(tabs[noticesIndex], "bell")
            && AutomationProperties.GetName(tabs[noticesIndex + 1]) == "狂暴模式" && HasIcon(tabs[noticesIndex + 1], "flame")
            && Field("frenzyDialog").GetValue(main) is null, "Notification settings keep a separate frenzy entry immediately below");
        var popupSetting = Descendants<CheckBox>(preferences).Single(box => AutomationProperties.GetName(box) == "重置与狂暴提醒：弹窗和声音");
        popupSetting.IsChecked = true;
        Check(settings.PromotionalPopups && Field("frenzy").GetValue(main) is null, "Notification preferences do not enable frenzy");
        popupSetting.IsChecked = false;
        Capture(preferences, "notifications-settings");
        tabs[noticesIndex + 1].IsChecked = true;
        await Settle(preferences);
        Check(!Descendants<CheckBox>(preferences).Any(box => AutomationProperties.GetName(box).Contains("弹窗和声音")), "Frenzy has no notification settings");
        Capture(preferences, "frenzy-settings");
        Click(Descendants<Button>(preferences).Single(button => AutomationProperties.GetName(button) == "开启狂暴模式"));
        var options = (Window)Field("frenzyDialog").GetValue(main)!;
        await Settle(options);
        Check(Descendants<Button>(options).Any(button => AutomationProperties.GetName(button) == "开启" && HasIcon(button, "flame"))
            && !Descendants<TextBlock>(options).Any(block => block.Text.Contains("续跑消息") || block.Text.Contains("遇到审批或输入请求")),
            "The shortcut opens the real enable flow without exposing the continuation prompt");
        options.Close();
        preferences.Close();
        center.Close();

        var trayItems = main.CreateWidgetMenu().Items.OfType<MenuItem>().ToArray();
        var trayNoticesIndex = Array.FindIndex(trayItems, item => AutomationProperties.GetName(item) == "通知中心");
        Check(trayNoticesIndex >= 0 && AutomationProperties.GetName(trayItems[trayNoticesIndex + 1]) == "开启狂暴模式",
            "The tray menu puts a one-click frenzy shortcut below notifications");
        trayItems[trayNoticesIndex + 1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(Field("frenzyDialog").GetValue(main) is Window { IsVisible: true } && !settings.PromotionalPopups,
            "Opening frenzy does not require pop-ups and sounds");
        ((Window)Field("frenzyDialog").GetValue(main)!).Close();

        Call("SetSimplifiedMode", true);
        await Settle(main);
        Capture(main, "frenzy-compact");
        var compact = (Button)main.FindName("CompactNotificationButton");
        Check(main.Width == 252 && compact.IsVisible && HasIcon(compact, "bell"), "The compact layout keeps a dedicated bell");
        Click(compact);
        center = Application.Current.Windows.OfType<NotificationCenterWindow>().Single();
        Check(center.IsVisible && Field("settingsWindow").GetValue(main) is null, "The compact bell opens the center directly");
        center.Close();
        Call("SetSimplifiedMode", false);
        var groups = (ObservableCollection<AccountGroupViewModel>)Field("visibleAccounts").GetValue(main)!;
        var widget = new TaskbarWidget(main, groups, null);
        try
        {
            var strip = (Button)widget.FindName("StripPromotionBadge");
            Check(strip.Visibility == Visibility.Visible && strip.Width == 9 && HasIcon(strip, "bell"), "The reset bell uses the existing compact strip");
            var flyout = new TaskbarFlyout(widget, main, groups);
            try
            {
                flyout.Show(); await Settle(flyout);
                var flyoutBell = (Button)flyout.FindName("FlyoutNotificationButton");
                Check(flyoutBell.IsVisible && HasIcon(flyoutBell, "bell"), "Taskbar flyout has a dedicated bell");
                Capture(flyout, "notifications-flyout");
                Click(flyoutBell);
                center = Application.Current.Windows.OfType<NotificationCenterWindow>().Single();
                Check(center.IsVisible && Field("frenzyDialog").GetValue(main) is null && Field("settingsWindow").GetValue(main) is null,
                    "The taskbar flyout bell doesn't open frenzy");
                center.Close();
            }
            finally { flyout.Close(); }
        }
        finally { widget.Close(); }

        Field("promotionalReset").SetValue(main, new PromotionalReset("banked", PromotionalResetKind.Banked, now, null, null));
        Call("UpdateFrenzyPresentation");
        Call("ShowFrenzyOptions");
        options = (Window)Field("frenzyDialog").GetValue(main)!;
        await Settle(options);
        Check(Descendants<Border>(options).Any(border => border.BorderBrush is SolidColorBrush brush && brush.Color.ToString() == "#FFF04438"),
            "A banked-only announcement shows the red warning");
        Capture(options, "frenzy-banked-warning");
        options.Close();
        Field("promotionalReset").SetValue(main, null);
        Call("UpdateFrenzyPresentation");
        Check(((Button)main.FindName("NotificationButton")).IsVisible && !main.ResetStatus.Visible, "The bell is available without an announcement");
        Call("ShowFrenzyOptions");
        options = (Window)Field("frenzyDialog").GetValue(main)!;
        await Settle(options);
        Check(Descendants<TextBlock>(options).Any(block => block.Text.Contains("没有可核实")), "No announcement has its own warning");
        options.Close();

        var thread = new CodexObservedTurn("97816c7e-a4f3-460e-978d-3e48fe600017", "turn", now, now, CodexActivityKind.Working, false);
        var watch = new FrenzyWatch(primary, now, ["a", "b"]);
        Field("frenzy").SetValue(main, watch);
        Call("FollowFrenzyTurn", thread);
        await Settle(main);
        Check(main.FindName("FrenzyBadge") is Button { IsVisible: true } frenzyBadge && HasIcon(frenzyBadge, "flame")
            && !main.ResetStatus.Visible && !main.ResetStatus.Tooltip.Contains("狂暴模式"),
            "Active frenzy shows its own flame without changing notifications");
        Capture(main, "frenzy-active");
        Call("SetSimplifiedMode", true);
        await Settle(main);
        Check(main.FindName("CompactFrenzyBadge") is Button { IsVisible: true } compactFrenzyBadge && HasIcon(compactFrenzyBadge, "flame"),
            "Compact frenzy uses the same flame");
        Capture(main, "frenzy-active-compact");
        Call("SetSimplifiedMode", false);
        Call("ObserveFrenzyActivity", new CodexActivitySnapshot(CodexActivityKind.Completed) { Turns = [thread with { Kind = CodexActivityKind.Completed }] });
        Check(main.CodexStatus.Flashing && main.CodexStatus.Color == "#F04438"
            && Field("attentionNotification").GetValue(main) is Window { IsVisible: true }
            && Field("resetPopup").GetValue(main) is null && sounds == 0, "A finished task immediately flashes red with only a notification when sound is off");
        Capture((Window)Field("attentionNotification").GetValue(main)!, "frenzy-terminal");

        settings.PromotionalPopups = true;
        Call("FollowFrenzyTurn", thread);
        Call("ObserveFrenzyActivity", new CodexActivitySnapshot(CodexActivityKind.Paused) { Turns = [thread with { Kind = CodexActivityKind.Paused }] });
        Check(Field("resetPopup").GetValue(main) is Window { IsVisible: true } && sounds == 1 && main.CodexStatus.Flashing,
            "An aborted task produces notification, red pop-up and one chime when enabled");
        ((Window)Field("resetPopup").GetValue(main)!).Close();
        Call("StopFrenzy");

        var exits = 0;
        Field("exitCodexForFrenzy").SetValue(main, (Func<CancellationToken, Task<CodexExitOutcome>>)(_ => { exits++; return Task.FromResult(CodexExitOutcome.Stopped); }));
        foreach (var stop in new[] { false, true })
        foreach (var pause in new[] { false, true })
        {
            settings.FrenzyStopOnReset = stop;
            settings.FrenzyPauseOnReset = pause;
            var cohort = new FrenzyWatch(primary, now, ["a", "b"]);
            Field("frenzy").SetValue(main, cohort);
            Field("frenzyAllLanded").SetValue(main, false);
            // A was the initial login; quota exhaustion already moved the active login to B.
            Field("frenzyExpectedCurrent").SetValue(main, "b");
            ((IDictionary)Field("frenzyProfiles").GetValue(main)!)["saved-b"] = "b";
            foreach (var id in new[] { "a", "b" }) cohort.Observe(Usage(id, now, now.AddHours(3), 95));
            var beforeExit = exits;
            cohort.Observe(Usage("b", now.AddMinutes(1), now.AddHours(5).AddMinutes(1), 0));
            Check(!await (Task<bool>)Call("CheckFrenzyCompletionAsync", cohort)! && exits == beforeExit,
                "The initial account is still required after a switch");
            cohort.Observe(Usage("a", now.AddMinutes(3), now.AddHours(5).AddMinutes(3), 0));
            Check(await (Task<bool>)Call("CheckFrenzyCompletionAsync", cohort)!
                && (Field("frenzy").GetValue(main) is null) == stop, "All-accounts completion respects the auto-off option");
            await (Task<bool>)Call("CheckFrenzyCompletionAsync", cohort)!;
            Check(exits == beforeExit + (pause ? 1 : 0), "A confirmed reset requests pause at most once, independent of auto-off");
        }
        Console.WriteLine("PASS separate notification entry points, frenzy shortcut and status, hidden continuation prompt, alert behavior and all-account actions");

        object? Call(string name, params object?[] values) => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, values);
        void Capture(Window window, string name) { if (output is not null) ProductScreenshotSmoke.Capture(window, output, name + ".png"); }
    }

    private static UsageSnapshot Usage(string id, DateTimeOffset at, DateTimeOffset reset, double used) => new()
    {
        AccountId = id, FetchedAt = at,
        Buckets = [new() { LimitId = "codex", Windows = [new() { Kind = "primary", DurationMinutes = 300, UsedPercent = used, ResetsAt = reset.ToUnixTimeSeconds() }] }]
    };
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static bool HasIcon(ContentControl control, string kind) => control.Content is AppIcon icon ? icon.Kind == kind
        : control.Content is DependencyObject content && Descendants<AppIcon>(content).Any(icon => icon.Kind == kind);
    private static void Check(bool result, string message) { if (!result) throw new Exception(message); }
    private static async Task Settle(Window window) { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout(); }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
