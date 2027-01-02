using System.Diagnostics;
using System.Text.Json;
using Quota.Core;

internal static class AccountFailoverRegression
{
    internal static void CheckQuota()
    {
        var now = DateTimeOffset.UtcNow;
        var freshness = TimeSpan.FromMinutes(6);
        UsageSnapshot Sample(string id, double used, string limit = "codex", DateTimeOffset? reset = null)
            => new()
            {
                AccountId = id, Email = id + "@example.com", FetchedAt = now,
                Buckets = [new() { LimitId = limit, Windows = [new() { UsedPercent = used, ResetsAt = (reset ?? now.AddHours(1)).ToUnixTimeSeconds() }] }]
            };
        var exhausted = Sample("active", 100);
        Check(QuotaFailover.IsExhausted(exhausted, now, freshness), "100% included usage triggers failover");
        Check(!QuotaFailover.IsExhausted(Sample("active", 99), now, freshness), "low quota does not trigger");
        Check(!QuotaFailover.IsExhausted(Sample("active", 100, "model-specific"), now, freshness), "a model-specific limit does not trigger");
        Check(!QuotaFailover.IsExhausted(Sample("active", 100, reset: now), now, freshness), "a window whose reset passed is not actionable");
        var backup = Sample("backup", 20);
        backup.Buckets[0].Windows.Add(new() { UsedPercent = 40 });
        backup.Buckets.Add(Sample("backup", 100, "model-specific").Buckets.Single());
        Check(QuotaFailover.Available(exhausted, backup, now, freshness) == 60, "rank by the smallest included headroom");
        Check(QuotaFailover.Available(exhausted, Sample("active", 0), now, freshness) is null, "do not switch to another source of the same account");
        Check(QuotaFailover.Available(exhausted, Sample("backup", 100), now, freshness) is null, "exhausted backup is ineligible");
        Check(QuotaFailover.Available(exhausted, Sample("backup", 50, reset: now), now, freshness) is null, "expired backup readings cannot prove headroom");
        Check(QuotaFailover.Available(exhausted, Sample("backup", 10, "other"), now, freshness) is null, "missing included windows cannot prove quota");
        backup.OrdinaryUsageAllowed = false;
        Check(QuotaFailover.Available(exhausted, backup, now, freshness) is null, "an explicit quota block makes the backup ineligible");
        backup.OrdinaryUsageAllowed = true;
        Check(QuotaFailover.Available(exhausted, backup, now.AddMinutes(7), freshness) is null, "stale snapshots are ineligible");
    }

