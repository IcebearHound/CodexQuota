using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Quota.Core;

namespace Quota.Desktop;
public partial class MainWindow
{
    private bool switching;
    private DateTimeOffset nextAutomaticRestart;
    private enum SwitchReason { Exhaustion, IdleWeek, Frenzy, AfterSwitch }
    private (SwitchReason Reason, string? AccountId, string Detail)? automaticSwitchNotice;
    private Func<Func<CancellationToken, Task<string?>>?, Func<CancellationToken, Task>?, bool, CancellationToken, Task<CodexRestartOutcome>>
        restartCodex = CodexDesktopRestart.RestartWithSessionAsync;
    private Func<Func<CancellationToken, Task<string?>>, Func<CancellationToken, Task>, CancellationToken, Task<CodexRestartOutcome>>
        restartAfterUserExit = CodexDesktopRestart.RestartAfterUserExitAsync;
    private Func<string, string, string, bool, CancellationToken, Task<SidebarGroupSyncResult>>
        syncSidebarGroups = CodexSidebarGroupSync.ApplyAsync;
    private CancellationTokenSource? deferredSidebarSync;
    private Func<DateTimeOffset, bool> hasNewDesktopWindow = CodexDesktopRestart.HasNewDesktopWindow;

    // Writing auth.json changes what the CLI reads, not the login in the running desktop.
    private void SetPendingRestart(AccountViewModel current, DateTimeOffset? since)
    {
        current.AwaitingRestart = since is not null;
        settings.PendingCodexRestartAt = since;
        SaveSettings();
    }

    private void ConfirmSwitch(AccountViewModel current, UsageSnapshot verified, CodexRestartOutcome outcome)
    {
        if (outcome is not (CodexRestartOutcome.Restarted or CodexRestartOutcome.SessionRequested or CodexRestartOutcome.SessionUnavailable)) return;
        SetPendingRestart(current, null);
        PublishQuotaSnapshot(current, verified, fromCache: true);
    }

    internal void BuildAccountSwitchingOptions(Panel parent, bool inGuide = false)
    {
        var section = inGuide ? new StackPanel() : SettingsDetails(parent, "switching", L.F("账号切换", "Account switching"), "arrow-right-left",
            () => (settings.AutoSwitchOnExhaustion
                ? settings.ResumeAfterAutoSwitch ? L.F("自动换号并续跑", "Auto-switch and resume") : L.F("自动换号", "Auto-switch")
                : L.F("手动换号", "Manual switching")) + " · " + (settings.SyncSidebarProjectGroups
                    ? L.F("保留本地项目分组", "Keep local project groups") : L.F("不同步项目分组", "Group sync off")));
        if (inGuide) parent.Children.Add(SettingsControls.Card(section));
        void SaveOptions()
        {
            SaveSettings();
            if (inGuide && settingsPage == "账号") QueueSettingsRender();
            if (!inGuide) guideWindow?.RefreshAccountSwitchingOptions();
        }
        var autoSwitch = SettingsControls.Toggle(section, L.F("额度耗尽时自动切换账号", "Switch accounts when quota runs out"), "arrow-right-left",
            settings.AutoSwitchOnExhaustion, enabled =>
            {
                settings.AutoSwitchOnExhaustion = enabled;
                ClearAutomaticSwitchNotice(SwitchReason.Exhaustion);
                SaveOptions();
            }, L.F("核实备用额度后，先用 Ctrl+Q 退出 Codex，8 秒后仍未退出才强制关闭。确认退出后换号、重启并打开原会话。与狂暴模式独立。",
                "After verifying backup quota, quit Codex with Ctrl+Q. Force quit only after 8 seconds. Once it exits, switch accounts, restart and reopen the chat. Independent of Frenzy."));
        var resume = SettingsControls.Toggle(section, L.F("换号后自动续跑", "Resume tasks after automatic switching"), "play",
            settings.ResumeAfterAutoSwitch, enabled => { settings.ResumeAfterAutoSwitch = enabled; SaveOptions(); },
            L.F("备用账号会收到运行中或因额度中断的桌面任务上下文。无目标且无排队消息时发送一次「继续」。等待输入或审批的任务不续跑。",
                "The backup receives the context of running or quota-blocked desktop tasks. Only chats without a goal or queued input get one “继续” (Continue) message. Tasks awaiting input or approval stay pending."));
        resume.Margin = new Thickness(25, 0, 0, 0);
        SettingsControls.RevealWhenChecked(resume, autoSwitch);
        var remembered = DialogLayout.Text(L.F("已保留自动续跑偏好。重新开启自动换号后，备用账号会收到任务上下文。",
            "Resume is saved. Turning automatic switching back on will share task context with the backup account."), 12, true);
        remembered.Margin = new Thickness(26, 0, 0, 6);
        void ShowReminder() => remembered.Visibility = !settings.AutoSwitchOnExhaustion && settings.ResumeAfterAutoSwitch
            ? Visibility.Visible : Visibility.Collapsed;
        autoSwitch.Checked += (_, _) => ShowReminder();
        autoSwitch.Unchecked += (_, _) => ShowReminder();
        ShowReminder();
        section.Children.Add(remembered);
        SettingsControls.Toggle(section, L.F("换号时保留本地项目分组", "Keep local project groups when switching"), "layers",
            settings.SyncSidebarProjectGroups, enabled =>
            {
                settings.SyncSidebarProjectGroups = enabled;
                if (!enabled) deferredSidebarSync?.Cancel();
                SaveOptions();
            }, inGuide ? L.F("补齐缺失的分组，不复制聊天或云端项目。", "Fill in missing groups without copying chats or cloud projects.") :
                L.F("退出 Codex 后，将缺失的本地项目分组补到目标账号。保留已有分组，不复制聊天或云端项目。",
                "After Codex closes, fill in missing local project groups for the destination account. Existing groups, chats, and cloud projects stay unchanged."));
    }

