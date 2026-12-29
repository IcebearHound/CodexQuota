using System.Collections;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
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
        var expected = now.AddHours(10);
        var outIndex = Array.IndexOf(args, "--preview-dir");
        var output = outIndex < 0 ? null : args[outIndex + 1];
        var sounds = 0;
        Field("playResetSound").SetValue(main, (Action<bool>)(_ => sounds++));
        using var previewHttp = new HttpClient(new ResetFeed(
            new { official_signal = new { tweet_id = "fixture", at = now.AddHours(-1), url = "https://x.com/thsottiaux/status/42",
                signal_type = "dated_commitment", window = new { target_at = expected } } },
            new { events = new[] { new { id = "fixture", scope = "global", type = "reset", preview = true } } }));
        Field("resetHttp").SetValue(main, previewHttp);
        settings.NotifyGlobalReset = false;
        await PollFeed();
        settings.NotifyGlobalReset = true;
        await Settle(main);
        var primary = main.ResetStatus.Current ?? throw new Exception("Missing global commitment on a preview");
        Check(main.ResetStatus.UpcomingGlobalResetAt == expected && settings.LastGlobalResetArrivalNotice is null,
            "The preview sets the countdown without recording an arrival, even with alerts muted");
        var mainTitle = (Button)main.FindName("MainTitleButton");
        Check(main.FindName("NotificationButton") is Button { IsVisible: true } full && HasIcon(full, "bell-compact") && full.ActualWidth > 50
            && Descendants<BrandIcon>(mainTitle).Single().IsVisible
            && full.ToolTip is string tip && tip.Contains("codex-reset.com") && main.ResetStatus.Label.Contains(primary.ExpectedAt!.Value.ToLocalTime().ToString("HH:mm")),
            "An announcement appears in the bell independently of frenzy");
        Capture(main, "frenzy-main");
        Check(TitleHit(main, Descendants<BrandIcon>(mainTitle).Single(), mainTitle)
            && TitleHit(main, Descendants<TextBlock>(mainTitle).Single(), mainTitle), "The main icon and wordmark share the Frenzy hit target");
        Click(mainTitle);
        Check(Field("frenzy").GetValue(main) is null && Field("frenzyDialog").GetValue(main) is Window { IsVisible: true },
            "The main title opens the confirmation even while Frenzy is off");
        ((Window)Field("frenzyDialog").GetValue(main)!).Close();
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
        tabs.Single(tab => AutomationProperties.GetName(tab) == "账号").IsChecked = true;
        await Settle(preferences);
        var ordinarySwitch = Descendants<CheckBox>(preferences).Single(box => AutomationProperties.GetName(box) == "额度耗尽时自动切换账号");
        Check(AutomationProperties.GetHelpText(ordinarySwitch).Contains("与狂暴模式独立"), "Ordinary switching explains its independence");
        tabs[noticesIndex + 1].IsChecked = true;
        await Settle(preferences);
        Check(!Descendants<CheckBox>(preferences).Any(box => AutomationProperties.GetName(box).Contains("弹窗和声音")), "Frenzy has no notification settings");
        Check(Descendants<TextBlock>(preferences).Any(block => block.Text.Contains("不受「额度耗尽时自动切换账号」开关影响")), "Frenzy settings clarify that ordinary switching is optional");
        Capture(preferences, "frenzy-settings");
        Click(Descendants<Button>(preferences).Single(button => AutomationProperties.GetName(button) == "开启狂暴模式"));
        var options = (Window)Field("frenzyDialog").GetValue(main)!;
        await Settle(options);
        Check(Descendants<Button>(options).Any(button => AutomationProperties.GetName(button) == "开启" && HasIcon(button, "flame"))
            && !Descendants<TextBlock>(options).Any(block => block.Text.Contains("续跑消息") || block.Text.Contains("遇到审批或输入请求")),
            "The shortcut opens the real enable flow without exposing the continuation prompt");
        Check(Descendants<TextBlock>(options).Any(block => block.Text.Contains("不受「额度耗尽时自动切换账号」开关影响")),
            "The account picker also explains the separate setting");
        Check(Descendants<TextBlock>(options).Any(block => block.Text.Contains("所有桌面会话")
            && block.Text.Contains("所选账号会收到这些会话的上下文")), "Consent covers every chat handed to the selected account");
        var pickers = Descendants<CheckBox>(options).Where(box => box.IsEnabled).ToArray();
        Check(pickers.Length == 2, "Only connected, synced accounts can be ranked");
        pickers[0].IsChecked = true;
        Capture(options, "frenzy-handoff-options");
        Click(Descendants<Button>(options).Single(button => button.IsEnabled && button.ToolTip is string label && label.StartsWith("下移 ")));
        await Settle(options);
        Check(Descendants<CheckBox>(options).First() == pickers[1] && pickers[0].IsChecked == true, "Moving a row preserves its selection");
        Click(Descendants<Button>(options).Single(button => AutomationProperties.GetName(button) == "恢复推荐顺序"));
        await Settle(options);
        Check(Descendants<CheckBox>(options).First() == pickers[0] && pickers[0].IsChecked == true, "Restore the suggested order without changing consent");
        var early = Usage("early", now, now.AddHours(1), 20);
        var later = Usage("later", now, now.AddHours(3), 20);
        var weekly = Usage("week", now, now.AddHours(2), 20);
        weekly.Buckets.Single().Windows.Single().DurationMinutes = 10080;
        var shortOnly = Usage("short", now, now.AddHours(10), 20);
        var ordinary = Usage("ordinary", now, now.AddDays(2), 20);
        ordinary.Buckets.Single().Windows.Single().DurationMinutes = 10080;
        var empty = Usage("empty", now, now.AddMinutes(5), 100);
        var ranking = new[] { empty, ordinary, shortOnly, weekly, later, early }
            .OrderBy(snapshot => FrenzyPriority.Read(snapshot, false, now, primary.ExpectedAt).SortKey);
        Check(ranking.SequenceEqual([early, later, weekly, shortOnly, ordinary, empty])
            && FrenzyPriority.Read(weekly, true, now, primary.ExpectedAt).BeforeGlobal is null
            && FrenzyPriority.Read(early, false, now, null).BeforeGlobal is null,
            "Rank usable 5h and pre-global renewals, ignoring unstarted cycles and unknown global times");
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
        Check(main.Width == 252 && compact.IsVisible && compact.Content is StatusLamp, "The compact status light doubles as the notification shortcut");
        Click(compact);
        center = Application.Current.Windows.OfType<NotificationCenterWindow>().Single();
        Check(center.IsVisible && Field("settingsWindow").GetValue(main) is null, "The compact light opens the center directly");
        center.Close();
        Call("SetSimplifiedMode", false);
        var groups = (ObservableCollection<AccountGroupViewModel>)Field("visibleAccounts").GetValue(main)!;
        var widget = new TaskbarWidget(main, groups, null);
        try
        {
            await Settle(widget);
            var strip = widget.RingStatus;
            Check(strip.Visibility == Visibility.Visible && strip.Content == widget.RuntimeLamp
                && ((Button)widget.FindName("StripFrenzyBadge")).Visibility == Visibility.Collapsed,
                "The taskbar uses just the status light when Frenzy is off");
            Click(strip);
            center = Application.Current.Windows.OfType<NotificationCenterWindow>().Single();
            Check(center.IsVisible, "The inactive strip shortcut opens the notification center");
            center.Close();
            var flyout = new TaskbarFlyout(widget, main, groups);
            try
            {
                flyout.Show(); await Settle(flyout);
                var flyoutBell = (Button)flyout.FindName("FlyoutNotificationButton");
                var titleButton = (Button)flyout.FindName("FlyoutTitleButton");
                var title = Descendants<TextBlock>(titleButton).Single();
                var brand = Descendants<BrandIcon>(titleButton).Single();
                Check(title.Text == "Codex Quota" && brand.IsVisible && title.Foreground == Application.Current.Resources["Text"]
                    && !Descendants<FrenzyEmbers>(titleButton).Single().IsAnimating, "Inactive flyout keeps its normal wordmark without embers");
                Check(TitleHit(flyout, title, titleButton) && TitleHit(flyout, brand, titleButton), "The normal icon and title are both clickable");
                var heartbeat = (Button)flyout.FindName("FlyoutHeartbeat");
                var mainHeartbeat = (Button)main.FindName("SessionIssuesButton");
                Check(heartbeat.Style == mainHeartbeat.Style && Equals(heartbeat.Content, mainHeartbeat.Content)
                    && HasIcon(heartbeat, "activity"), "Both heartbeats use the same glyph, count and styling");
                var refresh = (Button)main.FindName("RefreshButton");
                var flyoutRefresh = (Button)flyout.FindName("FlyoutRefreshButton");
                var refreshingAccount = ((ObservableCollection<AccountViewModel>)Field("accounts").GetValue(main)!).First();
                refreshingAccount.IsRefreshing = true;
                await Settle(flyout);
                Check(refresh.IsEnabled && flyoutRefresh.IsEnabled && HasIcon(refresh, "loader-circle") && HasIcon(flyoutRefresh, "loader-circle"),
                    "A background account sync uses the same busy glyph in both panels without greying either button");
                if (SystemParameters.ClientAreaAnimation)
                    Check(((RotateTransform)Descendants<AppIcon>(refresh).Single().RenderTransform).HasAnimatedProperties,
                        "The busy refresh glyph rotates when animation is enabled");
                refreshingAccount.IsRefreshing = false;
                await Settle(flyout);
                Check(HasIcon(refresh, "refresh-cw") && HasIcon(flyoutRefresh, "refresh-cw"), "Completing sync restores both refresh icons");
                Click(titleButton);
                Check(Field("frenzyDialog").GetValue(main) is Window { IsVisible: true }, "Inactive flyout wordmark opens Frenzy, not the dashboard");
                ((Window)Field("frenzyDialog").GetValue(main)!).Close();
                Check(flyoutBell.IsVisible && flyoutBell.Content is StatusLamp, "The flyout integrates notifications with its status light");
                Check(Descendants<TextBlock>(flyout).Any(label => label is { Name: "CardResetLabel", IsVisible: true }
                    && label.Text.Contains("自然 ") && label.Text.Contains("全局 ≈")),
                    "The flyout shows the preview countdown alongside the scheduled reset");
                Capture(flyout, "notifications-flyout");
                Click(flyoutBell);
                center = Application.Current.Windows.OfType<NotificationCenterWindow>().Single();
                Check(center.IsVisible && Field("frenzyDialog").GetValue(main) is null && Field("settingsWindow").GetValue(main) is null,
                    "The taskbar flyout light doesn't open frenzy");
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
        Check(Descendants<AppIcon>(mainTitle).Single() is { IsVisible: true, Kind: "flame" }
            && Descendants<TextBlock>(mainTitle).Single().Foreground == Application.Current.Resources["FrenzyInk"]
            && Descendants<FrenzyEmbers>(mainTitle).Single().IsAnimating == (SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
            && !main.ResetStatus.Visible && !main.ResetStatus.Tooltip.Contains("狂暴模式"),
            "Active frenzy shows its own flame without changing notifications");
        main.ResetStatus.Update(primary);
        await Settle(main);
        var notificationButton = (Button)main.FindName("NotificationButton");
        var statisticsButton = (Button)main.FindName("StatisticsButton");
        var bellLeft = notificationButton.TranslatePoint(new Point(0, notificationButton.ActualHeight / 2), main);
        var bellRight = bellLeft.X + notificationButton.ActualWidth;
        Check(notificationButton.IsVisible && notificationButton.ActualWidth > 50
            && bellRight <= statisticsButton.TranslatePoint(new Point(), main).X,
            "The main wordmark leaves room for the reset announcement and other toolbar actions");
        Capture(main, "frenzy-active");
        var activeWidget = new TaskbarWidget(main, groups, null);
        try
        {
            await Settle(activeWidget);
            var flame = (Button)activeWidget.FindName("StripFrenzyBadge");
            Check(flame.Visibility == Visibility.Visible && HasIcon(flame, "flame") && activeWidget.RingStatus.Visibility == Visibility.Visible,
                "Frenzy remains separate from the notification light");
            if (output is not null)
            {
                var bar = (Border)activeWidget.Content;
                bar.Background = new SolidColorBrush(Color.FromRgb(36, 39, 44));
                bar.Measure(new Size(44, 40)); bar.Arrange(new Rect(0, 0, 44, 40)); bar.UpdateLayout();
                ProductScreenshotSmoke.Capture(bar, output, "frenzy-active-taskbar.png");
            }
            Click(flame);
            Check(Field("frenzyDialog").GetValue(main) is Window { IsVisible: true } && !Application.Current.Windows.OfType<NotificationCenterWindow>().Any(),
                "The active strip shortcut opens frenzy instead of the notification center");
            ((Window)Field("frenzyDialog").GetValue(main)!).Close();
            var flyout = new TaskbarFlyout(activeWidget, main, groups);
            try
            {
                flyout.Show(); await Settle(flyout);
                var button = (Button)flyout.FindName("FlyoutTitleButton");
                var brand = Descendants<BrandIcon>(button).Single();
                var flyoutFlame = Descendants<AppIcon>(button).Single();
                var title = Descendants<TextBlock>(button).Single();
                var embers = Descendants<FrenzyEmbers>(button).Single();
                var animate = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
                Check(!brand.IsVisible && flyoutFlame is { IsVisible: true, Kind: "flame" }
                    && title.Foreground == Application.Current.Resources["FrenzyInk"] && embers.IsAnimating == animate,
                    "The active flyout uses a red wordmark and a small flame, respecting Windows motion settings");
                if (animate)
                {
                    var drawing = (DrawingVisual)VisualTreeHelper.GetChild(embers, 0);
                    var first = drawing.ContentBounds;
                    await Task.Delay(180);
                    Check(!drawing.ContentBounds.IsEmpty && drawing.ContentBounds != first, "The embers are emitted and drift while the flyout is shown");
                }
                Capture(flyout, "frenzy-flyout-light");
                ThemeService.Apply("dark");
                await Settle(flyout);
                Check(title.Foreground is SolidColorBrush ink && ink.Color == Color.FromRgb(255, 134, 119), "Frenzy wordmark adapts to the dark background");
                Capture(flyout, "frenzy-flyout-dark");
                Check(TitleHit(flyout, title, button) && TitleHit(flyout, flyoutFlame, button), "The title and flame hit the same accessible action through the ember overlay");
                Click(button);
                Check(Field("frenzyDialog").GetValue(main) is Window { IsVisible: true }, "Active wordmark opens frenzy controls");
                ((Window)Field("frenzyDialog").GetValue(main)!).Close();
                flyout.Hide(); await Settle(flyout);
                Check(!embers.IsAnimating, "A hidden flyout stops drawing embers");
                flyout.Show(); await Settle(flyout);
                Check(embers.IsAnimating == animate, "Reopening resumes embers only when motion is enabled");
                main.FrenzyStatus.Update("");
                await Settle(flyout);
                Check(!embers.IsAnimating && !flyoutFlame.IsVisible && brand.IsVisible && title.Foreground == Application.Current.Resources["Text"],
                    "Ending frenzy restores the standard header in the live flyout");
            }
            finally { flyout.Close(); ThemeService.Apply("light"); }
            await Settle(activeWidget);
            Check(flame.Visibility == Visibility.Collapsed && activeWidget.RingStatus.Visibility == Visibility.Visible, "The notification light stays in place when frenzy stops");
            Call("UpdateFrenzyPresentation");
        }
        finally { activeWidget.Close(); }
        Call("SetSimplifiedMode", true);
        await Settle(main);
        Check(main.FindName("CompactTitleButton") is Button { IsVisible: true } compactTitle
            && Descendants<AppIcon>(compactTitle).Single() is { IsVisible: true, Kind: "flame" }, "Compact frenzy uses the same wordmark");
        Capture(main, "frenzy-active-compact");
        Call("SetSimplifiedMode", false);
        var other = thread with { ThreadId = "97816c7e-a4f3-460e-978d-3e48fe600018", StartedAt = now.AddSeconds(-1) };
        var finished = thread with { Kind = CodexActivityKind.Completed };
        var allFinished = new CodexActivitySnapshot(CodexActivityKind.Completed)
        { Turns = [finished, other with { Kind = CodexActivityKind.Completed }] };
        int CompletionNotices() => main.Inbox.Entries.Count(entry => entry.Category == NotificationCategory.Frenzy
            && entry.Title == "狂暴模式 · 任务已完成");
        var beforeCompletion = CompletionNotices();
        Observe(new(CodexActivityKind.Working, Running: 1) { Turns = [finished, other] });
        Check(!main.CodexStatus.HasFrenzyAlert && main.CodexStatus.Breathing && main.CodexStatus.Color == "#00C46A"
            && CompletionNotices() == beforeCompletion + 1
            && Field("attentionNotification").GetValue(main) is Window { IsVisible: true }
            && Field("resetPopup").GetValue(main) is null && sounds == 0,
            "A finished tracked turn still notifies immediately, without overriding the lamp while an older task runs");
        Capture((Window)Field("attentionNotification").GetValue(main)!, "frenzy-terminal");
        await Settle(main);
        Capture(main, "frenzy-other-task-running");
        Observe(new(CodexActivityKind.NeedsInput, Waiting: 1) { Turns = [finished, other with { Kind = CodexActivityKind.NeedsInput }] });
        Check(!main.CodexStatus.HasFrenzyAlert && main.CodexStatus.NeedsInput && main.CodexStatus.Color == "#F2B600",
            "A task waiting for input is not complete and keeps its normal warning");
        Observe(new(CodexActivityKind.Unknown));
        Check(!main.CodexStatus.HasFrenzyAlert, "An unknown activity state cannot confirm completion");
        Observe(allFinished);
        Check(main.CodexStatus.Flashing && main.CodexStatus.Color == "#F04438"
            && CompletionNotices() == beforeCompletion + 1,
            "The lamp flashes once all tasks finish, without a duplicate notification");
        await Settle(main);
        Capture(main, "frenzy-all-tasks-complete");
        Observe(new(CodexActivityKind.Working, Running: 1) { Turns = [finished, other] });
        Check(!main.CodexStatus.HasFrenzyAlert && main.CodexStatus.Breathing, "Active work takes precedence over an earlier completion");

        settings.PromotionalPopups = true;
        Call("FollowFrenzyTurn", thread);
        Observe(new(CodexActivityKind.Paused, Running: 1) { Turns = [thread with { Kind = CodexActivityKind.Paused }, other] });
        Check(Field("resetPopup").GetValue(main) is Window { IsVisible: true } && sounds == 1 && main.CodexStatus.Flashing,
            "An aborted task produces notification, red pop-up and one chime when enabled");
        ((Window)Field("resetPopup").GetValue(main)!).Close();
        settings.PromotionalPopups = false;

        var soloFinished = new CodexActivitySnapshot(CodexActivityKind.Completed) { Turns = [finished] };
        Observe(soloFinished);
        Call("FollowFrenzyTurn", thread);
        Observe(soloFinished);
        Check(main.CodexStatus.HasFrenzyAlert && CompletionNotices() == beforeCompletion + 2,
            "A single observed task lights the lamp immediately after it finishes");
        Call("FollowFrenzyTurn", thread);
        Observe(new(CodexActivityKind.Working, Running: 1) { Turns = [thread with { TurnId = "desktop", StartedAt = now.AddSeconds(3) }] });
        Observe(soloFinished with { Turns = [finished with { TurnId = "desktop", StartedAt = now.AddSeconds(3) }] });
        Check(main.CodexStatus.HasFrenzyAlert && CompletionNotices() == beforeCompletion + 3,
            "Desktop-owned continuation notifies on observed completion");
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
        var observationAt = now.AddMinutes(-1);
        var source = new AccountViewModel(new() { Id = "saved", Name = "fixture" });
        void Quota(UsageSnapshot reading) => Call("ObserveFrenzyQuota", source, reading);
        var beforeReset = observationAt.AddSeconds(-15);
        var afterReset = observationAt.AddSeconds(15);
        Field("resetHttp").SetValue(main, new HttpClient(new ResetFeed(
            new { official_signal = (object?)null, last_reset_at = observationAt.AddDays(-1) },
            new { events = new[] { new { id = "observed", scope = "global", type = "reset", observation_result = "reset_observed", observed_at = observationAt } } })));
        async Task PollFeed()
        {
            Field("nextResetFeedRead").SetValue(main, default(DateTimeOffset));
            await (Task)Call("ReadPromotionalResetAsync")!;
        }
        foreach (var lastReadingBeforeFeed in new[] { false, true })
        {
            var delayed = new FrenzyWatch(null, now.AddMinutes(-5), ["a", "b", "c"]);
            Field("frenzy").SetValue(main, delayed);
            Field("frenzyAllLanded").SetValue(main, false);
            Quota(Usage("a", beforeReset, now.AddHours(3), 3));
            Quota(Usage("a", afterReset, afterReset.AddHours(5), 1));
            Quota(Usage("b", beforeReset, beforeReset.AddHours(5), 0));
            Quota(Usage("b", afterReset, afterReset.AddHours(5), 0));
            Quota(Usage("c", beforeReset, now.AddHours(3), 50));
            var beforeDelayedExit = exits;
            var lastReading = Usage("c", afterReset, afterReset.AddHours(5), 0);
            if (lastReadingBeforeFeed) Quota(lastReading);
            await PollFeed();
            Check(delayed.HasLanded("a") && delayed.HasLanded("b") && delayed.AllAccountsLanded == lastReadingBeforeFeed
                && exits == beforeDelayedExit + (lastReadingBeforeFeed ? 1 : 0),
                "The public observation replays quota and exits immediately only if every participant is verified");
            if (!lastReadingBeforeFeed) Quota(lastReading);
            await PollFeed();
            Check(exits == beforeDelayedExit + 1 && Field("frenzy").GetValue(main) is null,
                "The last verified account triggers one desktop exit, even when the reset announcement was missed");
        }
        Check(main.Inbox.Entries.Count(entry => entry is { Occurrence: "global-arrival/observed", ResetSource: true, Tone: NotificationTone.Success }) == 1,
            "Repeated observations produce a single sourced global arrival notification");
        settings.NotifyGlobalReset = false;
        var muted = new GlobalResetObservation("muted", now);
        await (Task)Call("ApplyGlobalResetObservationAsync", muted)!;
        settings.NotifyGlobalReset = true;
        await (Task)Call("ApplyGlobalResetObservationAsync", muted)!;
        await (Task)Call("ApplyGlobalResetObservationAsync", new GlobalResetObservation("history", now.AddDays(-2)))!;
        Check(settings.LastGlobalResetArrivalNotice == muted
            && main.Inbox.Entries.Count(entry => entry.Occurrence?.StartsWith("global-arrival/") == true) == 1,
            "Muted or historical arrivals do not replay");
        Console.WriteLine("PASS separate notification entry points, frenzy shortcut and status, hidden continuation prompt, alert behavior and all-account actions");

        object? Call(string name, params object?[] values) => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, values);
        void Observe(CodexActivitySnapshot snapshot)
        {
            Field("activity").SetValue(main, snapshot);
            Call("UpdateCodexStatus");
            Call("ObserveFrenzyActivity", snapshot);
        }
        void Capture(Window window, string name) { if (output is not null) ProductScreenshotSmoke.Capture(window, output, name + ".png"); }
    }

    private static UsageSnapshot Usage(string id, DateTimeOffset at, DateTimeOffset reset, double used) => new()
    {
        AccountId = id, FetchedAt = at,
        Buckets = [new() { LimitId = "codex", Windows = [new() { Kind = "primary", DurationMinutes = 300, UsedPercent = used, ResetsAt = reset.ToUnixTimeSeconds() }] }]
    };

    private sealed class ResetFeed(object forecast, object feed) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.RequestUri?.AbsolutePath switch
            {
                "/api/forecast" => JsonSerializer.Serialize(forecast),
                "/api/feed" => JsonSerializer.Serialize(feed),
                _ => throw new InvalidOperationException("Unexpected reset feed URL")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        }
    }
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static bool TitleHit(Window window, FrameworkElement content, Button button)
    {
        var point = content.TranslatePoint(new Point(content.ActualWidth / 2, content.ActualHeight / 2), window);
        return window.InputHitTest(point) is Visual hit && (hit == button || button.IsAncestorOf(hit));
    }
    private static bool HasIcon(ContentControl control, string kind) => Descendants<AppIcon>(control).Any(icon => icon.Kind == kind)
        || control.Content is DependencyObject content && Descendants<AppIcon>(content).Any(icon => icon.Kind == kind);
    private static void Check(bool result, string message) { if (!result) throw new Exception(message); }
    private static async Task Settle(Window window) { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout(); }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
