using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Controls;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private readonly QuotaRecovery quotaRecovery = new();
    private int weeklyCycleRevision, scheduledResetRevision;

    private void BuildQuotaRecoveryOptions(Panel parent)
    {
        var section = SettingsControls.Section(parent, L.F("额度自动化", "Quota automation"), "clock");
        SettingsControls.Toggle(section, L.F("周额度恢复后自动开始计时", "Start the weekly window after quota recovers"),
            "zap", settings.AutoStartWeeklyCycle, on =>
            {
                settings.AutoStartWeeklyCycle = on;
                weeklyCycleRevision++;
                if (!on) quotaRecovery.DiscardWeekly();
                SaveSettings();
            }, L.F("在额度回满的账号上，用临时会话发送一次「回复“你好”」。会消耗少量额度，不会切换登录。",
                "Send one short prompt in a temporary chat for the recovered account. Uses a small amount of quota without switching your sign-in."));
        SettingsControls.Toggle(section, L.F("自然重置后自动刷新额度", "Refresh quota after a scheduled reset"),
            "rotate-cw", settings.AutoRefreshScheduledReset, on =>
            {
                settings.AutoRefreshScheduledReset = on;
                scheduledResetRevision++;
                if (!on) quotaRecovery.DiscardScheduled();
                SaveSettings();
            }, L.F("5 小时或每周额度到期后，用该账号在临时会话发送一次短消息，再读取额度。会消耗少量额度。",
                "After a 5-hour or weekly window ends, send one short prompt in a temporary chat and check quota again. Uses a small amount of quota."));
    }

    private void ObserveQuotaRecovery(string cli, AccountViewModel account, UsageSnapshot snapshot)
    {
        if (demo || exiting || account.Record.IsApi) return;
        if (quotaRecovery.Observe(snapshot, settings.AutoStartWeeklyCycle, settings.AutoRefreshScheduledReset, CanRunQuotaPrompt(account)) is { } attempt)
            _ = SendQuotaRecoveryPromptAsync(cli, account, attempt);
    }

    private bool CanRunQuotaPrompt(AccountViewModel account) => !exiting && accounts.Contains(account)
        && !switching && !loggingIn && !frenzyPausingWork && appUpdateState.Phase != "installing";

    private async Task SendQuotaRecoveryPromptAsync(string cli, AccountViewModel account, QuotaRecovery.Attempt attempt)
    {
        var weeklyRevision = weeklyCycleRevision;
        var scheduledRevision = scheduledResetRevision;
        bool WeeklyEnabled() => weeklyCycleRevision == weeklyRevision && settings.AutoStartWeeklyCycle && CanRunQuotaPrompt(account);
        bool ScheduledEnabled() => scheduledResetRevision == scheduledRevision && settings.AutoRefreshScheduledReset && CanRunQuotaPrompt(account);
        var name = visibleAccounts.FirstOrDefault(group => group.Sources.Contains(account))?.DisplayName ?? account.Name;
        try
        {
            QuotaPrimerOutcome outcome;
            try { outcome = await service.StartQuotaRecoveryAsync(cli, account.Record, attempt, WeeklyEnabled, ScheduledEnabled, lifetime.Token); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
            catch (Exception error) when (error is CodexException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
            { outcome = QuotaPrimerOutcome.Failed; }
            if (exiting || outcome == QuotaPrimerOutcome.Skipped) return;
            var completed = outcome == QuotaPrimerOutcome.Completed;
            var title = (attempt.IncludesScheduled, completed) switch
            {
                (true, true) => L.F("已发送自然重置刷新消息", "Scheduled reset prompt sent"),
                (true, false) => L.F("自然重置刷新消息未能确认", "Scheduled reset prompt not confirmed"),
                (false, true) => L.F("已发送周额度计时消息", "Weekly quota prompt sent"),
                _ => L.F("周额度计时未能确认", "Weekly quota start not confirmed")
            };
            Inbox.Record(title, completed ? L.F("{0} · 已在临时会话发送「回复“你好”」。", "{0} · Sent a short greeting prompt in a temporary chat.", name)
                    : L.F("{0} · 未能确认临时会话完成，不会重复发送。可在 Codex 中手动发起请求。",
                        "{0} · The temporary turn could not be confirmed and will not be retried. You can start a request in Codex.", name),
                NotificationCategory.Reset, completed ? NotificationTone.Success : NotificationTone.Warning,
                NotificationDestination.AccountQuota, targets: [WidgetKey(AccountGroupViewModel.KeyFor(account))]);
            if (completed && attempt.IncludesScheduled)
            {
                // A read already in progress may predate the prompt. Start a new one after it drains.
                if (accountRefreshes.TryGetValue(account, out var previous)) await previous;
                if (CanRunQuotaPrompt(account)) await RefreshAccountTrackedAsync(cli, account);
            }
        }
        finally { quotaRecovery.Finished(attempt); }
    }
}