    private async Task TryAutomaticSwitchAsync(string cli)
    {
        if (settings.PendingCodexRestartAt is not null) return;
        if (frenzy is not null) { await TryFrenzyContinuationAsync(cli); return; }
        if (frenzyDialog is not null || frenzyPausingWork) return;
        if ((!settings.AutoSwitchOnExhaustion && !settings.AutoSwitchForIdleWeek) || demo || switching || refreshing || loggingIn || exiting
            || accountRefreshes.Count != 0 || appUpdateState.Phase == "installing") return;
        var current = accounts.FirstOrDefault(source => source.Record.IsCurrent);
        if (current is null || FreshSnapshot(current) is not { } loginSnapshot) return;
        var now = DateTimeOffset.UtcNow;
        var maxAge = TimeSpan.FromMinutes(settings.RefreshMinutes + 1);
        if (!settings.AutoSwitchOnExhaustion || !QuotaFailover.IsExhausted(loginSnapshot, now, maxAge))
        {
            if (settings.AutoSwitchForIdleWeek && now >= nextAutomaticRestart)
                await TryStartIdleWeekAsync(cli, current, loginSnapshot, now, maxAge);
            return;
        }
        if (now < nextAutomaticRestart) return;

        var candidates = accounts.Where(source => source.Managed && FreshSnapshot(source) is not null)
            .Select(source => (Source: source, Remaining: QuotaFailover.Available(loginSnapshot, source.Snapshot!, now, maxAge)))
            .Where(candidate => candidate.Remaining is not null).OrderByDescending(candidate => candidate.Remaining)
            .ThenBy(candidate => candidate.Source.Record.Id, StringComparer.Ordinal).Select(candidate => candidate.Source).ToArray();
        if (candidates.Length == 0) return;

        switching = true;
        var committed = false;
        try
        {
            foreach (var target in candidates)
            {
                await RefreshAccountTrackedAsync(cli, target);
                if (!settings.AutoSwitchOnExhaustion || exiting) return;
                var verifiedAt = DateTimeOffset.UtcNow;
                if (!QuotaFailover.IsExhausted(loginSnapshot, verifiedAt, maxAge)) return;
                if (FreshSnapshot(target) is not { } verified || QuotaFailover.Available(loginSnapshot, verified, verifiedAt, maxAge) is null) continue;
                var name = visibleAccounts.First(group => group.Sources.Contains(target)).Name;
                var switcher = new AccountSwitcher(store);
                bool CanSwitch(DateTimeOffset at) => settings.AutoSwitchOnExhaustion && !exiting && accounts.Contains(target)
                    && QuotaFailover.IsExhausted(loginSnapshot, at, maxAge)
                    && QuotaFailover.Available(loginSnapshot, verified, at, maxAge) is not null;
                bool CanResume() => settings.AutoSwitchOnExhaustion && settings.ResumeAfterAutoSwitch && !exiting;
                bool CanDeliver() => CanResume() && verified.AccountId is { Length: > 0 } id && AccountSwitcher.IsCurrentAccount(id);
                IReadOnlyList<FrenzyChat> work = [];
                FrenzyDelivery? delivery = null;
                var cutoff = default(DateTimeOffset);
                var outcome = await restartCodex(async cancellationToken =>
                {
                    string? session;
                    if (CanResume() && loginSnapshot.AccountId is { Length: > 0 } && verified.AccountId is { Length: > 0 })
                    {
                        var since = DateTimeOffset.UtcNow;
                        var observed = await ReadFrenzyActivityAsync(cancellationToken, since);
                        work = CaptureSwitchWork(observed, since, includeParked: false);
                        // The most recent turn may belong to an independent CLI, not this desktop.
                        session = work.FirstOrDefault(chat => chat.ThreadId == observed.RestartThreadId)?.ThreadId
                            ?? work.FirstOrDefault(chat => chat.ThreadId == observed.QuotaBlockedThreadId)?.ThreadId
                            ?? PreferredSwitchThread(work);
                    }
                    else session = await CaptureRestartSessionAsync(cancellationToken, includeQuotaBlocked: true);
                    if (!CanSwitch(DateTimeOffset.UtcNow)) throw new OperationCanceledException();
                    if (loginSnapshot.AccountId is { Length: > 0 } id && !AccountSwitcher.IsCurrentAccount(id))
                        throw new CodexException("读取时账号发生变化，请刷新后重试。");
                    return session;
                }, async cancellationToken =>
                {
                    cutoff = DateTimeOffset.UtcNow;
                    if (!CanSwitch(cutoff)) return;
                    await switcher.CommitVerifiedAsync(target.Record, verified, cancellationToken, loginSnapshot.AccountId);
                    committed = true;
                    SetPendingRestart(current, DateTimeOffset.UtcNow);
                    deferredSidebarSync?.Cancel();
                    if (SidebarTransfer(loginSnapshot.AccountId, verified.AccountId) is { } transfer)
                        await SyncSidebarAfterCloseAsync(transfer, false, cancellationToken);
                    if (work.Count == 0 || !CanResume() || verified.AccountId is not { } identity) return;
                    work = MarkSwitchInterruption(work, cutoff);
                    try
                    {
                        delivery = await QueueSwitchWorkAsync(cli, identity, work, cutoff, current, null, cancellationToken, CanDeliver);
                    }
                    catch (Exception error) when (error is CodexException or IOException or UnauthorizedAccessException
                        or JsonException or System.ComponentModel.Win32Exception or InvalidOperationException)
                    {
                        // A failed queue check must not turn a successful desktop restart into a failed switch.
                        delivery = new([], work.Select(chat => chat.ThreadId).ToArray());
                    }
                }, true, lifetime.Token);

                if (RestartBlockedMessage(outcome) is { } blocked)
                {
                    if (settings.AutoSwitchOnExhaustion) ReportAutomaticSwitchFailure(SwitchReason.Exhaustion, blocked);
                }
                else if (committed)
                {
                    ConfirmSwitch(current, verified, outcome);
                    var requestedResume = false;
                    if (delivery is not null && !current.AwaitingRestart && verified.AccountId is { } identity && CanDeliver())
                    {
                        WakeSwitchWork(delivery, work, cutoff, identity, null, reportDeferred: true);
                        requestedResume = delivery.Wake.Count > 0;
                    }
                    await RefreshAccountTrackedAsync(cli, current);
                    var detail = outcome switch
                    {
                        CodexRestartOutcome.SwitchedWhileOffline => L.F("下次打开 Codex 时将使用新账号。", "The new account will be used the next time Codex opens."),
                        _ when requestedResume => L.F("Codex 已重启，已请求续跑原任务。", "Codex restarted. Requested resumption of the original tasks."),
                        CodexRestartOutcome.SessionRequested => L.F("已请求打开重启前的会话。", "Requested to reopen the previous chat."),
                        CodexRestartOutcome.SessionUnavailable => L.F("Codex 已重启，请从异常会话列表打开原会话。", "Codex restarted. Open the previous chat from Session Issues."),
                        _ => L.F("Codex 已重启。", "Codex restarted.")
                    };
                    var title = outcome == CodexRestartOutcome.SwitchedWhileOffline ? L.F("待切换到 {0}", "Switch to {0} pending", name)
                        : L.F("已切换到 {0}", "Switched to {0}", name);
                    ShowAttentionNotification("quota/auto-switch", title, detail, "arrow-right-left", CodexStatusViewModel.SuccessColor,
                        outcome == CodexRestartOutcome.SessionUnavailable ? NotificationDestination.SessionIssues : NotificationDestination.AccountQuota,
                        [WidgetKey(AccountGroupViewModel.KeyFor(target))]);
                    if (outcome == CodexRestartOutcome.SessionUnavailable) ShowNotice(detail, includeInHistory: false, destination: NotificationDestination.SessionIssues);
                }
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is CodexException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            ReportAutomaticSwitchFailure(committed ? SwitchReason.AfterSwitch : SwitchReason.Exhaustion, committed
                ? L.F("新账号已保存，但 Codex 未能重启。请从开始菜单启动 Codex，再打开原会话。", "The new account is saved, but Codex could not restart. Start Codex and reopen the previous chat.")
                : L.F("当前账号未更改。请刷新额度或手动切换账号。", "The account is unchanged. Refresh quota or switch accounts manually."));
        }
        finally { switching = false; if (!exiting) UpdateSummary(); }
    }

    private static UsageSnapshot? FreshSnapshot(AccountViewModel? source)
        => source is { IsCached: false, HasError: false, IsRefreshing: false, AwaitingRestart: false } ? source.Snapshot : null;

    private static string? RestartBlockedMessage(CodexRestartOutcome outcome) => outcome switch
    {
        CodexRestartOutcome.ProfileBusy => L.F("Codex 个人资料仍被占用，自动切换已暂缓。请完全退出 Codex，再从开始菜单打开。",
            "Switch deferred because the Codex profile is still in use. Quit Codex completely, then open it from Start."),
        CodexRestartOutcome.StartupDialog => CodexStartupDialogMessage,
        CodexRestartOutcome.WindowNotShown => CodexWindowNotShownMessage,
        CodexRestartOutcome.StillRunning => L.F("自动切换已暂缓。请从菜单或托盘退出 Codex，稍后会自动重试。",
            "Switch deferred. Quit Codex from its menu or system tray. The app will retry automatically."),
        CodexRestartOutcome.OtherSessionDetected => L.F("自动切换已暂缓。请检查是否还有命令行或后台 Codex 会话在运行。",
            "Switch deferred. Check for a Codex session running in a terminal or in the background."),
        CodexRestartOutcome.Unavailable => L.F("未找到 Codex 桌面端的启动入口，未切换账号。请检查开始菜单中的 Codex。",
            "Account unchanged. The Codex desktop launch entry is missing. Check Codex in the Start menu."),
        _ => null
    };

    internal static string CodexStartupDialogMessage => L.F("请先处理 Codex 的启动弹窗。若换号时提示个人资料错误，下次可选择「等我手动退出 Codex」。正常打开也报错时，请到「诊断中心」检查个人资料。",
        "Resolve the Codex startup dialog. For profile errors when switching, try “Wait for me to quit Codex” next time. If normal starts also fail, check the profile in Diagnostics.");

    internal static string CodexWindowNotShownMessage => L.F("Codex 进程已启动，但主窗口还没有显示。请从托盘或开始菜单打开 Codex，无需再次换号。",
        "Codex is running, but its main window has not appeared. Open it from the tray or Start without switching accounts again.");

    private void ClearAutomaticSwitchNotice(SwitchReason? reason = null)
    {
        if (automaticSwitchNotice is not { } notice || reason is not null && notice.Reason != reason) return;
        if (Notice.Text == notice.Detail) FinishNotice();
        if (attentionNotification is { IsVisible: true, NotificationKey: "quota/auto-switch-failed" } popup) popup.Dismiss();
        automaticSwitchNotice = null;
        nextAutomaticRestart = default;
    }

    private void ReportAutomaticSwitchFailure(SwitchReason reason, string detail)
    {
        nextAutomaticRestart = DateTimeOffset.UtcNow.AddMinutes(5);
        var id = accounts.FirstOrDefault(source => source.Record.IsCurrent)?.Snapshot?.AccountId;
        // Keep retrying, but don't reopen a dismissed warning or add another history entry.
        if (exiting || automaticSwitchNotice == (reason, id, detail)) return;
        automaticSwitchNotice = (reason, id, detail);
        ShowNotice(detail, includeInHistory: false, destination: NotificationDestination.Accounts);
        ShowAttentionNotification("quota/auto-switch-failed", L.F("未完成自动切换", "Automatic switch incomplete"),
            detail, "arrow-right-left", CodexStatusViewModel.WarningColor, NotificationDestination.Accounts);
    }

    private async void SwitchAccountClick(object sender, RoutedEventArgs args)
    {
        if (appUpdateState.Phase == "installing" || switching || loggingIn || frenzyPausingWork || sender is not Button { Tag: AccountGroupViewModel group }) return;
        if (group.IsCurrent) return;
        var target = group.Sources.Where(source => source.Managed).OrderBy(source => source.HasError).ThenByDescending(source => source.Snapshot?.FetchedAt).FirstOrDefault();
        if (target is null || (!demo && GetCli() is null)) return;
        var originalWatch = frenzy;
        FrenzyWatch? carriedWatch = null;
        var accountChanged = false;
        var keepWatch = false;
        switching = true;
        var dialog = DialogLayout.Create(AccountDialogOwner, L.T("正在切换"), 420);
        var root = new StackPanel { Margin = new Thickness(24, 12, 24, 24) }; DialogLayout.Frame(dialog, root);
        var heading = DialogLayout.Text(L.T("正在切换"), 20); root.Children.Add(heading);
        var message = DialogLayout.Text(L.T("正在验证账号并更新认证，请稍候。"), 12, true); root.Children.Add(message);
        var progress = new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new Thickness(0, 10, 0, 18) }; root.Children.Add(progress);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }; root.Children.Add(actions);
        var completed = false;
        var restarting = false;
        var syncedDuringRestart = false;
        var openDiagnostics = false;
        (string Source, string Target)? sidebarTransfer = null;
        dialog.Closing += (_, eventArgs) => { if (!completed || restarting) eventArgs.Cancel = true; };
        dialog.Closed += (_, _) =>
        {
            if (!syncedDuringRestart && sidebarTransfer is { } transfer) _ = SyncSidebarOnDeferredRestartAsync(transfer);
        };
        dialog.Loaded += async (_, _) =>
        {
            try
            {
                var cli = demo ? null : GetCli()!;
                var local = accounts.Single(source => source.Record.IsCurrent);
                UsageSnapshot? verified = null;
                string? newIdentity = null;
                if (demo) await System.Threading.Tasks.Task.Delay(650);
                else
                {
                    await Task.WhenAll(accountRefreshes.Where(pair => pair.Key.Record.IsCurrent || ReferenceEquals(pair.Key, target)).Select(pair => pair.Value).ToArray());
                    var previousAccount = local.Snapshot?.AccountId;
                    verified = await new AccountSwitcher(store, service).SwitchAsync(cli!, target.Record, lifetime.Token);
                    SetPendingRestart(local, DateTimeOffset.UtcNow);
                    accountChanged = true;
                    ClearAutomaticSwitchNotice();
                    newIdentity = verified?.AccountId;
                    if (originalWatch is { } watch && SameWatch(watch) && newIdentity is not null
                        && frenzyProfiles.ContainsValue(newIdentity) && !watch.HasLanded(newIdentity))
                    {
                        carriedWatch = watch;
                        frenzyExpectedCurrent = newIdentity;
                    }
                    deferredSidebarSync?.Cancel();
                    sidebarTransfer = SidebarTransfer(previousAccount, newIdentity);
                }
                completed = true; progress.Visibility = Visibility.Collapsed;
                heading.Text = L.F("重启 Codex", "Restart Codex"); dialog.Title = L.F("等待重启", "Restart pending");
                message.Text = L.F("新账号已保存。重启前仍显示原账号的额度。", "New login saved. Quota stays on the previous account until Codex restarts.");
                if (carriedWatch is not null)
                    message.Text += " " + L.F("选择续跑可保留本轮狂暴模式。", "Resume tasks to keep this Frenzy watch running.");
                else if (originalWatch is not null)
                    message.Text += " " + L.F("这次换号会结束本轮狂暴模式。", "This switch ends the current Frenzy watch.");
                var resume = SettingsControls.CreateToggle(L.F("重启后续跑原任务", "Resume tasks after restart"), "play",
                    carriedWatch is not null, L.F("新账号会收到运行中或因额度中断的桌面任务上下文。无目标且无排队消息时发送一次「继续」。等待输入或审批的任务不续跑。",
                        "The new account receives the context of running or quota-blocked desktop tasks. Only chats without a goal or queued input get one “继续” (Continue) message. Tasks awaiting input or approval stay pending."));
                resume.Margin = new Thickness(0, 8, 0, 12);
                resume.IsEnabled = newIdentity is not null;
                if (resume.IsEnabled) root.Children.Insert(root.Children.IndexOf(actions), resume);
                var manual = SettingsControls.CreateToggle(L.F("等我手动退出 Codex", "Wait for me to quit Codex"), "shield-check", false,
                    L.F("适合换号时反复出现个人资料错误的情况。不会强制关闭，等你退出且资料文件不再被占用后自动重启。",
                        "For profile errors when switching. No forced shutdown. Codex reopens when you quit and the profile files are free."));
                manual.Margin = new Thickness(0, 0, 0, 14);
                if (!demo) root.Children.Insert(root.Children.IndexOf(actions), manual);
                CancellationTokenSource? waiting = null;
                var later = new Button { Content = L.T("稍后重启"), Style = (Style)dialog.FindResource("QuietButton"), Margin = new Thickness(0, 0, 8, 0) };
                later.Click += (_, _) =>
                {
                    if (waiting is null) dialog.Close();
                    else { later.IsEnabled = false; waiting.Cancel(); }
                };
                var restart = new Button();
                restart.SetResourceReference(Control.BackgroundProperty, "SelectedFill");
                restart.SetResourceReference(Control.BorderBrushProperty, "Accent");
                void LabelRestart() => restart.Content = manual.IsChecked == true
                    ? L.F("开始等待", "Start waiting") : resume.IsChecked == true
                    ? L.F("重启并续跑", "Restart and resume") : L.T("立即重启");
                resume.Checked += (_, _) => LabelRestart();
                resume.Unchecked += (_, _) => LabelRestart();
                manual.Checked += (_, _) => LabelRestart();
                manual.Unchecked += (_, _) => LabelRestart();
                LabelRestart();
                restart.Click += async (_, _) =>
                {
                    if (restarting) return;
                    restart.IsEnabled = later.IsEnabled = resume.IsEnabled = manual.IsEnabled = false;
                    restarting = true;
                    using var wait = manual.IsChecked == true ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token) : null;
                    var phase = System.Diagnostics.Stopwatch.StartNew();
                    var elapsed = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                    var afterClose = false;
                    void ShowPhase()
                    {
                        var title = afterClose ? L.F("正在重新打开 Codex", "Reopening Codex") : L.F("等待退出 Codex", "Waiting for Codex to quit");
                        heading.Text = phase.Elapsed.TotalSeconds < 1 ? title
                            : L.F("{0} · {1} 秒", "{0} · {1}s", title, (int)phase.Elapsed.TotalSeconds);
                    }
                    if (wait is not null)
                    {
                        waiting = wait;
                        ShowPhase();
                        elapsed.Tick += (_, _) => ShowPhase();
                        elapsed.Start();
                        message.Text = L.F("请保存工作，在 Codex 中按 Ctrl+Q 完全退出，或从托盘选择退出。无需手动重新打开。",
                            "Save your work and press Ctrl+Q in Codex, or quit from its tray menu. Codex will reopen automatically.");
                        later.Content = L.F("停止等待", "Stop waiting");
                        later.IsEnabled = true;
                        restart.Visibility = resume.Visibility = manual.Visibility = Visibility.Collapsed;
                        progress.Visibility = Visibility.Visible;
                    }
                    var continueWork = resume.IsChecked == true && newIdentity is not null;
                    var watch = continueWork ? carriedWatch : null;
                    IReadOnlyList<FrenzyChat> work = [];
                    FrenzyDelivery? delivery = null;
                    var cutoff = default(DateTimeOffset);
                    var closeOnly = false;
                    try
                    {
                        async Task BeforeLaunch(CancellationToken token)
                        {
                            afterClose = true;
                            if (wait is not null)
                            {
                                waiting = null;
                                later.Visibility = Visibility.Collapsed;
                                phase.Restart();
                                ShowPhase();
                                message.Text = L.F("Codex 已退出。主窗口可能需要几十秒才能显示，请稍候，不用手动启动。",
                                    "Codex has quit. The main window can take a few more seconds to appear. No need to open it yourself.");
                            }
                            cutoff = DateTimeOffset.UtcNow;
                            if (sidebarTransfer is { } transfer)
                            {
                                await SyncSidebarAfterCloseAsync(transfer, false, token);
                                syncedDuringRestart = true;
                            }
                            if (work.Count == 0 || watch is not null && !SameWatch(watch)) return;
                            work = MarkSwitchInterruption(work, cutoff);
                            if (watch is not null)
                            {
                                frenzyParked = work;
                                frenzyClosedAt = cutoff;
                                frenzyAwaiting.Clear();
                            }
                            delivery = await QueueSwitchWorkAsync(cli!, newIdentity!, work, cutoff, local, watch, token);
                            if (watch is not null && SameWatch(watch))
                            {
                                KeepDeferred(delivery, work, cutoff);
                                frenzyQuotaBlocked = frenzySawExhaustion = frenzyParked.Count > 0;
                            }
                        }
                        async Task<string?> Capture(CancellationToken token)
                        {
                            if (!continueWork) return await CaptureRestartSessionAsync(token);
                            var since = watch?.StartedAt ?? DateTimeOffset.UtcNow;
                            var observed = await ReadFrenzyActivityAsync(token, since);
                            work = CaptureSwitchWork(observed, since,
                                includeParked: watch is not null && ReferenceEquals(frenzy, watch));
                            return PreferredSwitchThread(work) ?? observed.RestartThreadId ?? observed.QuotaBlockedThreadId;
                        }
                        var outcome = demo ? CodexRestartOutcome.Restarted
                            : wait is not null ? await restartAfterUserExit(Capture, BeforeLaunch, wait.Token)
                            : await restartCodex(Capture, continueWork || sidebarTransfer is not null ? BeforeLaunch : null, true, lifetime.Token);
                        if (outcome is CodexRestartOutcome.ProfileBusy or CodexRestartOutcome.StartupDialog or CodexRestartOutcome.WindowNotShown)
                        {
                            heading.Text = L.F("新账号已保存", "New login saved");
                            message.Text = outcome == CodexRestartOutcome.ProfileBusy
                                ? L.F("Codex 个人资料仍被占用。请完全退出 Codex，稍后从开始菜单打开。",
                                    "The Codex profile is still in use. Quit Codex completely, then reopen it from Start.")
                                : outcome == CodexRestartOutcome.WindowNotShown ? CodexWindowNotShownMessage : CodexStartupDialogMessage;
                            // Retrying here could force-close the dialog or queue the same work again.
                            closeOnly = true;
                            restart.Visibility = resume.Visibility = manual.Visibility = Visibility.Collapsed;
                            later.Content = L.T("关闭");
                            later.Margin = new Thickness(0, 8, 0, 0);
                            if (outcome is CodexRestartOutcome.ProfileBusy or CodexRestartOutcome.StartupDialog)
                            {
                                var diagnostics = new Button { Content = L.T(DiagnosticsPage), Margin = new Thickness(8, 8, 0, 0) };
                                diagnostics.Click += (_, _) => { openDiagnostics = true; dialog.Close(); };
                                actions.Children.Add(diagnostics);
                            }
                            return;
                        }
                        if (outcome == CodexRestartOutcome.Unavailable)
                        {
                            message.Text = L.T("未找到可用的 Codex 注册启动入口，请从开始菜单启动 Codex。");
                            return;
                        }
                        if (outcome == CodexRestartOutcome.OtherSessionDetected)
                        {
                            message.Text = L.F("新账号已保存。请退出后台或命令行中的 Codex，再启动桌面端。",
                                "New account saved. Exit background or terminal Codex sessions, then start the desktop app.");
                            return;
                        }
                        if (outcome == CodexRestartOutcome.StillRunning)
                        {
                            message.Text = L.F("请先退出 Codex 桌面端，再从开始菜单启动以加载新账号。",
                                "Quit the Codex desktop app, then start it again to load the new account.");
                            return;
                        }
                        if (verified is not null)
                        {
                            ConfirmSwitch(local, verified, outcome);
                            if (!local.AwaitingRestart) _ = RefreshAccountTrackedAsync(cli!, local);
                        }
                        keepWatch = watch is not null && ReferenceEquals(watch, frenzy) && outcome != CodexRestartOutcome.SwitchedWhileOffline;
                        if (originalWatch is not null && ReferenceEquals(originalWatch, frenzy) && !keepWatch) StopFrenzy();
                        if (keepWatch) nextAutomaticRestart = default;
                        if (delivery is not null && outcome != CodexRestartOutcome.SwitchedWhileOffline
                            && (watch is null || SameWatch(watch)))
                            WakeSwitchWork(delivery, work, cutoff, newIdentity!, watch, reportDeferred: watch is null);
                        if (outcome == CodexRestartOutcome.SessionUnavailable && delivery?.Wake.Count is not > 0)
                            ShowNotice(L.F("Codex 已重启，请从异常会话列表打开原会话。", "Codex restarted. Open the previous chat from Session Issues."), destination: NotificationDestination.SessionIssues);
                        else if (outcome == CodexRestartOutcome.SwitchedWhileOffline)
                            ShowNotice(L.F("下次打开 Codex 时将使用新账号。", "The new account will be used the next time Codex opens."));
                        else if (watch is not null && !SameWatch(watch))
                            ShowNotice(L.F("本轮狂暴模式已结束，未自动续跑。", "This Frenzy watch ended. Tasks did not resume automatically."), destination: NotificationDestination.Frenzy);
                        else if (continueWork && work.Count == 0)
                            ShowNotice(L.F("Codex 已重启。未找到符合续跑条件的原任务。", "Codex restarted. No eligible tasks were found to resume."));
                        restarting = false; dialog.Close();
                    }
                    catch (OperationCanceledException) when (wait?.IsCancellationRequested == true && !afterClose)
                    {
                        message.Text = L.F("已停止等待。新账号已保存，重启 Codex 后生效。",
                            "Stopped waiting. Your new login will take effect when Codex restarts.");
                    }
                    catch (Exception error) when (error is CodexException or IOException or UnauthorizedAccessException or JsonException
                        or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or InvalidOperationException or OperationCanceledException)
                    {
                        if (!exiting && afterClose && work.Count > 0)
                            ReportFrenzyDeliveryIssue(work.Select(chat => chat.ThreadId).ToArray());
                        message.Text = continueWork
                            ? L.F("未能完成重启续跑。请检查 Codex 和原会话，或取消续跑后重试重启。",
                                "Could not finish restarting and resuming. Check Codex and the original chats, or turn off task resumption and retry.")
                            : L.T("Codex 未能自动重启，请手动启动并恢复会话。");
                    }
                    finally
                    {
                        elapsed.Stop();
                        restarting = false;
                        waiting = null;
                        later.Visibility = Visibility.Visible;
                        progress.Visibility = Visibility.Collapsed;
                        if (wait is not null && dialog.IsVisible && !closeOnly)
                        {
                            heading.Text = L.F("重启 Codex", "Restart Codex");
                            later.Content = L.T("稍后重启");
                            restart.Visibility = resume.Visibility = manual.Visibility = Visibility.Visible;
                        }
                        restart.IsEnabled = later.IsEnabled = manual.IsEnabled = true;
                        resume.IsEnabled = newIdentity is not null;
                    }
                };
                actions.Children.Add(later); actions.Children.Add(restart);
            }
            catch (Exception error) when (error is CodexException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or OperationCanceledException)
            {
                completed = true; progress.Visibility = Visibility.Collapsed;
                heading.Text = L.T("切换未完成"); message.Text = error is CodexException ? L.Error(error.Message) : L.T("请刷新账号或重新登录后再试。");
                var close = new Button { Content = L.T("关闭") }; close.Click += (_, _) => dialog.Close(); actions.Children.Add(close);
            }
        };
        try { dialog.ShowDialog(); }
        finally
        {
            switching = false;
            if (originalWatch is not null && ReferenceEquals(originalWatch, frenzy))
            {
                if (accountChanged && !keepWatch) StopFrenzy();
                else if (originalWatch.AllAccountsLanded) await CheckFrenzyCompletionAsync(originalWatch);
            }
            UpdateFrenzyPresentation();
        }
        if (!exiting && openDiagnostics) ShowProfileDiagnostics();
    }

    private (string Source, string Target)? SidebarTransfer(string? source, string? target)
        => settings.SyncSidebarProjectGroups && !string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(target)
            && source != target ? (source, target) : null;

    private async Task SyncSidebarOnDeferredRestartAsync((string Source, string Target) transfer)
    {
        if (!settings.SyncSidebarProjectGroups || exiting) return;
        deferredSidebarSync?.Cancel();
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deferredSidebarSync = pending;
        try { await SyncSidebarAfterCloseAsync(transfer, true, pending.Token); }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        finally { if (ReferenceEquals(deferredSidebarSync, pending)) deferredSidebarSync = null; }
    }

    private async Task SyncSidebarAfterCloseAsync((string Source, string Target) transfer, bool waitForExit, CancellationToken token)
    {
        if (!settings.SyncSidebarProjectGroups || exiting) return;
        var result = await syncSidebarGroups(AccountSwitcher.CurrentHome, transfer.Source, transfer.Target, waitForExit, token);
        if (exiting || token.IsCancellationRequested) return;
        if (result is SidebarGroupSyncResult.Failed)
            ShowNotice(L.F("项目分组未同步。请检查 Codex 已完全退出，或在下次换号时重试。", "Project groups could not be kept. Check that Codex has fully exited, or retry on the next switch."));
        else if (result is SidebarGroupSyncResult.DesktopRunning)
            ShowNotice(L.F("Codex 还在运行，未写入项目分组。", "Codex was still running, so project groups were not written."));
        else if (result is SidebarGroupSyncResult.Unavailable)
            ShowNotice(L.F("未找到可用的侧栏设置。请先分别用这两个账号打开 Codex，再通过 CodexQuota 换号。", "Sidebar settings were unavailable. Open Codex with both accounts first, then switch through CodexQuota."));
    }
}
