using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    public ResetStatusViewModel ResetStatus { get; } = new();
    private HttpClient? resetHttp;
    private PromotionalReset? promotionalReset;
    private DateTimeOffset lastResetFeedSuccess, nextResetFeedRead;
    private FrenzyWatch? frenzy;
    private readonly Dictionary<string, string> frenzyProfiles = new(StringComparer.Ordinal);
    private string? frenzyExpectedCurrent;
    private CodexObservedTurn? frenzyTurn;
    private DateTimeOffset frenzyFollowSince;
    private bool frenzyQuotaBlocked, frenzySawExhaustion, frenzyContinuing, frenzyManagedQuotaBlock, frenzyPausingWork;
    private bool frenzyAllLanded;
    private CancellationTokenSource? frenzyContinuationScope;
    private Func<CancellationToken, Task<bool>> exitCodexForFrenzy = CodexDesktopRestart.ExitDesktopAsync;
    private string? frenzyTaskAlert;
    private Window? frenzyDialog;
    private static readonly TimeSpan FrenzyQuotaAge = TimeSpan.FromMinutes(3);
    private static string ContinuationPrompt => L.F("请从原会话的进度继续尚未完成的任务。先核对已有修改；不要重复已完成的操作。",
        "Continue the unfinished task from this chat's current progress. Check the existing changes first; do not repeat completed actions.");
    private Func<string, string, string, string, Func<UsageSnapshot, bool>, CancellationToken, Task<CodexContinuationOutcome>>
        continueCodex = CodexContinuation.RunAsync;
    private Func<CancellationToken, Task<CodexActivitySnapshot>>? frenzyActivityReader = null;
    private Task<CodexActivitySnapshot> ReadFrenzyActivityAsync(CancellationToken token)
        => frenzyActivityReader?.Invoke(token) ?? ObserveActivityAsync(false, token);

    private async Task ReadPromotionalResetAsync()
    {
        var now = DateTimeOffset.UtcNow;
        TickFrenzyDeadline(now);
        if (exiting || now < nextResetFeedRead) return;
        nextResetFeedRead = now.AddMinutes(5);
        try
        {
            resetHttp ??= new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 2_000_000 };
            promotionalReset = await new PromotionalResetFeed(resetHttp).ReadAsync(now, lifetime.Token);
            if (exiting) return;
            lastResetFeedSuccess = now;
            if (frenzy is { } active && RecentPromotion(now) is { Kind: PromotionalResetKind.Global } global)
                active.AttachAnnouncement(global);
            if (RecentPromotion(now) is { } reset && (reset.Kind == PromotionalResetKind.Banked
                ? settings.LastBankedResetNotice != reset.Id : settings.LastPromotionalResetNotice != reset.Id))
            {
                if (reset.Kind == PromotionalResetKind.Banked) settings.LastBankedResetNotice = reset.Id;
                else settings.LastPromotionalResetNotice = reset.Id;
                SaveSettings();
                NotifyFrenzy("promotion/" + reset.Id, ResetStatusViewModel.TitleOf(reset),
                    ResetStatusViewModel.Describe(reset), "zap", CodexStatusViewModel.WarningColor, PromotionalResetFeed.Source);
            }
        }
        catch (PromotionalResetThrottledException error) when (error.RetryAt > nextResetFeedRead)
        {
            nextResetFeedRead = error.RetryAt;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException or ObjectDisposedException)
        {
            // Keep the last successful notice briefly, but never start a watch from stale data.
        }
        if (!exiting) UpdateFrenzyPresentation();
    }

    private PromotionalReset? RecentPromotion(DateTimeOffset now)
        => now - lastResetFeedSuccess <= TimeSpan.FromMinutes(15) && promotionalReset is { } reset
            && now <= (reset.Kind == PromotionalResetKind.Banked ? reset.AnnouncedAt.AddDays(7) : reset.WatchUntil)
            ? reset : null;

    private void TickFrenzyDeadline(DateTimeOffset now)
    {
        if (frenzy is not { } watch || frenzyAllLanded || now <= watch.EndsAt) return;
        StopFrenzy();
        var message = L.F("监听窗口已结束，未能确认所有账号的活动重置。未改变正在执行的任务。", "The watch window ended without confirming a reset on every account. Running work was left alone.");
        NotifyFrenzy("frenzy/timeout", L.F("狂暴模式已停止", "Frenzy stopped"), message, "zap", CodexStatusViewModel.WarningColor);
    }

    private void ObserveFrenzyQuota(AccountViewModel source, UsageSnapshot reading)
    {
        if (frenzy is not { } watch || !watch.Contains(reading.AccountId)
            || !(source.Record.IsCurrent && reading.AccountId == frenzyExpectedCurrent || frenzyProfiles.GetValueOrDefault(source.Record.Id) == reading.AccountId)) return;
        if (!watch.Observe(reading)) return;
        var name = visibleAccounts.FirstOrDefault(group => group.Sources.Contains(source))?.DisplayName ?? source.Name;
        NotifyFrenzy("frenzy/landed/" + reading.AccountId, L.F("{0} · 本机观察到活动重置", "{0} · Local reset observed", name),
            L.F("额度在自然重置之前恢复。此账号退出本轮轮换。", "Quota recovered before its scheduled refresh. This account leaves the rotation."),
            "zap", CodexStatusViewModel.SuccessColor);
        UpdateFrenzyPresentation();
    }

    private void ObserveFrenzyActivity(CodexActivitySnapshot observed)
    {
        if (frenzy is null || switching || frenzyContinuing || frenzyPausingWork) return;
        if (frenzyTurn is null)
        {
            var working = observed.Turns.Where(turn => turn.Kind == CodexActivityKind.Working && turn.StartedAt > frenzyFollowSince)
                .MaxBy(turn => turn.LastActivityAt);
            if (working is not null) FollowFrenzyTurn(working);
            return;
        }
        var latest = observed.Turns.FirstOrDefault(turn => turn.ThreadId == frenzyTurn.ThreadId);
        if (latest is null && observed.Kind != CodexActivityKind.Offline) return;
        if (latest is { } next && next.StartedAt > frenzyTurn.StartedAt && next.Kind == CodexActivityKind.Working)
        {
            FollowFrenzyTurn(next); return;
        }
        if (frenzyManagedQuotaBlock && (latest is null || latest.StartedAt <= frenzyFollowSince) && observed.Kind != CodexActivityKind.Offline)
            return; // The old desktop rollout can still be visible after our independent turn.
        if (observed.Kind == CodexActivityKind.Offline || latest?.Kind == CodexActivityKind.Paused)
            FinishFrenzyTurn(completed: false);
        else if (latest?.Kind == CodexActivityKind.Completed)
            FinishFrenzyTurn(completed: true);
        else if (latest is { Kind: CodexActivityKind.Error, QuotaBlocked: true })
        {
            if (!frenzyQuotaBlocked)
            {
                frenzyQuotaBlocked = true;
                UpdateFrenzyPresentation();
                if (!demo && accountRefreshes.Count == 0) _ = RefreshQuotasAsync(unsyncedOnly: false, frenzyOnly: true);
            }
        }
        else if (latest?.Kind == CodexActivityKind.Error) FinishFrenzyTurn(completed: false);
        else if (latest?.Kind == CodexActivityKind.Working && frenzyQuotaBlocked) FollowFrenzyTurn(latest);
    }

    private void FollowFrenzyTurn(CodexObservedTurn turn)
    {
        frenzyTurn = turn;
        frenzyQuotaBlocked = turn.QuotaBlocked;
        frenzyManagedQuotaBlock = false;
        frenzySawExhaustion = false;
        frenzyTaskAlert = null;
        UpdateFrenzyPresentation();
        UpdateCodexStatus();
    }

    private void FinishFrenzyTurn(bool completed, bool needsInput = false)
    {
        if (frenzy is null || frenzyTurn is not { } turn) return;
        frenzyTurn = null;
        frenzyFollowSince = DateTimeOffset.UtcNow;
        frenzyQuotaBlocked = frenzySawExhaustion = frenzyManagedQuotaBlock = false;
        var title = completed ? L.F("狂暴模式 · 任务已完成", "Frenzy · Task finished") :
            L.F("狂暴模式 · 任务已中止", "Frenzy · Task stopped");
        var detail = needsInput
            ? L.F("自动续跑遇到审批或输入请求。请打开原会话手动继续。", "Continuation reached an approval or input request. Open the original chat to continue.")
            : L.F("狂暴模式未继续派发。请返回 Codex 查看结果或开始新任务。", "Frenzy will wait. Return to Codex to review the result or start another task.");
        frenzyTaskAlert = title + Environment.NewLine + detail;
        UpdateFrenzyPresentation();
        UpdateCodexStatus();
        NotifyFrenzy("frenzy/turn/" + turn.ThreadId, title, detail, "zap", CodexStatusViewModel.ErrorColor, redBorder: true, urgent: true);
    }

    private bool SameWatch(FrenzyWatch watch) => ReferenceEquals(watch, frenzy) && !frenzyAllLanded && !exiting && DateTimeOffset.UtcNow <= watch.EndsAt;

    private async Task<bool> CheckFrenzyCompletionAsync(FrenzyWatch watch)
    {
        if (frenzyAllLanded) return true;
        var ids = frenzyProfiles.Values.Append(frenzyExpectedCurrent!).ToArray();
        if (!watch.AllLanded(ids)) return false;
        var stop = settings.FrenzyStopOnReset;
        var pause = settings.FrenzyPauseOnReset;
        frenzyAllLanded = true;
        if (stop) StopFrenzy();
        else UpdateFrenzyPresentation();
        NotifyFrenzy("frenzy/all-landed", L.F("所有参与账号均已重置", "All participating accounts reset"),
            (stop ? L.F("狂暴模式已自动关闭。", "Frenzy turned off automatically.")
                : L.F("狂暴模式保持开启，已停止本轮续跑。", "Frenzy stays on; no more turns will be started for this reset."))
            + (pause ? " " + L.F("将停止本轮续跑并退出 Codex 桌面端。", "Stopping managed continuation and quitting the Codex desktop app.") : ""),
            "zap", CodexStatusViewModel.SuccessColor);
        if (!pause) return true;
        frenzyPausingWork = true;
        frenzyContinuationScope?.Cancel();
        var exited = false;
        try { exited = await exitCodexForFrenzy(lifetime.Token); }
        catch (OperationCanceledException) when (exiting) { return true; }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        finally { frenzyPausingWork = false; }
        if (!exited)
            NotifyFrenzy("frenzy/pause-incomplete", L.F("部分 Codex 任务可能仍在运行", "Codex work may still be running"),
                L.F("桌面端未能正常退出，或有独立命令行会话。请在 Codex 中暂停剩余任务。", "The desktop app did not quit normally, or a separate CLI session is still open. Pause remaining work in Codex."),
                "activity", CodexStatusViewModel.ErrorColor, redBorder: true);
        return true;
    }

    private async Task TryFrenzyContinuationAsync(string cli)
    {
        if (frenzy is not { } watch || demo || switching || refreshing || loggingIn || exiting
            || accountRefreshes.Count != 0 || appUpdateState.Phase == "installing") return;
        if (await CheckFrenzyCompletionAsync(watch) || frenzyContinuing) return;
        TickFrenzyDeadline(DateTimeOffset.UtcNow);
        if (!SameWatch(watch)) return;
        var current = accounts.FirstOrDefault(source => source.Record.IsCurrent);
        if (FreshSnapshot(current) is not { AccountId: { Length: > 0 } currentId } usage) return;
        if (currentId != frenzyExpectedCurrent)
        {
            StopFrenzy();
            NotifyFrenzy("frenzy/account-changed", L.F("狂暴模式已停止", "Frenzy stopped"),
                L.F("检测到当前登录已更改。请核对账号后重新开启。", "The active login changed outside Frenzy. Verify the account before enabling it again."),
                "zap", CodexStatusViewModel.WarningColor);
            return;
        }
        if (!frenzyQuotaBlocked || frenzyTurn is not { } blocked || DateTimeOffset.UtcNow < nextAutomaticRestart) return;
        var now = DateTimeOffset.UtcNow;
        var exhausted = QuotaFailover.IsExhausted(usage, now, FrenzyQuotaAge);
        if (exhausted) frenzySawExhaustion = true;
        // If a model-specific limit blocked this task while the main quota still has room, don't blindly retry it.
        var canUseCurrent = frenzySawExhaustion && CanUseFrenzyAccount(watch, currentId, usage);
        if (!exhausted && !canUseCurrent && !watch.HasLanded(currentId)) return;
        var candidates = frenzyProfiles.Keys.Select(id => accounts.FirstOrDefault(source => source.Record.Id == id)).OfType<AccountViewModel>()
            .Where(source => source.Managed && frenzyProfiles.TryGetValue(source.Record.Id, out var expected)
            && FreshSnapshot(source) is { } alternative && CanUseFrenzyAccount(watch, expected, alternative)
            && QuotaFailover.Available(usage, alternative, now, FrenzyQuotaAge) is not null).ToArray();
        if (!canUseCurrent && candidates.Length == 0) return;

        string? handoffAccount = null;
        switching = true;
        try
        {
            var latest = await ReadFrenzyActivityAsync(lifetime.Token);
            if (!SameWatch(watch)) return;
            if (!HandoffSafe(latest, blocked)) return;
            if (canUseCurrent) handoffAccount = currentId;
            else foreach (var target in candidates)
            {
                await RefreshAccountTrackedAsync(cli, target);
                if (!SameWatch(watch) || !accounts.Contains(target)) return;
                var targetId = frenzyProfiles.GetValueOrDefault(target.Record.Id);
                if (targetId is null || FreshSnapshot(target) is not { } verified || !CanUseFrenzyAccount(watch, targetId, verified)) continue;
                var transfer = SidebarTransfer(currentId, targetId);
                var committed = false;
                var outcome = await restartCodex(async token =>
                {
                    var beforeClose = await ReadFrenzyActivityAsync(token);
                    if (!SameWatch(watch) || !HandoffSafe(beforeClose, blocked))
                        throw new OperationCanceledException();
                    return blocked.ThreadId;
                }, async token =>
                {
                    if (!SameWatch(watch) || !accounts.Contains(target) || !CanUseFrenzyAccount(watch, targetId, verified)
                        || (!watch.HasLanded(currentId) && !QuotaFailover.IsExhausted(usage, DateTimeOffset.UtcNow, FrenzyQuotaAge))) return;
                    await new AccountSwitcher(store).CommitVerifiedAsync(target.Record, verified, token, currentId);
                    frenzyExpectedCurrent = targetId;
                    committed = true;
                    PublishQuotaSnapshot(current!, verified, fromCache: true);
                    deferredSidebarSync?.Cancel();
                    if (transfer is { } groups) await SyncSidebarAfterCloseAsync(groups, false, token);
                }, false, lifetime.Token);
                if (outcome is CodexRestartOutcome.Unavailable or CodexRestartOutcome.StillRunning)
                {
                    ReportAutomaticSwitchFailure(L.F("Codex 未能正常退出，未更改登录。请在桌面端继续。", "Codex did not close cleanly. The login is unchanged; continue from the desktop."));
                    return;
                }
                if (committed) handoffAccount = targetId;
                break;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error) when (error is CodexException or IOException or UnauthorizedAccessException or JsonException
            or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            ReportAutomaticSwitchFailure(L.F("未能完成账号切换。请在 Codex 中核对登录与原会话。", "Could not finish switching. Verify the login and original chat in Codex."));
            return;
        }
        finally { switching = false; }
        if (handoffAccount is { } verifiedAccount && SameWatch(watch)) _ = RunFrenzyTurnAsync(cli, watch, verifiedAccount, blocked.ThreadId);
    }

    private bool CanUseFrenzyAccount(FrenzyWatch watch, string identity, UsageSnapshot snapshot)
        => snapshot.AccountId == identity && !watch.HasLanded(identity)
            && QuotaFailover.Capacity(snapshot, DateTimeOffset.UtcNow, FrenzyQuotaAge) is not null;

    private bool HandoffSafe(CodexActivitySnapshot observed, CodexObservedTurn blocked)
    {
        if (observed.Kind is CodexActivityKind.Offline or CodexActivityKind.Unknown || observed.Waiting > 0
            || observed.Turns.Any(turn => turn.Kind is CodexActivityKind.Working or CodexActivityKind.NeedsInput)) return false;
        var latest = observed.Turns.FirstOrDefault(turn => turn.ThreadId == blocked.ThreadId);
        if (latest is { Kind: CodexActivityKind.Error, QuotaBlocked: true }) return true;
        return frenzyManagedQuotaBlock && (latest is null || latest.StartedAt <= frenzyFollowSince);
    }

    private async Task RunFrenzyTurnAsync(string cli, FrenzyWatch watch, string identity, string threadId)
    {
        frenzyContinuing = true;
        frenzyFollowSince = DateTimeOffset.UtcNow;
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        frenzyContinuationScope = scope;
        frenzyQuotaBlocked = frenzySawExhaustion = false;
        UpdateFrenzyPresentation();
        CodexContinuationOutcome outcome;
        try
        {
            outcome = await continueCodex(cli, identity, threadId, ContinuationPrompt, reading =>
            {
                ObserveFrenzyQuota(accounts.First(source => source.Record.IsCurrent), reading);
                return SameWatch(watch) && CanUseFrenzyAccount(watch, identity, reading);
            }, scope.Token);
        }
        catch (OperationCanceledException) { outcome = CodexContinuationOutcome.Interrupted; }
        catch (Exception error) when (error is CodexException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        { outcome = CodexContinuationOutcome.Unavailable; }
        finally { frenzyContinuing = false; frenzyContinuationScope = null; }
        if (exiting || !ReferenceEquals(frenzy, watch) || frenzyAllLanded && settings.FrenzyPauseOnReset) return;
        if (outcome == CodexContinuationOutcome.QuotaBlocked)
        {
            if (frenzyAllLanded) { FinishFrenzyTurn(completed: false); return; }
            frenzyManagedQuotaBlock = true;
            frenzyQuotaBlocked = true;
            UpdateFrenzyPresentation();
            _ = RefreshQuotasAsync(unsyncedOnly: false, frenzyOnly: true);
        }
        else FinishFrenzyTurn(outcome == CodexContinuationOutcome.Completed, outcome == CodexContinuationOutcome.NeedsInput);
    }

    private void StopFrenzy()
    {
        frenzy = null; frenzyTurn = null; frenzyProfiles.Clear(); frenzyExpectedCurrent = null;
        frenzyQuotaBlocked = frenzySawExhaustion = frenzyManagedQuotaBlock = false; frenzyTaskAlert = null;
        UpdateFrenzyPresentation();
        UpdateCodexStatus();
        frenzyDialog?.Close();
        if (settingsPage == "额度监测") QueueSettingsRender();
    }

    private void UpdateFrenzyPresentation()
    {
        var reset = RecentPromotion(DateTimeOffset.UtcNow);
        var mode = frenzy is not null && frenzyAllLanded ? L.F("全部到账", "All accounts reset")
            : frenzyTaskAlert is not null ? L.F("任务待查看", "Review task")
            : frenzyContinuing && frenzy is not null ? L.F("续跑中", "Continuing")
            : frenzyQuotaBlocked ? L.F("等待可用额度", "Waiting for quota")
            : frenzy is null ? "" : frenzyTurn is null ? L.F("等待新任务", "Waiting for a task") : L.F("监控中", "Watching");
        ResetStatus.Update(reset, mode, frenzy?.Announcement);
        CodexStatus.SetFrenzyAlert(frenzyTaskAlert);
    }
}
