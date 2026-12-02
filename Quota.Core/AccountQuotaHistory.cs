using System.Security.Cryptography;
using System.Text;

namespace Quota.Core;

public sealed record QuotaCycleMark(int Minutes, long ScheduledAt, DateTimeOffset SeenAt,
    DateTimeOffset? EarlyAfter = null, DateTimeOffset? EarlyObservedAt = null);
public sealed record AccountQuotaReading(double Remaining, DateTimeOffset At, long? ResetsAt);
public sealed class AccountQuotaLog
{
    public Dictionary<DateTime, UsageTotals> Hours { get; set; } = [];
    public Dictionary<int, AccountQuotaReading> Latest { get; set; } = [];
    public List<QuotaCycleMark> Cycles { get; set; } = [];
}

/// <summary>One stream per verified subscription identity, even if several credential sources report it.</summary>
public sealed class AccountQuotaHistory
{
    private readonly Dictionary<string, AccountQuotaLog> logs;
    private readonly Dictionary<string, (string Source, UsageSnapshot Reading)> baselines = [];
    private readonly TimeZoneInfo zone;
    private bool dirty;
    private DateTime lastPruned;
    public IEnumerable<string> Keys => logs.Keys;

    public AccountQuotaHistory(TimeZoneInfo? zone = null) : this([], zone) { }
    private AccountQuotaHistory(Dictionary<string, AccountQuotaLog> logs, TimeZoneInfo? zone)
        => (this.logs, this.zone) = (logs, zone ?? TimeZoneInfo.Local);

    // Keep raw account IDs and email addresses out of statistics. Without a workspace ID, scope the
    // email to its local source: two workspaces on the same email must not silently become one.
    public static string? KeyFor(string source, UsageSnapshot? snapshot)
    {
        var id = snapshot?.AccountId?.Trim(); var email = snapshot?.Email?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(email)) return null;
        var identity = string.IsNullOrEmpty(id) ? $"source:{source.Length}:{source}:{email}" : $"workspace:{id.Length}:{id}:{email}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    public void Observe(string source, UsageSnapshot current, bool continuous)
    {
        if (KeyFor(source, current) is not { } key) return;
        baselines.TryGetValue(key, out var last);
        var prior = last.Reading;
        if (prior is not null && prior.FetchedAt >= current.FetchedAt) return;
        baselines[key] = (source, current);
        if (UsageStatistics.OrdinaryBucket(current) is not { } bucket) return;
        var before = continuous && last.Source == source && prior is not null && current.FetchedAt - prior.FetchedAt <= QuotaPaceHistory.Lookback ? prior : null;
        AccountQuotaLog? log = null;
        foreach (var minutes in new[] { 300, 10080 })
        {
            if (UsageStatistics.OrdinaryWindow(bucket, minutes) is not { } window) continue;
            if (!logs.TryGetValue(key, out log)) logs[key] = log = new();
            var due = window.ResetsAt is > 0 and < 253402300799 ? window.ResetsAt : null;
            log.Latest[minutes] = new(window.Remaining, current.FetchedAt, due);
            dirty = true;
            var previousBucket = before is null ? null : UsageStatistics.OrdinaryBucket(before);
            if (previousBucket is not null && previousBucket.Plan == bucket.Plan &&
                (previousBucket.LimitId ?? previousBucket.Name) == (bucket.LimitId ?? bucket.Name) &&
                UsageStatistics.OrdinaryWindow(previousBucket, minutes) is { } old && old.Kind == window.Kind &&
                old.ResetsAt is { } original && original > current.FetchedAt.ToUnixTimeSeconds() + 120 && window.Remaining > old.Remaining)
            {
                // A balance correction or a moved deadline alone is not evidence of an early reset.
                var newStart = due - minutes * 60L;
                var reopened = due is { } next && Math.Abs(next - original) > 120 && newStart >= before!.FetchedAt.ToUnixTimeSeconds() - 120 &&
                    newStart <= current.FetchedAt.ToUnixTimeSeconds() + 120;
                var redeemed = before!.ResetCreditAvailableCount is { } oldCards && current.ResetCreditAvailableCount is { } cards && cards < oldCards;
                if (reopened || redeemed)
                {
                    var index = OpenCycle(log, minutes, original);
                    if (index >= 0) log.Cycles[index] = log.Cycles[index] with { EarlyAfter = before.FetchedAt, EarlyObservedAt = current.FetchedAt };
                }
            }
            if (due is null || due <= current.FetchedAt.ToUnixTimeSeconds()) continue;
            // A redeemed card can leave the same scheduled deadline in place for the new period.
            var cycle = OpenCycle(log, minutes, due.Value);
            if (cycle < 0) log.Cycles.Add(new(minutes, due.Value, current.FetchedAt));
            else log.Cycles[cycle] = log.Cycles[cycle] with { SeenAt = current.FetchedAt };
        }
        if (log is not null && before is not null) new UsageStatistics(log.Hours, zone).ObserveQuota(before, current);
    }

