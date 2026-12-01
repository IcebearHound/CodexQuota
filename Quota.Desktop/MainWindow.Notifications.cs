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
    private sealed record ResetNotice(string Key, string Title, string Detail, string Glyph, string Color, string? Source, bool RedBorder, PromotionalResetKind? Promotion);
    private readonly Queue<ResetNotice> resetNotices = new();
    private void ShowAttentionNotification(string key, string title, string detail, string glyph, string color, string? source = null, bool redBorder = false)
    {
        if (exiting) return;
        var session = key.StartsWith("session/", StringComparison.Ordinal);
        RecordAttention(title, detail, color,
            session || key.StartsWith("input/", StringComparison.Ordinal) ? NotificationCategory.Session : NotificationCategory.Quota,
            session ? NotificationDestination.SessionIssues : NotificationDestination.None, source, session ? key : null);
        PresentAttentionNotification(key, title, detail, glyph, color, source, redBorder);
    }

    private void RecordAttention(string title, string detail, string color, NotificationCategory category,
        NotificationDestination destination = NotificationDestination.None, string? source = null, string? occurrence = null)
        => Inbox.Record(title, detail, category, color switch
        {
            CodexStatusViewModel.ErrorColor => NotificationTone.Error,
            CodexStatusViewModel.WarningColor => NotificationTone.Warning,
            CodexStatusViewModel.SuccessColor => NotificationTone.Success,
            _ => NotificationTone.Neutral
        }, destination, source == PromotionalResetFeed.Source, occurrence);

    private void PresentAttentionNotification(string key, string title, string detail, string glyph, string color, string? source = null, bool redBorder = false)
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
        attentionNotification.Present(key, title, detail, glyph, color, anchor,
            anchor is TaskbarWidget && !key.StartsWith("reset-notice/", StringComparison.Ordinal), source, redBorder);
    }

    private void ShowResetNotice(string key, string title, string detail, string glyph, string color,
        string? source = null, bool redBorder = false, bool urgent = false, PromotionalResetKind? promotion = null)
    {
        if (exiting) return;
        var alert = new ResetNotice("reset-notice/" + key, title, detail, glyph, color, source, redBorder, promotion);
        RecordAttention(title, detail, color,
            key.StartsWith("frenzy/", StringComparison.Ordinal) && !key.StartsWith("frenzy/landed/", StringComparison.Ordinal)
                ? NotificationCategory.Frenzy : NotificationCategory.Reset, source: source);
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
            PromotionalResetFeed.Source, promotion: reset.Kind);
    }

    private void PresentResetNotice(ResetNotice notice)
    {
        if (notice.Promotion is { } kind && !PromotionalNoticeEnabled(kind)) return;
        PresentAttentionNotification(notice.Key, notice.Title, notice.Detail, notice.Glyph, notice.Color, notice.Source, notice.RedBorder);
        if (!settings.PromotionalPopups) return;
        resetPopup?.Close();
        var popup = DialogLayout.Create(AccountDialogOwner, notice.Title, 390);
        popup.ShowActivated = false;
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(18, 10, 18, 18) };
        panel.Children.Add(notice.RedBorder ? FrenzyWarning(notice.Detail) : DialogLayout.Text(notice.Detail, 13));
        if (notice.Source is not null)
        {
            var source = new System.Windows.Controls.TextBlock { FontSize = 11, Margin = new Thickness(0, 0, 0, 8) };
            source.Inlines.Add(ResetStatusViewModel.SourceLink());
            panel.Children.Add(source);
        }
        var close = new System.Windows.Controls.Button { Content = L.T("关闭"), HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => popup.Close(); panel.Children.Add(close);
        DialogLayout.Frame(popup, panel);
        popup.Closed += (_, _) => { if (ReferenceEquals(resetPopup, popup)) resetPopup = null; };
        resetPopup = popup;
        popup.Show();
        playResetSound(notice.RedBorder);
    }
    private void ApplyDesktopWindowMode()
    {
        desktopModeNotice = UpdateRecoveryNotice(desktopHost.Apply(this, settings.DesktopOnly),
            L.F("桌面显示模式应用失败，请重新选择窗口位置，或切换为普通窗口后重试。", "Desktop placement could not be applied. Select a window mode again, or switch to Normal and retry."), desktopModeNotice);
        WindowSurface.ApplyMaterial(this);
    }
    private string? UpdateRecoveryNotice(bool healthy, string message, string? previous)
    {
        if (healthy)
        {
            if (previous is not null && Notice.Text == previous) NoticeBorder.Visibility = Visibility.Collapsed;
            return null;
        }
        if (previous is null) { ShowNotice(message); return message; }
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
            var exhausted = new List<string>();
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
                if (alert.Kind == "exhausted") exhausted.Add(text);
                else if (alert.Kind == "reset" && !group.IsApi)
                    ShowResetNotice("scheduled-reset/" + group.Key, L.F("Codex 自然重置", "Scheduled Codex reset"), text, "rotate-cw", CodexStatusViewModel.SuccessColor);
                else ShowQuotaNotification(alert.Kind, group.IsApi, text);
            }
            if (exhausted.Count > 0)
                ShowAttentionNotification("quota/exhausted", L.F("额度已耗尽", "Quota exhausted"),
                    string.Join(Environment.NewLine, exhausted.Distinct()), "minus", CodexStatusViewModel.ErrorColor);
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            notificationNotice = UpdateRecoveryNotice(false, L.T("通知状态未能保存，请检查本地目录权限。"), notificationNotice);
        }
    }
    private void ShowQuotaNotification(string kind, bool api, string detail)
    {
        var (title, icon) = DescribeQuotaNotification(kind, api);
        Inbox.Record(title, detail, kind is "expiry" or "expired" && !api ? NotificationCategory.Reset : NotificationCategory.Quota,
            kind == "reset" ? NotificationTone.Success : NotificationTone.Warning);
        (Application.Current as App)?.QuotaNotifications?.Show(title, detail, icon);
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
