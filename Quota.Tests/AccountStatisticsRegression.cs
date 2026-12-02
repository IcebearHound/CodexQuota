using Quota.Core;

internal static class AccountStatisticsRegression
{
    public static void Run(string root)
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var original = now.AddHours(2).ToUnixTimeSeconds();
        var weekly = now.AddDays(4).ToUnixTimeSeconds();
        var fresh = now.AddMinutes(18).AddHours(5).ToUnixTimeSeconds();
        UsageSnapshot Read(string id, int min, double used, long due, double weekUsed = 10) => new()
        {
            FetchedAt = now.AddMinutes(min), AccountId = id, Email = "shared@example.com",
            Buckets = [new() { LimitId = "codex", Plan = "pro", Windows = [
                new() { Kind = "primary", DurationMinutes = 300, ResetsAt = due, UsedPercent = used },
                new() { Kind = "secondary", DurationMinutes = 10080, ResetsAt = weekly, UsedPercent = weekUsed }] }]
        };
        var history = new AccountQuotaHistory(TimeZoneInfo.Utc);
        var a = Read("workspace-a", 0, 15, original);
        var b = Read("workspace-b", 0, 40, original);
        var ka = AccountQuotaHistory.KeyFor("current", a)!; var kb = AccountQuotaHistory.KeyFor("saved", b)!;
        Check(ka != kb && ka == AccountQuotaHistory.KeyFor("alias", a), "workspace identity, not label or credential slot");
        Check(AccountQuotaHistory.KeyFor("current", new()) == null, "never link unidentified current readings");
        history.Observe("current", a, false); history.Observe("saved", b, false);
        history.Observe("current", Read("workspace-a", 15, 21, original), true);
        history.Observe("saved", Read("workspace-b", 15, 42, original, 11), true);
        history.Observe("current", Read("workspace-a", 20, 2, fresh), true);
        history.Observe("current", Read("workspace-a", 20, 2, fresh), true);
        history.Observe("current", Read("workspace-a", 17, 28, original), true);
        history.Observe("current", Read("workspace-a", 35, 5, fresh), true);
        var report = history.Report(ka, now.AddHours(1), 7);
        var marks = history.Cycles(ka, 300, report).ToArray();
        var early = marks.Single(m => m.EarlyObservedAt.HasValue);
        Check(early.ScheduledAt == original && early.EarlyAfter == now.AddMinutes(15) && early.EarlyObservedAt == now.AddMinutes(20)
            && marks.Length == 2 && history.Cycles(ka, 10080, report).All(m => m.EarlyObservedAt == null),
            "retain original natural deadline and the sample interval of the early reset in only the affected window");
        Check(report.Total.ShortLoss == 9 && report.Total.ShortPace == 18 && history.Latest(ka, 300)?.Remaining == 95,
            "skip the reset jump, resume in the new cycle, do not replay identical or older polls");
        var bTotals = history.Report(kb, now, 1).Total;
        Check(bTotals.ShortLoss == 2 && bTotals.WeekLoss == 1 && bTotals.WeekPace == 4, "isolated backup and weekly consumption");
        history.Observe("alias", Read("workspace-b", 16, 70, original), true);
        Check(history.Report(kb, now, 1).Total == bTotals, "switching credential source starts a new baseline");
        history.Observe("alias", Read("workspace-b", 18, 75, original), false);
        Check(history.Report(kb, now, 1).Total == bTotals, "a failed read breaks continuity");

        void CheckNotEarly(string id, int min, long due, double used, bool continuous = true)
        {
            var first = Read(id, 0, 60, original); var second = Read(id, min, used, due);
            history.Observe(id, first, false); history.Observe(id, second, continuous);
            var key = AccountQuotaHistory.KeyFor(id, first)!;
            Check(history.Cycles(key, 300, report).All(c => !c.EarlyObservedAt.HasValue), id);
        }
        CheckNotEarly("balance correction", 5, original, 0);
        CheckNotEarly("schedule correction", 5, fresh, 65);
        CheckNotEarly("unobserved gap", 80, now.AddMinutes(78).AddHours(5).ToUnixTimeSeconds(), 0);
        CheckNotEarly("natural renewal", 121, now.AddHours(7).ToUnixTimeSeconds(), 0);
        CheckNotEarly("after error", 20, fresh, 0, false);
        var naturalBefore = Read("on-time", 115, 82, original);
        var onTime = Read("on-time", 125, 1, original + 5 * 3600);
        history.Observe("on-time", naturalBefore, false); history.Observe("on-time", onTime, true);
        var naturalKey = AccountQuotaHistory.KeyFor("on-time", onTime)!;
        var onTimeMarks = history.Cycles(naturalKey, 300, report).ToArray();
        Check(onTimeMarks.Length == 2 && onTimeMarks.Any(c => c.ScheduledAt == original) && onTimeMarks.All(c => c.EarlyObservedAt == null)
            && history.Report(naturalKey, now, 7).Total.ShortPace == null, "scheduled rollover within the polling interval is not early and the refill is not consumption");
        history.Observe("on-time", Read("on-time", 130, 1, original + 5 * 3600 + 1), true);
        Check(history.Cycles(naturalKey, 300, report).Count() == 2, "one second of deadline jitter does not create a second schedule");
        var oldCard = Read("redeemed", 0, 60, original); oldCard.ResetCreditAvailableCount = 2;
        var spent = Read("redeemed", 5, 0, original); spent.ResetCreditAvailableCount = 1;
        history.Observe("redeemed", oldCard, false); history.Observe("redeemed", spent, true);
        Check(history.Cycles(AccountQuotaHistory.KeyFor("redeemed", spent)!, 300, report).Count(c => c.EarlyObservedAt != null) == 1,
            "a redeemed card plus a verified refill can leave the same deadline");
        var store = new AccountStore(root); history.Save(store);
        var file = File.ReadAllText(Path.Combine(root, "account-quota-history.json"));
        Check(!file.Contains("shared@example") && !file.Contains("workspace-a"), "no raw identity on disk");
        var restored = AccountQuotaHistory.Load(store, now);
        Check(restored.Report(ka, now, 7).Total.ShortLoss == 9 && restored.Cycles(ka, 300, report).Contains(early),
            "loss and both timestamps survive restart");
        restored.Prune(now.AddDays(32)); restored.Save(store);
        Check(!AccountQuotaHistory.Load(store, now.AddDays(32)).Keys.Any(), "expired account readings, hourly totals and markers leave disk");
    }
    private static void Check(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }
}
