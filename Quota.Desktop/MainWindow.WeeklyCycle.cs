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
    private int weeklyCycleRevision, scheduledResetRevision, idleWeekRevision;

    private void BuildQuotaRecoveryOptions(Panel parent)
    {
        var section = SettingsDetails(parent, "quota-automation", L.F("额度自动化", "Quota automation"), "clock", () =>
        {
            var enabled = new[] { settings.AutoStartWeeklyCycle, settings.AutoSwitchForIdleWeek, settings.AutoRefreshScheduledReset }.Count(on => on);
            return enabled == 0 ? L.F("自动启动周计时和重置后刷新均未开启", "Automatic weekly timers and reset refresh are off")
                : L.F("已开启 {0} / 3 项 · 自动发送临时消息会消耗额度", "{0} of 3 on · Automatic messages use quota", enabled);
        });
        SettingsControls.Toggle(section, L.F("周额度恢复后自动开始计时", "Start the weekly window after quota recovers"),
            "zap", settings.AutoStartWeeklyCycle, on =>
            {
                settings.AutoStartWeeklyCycle = on;
                weeklyCycleRevision++;
                if (!on) quotaRecovery.DiscardWeekly();
                SaveSettings();
            }, L.F("在额度回满的账号上，用临时会话发送一次「回我\"1\"」。会消耗少量额度，不会切换登录。",
                "Send one short prompt in a temporary chat for the recovered account. Uses a small amount of quota without switching your sign-in."));
        SettingsControls.Toggle(section, L.F("自动切换账号并启动周计时", "Switch accounts to start idle weeks"),
            "arrow-right-left", settings.AutoSwitchForIdleWeek, on =>
            {
                settings.AutoSwitchForIdleWeek = on;
                ClearAutomaticSwitchNotice(SwitchReason.IdleWeek);
                idleWeekRevision++;
                SaveSettings();
            }, L.F("周额度停在 6d23h 时，切到该账号，用临时会话发送一次「回我\"1\"」。换号会在空闲时重启 Codex 桌面端，保留新登录。",
                "If the reset stays near 7 days, switch to that account and send 回我\"1\" once in a temporary chat. Switching restarts the idle desktop app and keeps the new sign-in."));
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

    private bool CanRunQuotaPrompt(AccountViewModel account) => !demo && !exiting && !account.Record.IsApi && accounts.Contains(account)
        && !switching && !loggingIn && !frenzyPausingWork && appUpdateState.Phase != "installing";

    // Run after all live reads, never in parallel with failover, Frenzy or a recovery prompt.
    private async Task TryStartIdleWeekAsync(string cli, AccountViewModel current, UsageSnapshot login, DateTimeOffset now, TimeSpan maxAge)
    {
        if (quotaRecovery.HasRunningPrompt || syncingCcSwitch || string.IsNullOrWhiteSpace(login.AccountId)
            || now - login.FetchedAt > maxAge) return;
        var (target, week) = accounts.Where(source => source.WeeklyTimerPending && FreshSnapshot(source) is { } reading
                && now - reading.FetchedAt <= maxAge && (source == current || source.Managed && QuotaFailover.IsDifferentAccount(login, reading)))
            .Select(source => (Source: source, Week: quotaRecovery.WaitingWeek(source.Snapshot!, forDispatch: true)))
            .FirstOrDefault(candidate => candidate.Week is not null);
        if (target is null || week is null) return;

        var revision = idleWeekRevision;
        bool Enabled() => settings.AutoSwitchForIdleWeek && revision == idleWeekRevision && !exiting && !loggingIn
            && !syncingCcSwitch && frenzy is null && frenzyDialog is null && !frenzyPausingWork
            && appUpdateState.Phase != "installing" && accounts.Contains(target);
        var name = visibleAccounts.FirstOrDefault(group => group.Sources.Contains(target))?.DisplayName ?? target.Name;
        var switched = false;
        var sending = false;
        switching = true;
        try
        {
            if (target != current)
            {
                await RefreshAccountTrackedAsync(cli, target);
                if (!Enabled() || FreshSnapshot(target) is not { } verified || !week.CanStart(verified)
                    || !AccountSwitcher.IsCurrentAccount(login.AccountId)) return;
                var outcome = await restartCodex(async token =>
                {
                    var observed = await ReadFrenzyActivityAsync(token);
                    if (!Enabled() || observed.Running > 0 || observed.Waiting > 0 || observed.FrenzyGoals.Count > 0
                        || observed.ReadIssue != CodexActivityReadIssue.None
                        || observed.Kind is CodexActivityKind.Working or CodexActivityKind.NeedsInput or CodexActivityKind.Unknown
                        || !AccountSwitcher.IsCurrentAccount(login.AccountId)) throw new OperationCanceledException();
                    return observed.RestartThreadId;
                }, async token =>
                {
                    if (!Enabled() || QuotaFailover.Capacity(verified, DateTimeOffset.UtcNow, maxAge) is null) return;
                    await new AccountSwitcher(store).CommitVerifiedAsync(target.Record, verified, token, login.AccountId);
                    switched = true;
                    SetPendingRestart(current, DateTimeOffset.UtcNow);
                    deferredSidebarSync?.Cancel();
                    if (SidebarTransfer(login.AccountId, verified.AccountId) is { } transfer)
                        await SyncSidebarAfterCloseAsync(transfer, false, token);
                }, false, lifetime.Token);
                if (RestartBlockedMessage(outcome) is { } blocked)
                {
                    if (Enabled()) ReportAutomaticSwitchFailure(SwitchReason.IdleWeek, blocked);
                    return;
                }
                if (!switched) return;
                ConfirmSwitch(current, verified, outcome);
                ShowAttentionNotification("quota/week-switch", current.AwaitingRestart ? L.F("待切换到 {0}", "Switch to {0} pending", name)
                    : L.F("已切换到 {0}", "Switched to {0}", name),
                    L.F("该账号的周额度待计时。", "This account's weekly timer is pending."), "arrow-right-left",
                    CodexStatusViewModel.SuccessColor, NotificationDestination.AccountQuota, [WidgetKey(AccountGroupViewModel.KeyFor(target))]);
            }
            if (!Enabled()) return;
            sending = true;
            var result = await service.StartIdleWeekAsync(cli, current.Record, week, Enabled, lifetime.Token);
            if (result != QuotaPrimerOutcome.Skipped)
            {
                quotaRecovery.MarkIdleWeekAttempted(week, result);
                if (!exiting) RecordQuotaPrompt(target, name, false, result == QuotaPrimerOutcome.Completed);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is CodexException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            if (sending)
            {
                quotaRecovery.MarkIdleWeekAttempted(week, QuotaPrimerOutcome.Failed);
                if (!exiting) RecordQuotaPrompt(target, name, false, false);
            }
            else ReportAutomaticSwitchFailure(switched ? SwitchReason.AfterSwitch : SwitchReason.IdleWeek, switched
                ? L.F("账号已更改，请检查 Codex 是否已重启。", "Account changed. Check that Codex restarted.")
                : L.F("未能切换账号，周额度仍待计时。", "Could not switch accounts. The weekly timer is still pending."));
        }
        finally
        {
            try
            {
                if (!exiting && (switched || sending)) await RefreshAccountTrackedAsync(cli, current);
                if (!exiting && switched && accounts.Contains(target)) await RefreshAccountTrackedAsync(cli, target);
            }
            finally { switching = false; if (!exiting) UpdateSummary(); }
        }
    }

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
            RecordQuotaPrompt(account, name, attempt.IncludesScheduled, completed);
            if (completed && attempt.IncludesScheduled)
            {
                // A read already in progress may predate the prompt. Start a new one after it drains.
                if (accountRefreshes.TryGetValue(account, out var previous)) await previous;
                if (CanRunQuotaPrompt(account)) await RefreshAccountTrackedAsync(cli, account);
            }
        }
        finally { quotaRecovery.Finished(attempt); }
    }

    private void RecordQuotaPrompt(AccountViewModel account, string name, bool scheduled, bool completed)
    {
        var title = (scheduled, completed) switch
        {
            (true, true) => L.F("已发送自然重置刷新消息", "Scheduled reset prompt sent"),
            (true, false) => L.F("自然重置刷新消息未能确认", "Scheduled reset prompt not confirmed"),
            (false, true) => L.F("已发送周额度计时消息", "Weekly quota prompt sent"),
            _ => L.F("周额度计时未能确认", "Weekly quota start not confirmed")
        };
        Inbox.Record(title, completed ? L.F("{0} · 已在临时会话发送「回我\"1\"」。", "{0} · Sent 回我\"1\" in a temporary chat.", name)
                : L.F("{0} · 未能确认临时会话完成，不会重复发送。可在 Codex 中手动发起请求。",
                    "{0} · The temporary turn could not be confirmed and will not be retried. You can start a request in Codex.", name),
            NotificationCategory.Reset, completed ? NotificationTone.Success : NotificationTone.Warning,
            NotificationDestination.AccountQuota, targets: [WidgetKey(AccountGroupViewModel.KeyFor(account))]);
    }
}
