using Quota.Core;

internal static class QuotaRecoveryRegression
{
    private static readonly DateTimeOffset Due = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private const int Short = 300, Week = 10080;

    internal static Task IdleWeeks()
    {
        UsageSnapshot Full(int at, int? end = null, bool allowed = true, string id = "account")
            => Usage(at, [Window(Week, 0, end ?? Week * 60 + at - 2)], allowed, id);
        var tracker = new QuotaRecovery();
        QuotaRecovery.IdleWeek? Observe(UsageSnapshot snapshot, bool dispatch = false)
        {
            tracker.Observe(snapshot, false, false, true);
            return tracker.WaitingWeek(snapshot, dispatch);
        }

        Check(Observe(Full(0)) is null && Observe(Full(1)) is null, "One full reading or a mirror is insufficient");
        Check(Observe(Full(30, id: "other")) is null, "Require the same account");
        Check(Observe(Full(60, Week * 60 - 2)) is null, "A fixed reset within the 6d23h display interval is already running");
        Check(Observe(Full(120)) is null, "A jump to another deadline needs confirmation");
        var blocked = Full(180, allowed: false);
        Check(Observe(blocked) is not null && tracker.WaitingWeek(blocked, true) is null,
            "An idle week is visible even with automation off, but blocked accounts cannot send");
        var ready = Full(240);
        var week = Observe(ready, true)!;
        Check(week is not null && week.CanStart(Full(242)) && !week.CanStart(Full(242, id: "other"))
            && !week.CanStart(Usage(242, [Window(Week, 1, Week * 60 + 240)]))
            && !week.CanStart(Full(260, Week * 60 + 238)) && !week.CanStart(Full(242, allowed: false)),
            "Recheck identity, unused rolling deadline and capacity before sending");
        tracker.MarkIdleWeekAttempted(week!, QuotaPrimerOutcome.Skipped);
        Check(tracker.WaitingWeek(ready, true) is not null, "A skipped turn does not count as a send");
        tracker.MarkIdleWeekAttempted(week!, QuotaPrimerOutcome.Completed);
        Check(Observe(Full(242)) is null, "A completed turn clears the warning even if usage rounds to zero");
        Check(Observe(Full(300), true) is null, "A moving estimate cannot replay the prompt");
        Check(Observe(Full(360, Week * 60 + 298)) is null, "Stop warning when the reset time becomes fixed even at 0% used");
        Check(Observe(Usage(400, [Window(Week, 2, Week * 60 + 298)])) is null
            && Observe(Full(600)) is null && Observe(Full(660), true) is not null, "A subsequent reset can start again");

        tracker = new();
        tracker.Observe(Usage(-60, [Window(Week, 91)]), true, true, true);
        var existing = tracker.Observe(Full(0), true, true, true)!;
        tracker.Finished(existing);
        Check(Observe(Full(60), true) is null, "Do not repeat the other reset automations' prompt");
        Check(Observe(Usage(120, [Window(Short, 0, Short * 60 + 120)]), true) is null,
            "A missing weekly window cannot start a chat");
        return Task.CompletedTask;
    }