    internal static async Task CheckRestart(string root)
    {
        var home = Path.Combine(root, "restart-capture-home");
        var sessions = Directory.CreateDirectory(Path.Combine(home, "sessions")).FullName;
        var archive = Directory.CreateDirectory(Path.Combine(home, "archived_sessions")).FullName;
        var now = DateTimeOffset.UtcNow;
        var start = now.AddHours(-1);
        string Rollout(string id) => Path.Combine(sessions, $"rollout-{id}.jsonl");
        string Event(DateTimeOffset timestamp, object payload) => JsonSerializer.Serialize(new { timestamp, type = "event_msg", payload });
        string Session(DateTimeOffset time, string? source = null, string? parent = null)
        {
            var id = Guid.NewGuid().ToString("D");
            File.WriteAllLines(Rollout(id), [
                JsonSerializer.Serialize(new { timestamp = time, type = "session_meta", payload = new { id, thread_source = source, attached_thread = parent is not null, forked_from_id = parent } }),
                Event(time, new { type = "task_started", turn_id = "turn" })
            ]);
            return id;
        }
        var oldQuotaError = Session(now.AddMinutes(-45));
        File.AppendAllLines(Rollout(oldQuotaError), [Event(now.AddMinutes(-44), new { type = "error", codex_error_info = "usageLimitExceeded" })]);
        var quotaError = Session(now.AddSeconds(-25));
        File.AppendAllLines(Rollout(quotaError), [
            Event(now.AddSeconds(-24), new { type = "error", codex_error_info = "usageLimitExceeded" }),
            Event(now.AddSeconds(-23), new { type = "task_complete", turn_id = "turn" })
        ]);
        var otherError = Session(now.AddSeconds(-20));
        File.AppendAllLines(Rollout(otherError), [Event(now.AddSeconds(-19), new { type = "error", codex_error_info = "contextWindowExceeded" })]);
        var older = Session(now.AddSeconds(-18));
        var latest = Session(now.AddSeconds(-14));
        var archived = Session(now.AddSeconds(-12));
        File.Copy(Rollout(archived), Path.Combine(archive, $"rollout-{archived}.jsonl"));
        _ = Session(now.AddSeconds(-10), source: "guardian_review");
        _ = Session(now.AddSeconds(-9), parent: latest);
        var journal = new AccountStore(Path.Combine(root, "restart-capture-state"));
        var monitor = new CodexActivityMonitor(home, journal);
        var order = new List<string>();
        Task<string?> Capture(CancellationToken _) { order.Add("capture"); return Task.FromResult(monitor.ReadSince(start).RestartThreadId); }
        Task<bool> Close() { order.Add("close"); return Task.FromResult(true); }
        Task Commit(CancellationToken _) { order.Add("commit"); return Task.CompletedTask; }
        Task<CodexRestartOutcome> Launch(Uri? link)
        {
            order.Add("launch");
            Check(link?.AbsoluteUri == "codex://threads/" + latest, "launch the latest visible running chat by ID");
            return Task.FromResult(CodexRestartOutcome.SessionRequested);
        }
        var outcome = await CodexDesktopRestart.RestartPreparedAsync(Capture, Close, Commit, Launch, CancellationToken.None);
        Check(outcome == CodexRestartOutcome.SessionRequested && order.SequenceEqual(["capture", "close", "commit", "launch"]),
            "capture the chat before stopping and commit before relaunch");
        order.Clear();
        outcome = await CodexDesktopRestart.RestartPreparedAsync(Capture, () => Task.FromResult(false), Commit, Launch, CancellationToken.None, () => false);
        Check(outcome == CodexRestartOutcome.StillRunning && order.SequenceEqual(["capture"]), "no credentials change and no launch when the desktop stays running");
        order.Clear();
        outcome = await CodexDesktopRestart.RestartPreparedAsync(Capture, () => Task.FromResult(false), Commit, link =>
        {
            Check(link is null, "never hand a chat to the exhausted login on a failed shutdown");
            order.Add("restore");
            return Task.FromResult(CodexRestartOutcome.Restarted);
        }, CancellationToken.None, () => true);
        Check(outcome == CodexRestartOutcome.StillRunning && order.SequenceEqual(["capture", "restore"]),
            "a failed switch restores a tray-hidden window without changing credentials or reporting a successful restart");
        order.Clear();
        if (OperatingSystem.IsWindows())
        {
            var profile = Directory.CreateDirectory(Path.Combine(root, "desktop-profile")).FullName;
            var history = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "Default")).FullName, "History");
            var legacy = Path.Combine(profile, "other");
            CodexProfileCheck Inspect() => CodexDesktopProfile.InspectClosed(profile, legacy);
            Check(Inspect() == CodexProfileCheck.Unknown, "first launch must not prompt repair");
            var prefs = Path.Combine(profile, "Default", "Preferences");
            File.WriteAllText(prefs, "{");
            Check(Inspect() == CodexProfileCheck.Unknown, "a file being written is inconclusive");
            File.SetLastWriteTimeUtc(prefs, DateTime.UtcNow.AddMinutes(-1));
            Check(Inspect() == CodexProfileCheck.InvalidPreferences, "invalid preferences are distinct from read errors");
            using (File.Open(prefs, FileMode.Open, FileAccess.Read, FileShare.None))
                Check(Inspect() == CodexProfileCheck.Unknown, "a sharing conflict is not corruption");
            File.WriteAllText(prefs, "{}");
            File.SetLastWriteTimeUtc(prefs, DateTime.UtcNow.AddMinutes(-1));
            Check(Inspect() == CodexProfileCheck.Ready, "a valid, stable preferences object should pass");
            Check(await CodexDesktopProfile.WaitForReleaseAsync(profile, TimeSpan.Zero) && !File.Exists(history),
                "a missing database does not block first launch or get created by the probe");
            using (var db = new SessionDatabaseFixture(history))
                db.Execute("DROP TABLE threads; PRAGMA journal_mode=DELETE; VACUUM");
            Check(!CodexDesktopProfile.HasHistorySchema(profile), "an empty SQLite page is not a rebuilt history database");
            File.SetLastWriteTimeUtc(history, DateTime.UtcNow.AddMinutes(-1));
            Check(Inspect() == CodexProfileCheck.InvalidDatabase, "an existing empty database should be diagnosed");
            using (var db = new SessionDatabaseFixture(history)) db.Execute("CREATE TABLE urls (id INTEGER)");
            Check(CodexDesktopProfile.HasHistorySchema(profile), "read the initialized schema header without querying browser data");
            var original = File.ReadAllBytes(history);
            Task<CodexRestartOutcome> pending;
            using (File.Open(history, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                outcome = await CodexDesktopRestart.RestartPreparedAsync(Capture, Close, Commit, Launch, default,
                    profileAvailable: () => CodexDesktopProfile.WaitForReleaseAsync(profile, TimeSpan.Zero));
                Check(outcome == CodexRestartOutcome.ProfileBusy && order.SequenceEqual(["capture", "close"]),
                    "a locked History must not trigger a new desktop or commit credentials");
                order.Clear();
                pending = CodexDesktopRestart.RestartPreparedAsync(Capture, Close, Commit, Launch, default,
                    profileAvailable: () => CodexDesktopProfile.WaitForReleaseAsync(profile, TimeSpan.FromSeconds(3)));
                Check(!pending.IsCompleted && order.SequenceEqual(["capture", "close"]), "wait for a late file owner");
            }
            Check(await pending == CodexRestartOutcome.SessionRequested && order.SequenceEqual(["capture", "close", "commit", "launch"])
                && File.ReadAllBytes(history).SequenceEqual(original), "resume once after release and preserve the database");
            order.Clear();

            // A file can be free on shutdown and become busy while sidebar sync or
            // work preparation is running. A second launch here causes a profile error.
            var historyJournal = history + "-journal";
            var journalBytes = new byte[8720];
            journalBytes[14] = 7;
            File.WriteAllBytes(historyJournal, journalBytes);
            FileStream? lateOwner = null;
            try
            {
                outcome = await CodexDesktopRestart.RestartPreparedAsync(Capture, Close, token =>
                {
                    lateOwner = File.Open(historyJournal, FileMode.Open, FileAccess.Read, FileShare.None);
                    return Commit(token);
                }, Launch, default, profileAvailable: () => CodexDesktopProfile.WaitForReleaseAsync(profile, TimeSpan.Zero));
                Check(outcome == CodexRestartOutcome.ProfileBusy && order.SequenceEqual(["capture", "close", "commit"]),
                    "a late journal lock blocks launch without retrying a completed commit");
            }
            finally { lateOwner?.Dispose(); }
            Check(File.ReadAllBytes(historyJournal).SequenceEqual(journalBytes), "never discard a rollback journal");
            order.Clear();

            var probes = 0;
            var partition = Directory.CreateDirectory(Path.Combine(profile, "Default", "Partitions", "codex-browser-app"));
            var favicons = Path.Combine(partition.FullName, "Favicons");
            File.WriteAllText(favicons, "untouched");
            var ready = CodexDesktopProfile.WaitForReleaseAsync(profile, TimeSpan.FromSeconds(4),
                quietFor: TimeSpan.FromMilliseconds(300), desktopRunning: () => { probes++; return false; });
            Check(!ready.IsCompleted, "one free sample cannot start the desktop");
            using (File.Open(favicons, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await Task.Delay(500);
                Check(probes > 1 && !ready.IsCompleted, "a late partition lock interrupts the quiet interval");
            }
            var released = Stopwatch.StartNew();
            Check(await ready && released.ElapsedMilliseconds >= 290, "wait for a new quiet interval after the last lock");
            Check(!await CodexDesktopProfile.WaitForReleaseAsync(profile, TimeSpan.Zero, desktopRunning: () => true),
                "a replacement desktop owns startup even before it starts opening files");
        }
        try
        {
            await CodexDesktopRestart.RestartPreparedAsync(Capture, Close, _ => throw new IOException("test commit failure"), Launch, CancellationToken.None);
            throw new InvalidOperationException("commit failure must propagate");
        }
        catch (IOException) { Check(order.SequenceEqual(["capture", "close", "launch"]), "the old desktop relaunches if writing credentials fails"); }
        await CheckDesktopActivation(CodexThreadLink.Create(latest)!);
        if (OperatingSystem.IsWindows())
        {
            Process Fixture(string args = "--fake normal") => Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true })!;
            using (var stalled = Fixture("--native-quit-window hang"))
            using (var warning = Fixture("--native-quit-window preferences"))
            {
                try
                {
                    foreach (var fixture in new[] { stalled, warning })
                        Check(await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) == "ready",
                            "diagnostics fixtures created");
                    var clock = new LaunchClock();
                    var observer = new CodexProfileDiagnostics(clock);
                    CodexProfileCheck Probe(Process app, long second)
                    {
                        clock.Seconds = second;
                        var owners = new HashSet<int> { app.Id };
                        var sample = CodexNativeQuit.InspectWindows(owners);
                        return observer.Observe(owners, sample.Owner, sample.State);
                    }
                    Check(Probe(stalled, 0) == CodexProfileCheck.InUse && Probe(stalled, 2) == CodexProfileCheck.InUse
                        && Probe(stalled, 6) == CodexProfileCheck.Unresponsive, "only sustained timeouts on a visible main window indicate a hang");
                    stalled.StandardInput.Close();
                    await Task.Delay(150);
                    Check(Probe(stalled, 8) == CodexProfileCheck.InUse, "the same window can recover without a restart");
                    Check(Probe(warning, 9) == CodexProfileCheck.PreferencesUnreadable
                        && observer.Observe([warning.Id], 0, CodexProfileCheck.InUse) == CodexProfileCheck.PreferencesUnreadable
                        && observer.Observe([], 0, CodexProfileCheck.Unknown) == CodexProfileCheck.PreferencesUnreadable
                        && Probe(stalled, 10) == CodexProfileCheck.InUse, "preference warning is scoped to this launch and survives dismissal");
                    Check(!CodexNativeQuit.IsProfileErrorTitle("Open") && !CodexNativeQuit.IsPreferencesError("打开您的个人资料时出了点问题。")
                        && CodexNativeQuit.IsPreferencesError("Your preferences can not be read."), "do not conflate other dialogs with unreadable preferences");
                }
                finally
                {
                    if (!stalled.HasExited) stalled.Kill();
                    if (!warning.HasExited) warning.Kill();
                }
            }
            using var hidden = Fixture("--native-quit-window");
            using var unrelated = Fixture("--native-quit-window");
            using var reopening = Fixture("--native-quit-window");
            try
            {
                foreach (var fixture in new[] { hidden, unrelated, reopening })
                    Check(await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) == "ready",
                        "isolated tray fixture created its window");
                using var cancelled = new CancellationTokenSource();
                var passive = CodexDesktopRestart.WaitForUserExitAsync([hidden], [], cancelled.Token);
                await Task.Delay(200);
                Check(!passive.IsCompleted && !hidden.HasExited, "waiting must not send Ctrl+Q or close the window");
                cancelled.Cancel();
                try { await passive; throw new Exception("expected cancelled wait"); }
                catch (OperationCanceledException) { Check(!hidden.HasExited, "cancelling the wait leaves the desktop alone"); }
                var startup = new CodexNativeQuit.StartupWindow();
                Check(CodexNativeQuit.VisibleWindow([reopening.Id]) == DesktopWindow.Missing
                    && CodexNativeQuit.VisibleWindow([reopening.Id], startup) == DesktopWindow.Starting,
                    "a hidden browser is not yet a usable window, and a passive check does not show it");
                var shown = await CodexDesktopRestart.WaitForStableWindowAsync(
                    () => CodexNativeQuit.VisibleWindow([reopening.Id], startup), TimeSpan.FromMilliseconds(150))
                    .WaitAsync(TimeSpan.FromSeconds(8));
                Check(shown == DesktopWindow.Ready && CodexNativeQuit.VisibleWindow([unrelated.Id]) == DesktopWindow.Missing,
                    "show only the target window and wait for actual visibility, without activating another process");
                reopening.Kill();
                order.Clear();
                outcome = await CodexDesktopRestart.RestartPreparedAsync(Capture,
                    () => CodexDesktopRestart.CloseAsync([hidden], allowForce: false, CancellationToken.None),
                    token =>
                    {
                        Check(hidden.HasExited && hidden.ExitCode == 0 && !unrelated.HasExited,
                            "only the captured hidden desktop receives Ctrl+Q, and exits normally before commit");
                        return Commit(token);
                    },
                    Launch, CancellationToken.None);
                Check(outcome == CodexRestartOutcome.SessionRequested && order.SequenceEqual(["capture", "commit", "launch"]),
                    "native Quit alone can complete a tray-resident restart without permission to force close");
            }
            finally
            {
                if (!hidden.HasExited) hidden.Kill();
                if (!reopening.HasExited) reopening.Kill();
                if (!unrelated.HasExited) unrelated.Kill();
            }

            // These fixtures have no window and stay alive reading stdin.
            using (var desktop = Fixture())
            using (var server = Fixture())
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                var passive = CodexDesktopRestart.WaitForUserExitAsync([desktop], [server], deadline.Token);
                desktop.StandardInput.Close();
                await desktop.WaitForExitAsync(deadline.Token);
                Check(!passive.IsCompleted && !server.HasExited, "the app server still owns the user-requested restart");
                server.StandardInput.Close();
                await passive;
                Check(server.HasExited, "the user can quit normally before the clean restart");
            }
            using var window = Fixture();
            using var stubborn = Fixture();
            using var cli = Fixture();
            try
            {
                order.Clear();
                outcome = await CodexDesktopRestart.RestartPreparedAsync(Capture,
                    () => CodexDesktopRestart.CloseAsync([window], allowForce: true, CancellationToken.None, [stubborn]),
                    token =>
                    {
                        Check(window.HasExited && stubborn.HasExited && !cli.HasExited,
                            "the desktop and surviving thread owner must exit before commit; independent CLI stays open");
                        return Commit(token);
                    },
                    Launch, CancellationToken.None);
                Check(outcome == CodexRestartOutcome.SessionRequested && order.SequenceEqual(["capture", "commit", "launch"]),
                    "only a failed native exit needs the forced shutdown path");
            }
            finally { window.StandardInput.Close(); stubborn.StandardInput.Close(); cli.StandardInput.Close(); }
        }
        foreach (var id in new[] { older, latest }) File.AppendAllLines(Rollout(id), [Event(now.AddSeconds(-1), new { type = "task_complete", turn_id = "turn" })]);
        var afterCompletion = monitor.ReadSince(start);
        Check(afterCompletion.RestartThreadId is null && afterCompletion.QuotaBlockedThreadId == quotaError, "a recent explicitly quota-blocked chat is the fallback");
        Check(afterCompletion.Turns.Single(t => t.ThreadId == quotaError) is { Kind: CodexActivityKind.Error, QuotaBlocked: true },
            "an empty task_complete after a quota error leaves the blocked turn available to Frenzy");
        File.AppendAllLines(Rollout(quotaError), [Event(now, new { type = "turn_aborted", turn_id = "turn" })]);
        var afterAbort = monitor.ReadSince(start);
        Check(afterAbort.RestartThreadId is null && afterAbort.QuotaBlockedThreadId is null, "do not reopen old errors, archived sessions, or internal workers");
    }

    private static async Task CheckDesktopActivation(Uri session)
    {
        var events = new List<string>();
        Task Activate() { events.Add("activate"); return Task.CompletedTask; }
        void Open(Uri uri) { Check(uri == session, "request the captured chat"); events.Add("chat"); }
        var visible = new TaskCompletionSource<DesktopWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launch = CodexDesktopRestart.LaunchAsync(session, Activate, () => visible.Task, Open);
        Check(events.SequenceEqual(["activate"]) && !launch.IsCompleted, "a background process alone must not signal restart or open the chat");
        visible.SetResult(CodexDesktopRestart.ClassifyWindow("Chrome_WidgetWin_1"));
        Check(await launch == CodexRestartOutcome.SessionRequested && events.SequenceEqual(["activate", "chat"]),
            "open the original chat once the window is visible");

        events.Clear();
        var clock = new LaunchClock();
        var times = new Queue<int>([0, 11, 22, 23, 24]);
        var cold = await CodexDesktopRestart.LaunchAsync(session, Activate, () =>
            CodexDesktopRestart.WaitForStableWindowAsync(() =>
            {
                clock.Seconds = times.Dequeue();
                return clock.Seconds < 23 ? DesktopWindow.Starting : DesktopWindow.Ready;
            }, TimeSpan.FromSeconds(1), clock), Open);
        Check(cold == CodexRestartOutcome.SessionRequested && times.Count == 0 && events.SequenceEqual(["activate", "chat"]),
            "a 23-second cold start must not trigger a second activation or lose the chat");

        events.Clear();
        var stalled = await CodexDesktopRestart.LaunchAsync(session, Activate, () =>
            CodexDesktopRestart.WaitForStableWindowAsync(() => { clock.Seconds += 40; return DesktopWindow.Starting; },
                TimeSpan.FromSeconds(1), clock), Open);
        Check(stalled == CodexRestartOutcome.WindowNotShown && events.SequenceEqual(["activate", "activate"]),
            "a persistent background host is not a successful restart and receives no chat");

        events.Clear();
        var windows = new Queue<DesktopWindow>([DesktopWindow.Missing, DesktopWindow.Ready]);
        var outcome = await CodexDesktopRestart.LaunchAsync(session, Activate, () => Task.FromResult(windows.Dequeue()), Open);
        Check(outcome == CodexRestartOutcome.SessionRequested && events.SequenceEqual(["activate", "activate", "chat"]),
            "retry a windowless activation without duplicating the chat request");

        events.Clear();
        outcome = await CodexDesktopRestart.LaunchAsync(session, Activate,
            () => Task.FromResult(CodexDesktopRestart.ClassifyWindow("#32770")), Open);
        Check(outcome == CodexRestartOutcome.StartupDialog && events.SequenceEqual(["activate"]),
            "a profile warning is not a desktop window, and must not start another instance or receive the chat");
        events.Clear();
        outcome = await CodexDesktopRestart.LaunchAsync(null, Activate, () => Task.FromResult(DesktopWindow.Ready), Open);
        Check(outcome == CodexRestartOutcome.Restarted && events.SequenceEqual(["activate"]), "restart without a chat");
        outcome = await CodexDesktopRestart.LaunchAsync(session, Activate, () => Task.FromResult(DesktopWindow.Ready), _ => throw new System.ComponentModel.Win32Exception());
        Check(outcome == CodexRestartOutcome.SessionUnavailable && events.SequenceEqual(["activate", "activate"]),
            "a missing protocol handler leaves the visible desktop running");

        events.Clear();
        try { await CodexDesktopRestart.LaunchAsync(session, Activate, () => Task.FromResult(DesktopWindow.Missing), Open); }
        catch (InvalidOperationException)
        {
            Check(events.SequenceEqual(["activate", "activate"]), "bound retries and do not send a chat to a windowless host");
            return;
        }
        throw new Exception("A windowless host must not be reported as restarted.");
    }

    private sealed class LaunchClock : TimeProvider
    {
        internal long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
