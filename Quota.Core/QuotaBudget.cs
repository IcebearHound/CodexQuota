namespace Quota.Core;

public sealed record QuotaDeadline(string Name, int Minutes, DateTimeOffset At, bool IsGlobal = false);

public sealed record BudgetCards(string Name, int Count, IReadOnlyList<DateTimeOffset> Expiries)
{
    public DateTimeOffset? FirstExpiry => Expiries.Count == 0 ? null : Expiries[0];

    internal static BudgetCards? Read(string name, UsageSnapshot snapshot, DateTimeOffset now)
    {
        // The count may be available without individual deadlines. Never invent an expiry.
        var count = snapshot.ResetCreditAvailableCount ?? snapshot.ResetCredits.Count;
        if (count <= 0) return null;
        var deadlines = new List<DateTimeOffset>();
        foreach (var credit in snapshot.ResetCredits)
        {
            if (!credit.ExpiryKnown || credit.ExpiresAt is not { } seconds) continue;
            var expiry = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (expiry <= now) count--;
            else deadlines.Add(expiry);
        }
        return count > 0 ? new(name, count, deadlines.Order().Take(count).ToArray()) : null;
    }
}

public sealed record WindowBudget(int Minutes, double Remaining, TimeSpan TimeLeft, bool UsesForecast = false, int ExpiringCards = 0)
{
    // Cumulative capacity assumes each card is redeemed after spending the preceding allowance.
    // It is not a balance that can be spent without a manual reset.
    public double Available => Remaining + 100d * ExpiringCards;
    public double Pace => Available * Minutes / TimeLeft.TotalMinutes;
    public double ReserveAfter(TimeSpan interval) => Math.Max(0, Remaining - Available * Math.Clamp(interval / TimeLeft, 0, 1));
}

public sealed record AccountBudget(string Name, IReadOnlyList<WindowBudget> Windows, QuotaDeadline? NextReset)
{
    public double Remaining => Windows.Min(w => w.Remaining);
    public double Available => Windows.Min(w => w.Available);
    // Both windows draw from the same cards. Their eligible sets are nested by deadline.
    public int ExpiringCards => Windows.Max(w => w.ExpiringCards);
    public double Pace => Windows.Min(w => w.Pace);
    public BudgetCards? Cards { get; init; }
    public QuotaDeadline? NextScheduledReset { get; init; } = NextReset;
    internal DateTimeOffset SpendBy => Cards?.FirstExpiry is { } expiry && expiry < NextReset?.At
        ? expiry : NextReset?.At ?? DateTimeOffset.MaxValue;

    // Pace is relative to spending one full allowance evenly over its own cycle.
    // A request consumes both allowances, so the tighter pace wins, not their average.
    public static AccountBudget? Measure(string name, UsageSnapshot snapshot, bool weeklyTimerPending, DateTimeOffset now,
        DateTimeOffset? globalResetAt = null)
    {
        if (UsageStatistics.OrdinaryBucket(snapshot) is not { } bucket || bucket.Windows.Count == 0) return null;
        var cards = BudgetCards.Read(name, snapshot, now);
        QuotaDeadline? next = null;
        var windows = new List<WindowBudget>(2);
        foreach (var window in bucket.Windows)
        {
            if (window.DurationMinutes is not (300 or 10080) || UsageStatistics.OrdinaryWindow(bucket, window.DurationMinutes.Value) != window)
                return null;
            var minutes = window.DurationMinutes.Value;
            var timeLeft = TimeSpan.FromMinutes(minutes);
            var usesForecast = false;
            var expiringCards = 0;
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
                // A later global reset can still shorten the weekly window after a natural 5h reset.
                if (globalResetAt is { } forecast && forecast > now && forecast - now < timeLeft)
                {
                    timeLeft = forecast - now;
                    usesForecast = true;
                }
                var cutoff = now + timeLeft;
                expiringCards = cards?.Expiries.Count(at => at <= cutoff) ?? 0;
            }
            windows.Add(new(minutes, window.Remaining, timeLeft, usesForecast, expiringCards));
        }
        var effective = next is not null && globalResetAt is { } global && global > now && global < next.At
            ? next with { At = global, IsGlobal = true } : next;
        var result = new AccountBudget(name, windows, effective)
        {
            NextScheduledReset = next, Cards = cards
        };
        return snapshot.OrdinaryUsageAllowed == false && result.Remaining > 0 ? null : result;
    }
}

public sealed class QuotaBudget
{
    public int Total { get; }
    public int Included { get; }
    public double? Remaining { get; }
    public double? Available { get; }
    public double? Pace { get; }
    public QuotaDeadline? NextReset { get; }
    public QuotaDeadline? NextScheduledReset { get; }
    public bool UsesForecast { get; }
    public long CardCount { get; }
    public long ExpiringCards { get; }
    public BudgetCards? FirstCards { get; }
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
        Available = valid.Average(a => a.Available);
        ExpiringCards = valid.Sum(a => (long)a.ExpiringCards);
        Pace = valid.Average(a => a.Pace);
        NextReset = valid.Select(a => a.NextReset).OfType<QuotaDeadline>().MinBy(d => d.At);
        NextScheduledReset = valid.Select(a => a.NextScheduledReset).OfType<QuotaDeadline>().MinBy(d => d.At);
        UsesForecast = valid.Any(a => a.Windows.Any(w => w.UsesForecast));
        var cards = valid.Select(a => a.Cards).OfType<BudgetCards>().ToArray();
        CardCount = cards.Sum(c => (long)c.Count);
        FirstCards = cards.MinBy(c => c.FirstExpiry ?? DateTimeOffset.MaxValue);
        // Spend surplus that will reset soon first. If all are behind, protect the tightest budgets.
        FirstChoice = valid.Where(a => a.Remaining > 0)
            .OrderBy(a => a.Pace >= 100 ? a.SpendBy : DateTimeOffset.MaxValue)
            .ThenByDescending(a => a.Pace).FirstOrDefault();
    }
}
