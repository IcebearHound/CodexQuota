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
    public FrenzyStatusViewModel FrenzyStatus { get; } = new();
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
    private CancellationTokenSource? frenzyRestartScope;
    private Task frenzyContinuationTask = Task.CompletedTask;
    private bool frenzyInterruptingForHandoff, frenzyHandoffPending;
    private Func<CancellationToken, Task<CodexExitOutcome>> exitCodexForFrenzy = CodexDesktopRestart.ExitDesktopWorkAsync;
    private (string Message, bool Completed)? frenzyTaskAlert;
    private Window? frenzyDialog;
    private static readonly TimeSpan FrenzyQuotaAge = TimeSpan.FromMinutes(3);
    private const string ContinuationPrompt = "继续";
    private Func<string, string, string, string, Func<UsageSnapshot, bool>, CancellationToken, Task<CodexContinuationOutcome>>
        continueCodex = CodexContinuation.RunAsync;
    private Func<CancellationToken, Task<CodexActivitySnapshot>>? frenzyActivityReader = null;
    private Task<CodexActivitySnapshot> ReadFrenzyActivityAsync(CancellationToken token)
        => frenzyActivityReader?.Invoke(token) ?? ObserveActivityAsync(false, token);

    private async Task ReadPromotionalResetAsync()
    {
        var now = DateTimeOffset.UtcNow;
        TickFrenzyDeadline(now);
        if (exiting) return;
        if (now < nextResetFeedRead) { UpdateResetPresentation(now); return; }
        nextResetFeedRead = now.AddMinutes(5);
        try
        {
            resetHttp ??= new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 2_000_000 };
            var feed = await new PromotionalResetFeed(resetHttp).ReadStateAsync(now, lifetime.Token);
            if (exiting) return;
            // Resolve the rollout we just witnessed before processing a forecast for the next one.
            var completion = feed.LatestGlobalReset is { } reset ? ApplyGlobalResetObservationAsync(reset) : Task.CompletedTask;
            if (feed.ForecastAvailable) ApplyResetFeed(feed.Notice, now);
            else if (feed.LatestGlobalReset is { } observed && promotionalReset?.Id == observed.Id)
                promotionalReset = null;
            await completion;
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

    private void ApplyResetFeed(PromotionalReset? notice, DateTimeOffset now)
    {
        lastResetFeedSuccess = now;
        promotionalReset = notice is { IsAnnouncement: true } ? notice : null;
        if (promotionalReset is { Kind: PromotionalResetKind.Global } global) frenzy?.AttachAnnouncement(global);
        UpdateResetPresentation(now);
        if (notice is not null) NotifyPromotionalReset(notice);
    }

    private async Task ApplyGlobalResetObservationAsync(GlobalResetObservation reset)
    {
        NotifyGlobalResetArrival(reset, DateTimeOffset.UtcNow);
        if (appUpdateState.Phase == "installing" || frenzy is not { } watch) return;
        var landed = watch.ConfirmGlobalReset(reset);
        foreach (var id in landed)
            NotifyFrenzyLanding(id, accounts.FirstOrDefault(source => source.Snapshot?.AccountId == id));
        if (landed.Count == 0) return;
        UpdateFrenzyPresentation();
        if (!switching) await CheckFrenzyCompletionAsync(watch);
    }

    private PromotionalReset? RecentPromotion(DateTimeOffset now)
        => now - lastResetFeedSuccess <= TimeSpan.FromMinutes(15) && promotionalReset is { } reset
            && now <= reset.WatchUntil
            ? reset : null;

    private void TickFrenzyDeadline(DateTimeOffset now)
    {
        if (frenzy is not { } watch || watch.AllAccountsLanded || now <= watch.EndsAt) return;
        StopFrenzy();
        var message = L.F("监听窗口已结束，未能确认所有账号的活动重置。未改变正在执行的任务。", "The watch window ended without confirming a reset on every account. Running work was left alone.");
        ShowResetNotice("frenzy/timeout", L.F("狂暴模式已停止", "Frenzy stopped"), message, "flame", CodexStatusViewModel.WarningColor);
    }

    private void ObserveFrenzyQuota(AccountViewModel source, UsageSnapshot reading)
    {
        if (appUpdateState.Phase == "installing" || frenzy is not { } watch || !watch.Contains(reading.AccountId)
            || source.Record.IsCurrent && reading.AccountId != frenzyExpectedCurrent) return;
        if (!watch.Observe(reading)) return;
        NotifyFrenzyLanding(reading.AccountId!, source);
        UpdateFrenzyPresentation();
        // A final live reading takes priority over unrelated refreshes and continuation.
        // If a restart is in flight, its finally block completes the pause after it returns.
        if (watch.AllAccountsLanded && !switching) _ = CheckFrenzyCompletionAsync(watch);
    }

    private void NotifyFrenzyLanding(string id, AccountViewModel? source)
    {
        if (id == frenzyExpectedCurrent) nextAutomaticRestart = default;
        var name = source is null ? L.F("参与账号", "Participating account")
            : visibleAccounts.FirstOrDefault(group => group.Sources.Contains(source))?.DisplayName ?? source.Name;
        ShowResetNotice("frenzy/landed/" + id, L.F("{0} · 已核实活动重置额度", "{0} · Reset quota verified", name),
            L.F("额度已恢复或本来就未使用。此账号退出本轮轮换。", "Quota recovered or was already unused. This account leaves the rotation."),
            "flame", CodexStatusViewModel.SuccessColor);
    }

    private void ObserveFrenzyActivity(CodexActivitySnapshot observed)
    {
        if (frenzyTaskAlert is { Completed: true }) UpdateFrenzyTaskLamp(observed);
        if (frenzy is null || frenzyAllLanded || switching || frenzyContinuing || frenzyPausingWork) return;
        if (frenzyTurn is null)
        {
            var working = observed.Turns.Where(turn => turn.Kind == CodexActivityKind.Working && turn.StartedAt > frenzyFollowSince)
                .MaxBy(turn => turn.LastActivityAt);
            if (working is not null) FollowFrenzyTurn(working);
            return;
        }
        var latest = observed.Turns.FirstOrDefault(turn => turn.ThreadId == frenzyTurn.ThreadId);
        if (frenzyHandoffPending && observed.Kind != CodexActivityKind.Offline
            && (latest is null || latest.StartedAt <= frenzyFollowSince)) return;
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
            FinishFrenzyTurn(completed: true, observed: observed);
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
        frenzyHandoffPending = false;
        frenzySawExhaustion = false;
        SetFrenzyTaskAlert(null);
        UpdateFrenzyPresentation();
        UpdateCodexStatus();
    }

    private void FinishFrenzyTurn(bool completed, bool needsInput = false, CodexActivitySnapshot? observed = null)
    {
        if (frenzy is null || frenzyTurn is not { } turn) return;
        frenzyTurn = null;
        frenzyFollowSince = DateTimeOffset.UtcNow;
        frenzyQuotaBlocked = frenzySawExhaustion = frenzyManagedQuotaBlock = frenzyHandoffPending = false;
        var title = completed ? L.F("狂暴模式 · 任务已完成", "Frenzy · Task finished") :
            L.F("狂暴模式 · 任务已中止", "Frenzy · Task stopped");
        var detail = needsInput
            ? L.F("自动续跑遇到审批或输入请求。请打开原会话手动继续。", "Continuation reached an approval or input request. Open the original chat to continue.")
            : L.F("狂暴模式未继续派发。请返回 Codex 查看结果或开始新任务。", "Frenzy will wait. Return to Codex to review the result or start another task.");
        SetFrenzyTaskAlert((title + Environment.NewLine + detail, completed), observed);
        UpdateFrenzyPresentation();
        UpdateCodexStatus();
        ShowResetNotice("frenzy/turn/" + turn.ThreadId, title, detail, "flame", CodexStatusViewModel.ErrorColor, redBorder: true, urgent: true);
    }

    private void SetFrenzyTaskAlert((string Message, bool Completed)? alert, CodexActivitySnapshot? observed = null)
    {
        frenzyTaskAlert = alert;
        UpdateFrenzyTaskLamp(observed);
    }

    private void UpdateFrenzyTaskLamp(CodexActivitySnapshot? observed)
        // An independently continued turn may finish before the activity monitor has a fresh snapshot.
        => CodexStatus.SetFrenzyAlert(frenzyTaskAlert is { } alert
            && (!alert.Completed || observed is { Kind: CodexActivityKind.Completed, Running: 0, Waiting: 0 })
            ? alert.Message : null);

    private bool SameWatch(FrenzyWatch watch) => ReferenceEquals(watch, frenzy) && !watch.AllAccountsLanded && !exiting && DateTimeOffset.UtcNow <= watch.EndsAt;

    private async Task<bool> CheckFrenzyCompletionAsync(FrenzyWatch watch)
    {
        if (!ReferenceEquals(watch, frenzy) || frenzyAllLanded) return true;
        if (!watch.AllAccountsLanded) return false;
        var stop = settings.FrenzyStopOnReset;
        var pause = settings.FrenzyPauseOnReset;
        frenzyAllLanded = true;
        if (stop) StopFrenzy();
        else UpdateFrenzyPresentation();
        var detail = stop ? L.F("狂暴模式已自动关闭。", "Frenzy turned off automatically.")
            : L.F("狂暴模式保持开启，本轮不再派发任务。", "Frenzy stays on; no more turns will be started for this reset.");
        if (pause)
        {
            frenzyPausingWork = true;
            var result = CodexExitOutcome.DesktopStillRunning;
            try
            {
                frenzyContinuationScope?.Cancel();
                await frenzyContinuationTask;
                result = await exitCodexForFrenzy(lifetime.Token);
            }
            catch (OperationCanceledException) when (exiting) { return true; }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            finally { frenzyPausingWork = false; }
            if (result != CodexExitOutcome.Stopped)
            {
                var remaining = result == CodexExitOutcome.OtherSessionDetected
                    ? L.F("桌面端已退出，续跑已停止，但仍检测到 Codex 进程。请检查独立命令行会话，手动暂停剩余任务。", "The desktop app exited and managed continuation stopped, but a Codex process remains. Check independent CLI sessions and pause remaining tasks there.")
                    : L.F("Codex 桌面端未能正常退出。请返回 Codex 手动暂停仍在运行的任务。", "The Codex desktop app did not quit normally. Open Codex and pause any tasks still running.");
                ShowResetNotice("frenzy/pause-incomplete", L.F("全部账号已到账 · 请检查剩余任务", "All accounts reset · Check remaining tasks"),
                    remaining, "activity", CodexStatusViewModel.ErrorColor, redBorder: true, urgent: true);
                return true;
            }
            detail += " " + L.F("桌面任务与续跑已停止。可重新打开原会话继续。", "Desktop work and managed continuation stopped. Reopen the original chat to continue.");
        }
        ShowResetNotice("frenzy/all-landed", L.F("所有参与账号均已重置", "All participating accounts reset"),
            detail, "flame", CodexStatusViewModel.SuccessColor);
        return true;
    }

    private async Task TryFrenzyContinuationAsync(string cli)
    {
        if (frenzy is not { } watch || demo || switching || refreshing || loggingIn || exiting
            || accountRefreshes.Count != 0 || appUpdateState.Phase == "installing") return;
        if (await CheckFrenzyCompletionAsync(watch)) return;
        TickFrenzyDeadline(DateTimeOffset.UtcNow);
        if (!SameWatch(watch)) return;
        var current = accounts.FirstOrDefault(source => source.Record.IsCurrent);
        if (FreshSnapshot(current) is not { AccountId: { Length: > 0 } currentId } usage) return;
        if (currentId != frenzyExpectedCurrent)
        {
            StopFrenzy();
            ShowResetNotice("frenzy/account-changed", L.F("狂暴模式已停止", "Frenzy stopped"),
                L.F("检测到当前登录已更改。请核对账号后重新开启。", "The active login changed outside Frenzy. Verify the account before enabling it again."),
                "flame", CodexStatusViewModel.WarningColor);
            return;
        }
        var rotate = watch.HasLanded(currentId);
        if (DateTimeOffset.UtcNow < nextAutomaticRestart || !rotate && frenzyTurn is null) return;
        var now = DateTimeOffset.UtcNow;
        var exhausted = QuotaFailover.IsExhausted(usage, now, FrenzyQuotaAge);
        var quotaHandoff = exhausted && frenzyTurn is not null;
        if (exhausted) frenzySawExhaustion = true;
        // If a model-specific limit blocked this task while the main quota still has room, don't blindly retry it.
        var canUseCurrent = !frenzyContinuing && (frenzyQuotaBlocked || frenzyHandoffPending)
            && frenzySawExhaustion && CanUseFrenzyAccount(watch, currentId, usage);
        if (!quotaHandoff && !canUseCurrent && !rotate) return;
        bool Eligible(string expected, UsageSnapshot alternative) => alternative.AccountId == expected && !watch.HasLanded(expected)
            && QuotaFailover.IsDifferentAccount(usage, alternative)
            && (CanUseFrenzyAccount(watch, expected, alternative)
                || rotate && !quotaHandoff && QuotaFailover.IsExhausted(alternative, DateTimeOffset.UtcNow, FrenzyQuotaAge));
        var candidates = frenzyProfiles.Keys.Select(id => accounts.FirstOrDefault(source => source.Record.Id == id)).OfType<AccountViewModel>()
            .Where(source => source.Managed && frenzyProfiles.TryGetValue(source.Record.Id, out var expected)
                && FreshSnapshot(source) is { } alternative && Eligible(expected, alternative))
            .OrderBy(source => QuotaFailover.IsExhausted(source.Snapshot!, now, FrenzyQuotaAge)).ToArray();
        if (!canUseCurrent && candidates.Length == 0) return;

        string? handoffAccount = null, resumeThread = null;
        using var restartScope = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        frenzyRestartScope = restartScope;
        switching = true;
        try
        {
            var latest = await ReadFrenzyActivityAsync(restartScope.Token);
            if (!SameWatch(watch)) return;
            if (!PlanFrenzyHandoff(latest, rotate, quotaHandoff, out resumeThread)) return;
            if (canUseCurrent) handoffAccount = currentId;
            else foreach (var target in candidates)
            {
                await RefreshAccountTrackedAsync(cli, target);
                if (!SameWatch(watch) || !accounts.Contains(target)) return;
                var targetId = frenzyProfiles.GetValueOrDefault(target.Record.Id);
                if (targetId is null || FreshSnapshot(target) is not { } verified || !Eligible(targetId, verified)) continue;
                var transfer = SidebarTransfer(currentId, targetId);
                var committed = false;
                resumeThread = null; // An offline switch does not capture a desktop chat.
                var outcome = await restartCodex(async token =>
                {
                    var beforeClose = await ReadFrenzyActivityAsync(token);
                    if (!SameWatch(watch) || !PlanFrenzyHandoff(beforeClose, rotate, quotaHandoff, out resumeThread))
                        throw new OperationCanceledException();
                    if (frenzyContinuationScope is { } running)
                    {
                        frenzyInterruptingForHandoff = true;
                        try { running.Cancel(); await frenzyContinuationTask; }
                        finally { frenzyInterruptingForHandoff = false; }
                        if (!SameWatch(watch) || frenzyTurn?.ThreadId != resumeThread) throw new OperationCanceledException();
                    }
                    return resumeThread;
                }, async token =>
                {
                    if ((quotaHandoff && resumeThread is null) || !SameWatch(watch) || !accounts.Contains(target) || !Eligible(targetId, verified)
                        || (!watch.HasLanded(currentId) && !QuotaFailover.IsExhausted(usage, DateTimeOffset.UtcNow, FrenzyQuotaAge))) return;
                    await new AccountSwitcher(store).CommitVerifiedAsync(target.Record, verified, token, currentId);
                    frenzyExpectedCurrent = targetId;
                    committed = true;
                    PublishQuotaSnapshot(current!, verified, fromCache: true);
                    deferredSidebarSync?.Cancel();
                    if (transfer is { } groups) await SyncSidebarAfterCloseAsync(groups, false, token);
                }, quotaHandoff, restartScope.Token);
                if (!SameWatch(watch)) return;
                if (outcome is CodexRestartOutcome.Unavailable or CodexRestartOutcome.StillRunning)
                {
                    ReportAutomaticSwitchFailure(outcome == CodexRestartOutcome.StillRunning
                        ? L.F("Codex 桌面端仍在运行，未更改登录。狂暴模式稍后会重试。", "Codex is still running. The login is unchanged; Frenzy will retry later.")
                        : L.F("找不到可重启的 Codex 桌面端，未更改登录。请从开始菜单打开 Codex。", "No restartable Codex desktop app was found. The login is unchanged. Open Codex from the Start menu."));
                    return;
                }
                if (committed && outcome != CodexRestartOutcome.SwitchedWhileOffline && resumeThread is not null)
                {
                    if (CanUseFrenzyAccount(watch, targetId, verified)) handoffAccount = targetId;
                    else
                    {
                        // The last unreset login can itself be exhausted. Park there without spending reset quota.
                        frenzyQuotaBlocked = frenzySawExhaustion = frenzyHandoffPending = true;
                        frenzyFollowSince = DateTimeOffset.UtcNow;
                        UpdateFrenzyPresentation();
                    }
                }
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
        finally
        {
            frenzyRestartScope = null;
            switching = false;
            if (watch.AllAccountsLanded) await CheckFrenzyCompletionAsync(watch);
        }
        if (handoffAccount is { } verifiedAccount && resumeThread is not null && SameWatch(watch))
            frenzyContinuationTask = RunFrenzyTurnAsync(cli, watch, verifiedAccount, resumeThread);
    }

    private bool CanUseFrenzyAccount(FrenzyWatch watch, string identity, UsageSnapshot snapshot)
        => snapshot.AccountId == identity && !watch.HasLanded(identity)
            && QuotaFailover.Capacity(snapshot, DateTimeOffset.UtcNow, FrenzyQuotaAge) is not null;

    private bool PlanFrenzyHandoff(CodexActivitySnapshot observed, bool rotate, bool quotaHandoff, out string? resumeThread)
    {
        resumeThread = null;
        if (observed.Kind == CodexActivityKind.Offline) return rotate && !quotaHandoff;
        var followed = frenzyTurn;
        var latest = observed.Turns.FirstOrDefault(turn => turn.ThreadId == followed?.ThreadId);
        if (quotaHandoff)
        {
            // Exhaustion can interrupt the desktop. Only resume the tracked chat, never a bystander.
            if (followed is null) return false;
            var owned = frenzyContinuing || (frenzyManagedQuotaBlock || frenzyHandoffPending)
                && (latest is null || latest.StartedAt <= frenzyFollowSince);
            if (!owned && latest is not null && (latest.TurnId != followed.TurnId || latest.StartedAt != followed.StartedAt
                || latest.Kind is not (CodexActivityKind.Working or CodexActivityKind.NeedsInput) && !latest.QuotaBlocked)) return false;
            resumeThread = followed.ThreadId;
            return true;
        }
        // Promotional rotation alone still waits for other chats and pending requests.
        if (observed.Kind is CodexActivityKind.Unknown or CodexActivityKind.NeedsInput || observed.Waiting > 0
            || observed.Turns.Any(turn => turn.Kind == CodexActivityKind.NeedsInput)) return false;
        var working = observed.Turns.Where(turn => turn.Kind == CodexActivityKind.Working).ToArray();
        if (working.Length != 0 || observed.Running > 0 || observed.Kind == CodexActivityKind.Working)
        {
            if (!rotate || observed.Running > 1 || working.Length != 1 || followed is null || working[0] != latest) return false;
            if (!frenzyContinuing && !(frenzyHandoffPending && latest.StartedAt <= frenzyFollowSince)
                && (latest.TurnId != followed.TurnId || latest.StartedAt != followed.StartedAt)) return false;
            resumeThread = followed.ThreadId;
            return true;
        }
        if (followed is not null && (latest is { Kind: CodexActivityKind.Error, QuotaBlocked: true }
            || (frenzyManagedQuotaBlock || frenzyHandoffPending) && (latest is null || latest.StartedAt <= frenzyFollowSince)))
            resumeThread = followed.ThreadId;
        return rotate || resumeThread is not null;
    }

    private async Task RunFrenzyTurnAsync(string cli, FrenzyWatch watch, string identity, string threadId)
    {
        frenzyContinuing = true;
        frenzyFollowSince = DateTimeOffset.UtcNow;
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        frenzyContinuationScope = scope;
        frenzyQuotaBlocked = frenzySawExhaustion = frenzyHandoffPending = false;
        UpdateFrenzyPresentation();
        CodexContinuationOutcome outcome;
        var declinedAfterReset = false;
        try
        {
            outcome = await continueCodex(cli, identity, threadId, ContinuationPrompt, reading =>
            {
                ObserveFrenzyQuota(accounts.First(source => source.Record.IsCurrent), reading);
                declinedAfterReset = watch.HasLanded(identity);
                return SameWatch(watch) && CanUseFrenzyAccount(watch, identity, reading);
            }, scope.Token);
        }
        catch (OperationCanceledException) { outcome = CodexContinuationOutcome.Interrupted; }
        catch (Exception error) when (error is CodexException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        { outcome = CodexContinuationOutcome.Unavailable; }
        finally { frenzyContinuing = false; frenzyContinuationScope = null; }
        if (exiting || !ReferenceEquals(frenzy, watch) || frenzyAllLanded && settings.FrenzyPauseOnReset) return;
        if ((frenzyInterruptingForHandoff && outcome == CodexContinuationOutcome.Interrupted
            || declinedAfterReset && outcome == CodexContinuationOutcome.Unavailable) && !watch.AllAccountsLanded)
        {
            frenzyHandoffPending = true;
            frenzyFollowSince = DateTimeOffset.UtcNow;
            UpdateFrenzyPresentation();
            if (declinedAfterReset && !switching) _ = RefreshQuotasAsync(unsyncedOnly: false, frenzyOnly: true);
        }
        else if (outcome == CodexContinuationOutcome.QuotaBlocked)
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
        frenzyRestartScope?.Cancel();
        frenzy = null; frenzyTurn = null; frenzyProfiles.Clear(); frenzyExpectedCurrent = null;
        frenzyQuotaBlocked = frenzySawExhaustion = frenzyManagedQuotaBlock = frenzyHandoffPending = false;
        SetFrenzyTaskAlert(null);
        UpdateFrenzyPresentation();
        UpdateCodexStatus();
        frenzyDialog?.Close();
        if (settingsPage == "狂暴模式") QueueSettingsRender();
    }

    private void UpdateFrenzyPresentation()
    {
        var mode = frenzy is not null && frenzyAllLanded ? L.F("全部到账", "All accounts reset")
            : frenzy?.HasLanded(frenzyExpectedCurrent) == true ? L.F("当前账号已到账，等待换号", "Current account reset · waiting to switch")
            : frenzyTaskAlert is not null ? L.F("任务待查看", "Review task")
            : frenzyContinuing && frenzy is not null ? L.F("续跑中", "Continuing")
            : frenzyQuotaBlocked ? L.F("等待可用额度", "Waiting for quota")
            : frenzy is null ? "" : frenzyTurn is null ? L.F("等待新任务", "Waiting for a task") : L.F("监控中", "Watching");
        UpdateResetPresentation(DateTimeOffset.UtcNow);
        FrenzyStatus.Update(mode);
    }

    private void UpdateResetPresentation(DateTimeOffset now)
    {
        if (ResetStatus.Update(RecentPromotion(now), now) && settingsPage == "通知") QueueSettingsRender();
    }
}
