using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Quota.Core;

namespace Quota.Desktop;
public partial class MainWindow
{
    // Preserve notification occurrence identities from releases before 2.3.
    private static string WidgetKey(string key) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
    private QuotaAlerts? alerts;
    private string? desktopModeNotice;
    private string? notificationNotice;
    private AttentionNotificationWindow? attentionNotification;
    private Window? resetPopup;
    private Action<bool> playResetSound = warning =>
        (warning ? System.Media.SystemSounds.Exclamation : System.Media.SystemSounds.Asterisk).Play();
    private sealed record ResetNotice(string Key, NotificationEntry Entry, string Glyph, string Color, string? Source, bool RedBorder,
        PromotionalResetKind? Promotion, string? FrenzyAnnouncement);
    private readonly Queue<ResetNotice> resetNotices = new();
    private NotificationEntry? ShowAttentionNotification(string key, string title, string detail, string glyph, string color,
        NotificationDestination destination, string[]? targets = null)
    {
        if (exiting) return null;
        var session = key.StartsWith("session/", StringComparison.Ordinal);
        var entry = RecordAttention(title, detail, color,
            session || key.StartsWith("input/", StringComparison.Ordinal) ? NotificationCategory.Session : NotificationCategory.Quota,
            destination, occurrence: session ? key : null, targets: targets);
        PresentAttentionNotification(key, entry, glyph, color);
        return entry;
    }

    private NotificationEntry RecordAttention(string title, string detail, string color, NotificationCategory category,
        NotificationDestination destination, string? source = null, string? occurrence = null, string[]? targets = null)
        => Inbox.Record(title, detail, category, color switch
        {
            CodexStatusViewModel.ErrorColor => NotificationTone.Error,
            CodexStatusViewModel.WarningColor => NotificationTone.Warning,
            CodexStatusViewModel.SuccessColor => NotificationTone.Success,
            _ => NotificationTone.Neutral
        }, destination, source == PromotionalResetFeed.Source, occurrence, targets);

    private void PresentAttentionNotification(string key, NotificationEntry entry, string glyph, string color, string? source = null,
        bool redBorder = false, Action? openFrenzy = null, Action? open = null)
    {
        if (exiting || !IsLoaded) return;
        if (attentionNotification is null)
        {
            attentionNotification = new AttentionNotificationWindow();
            attentionNotification.NotificationDismissed += (_, _) => PresentNextResetNotice();
        }
        else if (attentionNotification is { IsVisible: true } active && active.NotificationKey.StartsWith("reset-notice/", StringComparison.Ordinal)
            && !key.StartsWith("reset-notice/", StringComparison.Ordinal)) return;
        var anchor = taskbarWidget is { DockVisible: true } widget ? (Window)widget : this;
        attentionNotification.Present(key, entry.Title, entry.Detail, glyph, color, anchor,
            anchor is TaskbarWidget && !key.StartsWith("reset-notice/", StringComparison.Ordinal), source, redBorder,
            open ?? (() => OpenNotification(entry)), openFrenzy);
    }

    private void ShowResetNotice(string key, string title, string detail, string glyph, string color,
        string? source = null, bool redBorder = false, bool urgent = false, PromotionalResetKind? promotion = null, string? frenzyAnnouncement = null,
        NotificationDestination destination = NotificationDestination.Frenzy, string[]? targets = null)
    {
        if (exiting) return;
        var entry = RecordAttention(title, detail, color,
            key.StartsWith("frenzy/", StringComparison.Ordinal) && !key.StartsWith("frenzy/landed/", StringComparison.Ordinal)
                ? NotificationCategory.Frenzy : NotificationCategory.Reset,
            destination, source, occurrence: frenzyAnnouncement ?? (source is not null ? key : null), targets: targets);
        var alert = new ResetNotice("reset-notice/" + key, entry, glyph, color, source, redBorder, promotion, frenzyAnnouncement);
        if (!IsLoaded) return;
        if (urgent)
        {
            PresentResetNotice(alert);
            return;
        }
        resetNotices.Enqueue(alert);
        PresentNextResetNotice();
    }

    private void PresentNextResetNotice()
    {
        while (!exiting && attentionNotification is not { IsVisible: true } && resetNotices.TryDequeue(out var notice))
            PresentResetNotice(notice);
    }

    private bool PromotionalNoticeEnabled(PromotionalResetKind kind)
        => kind == PromotionalResetKind.Global ? settings.NotifyGlobalReset : settings.NotifyBankedReset;