    internal static Task ScheduledResets()
    {
        foreach (var minutes in new[] { Short, Week })
        {
            var tracker = new QuotaRecovery();
            var before = Usage(-60, [Window(minutes, 100)]);
            var stale = Usage(20, [Window(minutes, 100)], allowed: false);
            var renewed = Usage(50, [Window(minutes, 0, minutes * 60 + 30)]);
            Check(tracker.Observe(stale, false, true, true) is null, "An expired startup reading alone is not a detected reset");
            tracker = new();
            Check(tracker.Observe(before, false, true, true) is null, "Do not send before the scheduled time");
            Check(tracker.Observe(Usage(10, [Window(minutes, 100)], account: "other"), false, true, true) is null,
                "Never combine readings from different accounts");
            var attempt = tracker.Observe(stale, false, true, true)!;
            Check(attempt is { IncludesScheduled: true, IncludesWeekly: false } && attempt.CanSend(stale, false, true)
                && attempt.CanSend(renewed, false, true), "A scheduled refresh proceeds independently, even if the expired window still reports exhausted");
            Check(!attempt.CanSend(stale, true, false)
                && !attempt.CanSend(Usage(21, [Window(minutes, 100)], account: "other"), false, true)
                && !attempt.CanSend(Usage(22, [Window(minutes, 1, minutes * 60 + 20)]), false, true),
                "Recheck the setting, same account and unused renewal before sending");
            tracker.Finished(attempt);
            Check(tracker.Observe(Usage(30, [Window(minutes, 100)]), true, true, true) is null
                && tracker.Observe(renewed, true, true, true) is null,
                "Neither repeated stale readings nor weekly recovery of the already handled boundary send again");

            tracker = new();
            tracker.Observe(before, false, true, true);
            Check(tracker.Observe(renewed, false, true, true) is { IncludesScheduled: true },
                "A live read already showing a renewed scheduled window also triggers");

            tracker = new();
            tracker.Observe(before, false, false, true);
            tracker.Observe(stale, false, false, true);
            Check(tracker.Observe(renewed, false, true, true) is null, "Enabling does not replay a reset observed with the switch off");
        }

        var combined = new QuotaRecovery();
        combined.Observe(Usage(-20, [Window(Short, 40), Window(Week, 100)]), true, true, true);
        var full = Usage(10, [Window(Short, 0, Short * 60), Window(Week, 0, Week * 60)]);
        var shared = combined.Observe(full, true, true, true)!;
        Check(shared is { IncludesScheduled: true, IncludesWeekly: true } && shared.Scheduled.Length == 2
            && shared.CanSend(full, true, false) && shared.CanSend(full, false, true),
            "Both switches and two simultaneous boundaries share one request, either enabled reason is sufficient");
        combined.Finished(shared);
        Check(combined.Observe(Usage(30, [Window(Short, 0, Short * 60), Window(Week, 0, Week * 60)]), true, true, true) is null,
            "The shared reset does not send again");

        var blocked = new QuotaRecovery();
        blocked.Observe(Usage(-20, [Window(Short, 50), Window(Week, 100, 3600)]), false, true, true);
        Check(blocked.Observe(Usage(10, [Window(Short, 50), Window(Week, 100, 3600)], allowed: false), false, true, true) is null,
            "A still-active, exhausted weekly limit blocks a five-hour request");
        Check(blocked.Observe(Usage(20, [Window(Short, 50), Window(Week, 99, 3600)]), false, true, false) is null,
            "An account operation defers a valid request");
        blocked.DiscardScheduled();
        Check(blocked.Observe(Usage(30, [Window(Short, 50), Window(Week, 99, 3600)]), false, true, true) is null,
            "Turning the scheduled option off drops deferred work");

        var early = new QuotaRecovery();
        early.Observe(Usage(-3600, [Window(Week, 40)]), true, true, true);
        var earlyReset = early.Observe(Usage(-600, [Window(Week, 0, Week * 60 - 600)]), true, true, true);
        Check(earlyReset is { IncludesWeekly: true, IncludesScheduled: false }, "An early reset stays on the original weekly path");
        return Task.CompletedTask;
    }

    private static QuotaWindow Window(int minutes, int used, int endsAfter = 0) => new()
    {
        Kind = minutes == Short ? "primary" : "secondary", DurationMinutes = minutes,
        UsedPercent = used, ResetsAt = Due.AddSeconds(endsAfter).ToUnixTimeSeconds()
    };

    private static UsageSnapshot Usage(int seconds, QuotaWindow[] windows, bool allowed = true, string account = "account") => new()
    {
        AccountId = account, Email = "account@example.com", FetchedAt = Due.AddSeconds(seconds), OrdinaryUsageAllowed = allowed,
        Buckets = [new() { LimitId = "codex", Plan = "prolite", Windows = windows.ToList() }]
    };

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
