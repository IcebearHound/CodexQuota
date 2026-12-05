using System.Text.Json.Serialization;

namespace Quota.Core;

// Add numerators and denominators, not averages: a short poll must not weigh as much as a long one.
public readonly record struct UsageTotals(double Observed = 0, double Working = 0, double TpsSeconds = 0,
    double TpsIntegral = 0, double ShortSeconds = 0, double ShortLoss = 0, double WeekSeconds = 0, double WeekLoss = 0)
{
    [JsonIgnore] public double? AverageTps => TpsSeconds > 0 ? TpsIntegral / TpsSeconds : null;
    [JsonIgnore] public double? ShortPace => ShortSeconds > 0 ? ShortLoss * 3600 / ShortSeconds : null;
    [JsonIgnore] public double? WeekPace => WeekSeconds > 0 ? WeekLoss * 3600 / WeekSeconds : null;
    public static UsageTotals operator +(UsageTotals a, UsageTotals b) => new(a.Observed + b.Observed, a.Working + b.Working,
        a.TpsSeconds + b.TpsSeconds, a.TpsIntegral + b.TpsIntegral, a.ShortSeconds + b.ShortSeconds,
        a.ShortLoss + b.ShortLoss, a.WeekSeconds + b.WeekSeconds, a.WeekLoss + b.WeekLoss);
}

public sealed record UsageReport(DateTime Start, DateTime End, UsageTotals Total, UsageTotals[] Trend, UsageTotals[,] Heatmap);

/// <summary>Local civil-hour aggregates only. No account, conversation or process identifiers are persisted.</summary>
public sealed class UsageStatistics
{
    public const int RetentionDays = 30;
    private readonly TimeZoneInfo zone;
    private readonly Dictionary<DateTime, UsageTotals> hours;
    private DateTime lastPruned;
    private DateTimeOffset? lastActivityAt;
    private (bool Working, double? Tps) prior;
    public bool Changed { get; private set; }

    public UsageStatistics(Dictionary<DateTime, UsageTotals>? hours = null, TimeZoneInfo? zone = null)
    {
        this.hours = hours ?? [];
        this.zone = zone ?? TimeZoneInfo.Local;
    }

    public void ObserveActivity(DateTimeOffset at, CodexActivitySnapshot snapshot)
    {
        if (lastActivityAt is { } last && at <= last) return;
        if (snapshot.Kind == CodexActivityKind.Unknown || snapshot.ReadIssue != CodexActivityReadIssue.None)
        { lastActivityAt = null; return; }
        // Never extrapolate across suspension, shutdown or a stalled log read.
        if (lastActivityAt is { } start && at - start <= TimeSpan.FromSeconds(10))
        {
            var (working, tps) = prior;
            AddInterval(start, at, seconds => new(Observed: seconds, Working: working ? seconds : 0,
                TpsSeconds: tps.HasValue ? seconds : 0, TpsIntegral: (tps ?? 0) * seconds));
        }
        var active = snapshot.Running > 0 || snapshot.Kind == CodexActivityKind.Working;
        prior = (active, active && snapshot.OutputTokensPerSecond is >= 0 and var rate && double.IsFinite(rate) ? rate : null);
        lastActivityAt = at;
    }

    // A series belongs to one scope: the local sign-in overview or one verified account.
    public void ObserveQuota(UsageSnapshot? previous, UsageSnapshot current)
    {
        if (previous is null || current.FetchedAt - previous.FetchedAt > QuotaPaceHistory.Lookback) return;
        if (OrdinaryBucket(current) is not { } bucket) return;
        var rates = QuotaPace.Measure(previous, current);
        double? Rate(int minutes)
        {
            return OrdinaryWindow(bucket, minutes) is { } window && rates.TryGetValue(window, out var rate) ? rate : null;
        }
        var shortRate = Rate(300); var weekRate = Rate(10080);
        if (shortRate is null && weekRate is null) return;
        AddInterval(previous.FetchedAt, current.FetchedAt, seconds => new(ShortSeconds: shortRate.HasValue ? seconds : 0,
            ShortLoss: (shortRate ?? 0) * seconds / 3600, WeekSeconds: weekRate.HasValue ? seconds : 0,
            WeekLoss: (weekRate ?? 0) * seconds / 3600));
    }

    internal static QuotaBucket? OrdinaryBucket(UsageSnapshot reading)
    {
        var matches = reading.Buckets.Where(b => string.Equals(b.LimitId ?? b.Name, "codex", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
    internal static QuotaWindow? OrdinaryWindow(QuotaBucket bucket, int minutes)
    {
        var matches = bucket.Windows.Where(w => w.DurationMinutes == minutes && w.ApiCredit is null).Take(2).ToArray();
        return matches.Length == 1 && double.IsFinite(matches[0].UsedPercent) && matches[0].UsedPercent >= 0 ? matches[0] : null;
    }

    private void AddInterval(DateTimeOffset start, DateTimeOffset end, Func<double, UsageTotals> portion)
    {
        while (start < end)
        {
            var local = TimeZoneInfo.ConvertTime(start, zone).DateTime;
            var hour = local.Date.AddHours(local.Hour);
            var next = start + (hour.AddHours(1) - local);
            if (next > end) next = end;
            hours[hour] = hours.GetValueOrDefault(hour) + portion((next - start).TotalSeconds);
            start = next;
        }
        Changed = true;
    }

    public void Prune(DateTimeOffset now)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        if (lastPruned == today) return;
        lastPruned = today;
        foreach (var key in hours.Keys.Where(key => key < today.AddDays(1 - RetentionDays) || key.Date > today).ToArray())
            Changed |= hours.Remove(key);
    }

    public UsageReport Report(DateTimeOffset now, int days)
    {
        if (days is not (1 or 7 or RetentionDays)) throw new ArgumentOutOfRangeException(nameof(days));
        var end = TimeZoneInfo.ConvertTime(now, zone).Date;
        var start = end.AddDays(1 - days);
        var trend = new UsageTotals[days == 1 ? 24 : days];
        var heatmap = new UsageTotals[7, 24];
        var total = new UsageTotals();
        foreach (var (hour, value) in hours)
        {
            if (hour.Date < start || hour.Date > end) continue;
            total += value;
            trend[days == 1 ? hour.Hour : (hour.Date - start).Days] += value;
            heatmap[((int)hour.DayOfWeek + 6) % 7, hour.Hour] += value;
        }
        return new(start, end, total, trend, heatmap);
    }

    public UsageBreakdown Breakdown(LocalTokenHistory tokens, DateTimeOffset now, int days, UsageGrouping grouping)
    {
        if (days is not (1 or 7 or RetentionDays)) throw new ArgumentOutOfRangeException(nameof(days));
        var end = TimeZoneInfo.ConvertTime(now, zone).Date;
        return UsageBreakdown.Build(tokens, hours, end.AddDays(1 - days), end, grouping);
    }

    public static UsageStatistics Load(AccountStore store, DateTimeOffset now)
    {
        var result = new UsageStatistics(store.LoadUsageHours());
        result.Prune(now);
        return result;
    }

    public void Save(AccountStore store)
    {
        if (!Changed) return;
        store.SaveUsageHours(hours);
        Changed = false;
    }
}
