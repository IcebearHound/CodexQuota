using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class SwitchingSmoke
{
    public static async Task Run(MainWindow main, AccountStore store, string? preview = null)
    {
        if (!AccountSwitcher.CurrentHome.StartsWith(store.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Switch fixture must use its isolated Codex home.");
        var accounts = (ObservableCollection<AccountViewModel>)Field("accounts").GetValue(main)!;
        var groups = (ObservableCollection<AccountGroupViewModel>)Field("visibleAccounts").GetValue(main)!;
        var cli = store.LoadSettings().CodexPath!;
        var startup = (Task?)Field("startupRefresh").GetValue(main);
        if (startup is not null) await startup;
        Application.Current.Windows.OfType<GuideWindow>().Single().Dismiss();
        // The fixtures drive every refresh explicitly, including the simulated external restart.
        ((DispatcherTimer)Field("timer").GetValue(main)!).Stop();
        var current = accounts.Single(account => account.Record.IsCurrent);
        var restarted = false;
        Field("hasNewDesktopWindow").SetValue(main, (Func<DateTimeOffset, bool>)(_ => restarted));
        foreach (var verificationFails in new[] { false, true })
        {
            restarted = false;
            var home = AccountSwitcher.CurrentHome;
            WriteAuthentication(home, "old-current");
            current.SetSnapshot(new() { Email = "old-current@example.com", AccountId = "old-current", Buckets = [new() { Windows = [new() { UsedPercent = 99 }] }] });
            File.WriteAllText(Path.Combine(home, ".quota-test-scenario"), "switch-race");
            File.Delete(Path.Combine(home, ".quota-test-release")); File.Delete(Path.Combine(home, ".quota-test-reading"));
            File.WriteAllText(Path.Combine(home, ".quota-test-hold"), "hold");
            var record = new AccountRecord { Name = "Switch target" };
            var targetProfile = store.CreateProfile(record.Id);
            WriteAuthentication(targetProfile, "new-current");
            File.WriteAllText(Path.Combine(targetProfile, ".quota-test-scenario"), "switch-race");
            var target = new AccountViewModel(record); target.SetSnapshot(new() { Email = "new-current@example.com", AccountId = "new-current" });
            accounts.Add(target);
            var refresh = typeof(MainWindow).GetMethod("RefreshAccountAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var oldRead = (Task)refresh.Invoke(main, [cli, current])!;
            try
            {
                await WaitFor(() => File.Exists(Path.Combine(home, ".quota-test-reading")), "old current read starts");
                var joined = (Task)refresh.Invoke(main, [cli, current])!;
                Check(!joined.IsCompleted, "duplicate refresh waits for its existing read");
                var targetGroup = groups.Single(group => group.Sources.Contains(target));
                var verification = VerifyDialogAsync();
                typeof(MainWindow).GetMethod("SwitchAccountClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(main, [new Button { Tag = targetGroup }, new RoutedEventArgs()]);
                await verification;
                await Task.WhenAll(oldRead, joined);
                Check(!current.IsRefreshing && !((Dictionary<AccountViewModel, Task>)Field("accountRefreshes").GetValue(main)!).ContainsKey(current), "finished reads leave no pending tracker");
                await (Task)refresh.Invoke(main, [cli, current])!;
                Check(current.AwaitingRestart && current.Snapshot?.AccountId == "old-current" && store.LoadCache("current")?.AccountId == "old-current"
                    && store.LoadSettings().PendingCodexRestartAt is not null, "deferred restart keeps the old quota across manual reads and widget startup");
                restarted = true;
                await (Task)refresh.Invoke(main, [cli, current])!;
                Check(!current.AwaitingRestart && store.LoadSettings().PendingCodexRestartAt is null && current.HasError == verificationFails,
                    "a new desktop window releases the current read; errors remain explicit");
                if (!verificationFails)
                    Check(current.Snapshot?.AccountId == "new-current" && current.Snapshot.Buckets.Single().Windows.Single().Remaining == 73
                        && store.LoadCache("current")?.AccountId == "new-current", "manual relaunch publishes the new quota");
                Console.WriteLine(verificationFails ? "PASS failed restart preserves the original quota and a failed read after relaunch is explicit"
                    : "PASS deferred restart pins the previous current quota until an external relaunch");

                async Task VerifyDialogAsync()
                {
                    Window? dialog = null;
                    try
                    {
                        await WaitFor(() => Application.Current.Windows.OfType<Window>().Any(window => window.Title == L.T("正在切换")), "switch dialog opens");
                        dialog = Application.Current.Windows.OfType<Window>().Single(window => window.Title == L.T("正在切换"));
                        await Task.Delay(150);
                        Check(ReadAccount(home) == "old-current", "authentication waits for the active old read");
                        Check(dialog.Title == L.T("正在切换"), "switch dialog stays pending until the read finishes");
                        var skipped = (Task)refresh.Invoke(main, [cli, target])!;
                        Check(skipped.IsCompleted, "new quota refreshes wait outside the switch transaction");
                        if (verificationFails) File.WriteAllText(Path.Combine(home, ".quota-test-scenario"), "quota-error");
                        File.Delete(Path.Combine(home, ".quota-test-hold"));
                        File.WriteAllText(Path.Combine(home, ".quota-test-release"), "release");
                        await WaitFor(() => dialog.Title == L.F("等待重启", "Restart pending") && !current.IsRefreshing, "committed switch awaits restart");
                        Check(ReadAccount(home) == "new-current", "target authentication was committed");
                        Check(current.Snapshot?.AccountId == "old-current" && groups.Single(group => group.IsCurrent).CurrentTaskbarWindow?.Remaining == 1
                            && store.LoadCache("current")?.AccountId == "old-current", "current panel, taskbar and cache retain the old login before restart");
                        var later = Descendants<Button>(dialog).Single(button => Equals(button.Content, L.T("稍后重启")));
                        if (verificationFails)
                        {
                            var original = Field("restartCodex").GetValue(main);
                            try
                            {
                                var outcome = CodexRestartOutcome.StillRunning;
                                Field("restartCodex").SetValue(main,
                                    (Func<Func<CancellationToken, Task<string?>>?, Func<CancellationToken, Task>?, bool, CancellationToken, Task<CodexRestartOutcome>>)
                                    ((_, _, _, _) => Task.FromResult(outcome)));
                                var restart = Descendants<Button>(dialog).Single(button => Equals(button.Content, L.T("立即重启")));
                                restart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                Check(dialog.IsVisible && current.AwaitingRestart && current.Snapshot?.AccountId == "old-current",
                                    "blocked relaunch keeps the old account visible");
                                outcome = CodexRestartOutcome.StartupDialog;
                                restart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                Check(!restart.IsVisible && Equals(later.Content, L.T("关闭")) && current.AwaitingRestart
                                    && Descendants<TextBlock>(dialog).Any(text => text.Text.Contains("startup dialog")),
                                    "a startup dialog keeps the switch pending without offering a duplicate restart");
                                if (preview is not null)
                                {
                                    await dialog.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                                    GuideSmoke.Capture(dialog, preview, "switch-startup-dialog.png");
                                }
                            }
                            finally { Field("restartCodex").SetValue(main, original); }
                        }
                        later.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    finally
                    {
                        File.Delete(Path.Combine(home, ".quota-test-hold"));
                        File.WriteAllText(Path.Combine(home, ".quota-test-release"), "release");
                        if (dialog is not null)
                        {
                            await WaitFor(() => dialog.Title != L.T("正在切换"), "switch dialog becomes closable");
                            dialog.Close();
                        }
                    }
                }
            }
            finally
            {
                File.Delete(Path.Combine(home, ".quota-test-hold"));
                File.WriteAllText(Path.Combine(home, ".quota-test-release"), "release");
                await oldRead; accounts.Remove(target); store.DeleteProfile(record.Id);
            }
        }
        restarted = false;
        await CheckEarlyDialogClose(main, store, accounts, groups, current);
        Console.WriteLine("PASS duplicate refresh callers share completion and switches leave no pending refresh trackers");
        await CheckAutomaticSwitch(main, store, accounts, current);
        await CheckFrenzyNaturalRenewal(main, store, accounts);
        await CheckFrenzyResetRotation(main, store, accounts);
        await CheckFrenzyExhaustion(main, store, accounts);
        await CheckUntrackedFrenzyExhaustion(main, store, accounts, cli);
        await CheckManualContinuation(main, store, accounts, groups, preview);
    }

    private static async Task CheckUntrackedFrenzyExhaustion(MainWindow main, AccountStore store,
        ObservableCollection<AccountViewModel> accounts, string cli)
    {
        var home = AccountSwitcher.CurrentHome;
        var now = DateTimeOffset.UtcNow;
        var target = new AccountViewModel(new() { Name = "Untracked fallback" });
        var profile = store.CreateProfile(target.Record.Id);
        var saved = new[] { "restartCodex", "queueFrenzy", "openThread", "frenzyActivityReader" }.ToDictionary(key => key, key => Field(key).GetValue(main));
        var timer = (DispatcherTimer)Field("timer").GetValue(main)!;
        var activityTimer = (DispatcherTimer)Field("activityTimer").GetValue(main)!;
        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        var sync = settings.SyncSidebarProjectGroups;
        var activityPolling = activityTimer.IsEnabled;
        timer.Stop(); activityTimer.Stop();
        try
        {
            WriteAuthentication(home, "a"); SetQuota(home, 100, now);
            WriteAuthentication(profile, "b"); SetQuota(profile, 100, now);
            File.WriteAllText(Path.Combine(profile, ".quota-test-scenario"), "switch-race");
            accounts.Add(target);
            SetWatch(main, now, ["a", "b"], target, "b");
            settings.SyncSidebarProjectGroups = false;
            var blocked = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() }
                .Select(id => new CodexObservedTurn(id, "quota-turn", now.AddMinutes(-4), now, CodexActivityKind.Error, true) { IsDesktop = true }).ToArray();
            var state = new CodexActivitySnapshot(CodexActivityKind.Error)
            {
                Turns = blocked.Concat([blocked[0] with { ThreadId = Guid.NewGuid().ToString(), IsDesktop = false }]).ToArray()
            };
            var wakes = new List<string>();
            var restarts = 0;
            Field("frenzyActivityReader").SetValue(main, (Func<CancellationToken, Task<CodexActivitySnapshot>>)(_ => Task.FromResult(state)));
            Field("restartCodex").SetValue(main, (Func<Func<CancellationToken, Task<string?>>?, Func<CancellationToken, Task>?, bool, CancellationToken, Task<CodexRestartOutcome>>)Restart);
            Field("queueFrenzy").SetValue(main, (Func<string, string, IReadOnlyList<FrenzyChat>, DateTimeOffset, Func<UsageSnapshot, bool>, CancellationToken, Task<FrenzyDelivery>>)Queue);
            Field("openThread").SetValue(main, (Action<Uri>)(uri => wakes.Add(uri.Segments.Last())));
            await (Task)Call(main, "RefreshQuotasAsync", false, true)!;
            Check(restarts == 0 && main.FrenzyStatus.Tooltip.Contains("Waiting for usable quota"),
                "A live exhausted backup produces an actionable state without restarting");
            SetQuota(profile, 5, now);
            Call(main, "ObserveFrenzyActivity", state);
            await WaitFor(() => wakes.Count == blocked.Length && !(bool)Field("switching").GetValue(main)!, "untracked quota errors refresh and switch without a scheduled poll");
            Check(restarts == 1 && wakes.ToHashSet().SetEquals(blocked.Select(turn => turn.ThreadId)) && ReadAccount(home) == "b",
                "The original quota-blocked chats wake on the verified replacement account before the next timer tick");
            Call(main, "ObserveFrenzyActivity", state);
            Check(!(bool)Field("refreshing").GetValue(main)!, "The same blocked turns do not retrigger an immediate quota refresh");
            var nowAfterRestart = DateTimeOffset.UtcNow;
            var observed = state with { Turns = [blocked[0] with
                { TurnId = "resumed", StartedAt = nowAfterRestart, Kind = CodexActivityKind.Working, QuotaBlocked = false }, blocked[1]] };
            main.ObserveSwitchWakes(observed, nowAfterRestart.AddSeconds(16));
            main.ObserveSwitchWakes(observed, nowAfterRestart.AddSeconds(47));
            main.ObserveSwitchWakes(observed, nowAfterRestart.AddSeconds(90));
            Check(wakes.Count(id => id == blocked[0].ThreadId) == 1 && wakes.Count(id => id == blocked[1].ThreadId) == 3,
                "An unacknowledged cold-start wake gets two retries without waking its running sibling");
            main.ObserveSwitchWakes(observed, nowAfterRestart.AddSeconds(121));
            main.ObserveSwitchWakes(observed, nowAfterRestart.AddSeconds(130));
            var misses = store.LoadNotificationHistory().Where(entry => entry.Title == "Check chat continuation").ToArray();
            Check(misses.Count(entry => entry.Detail.Contains(blocked[1].ThreadId)) == 1
                && !misses.Any(entry => entry.Detail.Contains(blocked[0].ThreadId)), "Report only the chat still waiting after the retry window");
            Console.WriteLine("PASS frenzy failover retries a dropped wake without requeuing or disturbing its resumed sibling");

            async Task<CodexRestartOutcome> Restart(Func<CancellationToken, Task<string?>>? capture, Func<CancellationToken, Task>? commit,
                bool force, CancellationToken token)
            {
                restarts++;
                Check(force && await capture!(token) == blocked[0].ThreadId, "An untracked quota error may reopen the affected desktop chat");
                await commit!(token);
                return CodexRestartOutcome.SessionRequested;
            }
            Task<FrenzyDelivery> Queue(string usedCli, string identity, IReadOnlyList<FrenzyChat> work, DateTimeOffset cutoff,
                Func<UsageSnapshot, bool> canStart, CancellationToken token)
            {
                Check(usedCli == cli && identity == "b" && canStart(target.Snapshot!)
                    && work.Count == 2 && work.All(chat => chat.QuotaBlocked && chat.InterruptedAt == cutoff),
                    "The handoff queues both blocked desktop chats, not the CLI");
                return Task.FromResult(new FrenzyDelivery(work.Select(chat => chat.ThreadId).ToArray(), []));
            }
        }
        finally
        {
            Call(main, "StopFrenzy");
            foreach (var pair in saved) Field(pair.Key).SetValue(main, pair.Value);
            settings.SyncSidebarProjectGroups = sync;
            accounts.Remove(target); store.DeleteProfile(target.Record.Id);
            timer.Start(); if (activityPolling) activityTimer.Start();
        }
    }

    private static async Task CheckManualContinuation(MainWindow main, AccountStore store, ObservableCollection<AccountViewModel> accounts,
        ObservableCollection<AccountGroupViewModel> groups, string? preview)
    {
        var home = AccountSwitcher.CurrentHome;
        var now = DateTimeOffset.UtcNow;
        var saved = new[] { "restartCodex", "restartAfterUserExit", "frenzyActivityReader", "queueFrenzy", "openThread" }.ToDictionary(name => name, name => Field(name).GetValue(main));
        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        var sync = settings.SyncSidebarProjectGroups;
        var timer = (DispatcherTimer)Field("activityTimer").GetValue(main)!;
        var activityPolling = timer.IsEnabled;
        timer.Stop();
        try
        {
            settings.SyncSidebarProjectGroups = false;
            foreach (var withWatch in new[] { false, true })
            {
                var target = new AccountViewModel(new() { Name = "Manual continuation target" });
                var profile = store.CreateProfile(target.Record.Id);
                WriteAuthentication(home, "a"); SetQuota(home, 5, now);
                WriteAuthentication(profile, "b"); SetQuota(profile, 5, now);
                File.WriteAllText(Path.Combine(profile, ".quota-test-scenario"), "switch-race");
                var current = accounts.Single(account => account.Record.IsCurrent);
                current.SetSnapshot(new() { AccountId = "a", Email = "a@example.com" });
                target.SetSnapshot(new() { AccountId = "b", Email = "b@example.com" });
                accounts.Add(target);
                if (withWatch) SetWatch(main, now, ["a", "b"], target, "b");
                var watch = Field("frenzy").GetValue(main);
                var original = new CodexObservedTurn(Guid.NewGuid().ToString(), "current-turn", now, now, CodexActivityKind.Working, false) { IsDesktop = true };
                var blocked = original with { ThreadId = Guid.NewGuid().ToString(), Kind = CodexActivityKind.Error, QuotaBlocked = true };
                var waiting = original with { ThreadId = Guid.NewGuid().ToString(), Kind = CodexActivityKind.NeedsInput, WaitingForInput = true };
                var work = new CodexActivitySnapshot(CodexActivityKind.Error) { Turns = [original, blocked, waiting] };
                var wakes = new List<string>();
                var closeCalled = false;
                var queued = false;
                var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Field("frenzyActivityReader").SetValue(main, (Func<CancellationToken, Task<CodexActivitySnapshot>>)(_ => Task.FromResult(work)));
                Field("restartCodex").SetValue(main, (Func<Func<CancellationToken, Task<string?>>?, Func<CancellationToken, Task>?, bool, CancellationToken, Task<CodexRestartOutcome>>)Restart);
                Field("restartAfterUserExit").SetValue(main, (Func<Func<CancellationToken, Task<string?>>, Func<CancellationToken, Task>, CancellationToken, Task<CodexRestartOutcome>>)
                    (async (capture, prepare, token) =>
                    {
                        Check(await capture(token) == original.ThreadId && !queued, "capture before waiting for the user");
                        await quit.Task.WaitAsync(token);
                        closeCalled = true;
                        await prepare(token);
                        await shown.Task.WaitAsync(token);
                        return CodexRestartOutcome.SessionRequested;
                    }));
                Field("queueFrenzy").SetValue(main, (Func<string, string, IReadOnlyList<FrenzyChat>, DateTimeOffset, Func<UsageSnapshot, bool>, CancellationToken, Task<FrenzyDelivery>>)Queue);
                Field("openThread").SetValue(main, (Action<Uri>)(uri =>
                {
                    Check(queued && uri.AbsolutePath.StartsWith("/wake/"), "Resume by waking durable work from the new desktop");
                    wakes.Add(uri.Segments.Last());
                }));
                try
                {
                    var interaction = RestartFromDialog();
                    Call(main, "SwitchAccountClick", new Button { Tag = groups.Single(group => group.Sources.Contains(target)) }, new RoutedEventArgs());
                    await interaction;
                    Check(wakes.ToHashSet().SetEquals([original.ThreadId, blocked.ThreadId]) && wakes.Count == 2,
                        "Manual restart requests one initial wake for each eligible chat and leaves the pending input alone");
                    Check(ReferenceEquals(watch, Field("frenzy").GetValue(main)) && main.FrenzyStatus.Visible == withWatch,
                        "A selected account preserves the watch; one-shot resumption does not enable Frenzy");
                    var nowAfterRestart = DateTimeOffset.UtcNow;
                    var observed = work with { Turns = [original with { TurnId = "resumed", StartedAt = nowAfterRestart }, blocked, waiting] };
                    WriteAuthentication(home, "different-account");
                    main.ObserveSwitchWakes(observed, nowAfterRestart.AddSeconds(16));
                    WriteAuthentication(home, "b");
                    main.ObserveSwitchWakes(new(CodexActivityKind.Offline), nowAfterRestart.AddSeconds(17));
                    Check(wakes.Count == 2, "Never retry when the login has changed or when Codex is offline");
                    main.ObserveSwitchWakes(observed, nowAfterRestart.AddSeconds(18));
                    Check(wakes.Count == 3 && wakes.Last() == blocked.ThreadId,
                        "Retry only the missed wake once the desktop is active on the intended account");
                    var needsInput = blocked with { Kind = CodexActivityKind.NeedsInput, WaitingForInput = true };
                    main.ObserveSwitchWakes(observed with { Turns = [observed.Turns[0], needsInput, waiting] }, nowAfterRestart.AddSeconds(50));
                    Check(wakes.Count == 3, "Stop retrying when a chat needs input");
                    if (withWatch) Check((string?)Field("frenzyExpectedCurrent").GetValue(main) == "b", "Frenzy now monitors the chosen account");
                }
                finally
                {
                    await Task.WhenAll(((Dictionary<AccountViewModel, Task>)Field("accountRefreshes").GetValue(main)!).Values.ToArray());
                    Call(main, "StopFrenzy"); accounts.Remove(target); store.DeleteProfile(target.Record.Id);
                }

                async Task RestartFromDialog()
                {
                    Window? dialog = null;
                    try
                    {
                        await WaitFor(() => Application.Current.Windows.OfType<Window>().Any(window => window.Title == L.F("等待重启", "Restart pending")), "manual switch finishes");
                        dialog = Application.Current.Windows.OfType<Window>().Single(window => window.Title == L.F("等待重启", "Restart pending"));
                        var resume = Descendants<CheckBox>(dialog).Single(box => AutomationProperties.GetName(box) == "Resume tasks after restart");
                        Check(resume.IsChecked == withWatch, "Default to resuming only for a participating account while Frenzy is active");
                        resume.IsChecked = true;
                        await dialog.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        if (withWatch && preview is not null) GuideSmoke.Capture(dialog, preview, "switch-account-resume.png");
                        void Click(string label) => Descendants<Button>(dialog).Single(button => Equals(button.Content, label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (withWatch) Click("Restart and resume");
                        else
                        {
                            var manual = Descendants<CheckBox>(dialog).Single(box => AutomationProperties.GetName(box) == "Wait for me to quit Codex");
                            Check(manual.IsChecked == false, "manual quit is an explicit choice");
                            manual.IsChecked = true;
                            Click("Start waiting");
                            await dialog.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                            if (preview is not null) GuideSmoke.Capture(dialog, preview, "switch-wait-for-quit.png");
                            Click("Stop waiting");
                            await WaitFor(() => manual.IsVisible && manual.IsEnabled, "stop waiting restores the choice");
                            Check(!queued && !closeCalled && current.AwaitingRestart, "cancelling a passive wait leaves the saved login pending");
                            Click("Start waiting");
                            Check(!queued && !closeCalled, "no automatic quit or continuation before the user exits");
                            quit.SetResult();
                            try
                            {
                                await WaitFor(() => Descendants<TextBlock>(dialog).Any(text => text.Text.StartsWith("Reopening Codex · ")),
                                    "the reopening phase stays visible and shows elapsed time while startup is slow");
                                Check(wakes.Count == 0 && current.AwaitingRestart && !Descendants<Button>(dialog)
                                    .Any(button => button.IsVisible && Equals(button.Content, "Stop waiting")),
                                    "no wake, second restart or confirmation during startup");
                                if (preview is not null) GuideSmoke.Capture(dialog, preview, "switch-reopening.png");
                            }
                            finally { shown.TrySetResult(); }
                        }
                        await WaitFor(() => !dialog.IsVisible, "restart and resume completes");
                    }
                    finally { if (dialog is { IsVisible: true }) dialog.Close(); }
                }
                async Task<CodexRestartOutcome> Restart(Func<CancellationToken, Task<string?>>? capture, Func<CancellationToken, Task>? beforeLaunch,
                    bool force, CancellationToken token)
                {
                    Check(await capture!(token) == original.ThreadId && ReadAccount(home) == "b" && !queued,
                        "Capture original work before exit, without queuing it on the old server");
                    closeCalled = true;
                    await beforeLaunch!(token);
                    return CodexRestartOutcome.SessionRequested;
                }
                Task<FrenzyDelivery> Queue(string cli, string identity, IReadOnlyList<FrenzyChat> chats, DateTimeOffset cutoff,
                    Func<UsageSnapshot, bool> canStart, CancellationToken token)
                {
                    var available = new UsageSnapshot { AccountId = "b", FetchedAt = DateTimeOffset.UtcNow,
                        Buckets = [new() { LimitId = "codex", Windows = [new() { UsedPercent = 5 }] }] };
                    Check(closeCalled && identity == "b" && canStart(available)
                        && chats.Count == 2 && chats.All(chat => chat.InterruptedAt == cutoff), "Queue verified work only after the desktop exits");
                    available.AccountId = "someone-else";
                    Check(!canStart(available), "Reject credentials changed outside the account switch");
                    queued = true;
                    return Task.FromResult(new FrenzyDelivery(chats.Select(chat => chat.ThreadId).ToArray(), []));
                }
            }
            Console.WriteLine("PASS manual restart retries only missing wakes and respects login, desktop and input state");
        }
        finally
        {
            foreach (var pair in saved) Field(pair.Key).SetValue(main, pair.Value);
            settings.SyncSidebarProjectGroups = sync; if (activityPolling) timer.Start();
        }
    }

    private static object? Call(MainWindow main, string name, params object?[] args)
        => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, args);

    private static void SetWatch(MainWindow main, DateTimeOffset now, string[] identities, AccountViewModel target, string targetId)
    {
        Field("frenzy").SetValue(main, new FrenzyWatch(null, now, identities));
        Field("frenzyAllLanded").SetValue(main, false);
        Field("frenzyExpectedCurrent").SetValue(main, identities[0]);
        Field("nextAutomaticRestart").SetValue(main, default(DateTimeOffset));
        ((OrderedDictionary<string, string>)Field("frenzyProfiles").GetValue(main)!).Add(target.Record.Id, targetId);
    }

    private static void SetQuota(string profile, int used, DateTimeOffset now)
    {
        File.WriteAllText(Path.Combine(profile, ".quota-test-used-percent"), used.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.WriteAllText(Path.Combine(profile, ".quota-test-resets-at"), now.AddHours(3).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static async Task CheckFrenzyExhaustion(MainWindow main, AccountStore store, ObservableCollection<AccountViewModel> accounts)
    {
        var home = AccountSwitcher.CurrentHome;
        var now = DateTimeOffset.UtcNow;
        var original = new CodexObservedTurn(Guid.NewGuid().ToString(), "active", now, now, CodexActivityKind.Working, false) { IsDesktop = true };
        var other = original with { ThreadId = Guid.NewGuid().ToString() };
        var lateGoal = Guid.NewGuid().ToString();
        var observed = new CodexActivitySnapshot(CodexActivityKind.NeedsInput, Running: 2, Waiting: 1)
        {
            Turns = [other, original, other with { ThreadId = Guid.NewGuid().ToString(), Kind = CodexActivityKind.NeedsInput }]
        };
        var backups = new[] { "b", "c" }.Select(id => new AccountViewModel(new() { Name = id })).ToArray();
        var saved = new[] { "restartCodex", "queueFrenzy", "openThread", "frenzyActivityReader" }.ToDictionary(key => key, key => Field(key).GetValue(main));
        var resumes = new List<string>();
        var attempts = 0;
        var wakes = new List<string>();
        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        try
        {
            settings.SyncSidebarProjectGroups = false;
            Field("frenzy").SetValue(main, new FrenzyWatch(null, now, ["a", "b", "c"]));
            Field("frenzyAllLanded").SetValue(main, false);
            Field("frenzyExpectedCurrent").SetValue(main, "a");
            Field("nextAutomaticRestart").SetValue(main, default(DateTimeOffset));
            Call("FollowFrenzyTurn", original);
            foreach (var vm in backups)
            {
                var path = store.CreateProfile(vm.Record.Id);
                WriteAuthentication(path, vm.Record.Name);
                File.WriteAllText(Path.Combine(path, ".quota-test-scenario"), "switch-race");
                Usage(path, vm.Record.Name == "b" ? 20 : 10);
                accounts.Insert(1, vm); // C is listed first and has more quota, but B has higher confirmed priority.
                ((OrderedDictionary<string, string>)Field("frenzyProfiles").GetValue(main)!).Add(vm.Record.Id, vm.Record.Name);
            }
            WriteAuthentication(home, "a"); Usage(home, 99);
            Field("frenzyActivityReader").SetValue(main, (Func<CancellationToken, Task<CodexActivitySnapshot>>)(_ =>
                Task.FromResult(attempts == 0 ? observed with { Turns = [original] } : observed)));
            Field("restartCodex").SetValue(main, (Func<Func<CancellationToken, Task<string?>>?, Func<CancellationToken, Task>?, bool, CancellationToken, Task<CodexRestartOutcome>>)Restart);
            Field("queueFrenzy").SetValue(main, (Func<string, string, IReadOnlyList<FrenzyChat>, DateTimeOffset, Func<UsageSnapshot, bool>, CancellationToken, Task<FrenzyDelivery>>)Queue);
            Field("openThread").SetValue(main, (Action<Uri>)(uri =>
            {
                Check(uri.Host == "threads" && uri.Segments[1] == "wake/", "Wake the desktop queue, not a separate client");
                wakes.Add(uri.Segments.Last());
            }));
            await Refresh();
            Check(attempts == 0, "A working chat with remaining quota is not interrupted");
            Usage(home, 100);
            await Refresh();
            Check(resumes.SequenceEqual(["b"]) && ReadAccount(home) == "b", "Exhaustion transfers the working chat despite other work and pending input");
            Usage(store.ProfilePath(backups[1].Record.Id), 100);
            await Refresh();
            Check(wakes.ToHashSet().SetEquals([original.ThreadId, other.ThreadId]) && wakes.Count == 2 && attempts == 1, "No usable backup: do not restart or send another continuation");
            Usage(store.ProfilePath(backups[1].Record.Id), 30);
            await Refresh();
            Check(wakes.Count == 5 && wakes.Count(id => id == lateGoal) == 1 && attempts == 2
                && resumes.SequenceEqual(["b", "c"]) && ReadAccount(home) == "c",
                "A second exhaustion transfers both chats and the deferred goal to C without dropping or duplicating work");
            Console.WriteLine("PASS force-enabled exhaustion restarts across A → B → C; all working desktop chats wake without touching pending input; no backup means no restart");
        }
        finally
        {
            Call("StopFrenzy");
            foreach (var pair in saved) Field(pair.Key).SetValue(main, pair.Value);
            settings.SyncSidebarProjectGroups = true;
            foreach (var vm in backups) { accounts.Remove(vm); store.DeleteProfile(vm.Record.Id); }
        }

        object? Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, args);
        Task Refresh() => (Task)Call("RefreshAllAsync")!;
        void Usage(string path, int used)
        {
            File.WriteAllText(Path.Combine(path, ".quota-test-used-percent"), used.ToString());
            File.WriteAllText(Path.Combine(path, ".quota-test-resets-at"), now.AddHours(3).ToUnixTimeSeconds().ToString());
        }
        async Task<CodexRestartOutcome> Restart(Func<CancellationToken, Task<string?>>? capture, Func<CancellationToken, Task>? commit, bool force, CancellationToken token)
        {
            attempts++;
            // A goal between turns appears just before A exits. Once parked, it is no longer in B's live goals.
            observed = observed with { FrenzyGoals = attempts == 1 ? new Dictionary<string, string> { [lateGoal] = "goal" } : new Dictionary<string, string>() };
            Check(force && await capture!(token) == original.ThreadId, "Allow forced shutdown and reopen only the original chat");
            await commit!(token);
            return CodexRestartOutcome.SessionRequested;
        }
        Task<FrenzyDelivery> Queue(string cli, string account, IReadOnlyList<FrenzyChat> chats, DateTimeOffset closedAt, Func<UsageSnapshot, bool> canStart, CancellationToken token)
        {
            Check(account == ReadAccount(home) && chats.Select(chat => chat.ThreadId).ToHashSet().SetEquals([original.ThreadId, other.ThreadId, lateGoal]),
                "Queue every interrupted chat on the committed account, never the pending approval");
            resumes.Add(account);
            var deferred = account == "b" ? new[] { lateGoal } : [];
            return Task.FromResult(new FrenzyDelivery(chats.Select(chat => chat.ThreadId).Except(deferred).ToArray(), []) { Deferred = deferred });
        }
    }

    private static async Task CheckFrenzyResetRotation(MainWindow main, AccountStore store, ObservableCollection<AccountViewModel> accounts)
    {
        var home = AccountSwitcher.CurrentHome;
        var now = DateTimeOffset.UtcNow;
        var next = new AccountViewModel(new() { Name = "Next unreset account" });
        var last = new AccountViewModel(new() { Name = "Last unreset account" });
        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        var saved = new[] { "restartCodex", "frenzyActivityReader", "queueFrenzy", "openThread", "exitCodexForFrenzy" }
            .ToDictionary(name => name, name => Field(name).GetValue(main));
        var watch = new FrenzyWatch(new("rollout", PromotionalResetKind.Global, now.AddMinutes(-5), now.AddMinutes(30), null), now, ["a", "b", "c"]);
        var thread = new CodexObservedTurn(Guid.NewGuid().ToString(), "running", now.AddMinutes(-1), now, CodexActivityKind.Working, false) { IsDesktop = true };
        var observed = new CodexActivitySnapshot(CodexActivityKind.Working, Running: 1) { Turns = [thread] };
        var switches = new List<string?>();
        var resumes = new List<string>();
        var wakes = 0;
        var exits = 0;
        try
        {
            foreach (var (vm, id) in new[] { (next, "b"), (last, "c") })
            {
                var path = store.CreateProfile(vm.Record.Id);
                WriteAuthentication(path, id);
                File.WriteAllText(Path.Combine(path, ".quota-test-scenario"), "switch-race");
                Quota(path, id == "c" ? 100 : 65, 3);
                accounts.Add(vm);
                ((OrderedDictionary<string, string>)Field("frenzyProfiles").GetValue(main)!).Add(vm.Record.Id, id);
            }
            WriteAuthentication(home, "a"); Quota(home, 50, 3);
            settings.SyncSidebarProjectGroups = false;
            Check(settings.FrenzyPauseOnReset, "A fresh install pauses by default");
            Field("frenzy").SetValue(main, watch);
            Field("frenzyAllLanded").SetValue(main, false);
            Field("frenzyExpectedCurrent").SetValue(main, "a");
            Field("nextAutomaticRestart").SetValue(main, default(DateTimeOffset));
            Call("FollowFrenzyTurn", thread);
            Field("frenzyActivityReader").SetValue(main, (Func<CancellationToken, Task<CodexActivitySnapshot>>)(_ => Task.FromResult(observed)));
            Field("restartCodex").SetValue(main,
                (Func<Func<CancellationToken, Task<string?>>?, Func<CancellationToken, Task>?, bool, CancellationToken, Task<CodexRestartOutcome>>)Restart);
            Field("queueFrenzy").SetValue(main, (Func<string, string, IReadOnlyList<FrenzyChat>, DateTimeOffset, Func<UsageSnapshot, bool>, CancellationToken, Task<FrenzyDelivery>>)Queue);
            Field("openThread").SetValue(main, (Action<Uri>)(uri => { Check(uri.AbsolutePath == "/wake/" + thread.ThreadId, "Wake original desktop chat"); wakes++; }));
            Field("exitCodexForFrenzy").SetValue(main, (Func<CancellationToken, Task<CodexExitOutcome>>)(_ =>
            {
                Check(wakes == 2, "Desktop owns both continuations and can pause them on exit");
                exits++; return Task.FromResult(CodexExitOutcome.OtherSessionDetected);
            }));
            await Refresh();
            Check(switches.Count == 0, "An announcement alone never switches or pauses");
            Quota(home, 0, 5);
            observed = observed with { Waiting = 1 };
            await Refresh();
            Check(watch.HasLanded("a") && switches.Count == 0 && exits == 0, "Leave pending input alone");
            observed = observed with { Waiting = 0 };
            await Refresh();
            Check(switches.SequenceEqual(["b"]) && resumes.SequenceEqual(["b"]) && exits == 0, "Active A resets: switch and resume on B before exhaustion");
            Quota(home, 0, 5); Quota(store.ProfilePath(next.Record.Id), 0, 5);
            await Refresh();
            Check(switches.SequenceEqual(["b", "c"]) && resumes.SequenceEqual(["b"]) && wakes == 1 && exits == 0,
                "B resets during desktop work: park on the unreset, exhausted C without dispatching");
            observed = new(CodexActivityKind.Idle);
            Quota(home, 65, 3); Quota(store.ProfilePath(last.Record.Id), 65, 3);
            await Refresh();
            Check(resumes.SequenceEqual(["b", "c"]) && switches.Count == 2, "C regains usable quota and resumes without another restart");
            Quota(home, 0, 5); Quota(store.ProfilePath(last.Record.Id), 0, 5);
            await Refresh();
            await WaitFor(() => exits == 1, "last delivery pauses all desktop work");
            await Refresh();
            Check(watch.AllAccountsLanded && wakes == 2 && exits == 1 && resumes.Count == 2 && switches.Count == 2
                && main.Inbox.Entries.Any(entry => entry.Title == "All accounts reset · Check remaining tasks" && entry.Detail.Contains("independent CLI")),
                "Final delivery takes precedence over rotation; remaining CLI gets an actionable warning");
            Console.WriteLine("PASS staggered A → B → C desktop handoff, parked work resumed, one final desktop pause and independent CLI warning");
        }
        finally
        {
            Call("StopFrenzy");
            foreach (var pair in saved) Field(pair.Key).SetValue(main, pair.Value);
            settings.SyncSidebarProjectGroups = true;
            foreach (var vm in new[] { next, last }) { accounts.Remove(vm); store.DeleteProfile(vm.Record.Id); }
        }

        object? Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, args);
        Task Refresh() => (Task)Call("RefreshAllAsync")!;
        void Quota(string path, int used, int hours)
        {
            File.WriteAllText(Path.Combine(path, ".quota-test-used-percent"), used.ToString());
            File.WriteAllText(Path.Combine(path, ".quota-test-resets-at"), now.AddHours(hours).ToUnixTimeSeconds().ToString());
        }
        async Task<CodexRestartOutcome> Restart(Func<CancellationToken, Task<string?>>? capture, Func<CancellationToken, Task>? commit, bool force, CancellationToken token)
        {
            Check(!force && await capture!(token) == thread.ThreadId, "Only transfer the followed chat");
            await commit!(token);
            switches.Add(ReadAccount(home));
            Check(accounts.Single(source => source.Record.IsCurrent).Snapshot?.AccountId == (switches.Count == 1 ? "a" : "b"),
                "Frenzy retains the previous quota until the new window opens");
            // The fake CLI reads limits from its home directory independently of auth.json.
            Quota(home, switches.Last() == "b" ? 65 : 100, 3);
            return CodexRestartOutcome.SessionRequested;
        }
        Task<FrenzyDelivery> Queue(string cli, string account, IReadOnlyList<FrenzyChat> chats, DateTimeOffset closedAt, Func<UsageSnapshot, bool> canStart, CancellationToken token)
        {
            Check(chats.Single().ThreadId == thread.ThreadId, "Only queue previously running work");
            resumes.Add(account);
            return Task.FromResult(new FrenzyDelivery([thread.ThreadId], []));
        }
    }

    private static async Task CheckFrenzyNaturalRenewal(MainWindow main, AccountStore store, ObservableCollection<AccountViewModel> accounts)
    {
        var home = AccountSwitcher.CurrentHome;
        var now = DateTimeOffset.UtcNow;
        var record = new AccountRecord { Name = "Naturally renewing profile" };
        var profile = store.CreateProfile(record.Id);
        var target = new AccountViewModel(record);
        accounts.Add(target);
        void Quota(string path, int used, DateTimeOffset reset)
        {
            File.WriteAllText(Path.Combine(path, ".quota-test-used-percent"), used.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.WriteAllText(Path.Combine(path, ".quota-test-resets-at"), reset.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        Task Refresh() => (Task)typeof(MainWindow).GetMethod("RefreshAllAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, null)!;
        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        var before = new[] { "restartCodex", "frenzyActivityReader", "queueFrenzy", "openThread" }.ToDictionary(name => name, name => Field(name).GetValue(main));
        var activityTimer = (System.Windows.Threading.DispatcherTimer)Field("activityTimer").GetValue(main)!;
        activityTimer.Stop();
        try
        {
            WriteAuthentication(home, "old-current"); WriteAuthentication(profile, "renewed-b");
            File.WriteAllText(Path.Combine(profile, ".quota-test-scenario"), "switch-race");
            Quota(home, 100, now.AddHours(4)); Quota(profile, 100, now.AddSeconds(-5));
            var thread = new CodexObservedTurn("97816c7e-a4f3-460e-978d-3e48fe600017", "quota-turn", now.AddMinutes(-2), now, CodexActivityKind.Error, true) { IsDesktop = true };
            var activity = new CodexActivitySnapshot(CodexActivityKind.Error) { Turns = [thread] };
            Field("frenzyActivityReader").SetValue(main, (Func<CancellationToken, Task<CodexActivitySnapshot>>)(_ => Task.FromResult(activity)));
            var watch = new FrenzyWatch(new("fixture", PromotionalResetKind.Global, now.AddMinutes(-10), now.AddHours(10), null), now, ["old-current", "renewed-b"]);
            Field("frenzy").SetValue(main, watch);
            Field("frenzyExpectedCurrent").SetValue(main, "old-current");
            ((OrderedDictionary<string, string>)Field("frenzyProfiles").GetValue(main)!).Add(record.Id, "renewed-b");
            typeof(MainWindow).GetMethod("FollowFrenzyTurn", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, [thread]);
            var restarts = 0;
            var resumed = 0;
            Field("openThread").SetValue(main, (Action<Uri>)(uri => Check(uri.AbsolutePath == "/wake/" + thread.ThreadId, "Desktop wake link")));
            Field("restartCodex").SetValue(main,
                (Func<Func<CancellationToken, Task<string?>>?, Func<CancellationToken, Task>?, bool, CancellationToken, Task<CodexRestartOutcome>>)Restart);
            Field("queueFrenzy").SetValue(main, (Func<string, string, IReadOnlyList<FrenzyChat>, DateTimeOffset, Func<UsageSnapshot, bool>, CancellationToken, Task<FrenzyDelivery>>)Queue);
            settings.SyncSidebarProjectGroups = false;
            await Refresh();
            Check(restarts == 0 && resumed == 0, "All exhausted accounts wait without changing authentication");
            Quota(profile, 15, now.AddHours(5));
            await Refresh();
            Check(restarts == 1 && resumed == 1 && !watch.HasLanded("renewed-b"),
                "B naturally renews before the global target, switches, and runs the exact chat");
            Check(!main.CodexStatus.HasFrenzyAlert, "Completing the continued chat waits for a fresh activity reading");
            var completed = new CodexActivitySnapshot(CodexActivityKind.Completed) { Turns = [thread with { TurnId = "new-turn", StartedAt = DateTimeOffset.UtcNow, Kind = CodexActivityKind.Completed, QuotaBlocked = false }] };
            typeof(MainWindow).GetMethod("ObserveFrenzyActivity", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, [completed]);
            Check(main.CodexStatus.HasFrenzyAlert && main.CodexStatus.Flashing && main.CodexStatus.Color == CodexStatusViewModel.ErrorColor,
                "The completion lamp flashes red after the monitor confirms all work is complete");
            Console.WriteLine("PASS frenzy waits with no candidates and resumes on the selected account after natural renewal");

            async Task<CodexRestartOutcome> Restart(Func<CancellationToken, Task<string?>>? capture, Func<CancellationToken, Task>? commit,
                bool force, CancellationToken token)
            {
                Check(capture is not null && commit is not null && force && await capture(token) == thread.ThreadId, "Force-enabled restart for the exact blocked thread");
                await commit!(token);
                Check(ReadAccount(home) == "renewed-b", "The naturally renewed account is committed");
                restarts++;
                return CodexRestartOutcome.SessionRequested;
            }
            Task<FrenzyDelivery> Queue(string cli, string account, IReadOnlyList<FrenzyChat> chats, DateTimeOffset closedAt, Func<UsageSnapshot, bool> canStart, CancellationToken token)
            {
                Check(account == "renewed-b" && chats.Single().ThreadId == thread.ThreadId && canStart(target.Snapshot!),
                    "Queue the previously blocked chat under the verified naturally renewed login");
                resumed++;
                return Task.FromResult(new FrenzyDelivery([thread.ThreadId], []));
            }
        }
        finally
        {
            typeof(MainWindow).GetMethod("StopFrenzy", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, null);
            foreach (var pair in before) Field(pair.Key).SetValue(main, pair.Value);
            settings.SyncSidebarProjectGroups = true;
            accounts.Remove(target); store.DeleteProfile(record.Id);
        }
    }

    private static async Task CheckAutomaticSwitch(MainWindow main, AccountStore store, ObservableCollection<AccountViewModel> accounts, AccountViewModel current)
    {
        var home = AccountSwitcher.CurrentHome;
        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        var restartField = Field("restartCodex");
        var originalRestart = restartField.GetValue(main);
        var syncField = Field("syncSidebarGroups");
        var originalSync = syncField.GetValue(main);
        var syncCalls = 0;
        syncField.SetValue(main, (Func<string, string, string, bool, CancellationToken, Task<SidebarGroupSyncResult>>)Sync);
        Task<SidebarGroupSyncResult> Sync(string profile, string source, string target, bool wait, CancellationToken _)
        {
            Check(profile == home && source == "old-current" && target == "healthy" && !wait
                && ReadAccount(home) == "healthy", "automatic switch copies only after verified credentials are committed");
            syncCalls++;
            return Task.FromResult(SidebarGroupSyncResult.Failed); // Group failures must not abort the account switch.
        }
        var refreshAll = typeof(MainWindow).GetMethod("RefreshAllAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task Refresh() => (Task)refreshAll.Invoke(main, null)!;
        void Usage(string profile, int used) => File.WriteAllText(Path.Combine(profile, ".quota-test-used-percent"), used.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var targets = new[] { ("expired-candidate", 100), ("healthy", 36), ("old-current", 0) }.Select(item =>
        {
            var record = new AccountRecord { Name = item.Item1 };
            var profile = store.CreateProfile(record.Id);
            WriteAuthentication(profile, item.Item1);
            File.WriteAllText(Path.Combine(profile, ".quota-test-scenario"), "switch-race");
            Usage(profile, item.Item2);
            var target = new AccountViewModel(record);
            accounts.Add(target);
            return target;
        }).ToArray();
        var attempts = 0;
        CodexRestartOutcome? blocked = CodexRestartOutcome.StillRunning;
        var differentLogin = false;
        Func<Func<CancellationToken, Task<string?>>?, Func<CancellationToken, Task>?, bool, CancellationToken, Task<CodexRestartOutcome>> restart =
            async (capture, commit, force, token) =>
            {
                Check(capture is not null && commit is not null && force, "verified exhaustion allows the tray timeout fallback");
                Check(ReadAccount(home) == "old-current", "credentials remain unchanged until the old desktop stops");
                attempts++;
                if (blocked is { } reason) return reason;
                await capture!(token);
                if (differentLogin) WriteAuthentication(home, "external-change");
                await commit!(token);
                Check(ReadAccount(home) == "healthy", "the best still-usable different account is committed before relaunch");
                Usage(home, 36);
                return CodexRestartOutcome.SessionRequested;
            };
        restartField.SetValue(main, restart);
        try
        {
            WriteAuthentication(home, "old-current");
            Usage(home, 100);
            await Refresh();
            Check(attempts == 0 && ReadAccount(home) == "old-current", "disabled auto-switch never changes authentication");
            settings.AutoSwitchOnExhaustion = true;
            Usage(home, 99);
            await Refresh();
            Check(attempts == 0, "low but nonzero current quota does not trigger");
            Usage(home, 100);
            Usage(store.ProfilePath(targets[1].Record.Id), 100);
            await Refresh();
            Check(attempts == 0 && ReadAccount(home) == "old-current", "no different account with usable quota leaves current authentication alone");
            Usage(store.ProfilePath(targets[1].Record.Id), 36);
            await Refresh();
            Check(attempts == 1 && ReadAccount(home) == "old-current", "a desktop that did not close leaves credentials intact");
            var banner = (Border)main.FindName("NoticeBorder");
            var notice = (TextBlock)main.FindName("Notice");
            Check(banner.IsVisible && notice.Text.Contains("system tray") && !notice.Text.Contains("terminal"), "A desktop timeout is not blamed on a CLI");
            var count = main.Inbox.Entries.Count;
            typeof(MainWindow).GetMethod("DismissNotice", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(main, [main, new RoutedEventArgs()]);
            await Refresh();
            Check(attempts == 1, "a failed restart is not retried immediately");
            Field("nextAutomaticRestart").SetValue(main, default(DateTimeOffset));
            await Refresh();
            Check(attempts == 2 && !banner.IsVisible && main.Inbox.Entries.Count == count,
                "a retry of the same failure does not resurrect a dismissed warning or duplicate its history");
            Field("nextAutomaticRestart").SetValue(main, default(DateTimeOffset));
            blocked = CodexRestartOutcome.OtherSessionDetected;
            await Refresh();
            Check(banner.IsVisible && notice.Text.Contains("terminal") && ReadAccount(home) == "old-current", "An independent session has a separate action");
            Usage(home, 80);
            await Refresh();
            Check(!banner.IsVisible && Field("automaticSwitchNotice").GetValue(main) is null, "Live quota recovery clears a failed switch during cooldown");
            Usage(home, 100);
            blocked = CodexRestartOutcome.Unavailable;
            await Refresh();
            Check(banner.IsVisible && notice.Text.Contains("Start menu") && !notice.Text.Contains("terminal"), "Missing launch registration has its own action");
            Field("nextAutomaticRestart").SetValue(main, default(DateTimeOffset));
            blocked = null;
            differentLogin = true;
            await Refresh();
            Check(attempts == 5 && ReadAccount(home) == "external-change", "do not overwrite a current account changed outside the widget");
            Field("nextAutomaticRestart").SetValue(main, default(DateTimeOffset));
            differentLogin = false;
            WriteAuthentication(home, "old-current");
            File.WriteAllText(Path.Combine(store.ProfilePath(targets[0].Record.Id), ".quota-test-used-once"), "5");
            await Refresh();
            Check(attempts == 6 && current.Snapshot?.AccountId == "healthy" && store.LoadCache("current")?.AccountId == "healthy",
                "revalidation skips a backup that ran out and publishes the verified replacement");
            Check(syncCalls == 1, "only the committed automatic switch attempts sidebar sync; a sync failure does not block relaunch");
            await Refresh();
            Check(attempts == 6 && Field("automaticSwitchNotice").GetValue(main) is null && banner.IsVisible && notice.Text.Contains("Project groups"),
                "successful switching clears only its own warning and does not retrigger");
            Console.WriteLine("PASS opt-in failover rechecks quota, preserves changed auth, and serializes restart and commit");
            await CheckAutomaticContinuation(main, settings, targets[1], current, Refresh);
        }
        finally
        {
            restartField.SetValue(main, originalRestart);
            syncField.SetValue(main, originalSync);
            settings.AutoSwitchOnExhaustion = false;
            foreach (var target in targets) { accounts.Remove(target); store.DeleteProfile(target.Record.Id); }
        }
    }

    private static async Task CheckAutomaticContinuation(MainWindow main, WidgetSettings settings, AccountViewModel backup,
        AccountViewModel current, Func<Task> refresh)
    {
        var home = AccountSwitcher.CurrentHome;
        var saved = new[] { "restartCodex", "queueFrenzy", "openThread", "frenzyActivityReader" }.ToDictionary(key => key, key => Field(key).GetValue(main));
        var now = DateTimeOffset.UtcNow;
        var blocked = new CodexObservedTurn(Guid.NewGuid().ToString(), "blocked", now.AddMinutes(-4), now, CodexActivityKind.Error, true) { IsDesktop = true };
        var goal = blocked with { ThreadId = Guid.NewGuid().ToString(), Kind = CodexActivityKind.Working, QuotaBlocked = false };
        var terminal = goal with { ThreadId = Guid.NewGuid().ToString(), IsDesktop = false };
        var snapshot = new CodexActivitySnapshot(CodexActivityKind.Error)
        {
            RestartThreadId = terminal.ThreadId,
            QuotaBlockedThreadId = blocked.ThreadId,
            Turns = [goal, blocked, terminal, blocked with { ThreadId = Guid.NewGuid().ToString(), WaitingForInput = true }],
            FrenzyGoals = new Dictionary<string, string> { [goal.ThreadId] = "existing-goal" }
        };
        var events = new List<string>();
        var wakes = new List<string>();
        // Simulate a window closing into the tray: this isolated process has no window and stays alive on stdin.
        using var tray = Process.Start(new ProcessStartInfo(settings.CodexPath!, "--fake normal")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true })!;
        try
        {
            WriteAuthentication(home, "old-current");
            SetQuota(home, 100, now);
            settings.ResumeAfterAutoSwitch = true;
            Field("frenzyActivityReader").SetValue(main, (Func<CancellationToken, Task<CodexActivitySnapshot>>)(_ =>
            {
                Check(!tray.HasExited && ReadAccount(home) == "old-current", "capture work while the old desktop owns it");
                events.Add("capture");
                return Task.FromResult(snapshot);
            }));
            Field("restartCodex").SetValue(main, (Func<Func<CancellationToken, Task<string?>>?, Func<CancellationToken, Task>?, bool, CancellationToken, Task<CodexRestartOutcome>>)Restart);
            Field("queueFrenzy").SetValue(main, (Func<string, string, IReadOnlyList<FrenzyChat>, DateTimeOffset, Func<UsageSnapshot, bool>, CancellationToken, Task<FrenzyDelivery>>)Queue);
            Field("openThread").SetValue(main, (Action<Uri>)(uri => { events.Add("wake"); wakes.Add(uri.Segments.Last()); }));
            await refresh();
            Check(events.SequenceEqual(["capture", "close", "queue", "launch", "wake", "wake"])
                && wakes.Count == 2 && wakes.ToHashSet().SetEquals([blocked.ThreadId, goal.ThreadId])
                && current.Snapshot?.AccountId == "healthy" && !current.AwaitingRestart && !main.FrenzyStatus.Visible,
                "ordinary exhaustion switches, restarts and wakes only eligible desktop work without enabling Frenzy");
            Console.WriteLine("PASS a tray-resident desktop exits on timeout, switches accounts and resumes the blocked chat and active goal");
        }
        finally
        {
            tray.StandardInput.Close();
            if (!tray.HasExited) tray.Kill();
            settings.ResumeAfterAutoSwitch = false;
            foreach (var pair in saved) Field(pair.Key).SetValue(main, pair.Value);
            ((System.Collections.IDictionary)Field("frenzyAwaiting").GetValue(main)!).Clear();
        }

        Task<CodexRestartOutcome> Restart(Func<CancellationToken, Task<string?>>? capture, Func<CancellationToken, Task>? commit,
            bool force, CancellationToken token) => CodexDesktopRestart.RestartPreparedAsync(capture, () =>
            {
                events.Add("close");
                return CodexDesktopRestart.CloseAsync([tray], force, token);
            }, commit, link =>
            {
                Check(link == CodexThreadLink.Create(blocked.ThreadId) && ReadAccount(home) == "healthy", "launch the original chat under the replacement login");
                events.Add("launch");
                SetQuota(home, 36, now);
                return Task.FromResult(CodexRestartOutcome.SessionRequested);
            }, token);
        Task<FrenzyDelivery> Queue(string cli, string identity, IReadOnlyList<FrenzyChat> work, DateTimeOffset cutoff,
            Func<UsageSnapshot, bool> canStart, CancellationToken token)
        {
            Check(tray.HasExited && identity == "healthy" && ReadAccount(home) == identity && canStart(backup.Snapshot!)
                && work.Count == 2 && work.All(chat => chat.InterruptedAt == cutoff)
                && work.Single(chat => chat.ThreadId == goal.ThreadId).GoalId == "existing-goal", "prepare work only after exit and commit");
            settings.ResumeAfterAutoSwitch = false;
            Check(!canStart(backup.Snapshot!), "revoking task transfer during verification prevents submission");
            settings.ResumeAfterAutoSwitch = true;
            events.Add("queue");
            return Task.FromResult(new FrenzyDelivery(work.Select(chat => chat.ThreadId).ToArray(), []));
        }
    }

    private static async Task CheckEarlyDialogClose(MainWindow main, AccountStore store, ObservableCollection<AccountViewModel> accounts,
        ObservableCollection<AccountGroupViewModel> groups, AccountViewModel current)
    {
        var home = AccountSwitcher.CurrentHome;
        WriteAuthentication(home, "old-current");
        File.WriteAllText(Path.Combine(home, ".quota-test-scenario"), "switch-race");
        current.SetSnapshot(new() { Email = "old-current@example.com", AccountId = "old-current" });
        var targets = new[] { "new-current", "later-current" }.Select(identity =>
        {
            var record = new AccountRecord { Name = identity };
            var profile = store.CreateProfile(record.Id); WriteAuthentication(profile, identity);
            File.WriteAllText(Path.Combine(profile, ".quota-test-scenario"), "switch-race");
            var target = new AccountViewModel(record); target.SetSnapshot(new() { Email = identity + "@example.com", AccountId = identity });
            accounts.Add(target); return target;
        }).ToArray();
        var switchAccount = typeof(MainWindow).GetMethod("SwitchAccountClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var restartField = Field("restartCodex");
        var originalRestart = restartField.GetValue(main);
        var syncField = Field("syncSidebarGroups");
        var originalSync = syncField.GetValue(main);
        var syncCalls = new List<(string Source, string Target, bool Wait)>();
        syncField.SetValue(main, (Func<string, string, string, bool, CancellationToken, Task<SidebarGroupSyncResult>>)Sync);
        Task<SidebarGroupSyncResult> Sync(string profile, string source, string target, bool wait, CancellationToken _)
        {
            Check(profile == home && ReadAccount(home) == target, "sidebar sync uses the source and committed destination identities from this switch");
            syncCalls.Add((source, target, wait));
            return Task.FromResult(SidebarGroupSyncResult.Applied);
        }
        var manualRestarted = false;
        Func<Func<CancellationToken, Task<string?>>?, Func<CancellationToken, Task>?, bool, CancellationToken, Task<CodexRestartOutcome>> restart =
            async (capture, beforeLaunch, force, token) =>
            {
                Check(capture is not null && beforeLaunch is not null && force, "manual restart requests session capture and prelaunch sidebar sync");
                Check(ReadAccount(home) == "later-current", "manual restart uses the already committed authentication");
                await beforeLaunch!(token);
                Check(current.Snapshot?.AccountId == "old-current", "the desktop has not reopened yet");
                manualRestarted = true;
                return CodexRestartOutcome.SessionRequested;
            };
        restartField.SetValue(main, restart);
        try
        {
            foreach (var target in targets)
            {
                var second = ReferenceEquals(target, targets[1]);
                var observation = ObserveDialogAsync(second);
                switchAccount.Invoke(main, [new Button { Tag = groups.Single(group => group.Sources.Contains(target)) }, new RoutedEventArgs()]);
                await observation;
            }
            await WaitFor(() => !current.IsRefreshing, "post-restart verification completes");
            Check(current.Snapshot?.AccountId == "later-current" && !current.HasError && store.LoadCache("current")?.AccountId == "later-current",
                "a second switch cannot be overwritten by verification from the first switch");
            Check(manualRestarted, "Restart now uses the shared session recovery path");
            Check(syncCalls.SequenceEqual([("old-current", "new-current", true), ("old-current", "later-current", false)]),
                "deferred and immediate restarts each sync their corresponding sidebar before the target loads");
            Console.WriteLine("PASS deferred manual switching preserves verification ordering; Restart now requests session recovery");
        }
        finally
        {
            restartField.SetValue(main, originalRestart);
            syncField.SetValue(main, originalSync);
            await Task.WhenAll(((Dictionary<AccountViewModel, Task>)Field("accountRefreshes").GetValue(main)!).Values.ToArray());
            foreach (var target in targets) { accounts.Remove(target); store.DeleteProfile(target.Record.Id); }
        }

        async Task ObserveDialogAsync(bool second)
        {
            Window? dialog = null;
            try
            {
                await WaitFor(() => Application.Current.Windows.OfType<Window>().Any(window => window.Title == L.T("正在切换") || window.Title == L.F("等待重启", "Restart pending")), "switch dialog opens");
                dialog = Application.Current.Windows.OfType<Window>().Single(window => window.Title == L.T("正在切换") || window.Title == L.F("等待重启", "Restart pending"));
                await WaitFor(() => dialog.Title == L.F("等待重启", "Restart pending"), "new authentication is saved");
                Check(!current.IsRefreshing && current.Snapshot?.AccountId == "old-current", "neither saved account replaces the running one before restart");
                Descendants<Button>(dialog).Single(button => Equals(button.Content, L.T(second ? "立即重启" : "稍后重启"))).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally
            {
                if (dialog is not null && dialog.Title == L.F("等待重启", "Restart pending")) dialog.Close();
            }
        }
    }

    public static void WriteAuthentication(string profile, string account)
        => File.WriteAllText(Path.Combine(profile, "auth.json"), JsonSerializer.Serialize(new
        {
            auth_mode = "chatgpt", tokens = new { account_id = account, id_token = "fixture-id", access_token = "fixture-access", refresh_token = "fixture-refresh" }
        }));
    private static string? ReadAccount(string home)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(home, "auth.json")));
        return document.RootElement.GetProperty("tokens").Str("account_id");
    }
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static async Task WaitFor(Func<bool> ready, string message)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(6);
        while (!ready() && DateTimeOffset.UtcNow < deadline) await Task.Delay(25);
        Check(ready(), message);
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
