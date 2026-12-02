using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Controls;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private readonly WeeklyQuotaRecovery weeklyRecovery = new();
    private int weeklyCycleRevision;

    private void BuildWeeklyCycleOptions(Panel parent)
    {
        var section = SettingsControls.Section(parent, L.F("周额度周期", "Weekly quota window"), "clock");
        SettingsControls.Toggle(section, L.F("周额度恢复后自动开始计时", "Start the weekly window after quota recovers"),
            "zap", settings.AutoStartWeeklyCycle, on =>
            {
                settings.AutoStartWeeklyCycle = on;
                weeklyCycleRevision++;
                if (!on) weeklyRecovery.DiscardPending();
                SaveSettings();
            }, L.F("在额度回满的账号上，用临时会话发送一次「回复“你好”」。会消耗少量额度，不会切换登录。",
                "Send one short prompt in a temporary chat for the recovered account. Uses a small amount of quota without switching your sign-in."));
    }

    private void ObserveWeeklyCycle(string cli, AccountViewModel account, UsageSnapshot snapshot)
    {
        if (demo || exiting || account.Record.IsApi) return;
        if (weeklyRecovery.Observe(snapshot, settings.AutoStartWeeklyCycle, CanStartWeeklyCycle(account)) is { } recovery)
            _ = StartWeeklyCycleAsync(cli, account, recovery);
    }

    private bool CanStartWeeklyCycle(AccountViewModel account) => settings.AutoStartWeeklyCycle && accounts.Contains(account)
        && !exiting && !switching && !loggingIn && !frenzyPausingWork && appUpdateState.Phase != "installing";

    private async Task StartWeeklyCycleAsync(string cli, AccountViewModel account, WeeklyQuotaRecovery.Recovery recovery)
    {
        var revision = weeklyCycleRevision;
        bool CanStart() => weeklyCycleRevision == revision && CanStartWeeklyCycle(account);
        var name = visibleAccounts.FirstOrDefault(group => group.Sources.Contains(account))?.DisplayName ?? account.Name;
        QuotaPrimerOutcome outcome;
        try { outcome = await service.StartWeeklyCycleAsync(cli, account.Record, recovery, CanStart, lifetime.Token); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception error) when (error is CodexException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        { outcome = QuotaPrimerOutcome.Failed; }
        if (exiting || outcome == QuotaPrimerOutcome.Skipped) return;
        var completed = outcome == QuotaPrimerOutcome.Completed;
        Inbox.Record(completed ? L.F("已发送周额度计时消息", "Weekly quota prompt sent") : L.F("周额度计时未能确认", "Weekly quota start not confirmed"),
            completed ? L.F("{0} · 已在临时会话发送「回复“你好”」。", "{0} · Sent a short greeting prompt in a temporary chat.", name)
                : L.F("{0} · 未能确认临时会话完成，不会重复发送。可在 Codex 中手动发起请求。",
                    "{0} · The temporary turn could not be confirmed and will not be retried. You can start a request in Codex.", name),
            NotificationCategory.Reset, completed ? NotificationTone.Success : NotificationTone.Warning);
    }
}