    // Preserve the original reported deadline when subsequent polls differ only by clock jitter.
    private static int OpenCycle(AccountQuotaLog log, int minutes, long due) =>
        log.Cycles.FindLastIndex(c => c.Minutes == minutes && Math.Abs((double)c.ScheduledAt - due) <= 120 && c.EarlyObservedAt is null);

    public UsageReport Report(string key, DateTimeOffset now, int days) =>
        new UsageStatistics(logs.GetValueOrDefault(key)?.Hours, zone).Report(now, days);
    public AccountQuotaReading? Latest(string key, int minutes) => logs.GetValueOrDefault(key)?.Latest.GetValueOrDefault(minutes);
    public IEnumerable<QuotaCycleMark> Cycles(string key, int minutes, UsageReport period)
    {
        if (!logs.TryGetValue(key, out var log)) return [];
        bool InRange(DateTimeOffset at)
        { var date = TimeZoneInfo.ConvertTime(at, zone).Date; return date >= period.Start && date <= period.End; }
        return log.Cycles.Where(c => c.Minutes == minutes && (InRange(DateTimeOffset.FromUnixTimeSeconds(c.ScheduledAt)) ||
            c.EarlyObservedAt is { } early && InRange(early) || InRange(c.SeenAt)))
            .OrderByDescending(c => c.EarlyObservedAt ?? c.SeenAt);
    }
    public void Prune(DateTimeOffset now)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        if (today == lastPruned) return;
        lastPruned = today;
        var cutoff = today.AddDays(1 - UsageStatistics.RetentionDays);
        bool Old(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).Date < cutoff;
        foreach (var (key, log) in logs.ToArray())
        {
            foreach (var hour in log.Hours.Keys.Where(h => h < cutoff || h.Date > today).ToArray()) dirty |= log.Hours.Remove(hour);
            dirty |= log.Cycles.RemoveAll(c => Old(c.EarlyObservedAt ?? c.SeenAt)) > 0;
            foreach (var item in log.Latest.Where(item => Old(item.Value.At)).ToArray()) dirty |= log.Latest.Remove(item.Key);
            if (log.Latest.Count == 0 && log.Hours.Count == 0 && log.Cycles.Count == 0) dirty |= logs.Remove(key);
        }
        foreach (var pair in baselines.Where(pair => Old(pair.Value.Reading.FetchedAt)).ToArray()) baselines.Remove(pair.Key);
    }

    public static AccountQuotaHistory Load(AccountStore store, DateTimeOffset now)
    {
        var saved = store.LoadAccountQuotaLogs() ?? [];
        foreach (var (key, log) in saved.ToArray())
        {
            if (key.Length != 64 || !key.All(Uri.IsHexDigit) || log is null) { saved.Remove(key); continue; }
            log.Hours ??= []; log.Cycles ??= []; log.Latest ??= [];
            log.Cycles.RemoveAll(c => c is null || c.ScheduledAt is <= 0 or >= 253402300799 || c.Minutes is not (300 or 10080));
            foreach (var item in log.Latest.Where(item => item.Value is null).ToArray()) log.Latest.Remove(item.Key);
        }
        var history = new AccountQuotaHistory(saved, null);
        history.Prune(now); return history;
    }
    public void Save(AccountStore store)
    {
        if (!dirty) return;
        store.SaveAccountQuotaLogs(logs); dirty = false;
    }
}
