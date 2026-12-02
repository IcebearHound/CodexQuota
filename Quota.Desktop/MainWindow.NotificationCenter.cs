using System;
using System.Windows;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    public NotificationInbox Inbox { get; } = new();
    private NotificationCenterWindow? notificationCenter;

    internal void ShowNotifications()
    {
        if (exiting) return;
        if (notificationCenter is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        var center = new NotificationCenterWindow(Inbox, CodexStatus, ResetStatus, FrenzyStatus,
            () => ShowSettingsPage("通知"), ShowSessionIssues, () => ShowSettingsPage("通用"), OpenSuggestedFrenzy) { Topmost = Topmost };
        notificationCenter = center;
        center.Closed += (_, _) => notificationCenter = null;
        center.Show();
        if (!demo) _ = ReadActivityAsync();
    }
}
