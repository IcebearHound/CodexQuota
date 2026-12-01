using Quota.Core;

internal static class StatisticsRegression
{
    public static void Run(string root)
    {
        var start = new DateTimeOffset(2026, 12, 1, 23, 59, 58, TimeSpan.Zero);
        var history = new UsageStatistics(zone: TimeZoneInfo.Utc);
        var active = new CodexActivitySnapshot(CodexActivityKind.Working, Running: 3) { OutputTokensPerSecond = 12 };
        history.ObserveActivity(start, active);
        history.ObserveActivity(start.AddSeconds(4), active with { Kind = CodexActivityKind.NeedsInput, OutputTokensPerSecond = 24 });
        history.ObserveActivity(start.AddSeconds(6), new(CodexActivityKind.Idle));
        history.ObserveActivity(start.AddSeconds(10), new(CodexActivityKind.Idle));
        history.ObserveActivity(start.AddHours(2), active);
        history.ObserveActivity(start.AddHours(2).AddSeconds(2), new(CodexActivityKind.Unknown, ReadIssue: CodexActivityReadIssue.ReadFailed));
        history.ObserveActivity(start.AddHours(2).AddSeconds(4), active with { OutputTokensPerSecond = null });
        history.ObserveActivity(start.AddHours(2).AddSeconds(6), active);
        var end = start.AddHours(3);
        var today = history.Report(end, 1);
        Check(today.Trend.Length == 24 && today.Total.Working == 6 && today.Total.Observed == 10, "midnight, unavailable intervals, long gaps and parallel work");
        Check(today.Total.AverageTps == 18 && today.Trend[1].AverageTps == null, "only known working TPS is weighted, including work during an input wait");
        var week = history.Report(end, 7);
        Check(week.Trend[^2].Working == 2 && week.Total.Working == 8 && week.Heatmap[1, 23].Working == 2
            && week.Total.AverageTps == 16, "duration-weighted TPS and local weekday/hour totals");
        var shifted = new UsageStatistics(zone: TimeZoneInfo.CreateCustomTimeZone("UTC+5:45", TimeSpan.FromMinutes(345), "test", "test"));
        shifted.ObserveActivity(start, active); shifted.ObserveActivity(start.AddSeconds(4), active);
        Check(shifted.Report(end, 1).Trend[5].Working == 4, "group by local time, including fractional offsets");

        var reset = end.AddHours(5).ToUnixTimeSeconds();
        UsageSnapshot Snapshot(int minutes, double used, string id = "workspace", long? resetsAt = null) => new()
        {
            AccountId = id, Email = "fixture@example.com", FetchedAt = end.AddMinutes(minutes),
            Buckets = [new() { LimitId = "codex", Windows =
                [new() { Kind = "primary", DurationMinutes = 300, UsedPercent = used, ResetsAt = resetsAt ?? reset },
                 new() { Kind = "secondary", DurationMinutes = 10080, UsedPercent = 20, ResetsAt = reset + 200000 }] }]
        };
        history.ObserveQuota(null, Snapshot(0, 10));
        history.ObserveQuota(Snapshot(0, 10), Snapshot(15, 13));
        history.ObserveQuota(Snapshot(15, 13), Snapshot(60, 14));
        history.ObserveQuota(Snapshot(60, 14), Snapshot(65, 50, "other"));
        history.ObserveQuota(Snapshot(60, 14), Snapshot(65, 5, resetsAt: reset + 10000));
        history.ObserveQuota(Snapshot(65, 5), Snapshot(130, 55));
        var quota = history.Report(end.AddHours(3), 1).Total;
        Check(quota.ShortPace == 4 && quota.ShortLoss == 4 && quota.ShortSeconds == 3600 && quota.WeekPace == 0
            && quota.WeekSeconds == 3900, "separate windows, working baselines, weighted quota rates, no bridging long gaps");
        var other = Snapshot(65, 65); other.Buckets[0].LimitId = "review";
        history.ObserveQuota(Snapshot(60, 14), other);
        Check(history.Report(end.AddHours(3), 1).Total == quota, "specialty quotas never enter the ordinary series");

        var store = new AccountStore(root);
        history.Save(store);
        var stored = File.ReadAllText(Path.Combine(root, "usage-hours.json"));
        Check(!stored.Contains("workspace") && !stored.Contains("fixture@"), "aggregate-only storage");
        var restored = UsageStatistics.Load(store, new DateTimeOffset(end.Date.AddHours(12), TimeSpan.Zero));
        Check(restored.Report(end.AddHours(12), 7).Total.ShortPace == 4, "history survives restart");
        restored.Prune(end.AddDays(32)); restored.Save(store);
        Check(store.LoadUsageHours()!.Count == 0 && !restored.Changed, "old data also expires on disk");
    }

    private static void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
}
