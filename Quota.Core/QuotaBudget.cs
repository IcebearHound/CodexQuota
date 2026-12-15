namespace Quota.Core;

public sealed record QuotaDeadline(string Name, int Minutes, DateTimeOffset At);

public sealed record WindowBudget(int Minutes, double Remaining, TimeSpan TimeLeft)
{
    public double Pace => Remaining * Minutes / TimeLeft.TotalMinutes;
    public double ReserveAfter(TimeSpan interval) => Remaining * Math.Clamp(1 - interval / TimeLeft, 0, 1);
}

public sealed record AccountBudget(string Name, IReadOnlyList<WindowBudget> Windows, QuotaDeadline? NextReset)
{
    public double Remaining => Windows.Min(w => w.Remaining);
    public double Pace => Windows.Min(w => w.Pace);

    // Pace is relative to spending one full allowance evenly over its own cycle.
    // A request consumes both allowances, so the tighter pace wins, not their average.
    public static AccountBudget? Measure(string name, UsageSnapshot snapshot, bool weeklyTimerPending, DateTimeOffset now)
    {
        if (UsageStatistics.OrdinaryBucket(snapshot) is not { } bucket || bucket.Windows.Count == 0) return null;
        QuotaDeadline? next = null;
        var windows = new List<WindowBudget>(2);
        foreach (var window in bucket.Windows)
        {
            if (window.DurationMinutes is not (300 or 10080) || UsageStatistics.OrdinaryWindow(bucket, window.DurationMinutes.Value) != window)
                return null;
            var minutes = window.DurationMinutes.Value;
            var timeLeft = TimeSpan.FromMinutes(minutes);
            if (minutes == 10080 && weeklyTimerPending || window.ResetsAt is null)
            {
                // A full, not-yet-started cycle has no deadline to count down to.
                if (window.Remaining < 100) return null;
            }
            else
            {
                if (window.ResetsAt is <= 0 or >= 253402300799) return null;
                var due = DateTimeOffset.FromUnixTimeSeconds(window.ResetsAt.Value);
                if (due <= now) return null; // Wait for a real reading in the new cycle.
                if (due - now < timeLeft) timeLeft = due - now;
                if (next is null || due < next.At) next = new(name, minutes, due);
            }
            windows.Add(new(minutes, window.Remaining, timeLeft));
        }
        var result = new AccountBudget(name, windows, next);
        return snapshot.OrdinaryUsageAllowed == false && result.Remaining > 0 ? null : result;
    }
}

public sealed class QuotaBudget
{
    public int Total { get; }
    public int Included { get; }
    public double? Remaining { get; }
    public double? Pace { get; }
    public QuotaDeadline? NextReset { get; }
    public AccountBudget? FirstChoice { get; }

    // Each verified workspace counts once. Percentages do not reveal absolute plan sizes.
    public QuotaBudget(IEnumerable<AccountBudget?> readings)
    {
        var all = readings.ToArray();
        var valid = all.OfType<AccountBudget>().ToArray();
        Total = all.Length;
        Included = valid.Length;
        if (Included == 0) return;
        Remaining = valid.Average(a => a.Remaining);
        Pace = valid.Average(a => a.Pace);
        NextReset = valid.Select(a => a.NextReset).OfType<QuotaDeadline>().MinBy(d => d.At);
        // Spend surplus that will reset soon first. If all are behind, protect the tightest budgets.
        FirstChoice = valid.Where(a => a.Remaining > 0)
            .OrderBy(a => a.Pace >= 100 ? a.NextReset?.At ?? DateTimeOffset.MaxValue : DateTimeOffset.MaxValue)
            .ThenByDescending(a => a.Pace).FirstOrDefault();
    }
}
