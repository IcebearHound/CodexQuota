using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Quota.Core;

namespace Quota.Desktop;

public partial class NotificationCenterWindow : Window
{
    private readonly NotificationInbox inbox;
    private readonly CodexStatusViewModel status;
    private readonly ResetStatusViewModel resetStatus;
    private readonly Action openSettings, openIssues, openUpdates;
    private readonly ObservableCollection<InboxRow> rows = [];

    internal NotificationCenterWindow(NotificationInbox inbox, CodexStatusViewModel status, ResetStatusViewModel resetStatus,
        Action openSettings, Action openIssues, Action openUpdates)
    {
        this.inbox = inbox; this.status = status; this.resetStatus = resetStatus;
        this.openSettings = openSettings; this.openIssues = openIssues; this.openUpdates = openUpdates;
        InitializeComponent();
        DialogLayout.Configure(this, null, L.T("通知中心"), 570);
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        SizeToContent = SizeToContent.Manual;
        Height = Math.Min(600, Math.Max(1, SystemParameters.WorkArea.Height - 32));
        ShowInTaskbar = true;
        var panel = CenterBody;
        Content = null;
        DialogLayout.Frame(this, panel, null, null, scrollContent: false);
        if (Width < 440)
        {
            Overview.Columns = 1;
            foreach (Border card in Overview.Children) card.Margin = new Thickness(0, 0, 10, 6);
        }
        LiveLamp.Status = status;
        HistoryList.ItemsSource = rows;
        inbox.PropertyChanged += InboxChanged;
        status.PropertyChanged += StatusChanged;
        resetStatus.PropertyChanged += StatusChanged;
        L.LanguageChanged += LanguageChanged;
        Closed += (_, _) =>
        {
            LiveLamp.Status = null; inbox.PropertyChanged -= InboxChanged; status.PropertyChanged -= StatusChanged;
            resetStatus.PropertyChanged -= StatusChanged; L.LanguageChanged -= LanguageChanged;
        };
        RefreshLiveStatus();
        RefreshResetOverview();
        RefreshHistory();
    }

