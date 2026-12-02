namespace Quota.Core;

/// <summary>The selected account cohort for one promotional watch; observations never use cached balances.</summary>
public sealed class FrenzyWatch(PromotionalReset? announcement, DateTimeOffset started, IEnumerable<string> accountIds)
{
    private static readonly TimeSpan EvidenceAge = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan PollGap = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(2);
    private readonly HashSet<string> accounts = new(accountIds, StringComparer.Ordinal);
    private readonly Dictionary<string, List<UsageSnapshot>> liveReadings = new(StringComparer.Ordinal);
    private readonly HashSet<string> landed = new(StringComparer.Ordinal);
    private GlobalResetObservation? observedReset;
    public PromotionalReset? Announcement { get; private set; } = announcement is { Kind: PromotionalResetKind.Global } ? announcement : null;
    public DateTimeOffset StartedAt => started;
    public DateTimeOffset EndsAt => observedReset?.At.AddHours(24) ?? Announcement?.WatchUntil ?? started.AddHours(2);
    public bool Contains(string? id) => id is not null && accounts.Contains(id);
    public bool HasLanded(string? id) => id is not null && landed.Contains(id);
    public bool AllAccountsLanded => accounts.Count > 0 && landed.SetEquals(accounts);
    public bool AllLanded(IEnumerable<string> monitoredIds) => monitoredIds.Distinct().ToArray() is { Length: > 0 } ids && ids.All(HasLanded);

    public void AttachAnnouncement(PromotionalReset evt)
    {
        if (observedReset is null && evt.Kind == PromotionalResetKind.Global
            && (Announcement is null || Announcement.Id == evt.Id)) Announcement = evt;
    }

    public IReadOnlyList<string> ConfirmGlobalReset(GlobalResetObservation reset)
    {
        if (observedReset is not null || reset.At < started || reset.At > EndsAt) return [];
        // A watch launched for a known event is pinned to it. A watch launched without a
        // forecast may learn of a later announcement before the just-observed rollout arrives.
        if (Announcement is { } evt && evt.Id != reset.Id && (evt.AnnouncedAt <= started || landed.Count != 0)) return [];
        observedReset = reset;
        Announcement = null;
        var newlyLanded = new List<string>();
        foreach (var (id, readings) in liveReadings)
        {
            if (landed.Contains(id)) continue;
            for (var i = 1; i < readings.Count; i++)
                if (LooksDelivered(reset, readings[i - 1], readings[i]))
                {
                    landed.Add(id);
                    newlyLanded.Add(id);
                    break;
                }
        }
        return newlyLanded;
    }

    public bool Observe(UsageSnapshot reading)
    {
        if (reading.AccountId is not { } id || !Contains(id) || HasLanded(id) || reading.FetchedAt > EndsAt) return false;
        if (!liveReadings.TryGetValue(id, out var readings)) liveReadings.Add(id, readings = []);
        var before = readings.Count == 0 ? null : readings[^1];
        if (before is not null && reading.FetchedAt <= before.FetchedAt) return false;
        readings.Add(reading);
        var firstRecent = readings.FindIndex(sample => reading.FetchedAt - sample.FetchedAt <= EvidenceAge);
        if (firstRecent > 0) readings.RemoveRange(0, firstRecent);
        return before is not null && (observedReset is { } reset
            ? LooksDelivered(reset, before, reading)
            : Announcement is { } evt && reading.FetchedAt >= evt.AnnouncedAt && LooksPromotional(before, reading))
            && landed.Add(id);
    }

    internal static bool LooksPromotional(UsageSnapshot before, UsageSnapshot after)
        => Comparable(before, after) && EarlyRenewal(before, after, observedAt: null);

    private static bool LooksDelivered(GlobalResetObservation reset, UsageSnapshot before, UsageSnapshot after)
    {
        if (!Comparable(before, after) || after.FetchedAt < reset.At - ClockSlack) return false;
        return EarlyRenewal(before, after, reset.At)
            || before.FetchedAt < reset.At && after.FetchedAt >= reset.At && StayedUnused(before, after);
    }

    private static bool Comparable(UsageSnapshot before, UsageSnapshot after)
    {
        // A redeemed banked card can look identical in the allowance windows.
        if (before.ResetCreditAvailableCount is { } oldCards && after.ResetCreditAvailableCount is { } newCards && newCards < oldCards
            || before.ResetCreditDetailsKnown && after.ResetCreditDetailsKnown
                && before.ResetCredits.Any(old => after.ResetCredits.All(next => next.Id != old.Id))) return false;
        var elapsed = after.FetchedAt - before.FetchedAt;
        return elapsed > TimeSpan.Zero && elapsed <= PollGap;
    }

    private static bool EarlyRenewal(UsageSnapshot before, UsageSnapshot after, DateTimeOffset? observedAt)
    {
        var now = after.FetchedAt.ToUnixTimeSeconds();
        var beforeAt = before.FetchedAt.ToUnixTimeSeconds();
        var slack = (long)ClockSlack.TotalSeconds;
        var earliestStart = Math.Max(beforeAt, observedAt?.ToUnixTimeSeconds() ?? beforeAt) - slack;
        var nextWindows = Windows(after);
        return Windows(before).Any(old => old.ResetsAt is { } natural && natural > now + slack
            && nextWindows.Any(next => SameWindow(old, next) && next.ResetsAt is { } upcoming && upcoming > now
                && next.Remaining >= 95
                && (observedAt is null ? old.Remaining <= 90 && next.Remaining - old.Remaining >= 10 : old.UsedPercent > 0)
                // A fresh, distinct period is required even after a public confirmation.
                && next.DurationMinutes is > 0 && upcoming - next.DurationMinutes.Value * 60L is var periodStart
                && periodStart >= earliestStart && periodStart <= now + slack
                && Math.Abs((double)upcoming - natural) > slack));
    }

    private static bool StayedUnused(UsageSnapshot before, UsageSnapshot after)
    {
        var old = Windows(before);
        var next = Windows(after);
        // Unused rolling windows may have a moving deadline; verify both live samples across the event.
        return old.Length > 0 && old.Length == next.Length
            && old.All(window => Unused(window, before.FetchedAt)
                && next.Any(candidate => SameWindow(window, candidate) && Unused(candidate, after.FetchedAt)));
    }

    private static bool SameWindow(QuotaWindow a, QuotaWindow b) => a.Kind == b.Kind && a.DurationMinutes == b.DurationMinutes;
    private static bool Unused(QuotaWindow window, DateTimeOffset at)
        => window.UsedPercent == 0 && window.DurationMinutes is > 0 && window.ResetsAt > at.ToUnixTimeSeconds();

    private static QuotaWindow[] Windows(UsageSnapshot snapshot) => snapshot.Buckets
        .Where(bucket => string.Equals(bucket.LimitId, "codex", StringComparison.OrdinalIgnoreCase))
        .SelectMany(bucket => bucket.Windows).ToArray();
}
