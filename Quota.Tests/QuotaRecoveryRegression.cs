using Quota.Core;

internal static class QuotaRecoveryRegression
{
    private static readonly DateTimeOffset Due = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private const int Short = 300, Week = 10080;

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
