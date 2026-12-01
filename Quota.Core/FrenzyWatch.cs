namespace Quota.Core;

/// <summary>The selected account cohort for one promotional watch; observations never use cached balances.</summary>
public sealed class FrenzyWatch(PromotionalReset? announcement, DateTimeOffset started, IEnumerable<string> accountIds)
{
    private readonly HashSet<string> accounts = new(accountIds, StringComparer.Ordinal);
    private readonly Dictionary<string, UsageSnapshot> previous = new(StringComparer.Ordinal);
    private readonly HashSet<string> landed = new(StringComparer.Ordinal);
    public PromotionalReset? Announcement { get; private set; } = announcement is { Kind: PromotionalResetKind.Global } ? announcement : null;
    public DateTimeOffset EndsAt => Announcement?.WatchUntil ?? started.AddHours(2);
    public bool Contains(string? id) => id is not null && accounts.Contains(id);
    public bool HasLanded(string? id) => id is not null && landed.Contains(id);
    public bool AllAccountsLanded => accounts.Count > 0 && landed.SetEquals(accounts);
    public bool AllLanded(IEnumerable<string> monitoredIds) => monitoredIds.Distinct().ToArray() is { Length: > 0 } ids && ids.All(HasLanded);

    public void AttachAnnouncement(PromotionalReset evt)
    {
        if (evt.Kind == PromotionalResetKind.Global && (Announcement is null || Announcement.Id == evt.Id)) Announcement = evt;
    }

    public bool Observe(UsageSnapshot reading)
    {
        if (reading.AccountId is not { } id || !Contains(id) || HasLanded(id) || reading.FetchedAt > EndsAt) return false;
        var before = previous.GetValueOrDefault(id);
        if (before is not null && reading.FetchedAt <= before.FetchedAt) return false;
        previous[id] = reading;
        if (Announcement is not { } evt || reading.FetchedAt < evt.AnnouncedAt || before is null || !LooksPromotional(before, reading)) return false;
        return landed.Add(id);
    }

    internal static bool LooksPromotional(UsageSnapshot before, UsageSnapshot after)
    {
        // A redeemed banked card can look identical in the allowance windows.
        if (before.ResetCreditAvailableCount is { } oldCards && after.ResetCreditAvailableCount is { } newCards && newCards < oldCards
            || before.ResetCreditDetailsKnown && after.ResetCreditDetailsKnown
                && before.ResetCredits.Any(old => after.ResetCredits.All(next => next.Id != old.Id))) return false;
        var elapsed = after.FetchedAt - before.FetchedAt;
        if (elapsed <= TimeSpan.Zero || elapsed > TimeSpan.FromMinutes(10)) return false;
        var now = after.FetchedAt.ToUnixTimeSeconds();
        var beforeAt = before.FetchedAt.ToUnixTimeSeconds();
        var nextWindows = Windows(after);
        return Windows(before).Any(old => old.ResetsAt is { } natural && natural > now + 120
            && nextWindows.Any(next => next.Kind == old.Kind && next.DurationMinutes == old.DurationMinutes
                && next.ResetsAt is { } upcoming && upcoming > now
                && old.Remaining <= 90 && next.Remaining >= 95 && next.Remaining - old.Remaining >= 10
                // A new period with a start after the previous poll is stronger evidence than a percentage correction.
                && next.DurationMinutes is > 0 && upcoming - next.DurationMinutes.Value * 60L is var periodStart
                && periodStart >= beforeAt - 120 && periodStart <= now + 120
                && Math.Abs((double)upcoming - natural) > 120));
    }

    private static QuotaWindow[] Windows(UsageSnapshot snapshot) => snapshot.Buckets
        .Where(bucket => string.Equals(bucket.LimitId, "codex", StringComparison.OrdinalIgnoreCase))
        .SelectMany(bucket => bucket.Windows).ToArray();
}