    private void NotifyPromotionalReset(PromotionalReset reset)
    {
        if (reset.Kind == PromotionalResetKind.Global)
        {
            if (settings.LastPromotionalResetNotice == reset.Id) return;
            settings.LastPromotionalResetNotice = reset.Id;
        }
        else
        {
            if (settings.LastBankedResetNotice == reset.Id) return;
            settings.LastBankedResetNotice = reset.Id;
        }
        // Muted announcements remain visible in Settings, but are not replayed later.
        SaveSettings();
        if (!PromotionalNoticeEnabled(reset.Kind)) return;
        ShowResetNotice("promotion/" + reset.Id, ResetStatusViewModel.TitleOf(reset),
            ResetStatusViewModel.Describe(reset), ResetStatusViewModel.IconOf(reset), CodexStatusViewModel.WarningColor,
            PromotionalResetFeed.Source, promotion: reset.Kind,
            frenzyAnnouncement: reset is { Kind: PromotionalResetKind.Global, IsAnnouncement: true } ? reset.Id : null,
            destination: NotificationDestination.ResetAnnouncement);
    }

    private void NotifyGlobalResetArrival(GlobalResetObservation reset, DateTimeOffset now)
    {
        if (reset.At > now || now - reset.At > TimeSpan.FromHours(24)
            || settings.LastGlobalResetArrivalNotice is { } last && (last.Id == reset.Id || last.At >= reset.At)) return;
        settings.LastGlobalResetArrivalNotice = reset;
        SaveSettings();
        if (!settings.NotifyGlobalReset) return;
        ShowResetNotice("global-arrival/" + reset.Id, L.F("Codex 全局重置已观测到账", "Codex global reset observed"),
            L.F("监测账号于当地时间 {0:M/d HH:mm}（UTC{0:zzz}）观测到额度恢复。你的账号可能分批到账，请以本机额度读数为准。",
                "Monitor accounts detected quota recovery at {0:M/d HH:mm} local (UTC{0:zzz}). Accounts may reset in batches; check your own quota readings.",
                reset.At.ToLocalTime()), "globe", CodexStatusViewModel.SuccessColor, PromotionalResetFeed.Source,
            promotion: PromotionalResetKind.Global, destination: NotificationDestination.ResetAnnouncement);
    }

    internal static string EnableFrenzyLabel => L.T("开启狂暴模式");
    private bool CanSuggestFrenzy(string id) => !exiting && frenzy is null
        && RecentPromotion(DateTimeOffset.UtcNow) is { Kind: PromotionalResetKind.Global } current && current.Id == id;
    private void OpenSuggestedFrenzy(string id)
    {
        if (CanSuggestFrenzy(id)) ShowFrenzyOptions();
    }