    private void InboxChanged(object? sender, PropertyChangedEventArgs args) => RefreshHistory();
    private void StatusChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender == resetStatus) RefreshResetOverview();
        else if (args.PropertyName == nameof(CodexStatusViewModel.Message)) RefreshLiveStatus();
    }
    private void LanguageChanged(object? sender, EventArgs args)
    {
        Title = L.T("通知中心");
        RefreshLiveStatus();
        RefreshResetOverview();
        RefreshHistory(refreshLabels: true);
    }
    private void RefreshLiveStatus()
    {
        LiveTitle.Text = status.HasFrenzyAlert ? L.F("任务待查看", "Review the task") : status.Signal switch
        {
            CodexSignal.Working => L.F("正在运行", "Running"),
            CodexSignal.NeedsInput => L.F("等待输入", "Waiting for input"),
            CodexSignal.Completed => L.F("任务已完成", "Tasks complete"),
            CodexSignal.Idle => L.F("空闲", "Idle"),
            CodexSignal.Paused => L.F("会话已中断", "Chat interrupted"),
            CodexSignal.Error => L.F("需要处理", "Needs attention"),
            CodexSignal.Exhausted => L.F("额度已耗尽", "Quota exhausted"),
            CodexSignal.Low => L.F("额度偏低", "Low quota"),
            CodexSignal.Offline => L.F("未运行", "Offline"),
            _ => L.F("等待状态", "Waiting for status")
        };
        LiveDetail.Text = status.HasFrenzyAlert ? status.Message : status.Signal switch
        {
            CodexSignal.Working when status.RunningCount > 0 => L.F("{0} 个任务正在执行。",
                status.RunningCount == 1 ? "{0} task in progress." : "{0} tasks in progress.", status.RunningCount),
            CodexSignal.NeedsInput when status.WaitingCount > 0 => L.F("{0} 个会话等待确认或输入，请返回 Codex。",
                status.WaitingCount == 1 ? "{0} chat needs your input in Codex." : "{0} chats need your input in Codex.", status.WaitingCount),
            _ => status.Message
        };
        var issues = status.SessionIssues.Count;
        SessionLink.Content = L.F("异常会话 · {0}", "Session issues · {0}", issues);
        SessionLink.Visibility = issues > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private void RefreshResetOverview()
    {
        var reset = resetStatus.Current;
        ResetIcon.Kind = reset is null ? "globe" : ResetStatusViewModel.IconOf(reset);
        ResetCaption.Text = L.T("活动重置");
        ResetTitle.Text = reset?.Kind switch
        {
            PromotionalResetKind.Global => L.F("全局重置预告", "Global reset"),
            PromotionalResetKind.Banked => L.F("重置卡预告", "Banked reset"),
            _ => L.F("暂无可核实预告", "No verified announcement")
        };
        ResetDetail.Text = reset is null ? L.F("新的公开预告会显示在这里。", "New public announcements will appear here.")
            : ResetStatusViewModel.Describe(reset);
        if (reset is { Kind: PromotionalResetKind.Global, ExpectedAt: { } expected })
        {
            var local = expected.ToLocalTime();
            ResetCaption.Text = ResetTitle.Text;
            ResetTitle.Text = L.F("{0:M/d HH:mm}", "{0:MMM d · HH:mm}", local);
            ResetDetail.Text = L.F("预计 · 本地时间（UTC{0:zzz}）。各账号可能分批到账。",
                "Estimated local time (UTC{0:zzz}). Accounts may reset in batches.", local);
        }
        ResetSource.Inlines.Clear(); ResetSource.Inlines.Add(ResetStatusViewModel.SourceLink());
    }

    private void RefreshHistory(bool refreshLabels = false)
    {
        var unreadOnly = ShowUnread.IsChecked == true;
        var entries = inbox.Entries.Where(entry => !unreadOnly || !entry.IsRead).ToArray();
        var ids = entries.Select(entry => entry.Id).ToHashSet();
        for (var i = rows.Count - 1; i >= 0; i--)
            if (!ids.Contains(rows[i].Entry.Id)) rows.RemoveAt(i);
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (i == rows.Count || rows[i].Entry.Id != entry.Id) rows.Insert(i, new InboxRow(entry));
            else if (refreshLabels || rows[i].Entry != entry) rows[i] = new InboxRow(entry);
        }
        EmptyState.Visibility = entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyHeading.Text = unreadOnly ? L.F("没有未读通知", "You're caught up") : L.F("暂无通知记录", "No notifications yet");
        EmptyDetail.Text = unreadOnly && inbox.Entries.Count > 0 ? L.F("切换到「全部」可回看已读消息。", "Switch to All to see earlier notices.")
            : L.F("额度、会话和重置提醒会保留在这里。", "Quota, chat, and reset alerts will stay here after dismissal.");
        ShowUnread.Content = inbox.HasUnread ? L.F("未读 {0}", "Unread {0}", inbox.UnreadCount) : L.F("未读", "Unread");
        ReadAll.IsEnabled = inbox.HasUnread;
        ClearHistory.IsEnabled = inbox.Entries.Count > 0;
        StorageWarning.Visibility = inbox.Saved ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FilterChanged(object sender, RoutedEventArgs args) { if (IsLoaded) RefreshHistory(); }
    private void SettingsClick(object sender, RoutedEventArgs args) => openSettings();
    private void SessionClick(object sender, RoutedEventArgs args) => openIssues();
    private void ReadAllClick(object sender, RoutedEventArgs args) => inbox.MarkAllRead();
    private void ClearClick(object sender, RoutedEventArgs args)
    {
        if (DialogLayout.Confirm(this, L.T("清空记录"),
            L.F("将删除本机保存的全部通知记录，不影响提醒设置和实时状态。", "Delete the saved notifications on this device? Alert preferences and live status stay unchanged."),
            L.T("清空记录")))
            inbox.Clear();
    }
    private void ReadClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: InboxRow row }) inbox.MarkRead(row.Entry.Id);
    }
    private void DestinationClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: InboxRow row }) return;
        inbox.MarkRead(row.Entry.Id);
        if (row.Entry.Destination == NotificationDestination.SessionIssues) openIssues();
        else if (row.Entry.Destination == NotificationDestination.Updates) openUpdates();
    }
    private void SourceClick(object sender, RoutedEventArgs args) => ResetStatusViewModel.OpenSource();

    private sealed class InboxRow(NotificationEntry entry)
    {
        public NotificationEntry Entry => entry;
        public string Title => entry.Title;
        public string Detail => entry.Detail;
        public bool ResetSource => entry.ResetSource;
        public bool IsUnread => !entry.IsRead;
        public bool HasDestination => entry.Destination != NotificationDestination.None;
        public string DestinationLabel => entry.Destination == NotificationDestination.SessionIssues ? L.T("异常会话") : L.F("版本与更新", "Version and updates");
        public string Metadata => (entry.Category switch
        {
            NotificationCategory.Session => L.F("会话", "Chat"),
            NotificationCategory.Quota => L.F("额度", "Quota"),
            NotificationCategory.Reset => L.F("重置", "Reset"),
            NotificationCategory.Frenzy => L.T("狂暴模式"),
            _ => L.F("应用", "App")
        }) + "  ·  " + entry.OccurredAt.ToLocalTime().ToString("M/d HH:mm");
        public string Glyph => entry.Category switch
        {
            NotificationCategory.Session => "activity",
            NotificationCategory.Quota => "layers",
            NotificationCategory.Reset => entry.ResetSource ? "globe" : "rotate-cw",
            NotificationCategory.Frenzy => "flame",
            _ => entry.Destination == NotificationDestination.Updates ? "download" : "info"
        };
        public NotificationTone Tone => entry.Tone;
    }
}
