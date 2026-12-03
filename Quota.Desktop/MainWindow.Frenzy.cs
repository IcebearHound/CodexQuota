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
    private bool frenzyQuotaBlocked, frenzySawExhaustion, frenzyPausingWork, frenzyAllLanded;
    private readonly HashSet<(string Thread, string? Turn, DateTimeOffset Started)> frenzyBlockedTurns = [];
    private bool frenzyWaitingForBackup;
    private CancellationTokenSource? frenzyRestartScope;
    private IReadOnlyList<FrenzyChat> frenzyParked = [];
    private DateTimeOffset frenzyClosedAt;
    private sealed record PendingWake(FrenzyChat Chat, string AccountId, FrenzyWatch? Watch, DateTimeOffset Baseline,
        DateTimeOffset FirstAttempt, DateTimeOffset RetryAt, int RetriesLeft);
    private readonly Dictionary<string, PendingWake> frenzyAwaiting = new();
    private Func<CancellationToken, Task<CodexExitOutcome>> exitCodexForFrenzy = CodexDesktopRestart.ExitDesktopWorkAsync;
    private (string Message, bool Completed)? frenzyTaskAlert;
    private Window? frenzyDialog;
    private static readonly TimeSpan FrenzyQuotaAge = TimeSpan.FromMinutes(3);
    private Func<string, string, IReadOnlyList<FrenzyChat>, DateTimeOffset, Func<UsageSnapshot, bool>, CancellationToken, Task<FrenzyDelivery>>
        queueFrenzy;
    private Func<CancellationToken, Task<CodexActivitySnapshot>>? frenzyActivityReader = null;
    private async Task<CodexActivitySnapshot> ReadFrenzyActivityAsync(CancellationToken token, DateTimeOffset? since = null)
    {
        if (frenzyActivityReader is not null) return await frenzyActivityReader(token);
        var snapshot = await ObserveActivityAsync(false, token);
        var started = since ?? frenzy?.StartedAt ?? DateTimeOffset.UtcNow;
        return await Task.Run(() => FrenzyHandoff.WithGoals(AccountSwitcher.CurrentHome, snapshot, started), token);
    }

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
            "flame", CodexStatusViewModel.SuccessColor,
            destination: source is null ? NotificationDestination.Frenzy : NotificationDestination.AccountQuota,
            targets: source is null ? null : [WidgetKey(AccountGroupViewModel.KeyFor(source))]);
    }

    private void ObserveFrenzyActivity(CodexActivitySnapshot observed)
    {
        if (frenzyTaskAlert is { Completed: true }) UpdateFrenzyTaskLamp(observed);
        if (switching || frenzyPausingWork) return;
        ObserveSwitchWakes(observed, DateTimeOffset.UtcNow);
        if (frenzy is not { } watch || frenzyAllLanded || !SameWatch(watch)) return;
        // The status lamp follows one turn, but any quota-blocked desktop chat can trigger a fresh quota check.
        var blocked = observed.Turns.Where(turn => turn.IsDesktop && turn.QuotaBlocked && !turn.WaitingForInput
                && turn.LastActivityAt >= watch.StartedAt.AddMinutes(-35))
            .Select(turn => (turn.ThreadId, turn.TurnId, turn.StartedAt)).ToHashSet();
        var newlyBlocked = blocked.Any(turn => !frenzyBlockedTurns.Contains(turn));
        frenzyBlockedTurns.Clear();
        frenzyBlockedTurns.UnionWith(blocked);
        if (newlyBlocked && !demo && accountRefreshes.Count == 0)
            _ = RefreshQuotasAsync(unsyncedOnly: false, frenzyOnly: true);
        if (frenzyTurn is null)
        {
            var working = observed.Turns.Where(turn => turn.IsDesktop && turn.Kind == CodexActivityKind.Working && turn.StartedAt > frenzyFollowSince)
                .MaxBy(turn => turn.LastActivityAt);
            if (working is not null) FollowFrenzyTurn(working);
            return;
        }
        var latest = observed.Turns.FirstOrDefault(turn => turn.ThreadId == frenzyTurn.ThreadId);
        if (frenzyAwaiting.ContainsKey(frenzyTurn.ThreadId) || frenzyParked.Any(chat => chat.ThreadId == frenzyTurn.ThreadId)) return;
        if (latest is null && observed.Kind != CodexActivityKind.Offline) return;
        if (latest is { } next && next.StartedAt > frenzyTurn.StartedAt && next.Kind == CodexActivityKind.Working)
        {
            FollowFrenzyTurn(next); return;
        }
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
            }
        }
        else if (latest?.Kind == CodexActivityKind.Error) FinishFrenzyTurn(completed: false);
        else if (latest?.Kind == CodexActivityKind.Working && frenzyQuotaBlocked) FollowFrenzyTurn(latest);
    }

    private void FollowFrenzyTurn(CodexObservedTurn turn)
    {
        frenzyTurn = turn;
        frenzyQuotaBlocked = turn.QuotaBlocked;
        frenzySawExhaustion = false;
        SetFrenzyTaskAlert(null);
        UpdateFrenzyPresentation();
        UpdateCodexStatus();
    }

    private void FinishFrenzyTurn(bool completed, CodexActivitySnapshot? observed = null)
    {
        if (frenzy is null || frenzyTurn is not { } turn) return;
        frenzyTurn = null;
        frenzyFollowSince = DateTimeOffset.UtcNow;
        frenzyQuotaBlocked = frenzySawExhaustion = false;
        var title = completed ? L.F("狂暴模式 · 任务已完成", "Frenzy · Task finished") :
            L.F("狂暴模式 · 任务已中止", "Frenzy · Task stopped");
        var detail = L.F("请返回 Codex 查看原会话。", "Open the original chat in Codex to review it.");
        SetFrenzyTaskAlert((title + Environment.NewLine + detail, completed), observed);
        UpdateFrenzyPresentation();
        UpdateCodexStatus();
        ShowResetNotice("frenzy/turn/" + turn.ThreadId, title, detail, "flame", CodexStatusViewModel.ErrorColor, redBorder: true, urgent: true,
            destination: NotificationDestination.Thread, targets: [turn.ThreadId]);
    }

    private void SetFrenzyTaskAlert((string Message, bool Completed)? alert, CodexActivitySnapshot? observed = null)
    {
        frenzyTaskAlert = alert;
        UpdateFrenzyTaskLamp(observed);
    }

    private void UpdateFrenzyTaskLamp(CodexActivitySnapshot? observed)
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
                result = await exitCodexForFrenzy(lifetime.Token);
            }
            catch (OperationCanceledException) when (exiting) { return true; }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            finally { frenzyPausingWork = false; }
            if (result != CodexExitOutcome.Stopped)
            {
                var remaining = result == CodexExitOutcome.OtherSessionDetected
                    ? L.F("桌面端已退出，续跑已停止，但仍检测到 Codex 进程。请检查独立命令行会话，手动暂停剩余任务。", "The desktop app exited, but a Codex process remains. Check independent CLI sessions and pause remaining tasks there.")
                    : L.F("Codex 桌面端未能正常退出。请返回 Codex 手动暂停仍在运行的任务。", "The Codex desktop app did not quit normally. Open Codex and pause any tasks still running.");
                ShowResetNotice("frenzy/pause-incomplete", L.F("全部账号已到账 · 请检查剩余任务", "All accounts reset · Check remaining tasks"),
                    remaining, "activity", CodexStatusViewModel.ErrorColor, redBorder: true, urgent: true);
                return true;
            }
            detail += " " + L.F("桌面任务与续跑已停止。可重新打开原会话继续。", "Desktop work stopped. Reopen the original chat to continue.");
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
        if (DateTimeOffset.UtcNow < nextAutomaticRestart) return;
        var exhausted = QuotaFailover.IsExhausted(usage, DateTimeOffset.UtcNow, FrenzyQuotaAge);
        frenzyWaitingForBackup = false;
        if (exhausted) frenzySawExhaustion = true;
        var useCurrent = !rotate && CanUseFrenzyAccount(watch, currentId, usage)
            && (frenzyParked.Count > 0 || frenzySawExhaustion);
        if (!exhausted && !rotate && !useCurrent) { UpdateFrenzyPresentation(); return; }

        bool Eligible(string expected, UsageSnapshot alternative) => alternative.AccountId == expected && !watch.HasLanded(expected)
            && QuotaFailover.IsDifferentAccount(usage, alternative)
            && (CanUseFrenzyAccount(watch, expected, alternative)
                || rotate && QuotaFailover.IsExhausted(alternative, DateTimeOffset.UtcNow, FrenzyQuotaAge));
        var candidates = frenzyProfiles.Keys.Select(id => accounts.FirstOrDefault(source => source.Record.Id == id)).OfType<AccountViewModel>()
            .Where(source => source.Managed && FreshSnapshot(source) is { } alternative && Eligible(frenzyProfiles[source.Record.Id], alternative))
            .OrderBy(source => QuotaFailover.IsExhausted(source.Snapshot!, DateTimeOffset.UtcNow, FrenzyQuotaAge)).ToArray();
        if (!useCurrent && candidates.Length == 0)
        {
            frenzyWaitingForBackup = true;
            UpdateFrenzyPresentation();
            return;
        }

        using var scope = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        frenzyRestartScope = scope;
        switching = true;
        var committed = false;
        try
        {
            var latest = await ReadFrenzyActivityAsync(scope.Token);
            if (!SameWatch(watch)) return;
            if (useCurrent)
            {
                if (latest.Kind == CodexActivityKind.Offline) return;
                var pending = frenzyParked.Count > 0 ? frenzyParked.Where(chat => FrenzyHandoff.StillInterrupted(chat, latest)).ToArray() : FrenzyHandoff.Capture(latest, watch.StartedAt)
                    .Where(chat => chat.QuotaBlocked && !frenzyAwaiting.ContainsKey(chat.ThreadId)).ToArray();
                var cutoff = frenzyParked.Count > 0 ? frenzyClosedAt : DateTimeOffset.UtcNow;
                if (pending.Length > 0)
                {
                    var delivery = await QueueSwitchWorkAsync(cli, currentId, pending, cutoff, current, watch, scope.Token);
                    if (!SameWatch(watch)) return;
                    KeepDeferred(delivery, pending, cutoff);
                    WakeSwitchWork(delivery, pending, cutoff, currentId, watch);
                }
                else frenzyParked = [];
                frenzyQuotaBlocked = frenzySawExhaustion = frenzyParked.Count > 0;
                return;
            }

            bool CanClose(CodexActivitySnapshot state, IReadOnlyList<FrenzyChat> work)
            {
                if (state.Kind == CodexActivityKind.Offline) return rotate;
                if (exhausted && work.Count > 0) return true;
                // An early promotional reset alone still defers to other work and pending approvals.
                if (!rotate || state.Kind is CodexActivityKind.Unknown or CodexActivityKind.NeedsInput
                    || state.Waiting > 0 || state.Turns.Any(t => t.Kind == CodexActivityKind.NeedsInput)) return false;
                var running = state.Turns.Where(t => t.Kind == CodexActivityKind.Working).ToArray();
                return running.Length == 0 ? state.Running == 0 && state.Kind != CodexActivityKind.Working
                    : running.Length == 1 && state.Running <= 1 && running[0].ThreadId == frenzyTurn?.ThreadId && running[0].IsDesktop;
            }
            IReadOnlyList<FrenzyChat> Capture(CodexActivitySnapshot state) => CaptureSwitchWork(state, watch.StartedAt, includeParked: true);
            var planned = Capture(latest);
            var quotaHandoff = exhausted && planned.Count > 0;
            if (!CanClose(latest, planned)) return;
            foreach (var target in candidates)
            {
                await RefreshAccountTrackedAsync(cli, target);
                if (!SameWatch(watch) || !accounts.Contains(target)) return;
                var targetId = frenzyProfiles.GetValueOrDefault(target.Record.Id);
                if (targetId is null || FreshSnapshot(target) is not { } verified || !Eligible(targetId, verified)
                    || quotaHandoff && !CanUseFrenzyAccount(watch, targetId, verified)) continue;
                var transfer = SidebarTransfer(currentId, targetId);
                IReadOnlyList<FrenzyChat> work = [];
                FrenzyDelivery? delivery = null;
                var outcome = await restartCodex(async token =>
                {
                    var beforeClose = await ReadFrenzyActivityAsync(token);
                    work = Capture(beforeClose);
                    if (!SameWatch(watch) || !CanClose(beforeClose, work) || (quotaHandoff != (exhausted && work.Count > 0))) throw new OperationCanceledException();
                    return PreferredSwitchThread(work);
                }, async token =>
                {
                    if ((quotaHandoff && work.Count == 0) || !SameWatch(watch) || !accounts.Contains(target) || !Eligible(targetId, verified)
                        || (!watch.HasLanded(currentId) && !QuotaFailover.IsExhausted(usage, DateTimeOffset.UtcNow, FrenzyQuotaAge))) return;
                    var closedAt = DateTimeOffset.UtcNow;
                    work = MarkSwitchInterruption(work, closedAt);
                    await new AccountSwitcher(store).CommitVerifiedAsync(target.Record, verified, token, currentId);
                    committed = true;
                    frenzyExpectedCurrent = targetId;
                    frenzyParked = work;
                    frenzyClosedAt = closedAt;
                    frenzyAwaiting.Clear();
                    PublishQuotaSnapshot(current!, verified, fromCache: true);
                    deferredSidebarSync?.Cancel();
                    if (transfer is { } groups) await SyncSidebarAfterCloseAsync(groups, false, token);
                    // Prepare the durable queue before relaunch. Only the new desktop loads the chats.
                    if (work.Count > 0 && CanUseFrenzyAccount(watch, targetId, verified) && SameWatch(watch))
                    {
                        delivery = await QueueSwitchWorkAsync(cli, targetId, work, closedAt, current, watch, token);
                        if (SameWatch(watch)) KeepDeferred(delivery, work, closedAt);
                    }
                    frenzyQuotaBlocked = frenzySawExhaustion = frenzyParked.Count > 0;
                }, quotaHandoff, scope.Token);
                if (!SameWatch(watch)) return;
                if (outcome is CodexRestartOutcome.Unavailable or CodexRestartOutcome.StillRunning)
                {
                    ReportAutomaticSwitchFailure(outcome == CodexRestartOutcome.StillRunning
                        ? L.F("Codex 桌面端仍在运行，未更改登录。狂暴模式稍后会重试。", "Codex is still running. The login is unchanged; Frenzy will retry later.")
                        : L.F("找不到可重启的 Codex 桌面端，未更改登录。请从开始菜单打开 Codex。", "No restartable Codex desktop app was found. The login is unchanged. Open Codex from the Start menu."));
                    return;
                }
                if (committed && delivery is not null && outcome != CodexRestartOutcome.SwitchedWhileOffline)
                    WakeSwitchWork(delivery, work, frenzyClosedAt, targetId, watch);
                return;
            }
            frenzyWaitingForBackup = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is CodexException or IOException or UnauthorizedAccessException or JsonException
            or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            ReportAutomaticSwitchFailure(committed
                ? L.F("已保存新账号，但未能完成会话交接。请在 Codex 中检查原会话。", "The new login was saved, but the handoff did not finish. Check the original chats in Codex.")
                : L.F("未能完成账号切换。请在 Codex 中核对登录与原会话。", "Could not finish switching. Verify the login and original chats in Codex."));
        }
        finally
        {
            frenzyRestartScope = null;
            switching = false;
            if (watch.AllAccountsLanded) await CheckFrenzyCompletionAsync(watch);
            UpdateFrenzyPresentation();
        }
    }

    private Task<FrenzyDelivery> QueueSwitchWorkAsync(string cli, string identity, IReadOnlyList<FrenzyChat> work, DateTimeOffset cutoff,
        AccountViewModel? current, FrenzyWatch? watch, CancellationToken token) =>
        queueFrenzy(cli, identity, work, cutoff, reading =>
        {
            if (reading.AccountId != identity) return false;
            if (watch is null) return QuotaFailover.Capacity(reading, DateTimeOffset.UtcNow, FrenzyQuotaAge) is not null;
            if (!SameWatch(watch) || frenzyExpectedCurrent != identity) return false;
            if (current is not null) ObserveFrenzyQuota(current, reading);
            return SameWatch(watch) && CanUseFrenzyAccount(watch, identity, reading);
        }, token);

    private IReadOnlyList<FrenzyChat> CaptureSwitchWork(CodexActivitySnapshot state, DateTimeOffset started, bool includeParked)
    {
        var work = FrenzyHandoff.Capture(state, started);
        return !includeParked || state.Kind == CodexActivityKind.Offline ? work
            : work.Concat(frenzyAwaiting.Values.Select(entry => entry.Chat).Concat(frenzyParked)
                .Where(chat => FrenzyHandoff.StillInterrupted(chat, state))).DistinctBy(chat => chat.ThreadId).ToArray();
    }

    private string? PreferredSwitchThread(IReadOnlyList<FrenzyChat> work)
        => work.Any(chat => chat.ThreadId == frenzyTurn?.ThreadId) ? frenzyTurn!.ThreadId : work.FirstOrDefault()?.ThreadId;

    private static FrenzyChat[] MarkSwitchInterruption(IEnumerable<FrenzyChat> work, DateTimeOffset cutoff)
        => work.Select(chat => chat with { InterruptedAt = chat.InterruptedAt ?? cutoff }).ToArray();

    private void KeepDeferred(FrenzyDelivery delivery, IReadOnlyList<FrenzyChat> work, DateTimeOffset cutoff)
    {
        // The new account may have reset or lost capacity during final verification.
        // These chats are already interrupted; the next capture cannot rediscover them as running.
        frenzyParked = MarkSwitchInterruption(work.Where(chat => delivery.Deferred.Contains(chat.ThreadId)), cutoff);
        frenzyClosedAt = cutoff;
    }

    private void WakeSwitchWork(FrenzyDelivery delivery, IReadOnlyList<FrenzyChat> work, DateTimeOffset cutoff, string identity,
        FrenzyWatch? watch, bool reportDeferred = false)
    {
        var failed = delivery.Failed.ToList();
        if (reportDeferred) failed.AddRange(delivery.Deferred);
        foreach (var id in delivery.Wake)
        {
            var chat = work.First(item => item.ThreadId == id);
            var now = DateTimeOffset.UtcNow;
            frenzyAwaiting[id] = new(chat with { InterruptedAt = chat.InterruptedAt ?? cutoff }, identity, watch,
                cutoff, now, now.AddSeconds(15), 2);
            RequestSwitchWake(id);
        }
        if (failed.Count > 0) ReportFrenzyDeliveryIssue(failed);
    }

    internal void ObserveSwitchWakes(CodexActivitySnapshot observed, DateTimeOffset now)
    {
        if (frenzyAwaiting.Count == 0 || exiting) return;
        var awaiting = frenzyAwaiting.Count;
        var failed = new List<string>();
        foreach (var (id, pending) in frenzyAwaiting.ToArray())
        {
            var current = observed.Turns.FirstOrDefault(turn => turn.ThreadId == id);
            if (current is not null && (current.WaitingForInput || current.Kind == CodexActivityKind.NeedsInput
                || current.TurnId is not null && current.TurnId != pending.Chat.TurnId && current.StartedAt >= pending.Baseline))
                frenzyAwaiting.Remove(id);
            else if (now - pending.FirstAttempt >= TimeSpan.FromMinutes(2))
            {
                frenzyAwaiting.Remove(id);
                failed.Add(id);
            }
            else if (pending.RetriesLeft > 0 && now >= pending.RetryAt && observed.Kind != CodexActivityKind.Offline
                && (pending.Watch is null || SameWatch(pending.Watch) && !pending.Watch.HasLanded(pending.AccountId))
                && AccountSwitcher.IsCurrentAccount(pending.AccountId))
            {
                // Windows can accept a cold-start URI before Codex can handle it. Retry only the
                // desktop wake; the original message is already in the durable queue.
                frenzyAwaiting[id] = pending with { RetryAt = now.AddSeconds(30), RetriesLeft = pending.RetriesLeft - 1 };
                RequestSwitchWake(id);
            }
        }
        if (failed.Count > 0) ReportFrenzyDeliveryIssue(failed);
        if (frenzyAwaiting.Count != awaiting) UpdateFrenzyPresentation();
    }

    private void RequestSwitchWake(string id)
    {
        try { openThread(new Uri("codex://threads/wake/" + id)); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Keep this chat pending for a retry and the same turn-start confirmation as its siblings.
        }
    }

    private bool CanUseFrenzyAccount(FrenzyWatch watch, string identity, UsageSnapshot snapshot)
        => snapshot.AccountId == identity && !watch.HasLanded(identity)
            && QuotaFailover.Capacity(snapshot, DateTimeOffset.UtcNow, FrenzyQuotaAge) is not null;

    private void ReportFrenzyDeliveryIssue(IReadOnlyList<string> threads)
    {
        var detail = L.F("请打开以下会话检查队列或恢复目标。若新账号看不到原会话，请切回创建会话的账号。",
            "Open these chats to check the queue or resume the goal. If they are not visible on the new account, switch back to the account that created them.")
            + Environment.NewLine + string.Join(Environment.NewLine, threads);
        ShowResetNotice("frenzy/delivery/" + threads[0], L.F("请检查续跑会话", "Check chat continuation"), detail, "flame", CodexStatusViewModel.WarningColor,
            destination: NotificationDestination.Thread, targets: threads.ToArray());
    }

    private void StopFrenzy()
    {
        frenzyRestartScope?.Cancel();
        frenzyAwaiting.Clear(); frenzyParked = [];
        frenzyBlockedTurns.Clear();
        frenzy = null; frenzyTurn = null; frenzyProfiles.Clear(); frenzyExpectedCurrent = null;
        frenzyQuotaBlocked = frenzySawExhaustion = frenzyWaitingForBackup = false;
        SetFrenzyTaskAlert(null);
        UpdateFrenzyPresentation();
        UpdateCodexStatus();
        frenzyDialog?.Close();
        if (settingsPage == "狂暴模式") QueueSettingsRender();
    }

    private void UpdateFrenzyPresentation()
    {
        var mode = frenzy is null ? ""
            : frenzyAllLanded ? L.F("全部到账", "All accounts reset")
            : frenzyWaitingForBackup ? L.F("等待勾选账号的可用额度", "Waiting for usable quota on a selected account")
            : frenzy.HasLanded(frenzyExpectedCurrent) ? L.F("当前账号已到账，等待换号", "Current account reset · waiting to switch")
            : frenzyTaskAlert is not null ? L.F("任务待查看", "Review task")
            : frenzyAwaiting.Count > 0 ? L.F("等待桌面端续跑", "Waiting for Codex")
            : frenzyQuotaBlocked ? L.F("等待可用额度", "Waiting for quota")
            : frenzyTurn is null ? L.F("等待新任务", "Waiting for a task") : L.F("监控中", "Watching");
        UpdateResetPresentation(DateTimeOffset.UtcNow);
        FrenzyStatus.Update(mode);
    }

    private void UpdateResetPresentation(DateTimeOffset now)
    {
        if (ResetStatus.Update(RecentPromotion(now), now) && settingsPage == "通知") QueueSettingsRender();
    }
}
