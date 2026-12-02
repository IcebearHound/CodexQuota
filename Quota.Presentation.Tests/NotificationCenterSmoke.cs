using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Ellipse = System.Windows.Shapes.Ellipse;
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
        Click(offer);
        Check(!notification.IsVisible && Field("frenzy").GetValue(main) is null
            && Field("frenzyDialog").GetValue(main) is Window { IsVisible: true }, "The suggestion opens confirmation without enabling Frenzy");
        ((Window)Field("frenzyDialog").GetValue(main)!).Close();
        Call("ShowAttentionNotification", "session/fixture/2", "会话发生错误", "有 1 个会话需要处理，可在异常会话列表中查看。", "activity",
            CodexStatusViewModel.ErrorColor, null, false);
        Call("ShowQuotaNotification", "low", false, "日常账号的每周额度剩余 4%。");
        Call("ShowQuotaNotification", "expiry", true, "团队账号：下一笔额度 3 天内到期。");
        Call("ShowResetNotice", "frenzy/turn/fixture", "狂暴模式 · 任务已完成", "返回 Codex 查看结果，或开始新的任务。", "flame",
            CodexStatusViewModel.ErrorColor, null, true, false, null, null);
        Call("ShowNotice", "本地项目分组已经同步。", false, true);
        notification.Dismiss(); notification.Dismiss();
        await Settle();
        Check(main.Inbox.Entries.Count == 6 && main.Inbox.UnreadCount == 6 && Find<ItemsControl>("HistoryList").Items.Count == 6
            && main.Inbox.Entries[0].Category == NotificationCategory.Application
            && main.Inbox.Entries.Any(entry => entry.Title == "API 赠送额度即将到期" && entry.Category == NotificationCategory.Quota)
            && main.Inbox.Entries.Any(entry => entry.Destination == NotificationDestination.SessionIssues),
            "System quota alerts, queued, suppressed, inline and promotion notifications reach history once");
        Check(!notification.IsVisible && main.Inbox.Entries.Any(entry => entry.ResetSource),
            "Dismissing transient toasts leaves history and source attribution intact");
        Check(Find<TextBlock>("ResetCaption").Text == "全局重置预告"
            && Find<TextBlock>("ResetTitle").Text.Contains(expected.ToLocalTime().ToString("HH:mm")),
            "The live reset card shows the expected local time");
        Check(Descendants<Ellipse>(bell).Any(dot => dot.IsVisible), "The bell shows an unread dot");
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
        Check(Find<ItemsControl>("HistoryList").Items.Count == 5 && main.Inbox.Entries.Count == 6, "Marking one row read hides it only from the unread view");
        Click(Find<Button>("ReadAll"));
        await Settle();
        Check(Find<ItemsControl>("HistoryList").Items.Count == 0 && Find<TextBlock>("EmptyHeading").Text == "没有未读通知"
            && Descendants<Ellipse>(bell).All(dot => !dot.IsVisible), "Mark all read clears both the unread view and bell dot");
        Find<RadioButton>("ShowAll").IsChecked = true;
        await Settle();
        var restored = new NotificationInbox(); restored.Load(store);
        Check(restored.Entries.Count == 6 && !restored.HasUnread && Find<ItemsControl>("HistoryList").Items.Count == 6,
            "Restarted inbox restores history, order, and read state");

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
        Check(bell.IsVisible && Equals(bell.ToolTip, "通知中心") && !Descendants<TextBlock>(bell).Any(text => text.IsVisible)
            && Descendants<Ellipse>(bell).Any(dot => dot.IsVisible) && Find<TextBlock>("ResetTitle").Text == "暂无可核实预告"
            && main.Inbox.Entries.Single().Title.Contains("重置卡"), "An old banked grant reaches history, leaving just the bell and its unread dot");
        if (output is not null) ProductScreenshotSmoke.Capture(bell, output, "bell-without-announcement.png", main);
        Call("ApplyResetFeed", banked, now);
        Call("UpdateResetPresentation", now);
        await Settle();
        Check(Descendants<TextBlock>(bell).Any(text => text.IsVisible && text.Text == "重置卡预告"),
            "A current banked announcement restores the bell label");
        var bounded = new NotificationInbox();
        for (var i = 0; i <= NotificationInbox.Capacity; i++) bounded.Record(i.ToString(), "", NotificationCategory.Application);
        Check(bounded.Entries.Count == NotificationInbox.Capacity && bounded.Entries[^1].Title == "1", "History retains the newest entries");
        center.Close();
        Console.WriteLine("PASS notification center opens independently, surfaces live status, collects all alert routes and persists read/clear state");

        T Find<T>(string name) where T : DependencyObject => (T)center.FindName(name);
        void Capture(string name) { if (output is not null) ProductScreenshotSmoke.Capture(center, output, name + ".png"); }
        async Task Settle() { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); center.UpdateLayout(); }
        object? Call(string method, params object?[] arguments) => typeof(MainWindow).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(main, arguments);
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
