using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ellipse = System.Windows.Shapes.Ellipse;
using Polygon = System.Windows.Shapes.Polygon;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class NotificationCenterSmoke
{
    public static async Task Run(MainWindow main, AccountStore store, string[] args)
    {
        QuotaToastSmoke.CheckIconAssets();
        L.Apply("zh-CN");
        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        settings.Theme = "light"; settings.PromotionalPopups = false;
        Call("ApplySettings");
        main.Inbox.Load(store);
        var index = Array.IndexOf(args, "--preview-dir");
        var output = index >= 0 ? args[index + 1] : null;
        if (output is not null) Directory.CreateDirectory(output);
        await CheckShortcuts(main, store, settings, output);
        var bell = (Button)main.FindName("NotificationButton");
        Click(bell);
        var center = Application.Current.Windows.OfType<NotificationCenterWindow>().Single();
        await Settle();
        Check(center.Owner is null && center.IsVisible && Field("settingsWindow").GetValue(main) is null,
            "The bell opens a standalone window without opening preferences");
        Check(Find<StackPanel>("EmptyState").IsVisible && Find<TextBlock>("LiveTitle").Text == "正在运行"
            && Find<TextBlock>("ResetTitle").Text == "暂无可核实预告", "Empty history does not hide live status");

        var expected = DateTimeOffset.UtcNow.AddHours(8);
        var reset = new PromotionalReset("fixture-reset", PromotionalResetKind.Global, DateTimeOffset.UtcNow.AddMinutes(-20), expected, null);
        Field("promotionalReset").SetValue(main, reset);
        Field("lastResetFeedSuccess").SetValue(main, DateTimeOffset.UtcNow);
        Call("UpdateFrenzyPresentation");
        Call("NotifyPromotionalReset", reset);
        var notification = (AttentionNotificationWindow)Field("attentionNotification").GetValue(main)!;
        var offer = Descendants<Button>(notification).Single(button => AutomationProperties.GetName(button) == "开启狂暴模式");
        Check(offer.IsVisible, "The new global announcement offers Frenzy directly in its toast");
        // The body and the explicit Frenzy action are separate: viewing an announcement does not offer to start by default.
        Click(Descendants<Button>(notification).Single(button => AutomationProperties.GetName(button).StartsWith("打开相关内容：")));
        var announcement = Application.Current.Windows.OfType<Window>().Single(window => window.IsVisible && window.Title == main.Inbox.Entries[0].Title);
        Check(announcement.IsVisible && main.Inbox.Entries[0].IsRead && Field("frenzyDialog").GetValue(main) is null,
            "Clicking the toast body opens and reads the exact announcement");
        announcement.Close();
        // A second announcement exercises the dedicated action without changing the rest of the history fixture.
        main.Inbox.Clear();
        settings.LastPromotionalResetNotice = null;
        Call("NotifyPromotionalReset", reset);
        Click(offer);
        Check(!notification.IsVisible && Field("frenzy").GetValue(main) is null
            && Field("frenzyDialog").GetValue(main) is Window { IsVisible: true }, "The suggestion opens confirmation without enabling Frenzy");
        ((Window)Field("frenzyDialog").GetValue(main)!).Close();
        Call("ShowAttentionNotification", "session/fixture/2", "会话发生错误", "有 1 个会话需要处理，可在异常会话列表中查看。", "activity",
            CodexStatusViewModel.ErrorColor, NotificationDestination.SessionIssues, null);
        var group = ((IEnumerable<AccountGroupViewModel>)Field("visibleAccounts").GetValue(main)!).First();
        var key = (string)typeof(MainWindow).GetMethod("WidgetKey", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [group.Key])!;
        Call("ShowQuotaNotification", "low", false, "日常账号的每周额度剩余 4%。", key);
        Call("ShowQuotaNotification", "expiry", true, "团队账号：下一笔额度 3 天内到期。", "unavailable");
        Call("ShowResetNotice", "frenzy/turn/fixture", "狂暴模式 · 任务已完成", "返回 Codex 查看结果，或开始新的任务。", "flame",
            CodexStatusViewModel.ErrorColor, null, true, false, null, null, NotificationDestination.Frenzy, null);
        Call("ShowNotice", "本地项目分组已经同步。", false, true, NotificationDestination.None);
        notification.Dismiss(); notification.Dismiss();
        var banner = (Border)main.FindName("NoticeBorder");
        Check(banner.Visibility == Visibility.Visible && main.Inbox.Entries.Count == 5 && main.Inbox.UnreadCount == 4,
            "inline notices stay out of history and the badge while displayed");
        await Task.Delay(5300);
        await Settle();
        Check(banner.Visibility == Visibility.Collapsed && main.Inbox.Entries.Count == 6 && main.Inbox.UnreadCount == 4
            && Find<ItemsControl>("HistoryList").Items.Count == 6
            && main.Inbox.Entries[0] is { Category: NotificationCategory.Application, IsRead: true }
            && main.Inbox.Entries.Any(entry => entry.Title == "API 赠送额度即将到期" && entry.Category == NotificationCategory.Quota)
            && main.Inbox.Entries.Any(entry => entry.Destination == NotificationDestination.SessionIssues),
            "System quota alerts, queued, suppressed, inline and promotion notifications reach history once");
        Check(!notification.IsVisible && main.Inbox.Entries.Any(entry => entry.ResetSource),
            "Dismissing transient toasts leaves history and source attribution intact");
        Check(Find<TextBlock>("ResetCaption").Text == "全局重置预告"
            && Find<TextBlock>("ResetTitle").Text.Contains(expected.ToLocalTime().ToString("HH:mm")),
            "The live reset card shows the expected local time");
        Check(Descendants<Polygon>(bell).Single().IsVisible, "The bell shows the important mark for unread warnings and errors");
        var history = Find<ItemsControl>("HistoryList");
        var firstRow = Descendants<Border>(history).First(border => border.Name == "HistoryRow");
        var title = Descendants<TextBlock>(firstRow).Single(text => text.Name == "HistoryTitle");
        var metadata = Descendants<TextBlock>(firstRow).Single(text => text.Name == "HistoryMetadata");
        var titlePosition = title.TranslatePoint(new Point(), firstRow);
        var metadataPosition = metadata.TranslatePoint(new Point(), firstRow);
        Capture("notification-center-light");
        var rightInset = firstRow.ActualWidth - metadataPosition.X - metadata.ActualWidth;
        Check(firstRow.ActualHeight < 55 && Math.Abs(metadataPosition.Y - titlePosition.Y) < 6 && rightInset < 40,
            $"Short notifications use two compact lines with metadata across from the title (height {firstRow.ActualHeight}, right inset {rightInset}, metadata {metadataPosition}, title {titlePosition})");
        var itemHit = center.InputHitTest(title.TranslatePoint(new Point(6, 6), center)) as DependencyObject;
        var openFirst = Descendants<Button>(firstRow).Single(button => button.Name == "OpenEntry");
        while (itemHit is FrameworkElement element && element != openFirst) itemHit = VisualTreeHelper.GetParent(element);
        Check(itemHit == openFirst, "The visible title is part of the primary button's pointer hit area");
        Click(openFirst);
        var appNotice = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "应用提示");
        Check(appNotice.Owner == center && main.Inbox.Entries[0].IsRead
            && Descendants<TextBlock>(appNotice).Any(text => text.Text == "本地项目分组已经同步。"),
            "A history row without a dedicated destination opens its full text and is marked read");
        appNotice.Close();
        var quota = main.Inbox.Entries.Single(entry => entry.Title == "Codex 额度偏低");
        main.OpenNotification(quota.Id);
        var quotaDetails = Application.Current.Windows.OfType<Window>().Single(window => window.Title == quota.Title);
        Check(main.Inbox.Entries.Single(entry => entry.Id == quota.Id).IsRead
            && Descendants<TextBlock>(quotaDetails).Any(text => text.Text == group.DisplayName),
            "Activation by notification ID shows the linked account's quota, not the inbox");
        if (output is not null) ProductScreenshotSmoke.Capture(quotaDetails, output, "notification-quota-details.png", quotaDetails);
        quotaDetails.Close();

        var scroll = Descendants<ScrollViewer>(history).Single();
        scroll.ScrollToEnd(); await Settle();
        var sourceRow = Descendants<Border>(history).Where(border => border.Name == "HistoryRow")
            .Single(border => Descendants<Button>(border).Any(button => Equals(button.Content, "数据：codex-reset.com") && button.IsVisible));
        var source = Descendants<Button>(sourceRow).Single(button => Equals(button.Content, "数据：codex-reset.com"));
        var detail = Descendants<TextBlock>(sourceRow).Single(text => text.Name == "HistoryDetail");
        Check(source.TranslatePoint(new Point(), sourceRow).X > sourceRow.ActualWidth / 2
            && Math.Abs(source.TranslatePoint(new Point(), sourceRow).Y - detail.TranslatePoint(new Point(), sourceRow).Y) < 6,
            "The source link stays on the right of the details without adding a footer line");
        Check(Descendants<Button>(sourceRow).Any(button => button.IsVisible && Equals(button.Content, "开启狂暴模式")),
            "The current announcement keeps the suggested action in history");
        main.FrenzyStatus.Update("测试");
        await Settle();
        Check(!Descendants<Button>(history).Any(button => button.IsVisible && Equals(button.Content, "开启狂暴模式")),
            "History hides the enable suggestion when Frenzy is already on");
        main.FrenzyStatus.Update("");
        scroll.ScrollToHome(); await Settle();

        Find<RadioButton>("ShowUnread").IsChecked = true;
        await Settle();
        Click(Descendants<Button>(Find<ItemsControl>("HistoryList")).First(button => AutomationProperties.GetName(button) == "标为已读"));
        Check(Find<ItemsControl>("HistoryList").Items.Count == 2 && main.Inbox.Entries.Count == 6, "Marking one row read hides it only from the unread view");
        Click(Find<Button>("ReadAll"));
        await Settle();
        Check(Find<ItemsControl>("HistoryList").Items.Count == 0 && Find<TextBlock>("EmptyHeading").Text == "没有未读通知"
            && NotificationGlyph.GetState(bell) == NotificationBadge.None, "Mark all read clears both the unread view and the bell badge");
        Find<RadioButton>("ShowAll").IsChecked = true;
        await Settle();
        var restored = new NotificationInbox(); restored.Load(store);
        Check(restored.Entries.Count == 6 && !restored.HasUnread && Find<ItemsControl>("HistoryList").Items.Count == 6
            && restored.Entries.Single(entry => entry.Id == quota.Id).Targets!.SequenceEqual([key]),
            "Restarted inbox restores history, order, and read state");

        var activity = Field("activity");
        var original = (CodexActivitySnapshot)activity.GetValue(main)!;
        var savedIds = main.Inbox.Entries.Select(entry => entry.Id).ToArray();
        var first = new CodexSessionActivity(Guid.NewGuid().ToString());
        var second = new CodexSessionActivity(Guid.NewGuid().ToString());
        void Observe()
        {
            activity.SetValue(main, CodexSessionActivity.Aggregate([first, second], DateTimeOffset.MinValue, null));
            Call("UpdateCodexStatus");
        }
        static void Input(CodexSessionActivity chat, string id, bool answered = false) =>
            chat.Apply(JsonSerializer.SerializeToElement(new { type = "response_item",
                payload = new { type = answered ? "function_call_output" : "function_call", name = "request_user_input", call_id = id } }));
        Input(first, "one"); Observe();
        Input(second, "two"); Observe();
        await Settle();
        var pending = main.Inbox.Entries[0];
        Check(history.Items.Count == savedIds.Length + 1 && main.Inbox.UnreadCount == 1 && pending.Targets?.Length == 2
            && NotificationGlyph.GetState(bell) == NotificationBadge.Important, "Two waiting chats share one actionable input alert");
        Capture("notification-center-waiting");
        notification.Dismiss();
        main.Inbox.MarkRead(pending.Id);
        Input(first, "one", answered: true); Observe();
        restored.Load(store);
        Check(!notification.IsVisible && restored.Entries[0].Id == pending.Id && restored.Entries[0].IsRead
            && restored.Entries[0].Targets is [var remaining] && remaining == second.ThreadId,
            "A partial reply updates only the remaining chat without replaying the alert or undoing read status");
        Input(second, "next"); Observe();
        Check(notification.IsVisible && main.Inbox.UnreadCount == 1 && main.Inbox.Entries[0].Id != pending.Id,
            "A new question in the remaining chat alerts again");
        Input(second, "two", answered: true); Observe();
        Input(second, "next", answered: true); Observe();
        await Settle();
        Check(history.Items.Count == savedIds.Length && NotificationGlyph.GetState(bell) == NotificationBadge.None
            && store.LoadNotificationHistory().Select(entry => entry.Id).SequenceEqual(savedIds),
            "The last answer retires the input row and badge without disturbing saved history");
        Capture("notification-center-answered");
        activity.SetValue(main, original); Call("UpdateCodexStatus");

        var legacy = new NotificationEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "需要你的输入", "Legacy",
            NotificationCategory.Session, NotificationTone.Warning, NotificationDestination.Thread);
        store.SaveNotificationHistory([legacy, legacy with { Id = Guid.NewGuid(), Title = "Your input is needed",
            Destination = NotificationDestination.None, IsRead = true }, .. main.Inbox.Entries]);
        restored.Load(store);
        Check(restored.Entries.Select(entry => entry.Id).SequenceEqual(savedIds)
            && store.LoadNotificationHistory().Select(entry => entry.Id).SequenceEqual(savedIds),
            "Upgrading retires both read and unread legacy input alerts in either language");

        var waiting = new CodexActivitySnapshot(CodexActivityKind.NeedsInput, Waiting: 1);
        var banked = reset with { Kind = PromotionalResetKind.Banked };
        main.CodexStatus.Update(waiting);
        main.ResetStatus.Update(banked);
        Check(Find<TextBlock>("LiveTitle").Text == "等待输入" && Find<TextBlock>("ResetTitle").Text == "重置卡预告"
            && Find<ItemsControl>("HistoryList").Items.Count == 6, "Both live cards update while the history stays in place");
        await Settle();
        Check(!Descendants<Button>(history).Any(button => button.IsVisible && Equals(button.Content, "开启狂暴模式")),
            "A previous global announcement no longer offers Frenzy after the live event changes");
        settings.Theme = "dark";
        Call("ApplySettings");
        main.CodexStatus.Update(waiting); main.ResetStatus.Update(banked);
        await Settle();
        Capture("notification-center-dark");

        Click(Find<Button>("NotificationSettings"));
        Check(Field("settingsWindow").GetValue(main) is Window { IsVisible: true } && center.IsVisible
            && Equals(Field("settingsPage").GetValue(main), "通知"), "Preferences open from the center without replacing it");
        ((Window)Field("settingsWindow").GetValue(main)!).Close();
        Exception? confirmationFailure = null;
        var confirm = center.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            var dialog = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "清空记录");
            try { Click(Descendants<Button>(dialog).Single(button => Equals(button.Content, "清空记录"))); }
            catch (Exception error) { confirmationFailure = error; if (dialog.IsVisible) dialog.Close(); }
        });
        Click(Find<Button>("ClearHistory"));
        await confirm;
        if (confirmationFailure is not null) throw confirmationFailure;
        restored.Load(store);
        Check(restored.Entries.Count == 0 && !File.Exists(Path.Combine(store.Root, "notification-history.json.bak")),
            "Clearing history persists without leaving a backup of removed records");
        var now = DateTimeOffset.UtcNow;
        var bankedHistory = new PromotionalReset("past-grant", PromotionalResetKind.Banked, now.AddDays(-5), null, null, BankedAvailable: true)
            { IsAnnouncement = false };
        Call("ApplyResetFeed", bankedHistory, now);
        Call("UpdateResetPresentation", now);
        await Settle();
        Check(bell.IsVisible && Equals(bell.ToolTip, "通知中心 · 1 条未读（含重要通知）") && !Descendants<TextBlock>(bell).Any(text => text.IsVisible)
            && NotificationGlyph.GetState(bell) != NotificationBadge.None && Find<TextBlock>("ResetTitle").Text == "暂无可核实预告"
            && main.Inbox.Entries.Single().Title.Contains("重置卡"), $"An old banked grant reaches history, leaving just the bell and its unread badge ({bell.ToolTip})");
        if (output is not null) ProductScreenshotSmoke.Capture(bell, output, "bell-without-announcement.png", main);
        Call("ApplyResetFeed", banked, now);
        Call("UpdateResetPresentation", now);
        await Settle();
        Check(Descendants<TextBlock>(bell).Any(text => text.IsVisible && text.Text == "重置卡预告"),
            "A current banked announcement restores the bell label");

        notification.Dismiss();
        settings.PromotionalPopups = true;
        Field("playResetSound").SetValue(main, (Action<bool>)(_ => { }));
        Call("ShowResetNotice", "fixture-popup", "自然重置弹窗", "账号额度已恢复。", "rotate-cw",
            CodexStatusViewModel.SuccessColor, null, false, true, null, null, NotificationDestination.AccountQuota, new[] { key });
        var popup = (Window)Field("resetPopup").GetValue(main)!;
        Click(Descendants<Button>(popup).Single(button => AutomationProperties.GetName(button).StartsWith("打开相关内容：")));
        var popupDestination = Application.Current.Windows.OfType<Window>().Single(window => window.IsVisible && window.Title == "自然重置弹窗");
        Check(!popup.IsVisible && !notification.IsVisible && main.Inbox.Entries[0].IsRead
            && Descendants<TextBlock>(popupDestination).Any(text => text.Text == group.DisplayName),
            "The optional reset popup opens the same account and dismisses the matching overlay");
        popupDestination.Close();

        Call("ShowNotice", "更新提示测试", false, true, NotificationDestination.Updates);
        var inline = (Border)main.FindName("NoticeBorder");
        Click(Descendants<Button>(inline).Single(button => Equals(button.ToolTip, "打开相关内容")));
        await Settle();
        Check(Field("settingsWindow").GetValue(main) is Window { IsVisible: true } updateSettings
            && Equals(Field("settingsPage").GetValue(main), "通用") && main.Inbox.Entries[0].IsRead
            && ((ScrollViewer)Field("settingsScroll").GetValue(main)!).VerticalOffset > 0
            && Descendants<TextBlock>(updateSettings).Any(text => text.Text == "版本与更新"),
            "An inline update notice takes the user to the update section and marks its history entry read");
        ((Window)Field("settingsWindow").GetValue(main)!).Close();

        var count = main.Inbox.Entries.Count;
        Call("ShowNotice", "正在备份", false, false, NotificationDestination.ProfileRepair);
        Call("ShowNotice", "原资料已备份。Codex 主窗口已打开，启动检查通过。", false, true, NotificationDestination.ProfileRepair);
        Call("ShowNotice", "新信息", false, true, NotificationDestination.None);
        Check(main.Inbox.Entries.Count == count + 1 && main.Inbox.Entries[0] is { IsRead: true, Destination: NotificationDestination.ProfileRepair }
            && main.Inbox.Entries[0].Detail.StartsWith("原资料已备份"), "replacement archives only the repair result as read");
        Call("DismissNotice", main, new RoutedEventArgs());
        Call("DismissNotice", main, new RoutedEventArgs());
        Check(main.Inbox.Entries.Count == count + 2 && main.Inbox.Entries[0] is { IsRead: true, Detail: "新信息" },
            "manual dismissal archives once");
        Call("ShowNotice", "清空前的提示", false, true, NotificationDestination.None);
        main.Inbox.Clear();
        Check(inline.Visibility == Visibility.Collapsed && !((DispatcherTimer)Field("inlineTimer").GetValue(main)!).IsEnabled,
            "clearing history cancels pending inline archival");
        var bounded = new NotificationInbox();
        for (var i = 0; i <= NotificationInbox.Capacity; i++) bounded.Record(i.ToString(), "", NotificationCategory.Application);
        Check(bounded.Entries.Count == NotificationInbox.Capacity && bounded.Entries[^1].Title == "1", "History retains the newest entries");
        center.Close();
        Console.WriteLine("PASS notification center, shared unread badges, important pulse, widget layouts and persisted read/clear state");

        T Find<T>(string name) where T : DependencyObject => (T)center.FindName(name);
        void Capture(string name) { if (output is not null) ProductScreenshotSmoke.Capture(center, output, name + ".png"); }
        async Task Settle() { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); center.UpdateLayout(); }
        object? Call(string method, params object?[] arguments) => typeof(MainWindow).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(main, arguments);
    }

    private static async Task CheckShortcuts(MainWindow main, AccountStore store, WidgetSettings settings, string? output)
    {
        var groups = (ObservableCollection<AccountGroupViewModel>)Field("visibleAccounts").GetValue(main)!;
        var widget = new TaskbarWidget(main, groups, null);
        var flyout = new TaskbarFlyout(widget, main, groups);
        var bar = (Border)widget.Content;
        var menu = main.CreateWidgetMenu();
        var menuBell = menu.Items.OfType<MenuItem>().Single(item => AutomationProperties.GetName(item) == "通知中心");
        var darkBackground = new RgbColor(36, 39, 44);
        var host = typeof(TaskbarWidget).GetField("host", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(widget)!;
        var background = host.GetType().GetField("<BackgroundColor>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var updateWidget = typeof(TaskbarWidget).GetMethod("UpdateStatus", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var bell = (Button)main.FindName("NotificationButton");
        var compact = (Button)main.FindName("CompactNotificationButton");
        var shortcut = widget.RingStatus;
        var flame = (Button)widget.FindName("StripFrenzyBadge");
        var flyoutBell = (Button)flyout.FindName("FlyoutNotificationButton");
        var previousDetailed = settings.DetailedTaskbar;
        try
        {
            flyout.Show();
            menu.PlacementTarget = main; menu.IsOpen = true;
            await ArrangeWidget(44, darkBackground);
            CheckState(NotificationBadge.None);
            CheckRingClearance(shortcut, NotificationBadge.None);
            CheckHover(shortcut);
            CaptureWidget("taskbar-notifications-idle");

            main.Inbox.Record("常规消息", "", NotificationCategory.Application, NotificationTone.Success);
            await ArrangeWidget(44, darkBackground);
            CheckState(NotificationBadge.Unread);
            CheckRingClearance(shortcut, NotificationBadge.Unread);
            Check(AutomationProperties.GetHelpText(shortcut).StartsWith("通知中心 · 1 条未读通知\n"), "The strip reports the unread count");
            CaptureWidget("taskbar-notifications-unread");

            main.Inbox.Record("额度偏低", "", NotificationCategory.Quota, NotificationTone.Warning);
            var warning = main.Inbox.Entries[0].Id;
            await ArrangeWidget(44, darkBackground);
            CheckState(NotificationBadge.Important);
            CheckRingClearance(shortcut, NotificationBadge.Important);
            var motion = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
            var halo = Descendants<Ellipse>(bell).First();
            Check(halo.HasAnimatedProperties == motion, "Only important notifications animate when Windows allows motion");
            CaptureWidget("taskbar-notifications-important");
            if (output is not null) ProductScreenshotSmoke.Capture(flyout, output, "flyout-notifications-important.png");
            foreach (var height in new[] { 32, 40 })
            {
                await ArrangeWidget(44, darkBackground, height);
                CheckRingClearance(shortcut, NotificationBadge.Important);
                CaptureWidget($"taskbar-notifications-important-{height}");
            }

            var restored = new NotificationInbox(); restored.Load(store);
            Check(restored.Badge == NotificationBadge.Important, "Opening a saved inbox restores unread priority");
            L.Apply("en"); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(AutomationProperties.GetItemStatus(bell) == "Important unread notifications"
                && AutomationProperties.GetHelpText(flyoutBell).StartsWith("Notification Center · 2 unread notifications (includes important alerts)"),
                $"The light reports unread count and importance in English ({AutomationProperties.GetHelpText(flyoutBell)})");
            L.Apply("zh-CN");
            main.SetSimplifiedMode(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(compact.IsVisible && Ring(compact).Stroke != null && !Descendants<NotificationGlyph>(compact).Any(),
                "The compact header presents only the combined light");
            if (output is not null) ProductScreenshotSmoke.Capture(main, output, "compact-notifications-important.png");
            var tooltip = (ToolTip)compact.ToolTip;
            tooltip.PlacementTarget = compact;
            tooltip.IsOpen = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(tooltip.Content is TextBlock detail && detail.Text.Contains("2 条未读通知") && detail.Text.Contains(main.CodexStatus.Tooltip),
                "The wrapped tooltip includes both the unread count and live status");
            tooltip.IsOpen = false;
            main.SetSimplifiedMode(false);
            main.FrenzyStatus.Update("测试");
            await ArrangeWidget(44, darkBackground);
            Check(shortcut.Visibility == Visibility.Visible && flame.Visibility == Visibility.Visible
                && Equals(flame.ToolTip, "狂暴模式：测试") && Ring(shortcut).Stroke != null
                && !Descendants<NotificationGlyph>(flame).Any(), "Frenzy does not replace or duplicate the unread light");
            CheckRingClearance(shortcut, NotificationBadge.Important);
            CheckHover(flame);
            CaptureWidget("taskbar-notifications-frenzy");

            main.FrenzyStatus.Update("");
            settings.DetailedTaskbar = true;
            var lightBackground = new RgbColor(239, 243, 247);
            await ArrangeWidget(168, lightBackground);
            var ink = ((SolidColorBrush)Ring(widget.BarStatus).Stroke).Color;
            var fullPanel = (Grid)widget.FindName("FullPanel");
            Check(fullPanel.Margin == new Thickness(8, 0, 8, 0)
                && ContrastColors.Contrast(new(ink.R, ink.G, ink.B), lightBackground) >= 4.5,
                "The status bar retains its original spacing and a contrast-adjusted badge on a light taskbar");
            CaptureWidget("taskbar-notifications-detailed-light");

            main.Inbox.MarkRead(warning);
            await ArrangeWidget(168, lightBackground);
            CheckState(NotificationBadge.Unread);
            Check(AutomationProperties.GetHelpText(widget.BarStatus).StartsWith("通知中心 · 1 条未读通知\n"), "Reading the warning clears the priority hint");
            CaptureWidget("taskbar-notifications-unread-light");
            Check(!halo.HasAnimatedProperties, "Reading the last important notification stops its pulse immediately");
            main.Inbox.MarkAllRead();
            await ArrangeWidget(168, lightBackground);
            CheckState(NotificationBadge.None);
            Check(AutomationProperties.GetHelpText(widget.BarStatus) == "通知中心\n" + main.CodexStatus.Tooltip, "The idle light has no stale count");
            main.Inbox.Record("同步失败", "", NotificationCategory.Application, NotificationTone.Error);
            await ArrangeWidget(168, lightBackground);
            CheckState(NotificationBadge.Important);
        }
        finally
        {
            menu.IsOpen = false;
            flyout.Close(); widget.Close();
            settings.DetailedTaskbar = previousDetailed;
            main.Inbox.Clear();
        }

        async Task ArrangeWidget(double width, RgbColor color, double height = 48)
        {
            background.SetValue(host, color);
            updateWidget.Invoke(widget, null);
            bar.Background = new SolidColorBrush(Color.FromRgb(color.Red, color.Green, color.Blue));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bar.Measure(new Size(width, height)); bar.Arrange(new Rect(0, 0, width, height));
        }
        void CheckHover(Button target)
        {
            var timer = (DispatcherTimer)typeof(TaskbarWidget).GetField("openTimer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(widget)!;
            timer.Start();
            target.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
            Check(!timer.IsEnabled, "Hovering a shortcut stops the account preview so its tooltip can open");
        }
        void CheckState(NotificationBadge expected)
        {
            Check(main.Inbox.Badge == expected, "Inbox derives its badge from the unread messages");
            var description = expected switch { NotificationBadge.Important => "有重要未读通知", NotificationBadge.Unread => "有未读通知", _ => "" };
            foreach (var entry in new FrameworkElement[] { bell, menuBell })
            {
                var glyph = Glyph(entry);
                Check(Descendants<AppIcon>(glyph).Single().Filled == (expected != NotificationBadge.None)
                    && NotificationGlyph.GetState(glyph) == expected && AutomationProperties.GetItemStatus(entry) == description
                    && (Descendants<Ellipse>(glyph).Last().Visibility == Visibility.Visible) == (expected == NotificationBadge.Unread)
                    && (Descendants<Polygon>(glyph).Single().Visibility == Visibility.Visible) == (expected == NotificationBadge.Important),
                    $"The panel and tray still show the bell state {expected}");
            }
            var active = settings.DetailedTaskbar ? widget.BarStatus : widget.RingStatus;
            foreach (var button in new[] { compact, active, flyoutBell, widget.PairBarStatus, widget.PairRingStatus })
            {
                Check(button.Content is StatusLamp lamp && lamp.Status == main.CodexStatus
                    && NotificationGlyph.GetState(button) == expected && AutomationProperties.GetItemStatus(button) == description,
                    $"{button.Name} shares the status lamp and announces {expected}");
                if (button != active && !button.IsVisible) continue;
                var ring = Ring(button);
                var color = expected == NotificationBadge.Unread ? (button == active ? "Accent" : "DataBlue") : "Warning";
                Check(expected == NotificationBadge.None ? ring.Stroke is null : ring.Stroke == button.FindResource(color),
                    $"{button.Name} renders {expected} around the lamp");
                if (button == active && ring.Stroke is SolidColorBrush ink)
                {
                    var surface = ((SolidColorBrush)bar.Background).Color;
                    Check(ContrastColors.Contrast(new(ink.Color.R, ink.Color.G, ink.Color.B), new(surface.R, surface.G, surface.B)) >= 4.5,
                        $"The {expected} ring contrasts with the taskbar");
                }
            }
        }
        static Ellipse Ring(Button button) => (Ellipse)button.Template.FindName("UnreadRing", button);
        void CheckRingClearance(Button active, NotificationBadge state)
        {
            Rect Bounds(FrameworkElement element) => element.TransformToAncestor(bar).TransformBounds(new Rect(element.RenderSize));
            var light = Bounds(Ring(active));
            var core = Bounds((StatusLamp)active.Content);
            var ring = Bounds((FrameworkElement)widget.FindName("ProgressRing"));
            var reset = Bounds((FrameworkElement)widget.FindName("ResetText"));
            var expectedRingSize = Math.Min(24, bar.ActualHeight - 16);
            Check(Math.Abs(ring.Width - expectedRingSize) < .75 && Math.Abs(ring.X + ring.Width / 2 - bar.ActualWidth / 2) < .75
                && Math.Abs(reset.X + reset.Width / 2 - bar.ActualWidth / 2) < .75,
                $"The quota ring retains its original size and stays centered with the countdown ({ring}, {reset})");
            Point Center(Rect r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
            Check(light.Contains(core) && (Center(light) - Center(core)).Length < .8
                && light.Right <= bar.ActualWidth + .25 && light.Top >= 0
                && (Center(light) - Center(ring)).Length >= (light.Width + ring.Width) / 2 - .25
                && light.Bottom <= reset.Top + .25,
                $"The {state} light stays concentric and clear of the quota and countdown ({light}, {core}, {ring}, {reset})");
        }
        static NotificationGlyph Glyph(FrameworkElement entry)
        {
            var content = entry is Button button ? button.Content : ((MenuItem)entry).Header;
            return Descendants<NotificationGlyph>((DependencyObject)content).Single();
        }
        void CaptureWidget(string name) { if (output is not null) ProductScreenshotSmoke.Capture(bar, output, name + ".png"); }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T found) yield return found;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