    private void PresentResetNotice(ResetNotice notice)
    {
        if (notice.Promotion is { } kind && !PromotionalNoticeEnabled(kind)) return;
        var entry = notice.Entry;
        var suggest = notice.FrenzyAnnouncement is { } id && CanSuggestFrenzy(id);
        Window? popup = null;
        void DismissCurrent()
        {
            if (popup is not null && ReferenceEquals(resetPopup, popup)) popup.Close();
            if (attentionNotification is { IsVisible: true } toast && toast.NotificationKey == notice.Key) toast.Dismiss();
        }
        void Open() { DismissCurrent(); OpenNotification(entry); }
        Action? openFrenzy = suggest ? () => { DismissCurrent(); OpenSuggestedFrenzyNotification(entry); } : null;
        PresentAttentionNotification(notice.Key, entry, notice.Glyph, notice.Color, notice.Source, notice.RedBorder, openFrenzy, Open);
        if (!settings.PromotionalPopups) return;
        resetPopup?.Close();
        popup = DialogLayout.Create(AccountDialogOwner, entry.Title, 390);
        popup.ShowActivated = false;
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(18, 10, 18, 18) };
        var content = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("NotificationOpenButton"),
            Content = notice.RedBorder ? FrenzyWarning(entry.Detail) : DialogLayout.Text(entry.Detail, 13),
            ToolTip = L.F("打开相关内容", "Open related content")
        };
        System.Windows.Automation.AutomationProperties.SetName(content, L.F("打开相关内容：{0}", "Open related content: {0}", entry.Title));
        content.Click += (_, _) => Open();
        panel.Children.Add(content);
        if (notice.Source is not null)
        {
            var source = new System.Windows.Controls.TextBlock { FontSize = 11, Margin = new Thickness(0, 0, 0, 8) };
            source.Inlines.Add(ResetStatusViewModel.SourceLink());
            panel.Children.Add(source);
        }
        var actions = new System.Windows.Controls.DockPanel { LastChildFill = false, Margin = new Thickness(0, 7, 0, 0) };
        var close = new System.Windows.Controls.Button { Content = L.T("关闭") };
        close.Click += (_, _) => popup.Close();
        System.Windows.Controls.DockPanel.SetDock(close, System.Windows.Controls.Dock.Right);
        actions.Children.Add(close);
        actions.Children.Add(SettingsControls.Action(L.F("查看详情", "View details"), "chevron-right", Open));
        if (openFrenzy is not null)
            actions.Children.Add(SettingsControls.Action(EnableFrenzyLabel, "flame", openFrenzy, primary: true));
        panel.Children.Add(actions);
        DialogLayout.Frame(popup, panel);
        popup.Closed += (_, _) => { if (ReferenceEquals(resetPopup, popup)) resetPopup = null; };
        resetPopup = popup;
        popup.Show();
        playResetSound(notice.RedBorder);
    }
    private void ApplyDesktopWindowMode()
    {
        if (settings.DesktopOnly) Topmost = false;
        desktopModeNotice = UpdateRecoveryNotice(desktopHost.Apply(this, settings.DesktopOnly),
            L.F("桌面显示模式应用失败，请重新选择窗口位置，或切换为普通窗口后重试。", "Desktop placement could not be applied. Select a window mode again, or switch to Normal and retry."), desktopModeNotice);
        WindowSurface.ApplyMaterial(this);
    }
    private string? UpdateRecoveryNotice(bool healthy, string message, string? previous, NotificationDestination destination = NotificationDestination.None)
    {
        if (healthy)
        {
            if (previous is not null && Notice.Text == previous) NoticeBorder.Visibility = Visibility.Collapsed;
            return null;
        }
        if (previous is null) { ShowNotice(message, destination: destination); return message; }
        if (Notice.Text == previous) { Notice.Text = message; return message; }
        return previous;
    }
    internal void SwitchFromTaskbar(object sender, RoutedEventArgs args) => SwitchAccountClick(sender, args);
    private void MaintainDesktopWindows()
    {
        if (exiting || !settings.DesktopOnly) return;
        ApplyDesktopWindowMode();
    }
    private void CheckNotifications()
    {
        if (demo) return;
        var windows = new List<AlertWindow>();
        var resetCards = new List<ResetCreditDeadline>();
        foreach (var group in visibleAccounts)
        {
            var accountKey = WidgetKey(group.Key);
            foreach (var source in group.Sources.Where(source => source.Snapshot is not null && !source.HasError && !source.IsCached).GroupBy(source => source.Snapshot!.AccountId ?? source.Record.Id).Select(sources => sources.OrderByDescending(source => source.Snapshot!.FetchedAt).First()))
            {
                foreach (var bucket in source.Snapshot!.Buckets)
                    for (var index = 0; index < bucket.Windows.Count; index++)
                    {
                        var window = bucket.Windows[index];
                        if (window.ApiCredit is { } api)
                        {
                            windows.Add(new(accountKey, "api-grant", api.RemainingPercent ?? (api.RemainingUsd > 0 ? 100 : 0),
                                api.ExpiryBoundary?.ToUnixTimeSeconds(), window.Kind, api.RemainingUsd, api.LatestGrant, api.RemainingPercent is not null));
                            if (api.ExpiryBoundary is { } expiry && expiry.Date >= DateTimeOffset.Now.Date)
                                resetCards.Add(new(accountKey, "api-grant", expiry, IsApi: true));
                            continue;
                        }
                        var slot = window.Kind switch { "primary" => 0, "secondary" => 1, _ => index };
                        windows.Add(new(accountKey, (source.Snapshot.AccountId ?? source.Record.Id) + "/" + bucket.Name + "/" + slot, window.Remaining, window.ResetsAt, window.Kind));
                    }
                foreach (var credit in source.Snapshot.ResetCredits.Where(credit => credit.ExpiryKnown && credit.ExpiresAt is not null))
                    resetCards.Add(new(accountKey, (source.Snapshot.AccountId ?? source.Record.Id) + "/" + credit.Id, DateTimeOffset.FromUnixTimeSeconds(credit.ExpiresAt!.Value)));
            }
        }
        try
        {
            alerts ??= new QuotaAlerts(store.Root);
            var pending = alerts.Evaluate(windows, settings, DateTimeOffset.Now, resetCards);
            notificationNotice = UpdateRecoveryNotice(true, "", notificationNotice);
            var exhausted = new List<(string Text, string Account)>();
            foreach (var alert in pending)
            {
                var group = visibleAccounts.FirstOrDefault(group => WidgetKey(group.Key) == alert.AccountKey);
                if (group is null) continue;
                var text = group.IsApi ? ApiAlertText(group, alert) : alert.Kind switch
                {
                    "low" => L.F("{0} 额度即将用尽，剩余 {1:0.#}%。", "{0} is running low, {1:0.#}% remaining.", group.Name, alert.Value),
                    "exhausted" => L.F("{0} 的额度已用尽。", "{0} has exhausted its quota.", group.Name),
                    "reset" => L.F("{0} 的额度已重置。", "{0} quota has reset.", group.Name),
                    "expiry" => L.F("{0} 有 {1} 张重置卡将在 {2} 天内到期。", "{0} has {1} reset cards expiring within {2} days.", group.Name, alert.Count, alert.Value),
                    _ => L.F("{0} 有 {1} 张重置卡已到期。", "{0} has {1} expired reset cards.", group.Name, alert.Count)
                };
                if (alert.Kind == "exhausted") exhausted.Add((text, alert.AccountKey));
                else if (alert.Kind == "reset" && !group.IsApi)
                    ShowResetNotice("scheduled-reset/" + group.Key, L.F("Codex 自然重置", "Scheduled Codex reset"), text, "rotate-cw", CodexStatusViewModel.SuccessColor,
                        destination: NotificationDestination.AccountQuota, targets: [alert.AccountKey]);
                else ShowQuotaNotification(alert.Kind, group.IsApi, text, alert.AccountKey);
            }
            if (exhausted.Count > 0)
                ShowAttentionNotification("quota/exhausted", L.F("额度已耗尽", "Quota exhausted"),
                    string.Join(Environment.NewLine, exhausted.Select(alert => alert.Text).Distinct()), "minus", CodexStatusViewModel.ErrorColor,
                    NotificationDestination.AccountQuota, exhausted.Select(alert => alert.Account).Distinct().ToArray());
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            notificationNotice = UpdateRecoveryNotice(false, L.T("通知状态未能保存，请检查本地目录权限。"), notificationNotice, NotificationDestination.NotificationSettings);
        }
    }
    private void ShowQuotaNotification(string kind, bool api, string detail, string accountKey)
    {
        var (title, icon) = DescribeQuotaNotification(kind, api);
        var resetCard = kind is "expiry" or "expired" && !api;
        var entry = Inbox.Record(title, detail, resetCard ? NotificationCategory.Reset : NotificationCategory.Quota,
            kind == "reset" ? NotificationTone.Success : NotificationTone.Warning,
            resetCard ? NotificationDestination.ResetCards : NotificationDestination.AccountQuota, targets: [accountKey]);
        (Application.Current as App)?.QuotaNotifications?.Show(entry, icon);
    }
    private void OpenSuggestedFrenzyNotification(NotificationEntry entry)
    {
        if (entry.Occurrence is { } id && CanSuggestFrenzy(id))
        {
            Inbox.MarkRead(entry.Id);
            OpenSuggestedFrenzy(id);
        }
        else OpenNotification(entry);
    }
    internal static (string Title, QuotaToastIcon Icon) DescribeQuotaNotification(string kind, bool api) => (kind, api) switch
    {
        ("low", true) => (L.F("API 赠送额度偏低", "API credits running low"), QuotaToastIcon.ApiLow),
        ("low", false) => (L.F("Codex 额度偏低", "Codex quota running low"), QuotaToastIcon.CodexLow),
        ("reset", _) => (L.F("API 赠送额度已发放", "New API promotional credits"), QuotaToastIcon.ApiGranted),
        (_, true) => (L.F("API 赠送额度即将到期", "API credits expiring"), QuotaToastIcon.ApiExpiring),
        ("expired", _) => (L.F("重置卡已到期", "Reset card expired"), QuotaToastIcon.ResetCardExpired),
        _ => (L.F("重置卡即将到期", "Reset card expiring"), QuotaToastIcon.ResetCardExpiring)
    };
    private static string ApiAlertText(AccountGroupViewModel group, QuotaAlert alert) => alert.Kind switch
    {
        "low" => L.F("{0} 赠送额度偏低，剩余 {1}（{2:0.#}%）。", "{0} promotional credits are low: {1} left ({2:0.#}%).", group.Name, group.FocusWindow?.ApiRemainingText ?? "—", alert.Value),
        "exhausted" => L.F("{0} 的赠送额度已用尽。", "{0} has used up its promotional credits.", group.DisplayName),
        "reset" => L.F("{0} 有新发放的赠送额度。", "{0} has received new promotional credits.", group.Name),
        _ when alert.Value == 0 => L.F("{0}：下一笔额度今天到期。", "{0}: Next grant expires today.", group.Name),
        _ => L.F("{0}：下一笔额度 {1} 天内到期。", alert.Value == 1
            ? "{0}: Next grant expires within {1} day." : "{0}: Next grant expires within {1} days.", group.Name, alert.Value)
    };
}
