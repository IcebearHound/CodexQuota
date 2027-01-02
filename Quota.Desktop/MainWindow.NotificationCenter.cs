using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    public NotificationInbox Inbox { get; } = new();
    private NotificationCenterWindow? notificationCenter;

    internal void OpenWidgetStatus()
    {
        if (CodexStatus.CanOpenInterruptedTask) CodexStatus.OpenInterruptedTask();
        else ShowNotifications();
    }

    private void CompactStatusClick(object sender, RoutedEventArgs args) => OpenWidgetStatus();

    internal void ShowNotifications()
    {
        if (exiting) return;
        if (notificationCenter is { } existing)
        {
            WindowPlacementGuard.ShowInFront(existing);
            return;
        }
        var center = new NotificationCenterWindow(Inbox, CodexStatus, ResetStatus, FrenzyStatus,
            () => ShowSettingsPage("通知"), ShowSessionIssues, OpenNotification, OpenSuggestedFrenzyNotification) { Topmost = Topmost };
        notificationCenter = center;
        center.Closed += (_, _) => notificationCenter = null;
        WindowPlacementGuard.ShowInFront(center);
        if (!demo) _ = ReadActivityAsync();
    }

    internal void OpenNotification(Guid id)
    {
        if (id != Guid.Empty && Inbox.Entries.FirstOrDefault(entry => entry.Id == id) is { } entry)
            OpenNotification(entry);
        else ShowNotifications();
    }

    private void OpenNotification(NotificationEntry entry, Window? owner = null)
    {
        if (exiting) return;
        Inbox.MarkRead(entry.Id);
        switch (entry.Destination)
        {
            case NotificationDestination.Thread when entry.Targets is [var thread] && TryOpenNotificationThread(thread):
                return;
            case NotificationDestination.SessionIssues:
                ShowSessionIssues();
                return;
            case NotificationDestination.Updates:
                OpenNotificationSettingsSection(() => updateSettingsHeading);
                return;
            case NotificationDestination.CodexProgram:
                OpenNotificationSettingsSection(() => codexProgramHeading);
                return;
            case NotificationDestination.Accounts:
                ShowSettingsPage("账号");
                return;
            case NotificationDestination.ProfileRepair:
                ShowProfileDiagnostics();
                return;
            case NotificationDestination.Widgets:
                ShowSettingsPage("小组件");
                return;
            case NotificationDestination.Proxy:
                ShowSettingsPage(TunPage);
                return;
            case NotificationDestination.NotificationSettings:
                ShowSettingsPage("通知");
                return;
        }
        ShowNotificationDetails(entry, owner);
    }

    private void OpenNotificationSettingsSection(Func<FrameworkElement?> heading)
    {
        ShowSettingsPage("通用");
        // Activation can queue a settings refresh. Scroll the replacement section, not the old one.
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (settingsWindow is not null && settingsPage == "通用" && settingsScroll is { } scroll && heading() is { } section)
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset + section.TranslatePoint(new Point(), scroll).Y - 8);
        });
    }

    private bool TryOpenNotificationThread(string? id)
    {
        try
        {
            if (CodexThreadLink.CreateCurrent(id) is not { } link) return false;
            openThread(link);
            return true;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        { return false; }
    }

    private void ShowNotificationDetails(NotificationEntry entry, Window? owner)
    {
        var dialog = DialogLayout.Create(owner ?? (IsVisible ? this : null), entry.Title, 440);
        dialog.ShowInTaskbar = dialog.Owner is null;
        var body = new StackPanel { Margin = new Thickness(20, 12, 20, 16) };
        DialogLayout.Frame(dialog, body);
        body.Children.Add(DialogLayout.Text(entry.Detail, 13));
        if (entry.ResetSource)
        {
            var source = new TextBlock { FontSize = 11 };
            source.Inlines.Add(ResetStatusViewModel.SourceLink());
            body.Children.Add(source);
        }
        if (entry.Destination is NotificationDestination.AccountQuota or NotificationDestination.ResetCards)
        {
            var targets = entry.Targets ?? [];
            var groups = visibleAccounts.Where(group => targets.Contains(WidgetKey(group.Key))).ToArray();
            if (groups.Length > 0)
                body.Children.Add(DialogLayout.Text(entry.Destination == NotificationDestination.ResetCards
                    ? L.F("当前重置卡", "Current reset cards") : L.F("当前额度", "Current quota"), 11, true));
            foreach (var group in groups)
            {
                var card = SettingsControls.Section(body, group.DisplayName, group.IsApi ? "layers" : "user-round", group.Status);
                if (entry.Destination == NotificationDestination.ResetCards)
                    card.Children.Add(DialogLayout.Text(group.ResetCardSummary, 12));
                else
                    foreach (var bucket in group.Buckets)
                        foreach (var window in bucket.Windows)
                        {
                            card.Children.Add(DialogLayout.Text($"{bucket.Name} · {window.Label} · {window.RingCaption} {window.Percent}", 12));
                            card.Children.Add(DialogLayout.Text(window.IsApi ? window.ResetTooltip : window.ResetText, 11, true));
                        }
            }
            if (targets.Length > groups.Length)
                body.Children.Add(DialogLayout.Text(L.F("部分或全部关联账号已不可用。", "Some or all linked accounts are no longer available."), 12, true));
        }
        if (entry.Destination == NotificationDestination.Thread)
        {
            var threads = entry.Targets ?? [];
            var problem = L.F("无法打开原会话。请确认已安装 Codex 桌面端，且原会话仍在当前账号下。", "Could not open the original chat. Check that Codex is installed and the chat is still available on the current account.");
            var status = DialogLayout.Text(threads.Length <= 1 ? problem : "", 12, true);
            body.Children.Add(status);
            if (threads.Length > 1)
            {
                var titles = new SessionTitleIndex();
                titles.Refresh();
                foreach (var thread in threads)
                {
                    var button = SettingsControls.Action(titles.DisplayName(thread), "chevron-right", () =>
                    { if (TryOpenNotificationThread(thread)) dialog.Close(); else status.Text = problem; });
                    button.ToolTip = thread;
                    body.Children.Add(button);
                }
            }
            body.Children.Add(SettingsControls.Action(L.T("异常会话"), "activity", () => { dialog.Close(); ShowSessionIssues(); }));
        }
        if (entry.Destination is NotificationDestination.Frenzy or NotificationDestination.ResetAnnouncement
            && entry.Occurrence is { } id && CanSuggestFrenzy(id))
            body.Children.Add(SettingsControls.Action(EnableFrenzyLabel, "flame", () => { dialog.Close(); OpenSuggestedFrenzy(id); }));
        else if (entry.Destination == NotificationDestination.Frenzy && entry.Occurrence is null)
            body.Children.Add(SettingsControls.Action(L.F("查看狂暴模式", "View Frenzy mode"), "flame", () => { dialog.Close(); ShowFrenzyOptions(); }));
        WindowPlacementGuard.ShowInFront(dialog);
    }
}
