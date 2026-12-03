namespace Quota.Core;

/// <summary>Recognizes a renewed, unused weekly allowance from consecutive live readings.</summary>
public sealed class WeeklyQuotaRecovery
{
    private const int Minutes = 7 * 24 * 60;
    private const int ClockSlackSeconds = 120;

    private sealed record Reading(DateTimeOffset At, long End, double Used, string? Plan, string? Slot);
    private sealed record State(Reading Latest, Recovery? Pending);
    private readonly Dictionary<(string AccountId, string Email), State> accounts = [];

    public sealed record Recovery(string AccountId, string Email, DateTimeOffset ObservedAt, long PreviousEnd);

    public void DiscardPending()
    {
        foreach (var entry in accounts.Where(entry => entry.Value.Pending is not null).ToArray())
            accounts[entry.Key] = entry.Value with { Pending = null };
    }

    public Recovery? Observe(UsageSnapshot snapshot, bool enabled, bool canDispatch = true)
    {
        if (Identity(snapshot) is not { } id || Read(snapshot) is not { } next) return null;
        var state = accounts.GetValueOrDefault(id);
        var before = state?.Latest;
        if (before is not null && (next.At <= before.At || next.End < before.End - ClockSlackSeconds))
            return null;
        Recovery? pending = null;
        if (enabled && before is not null && SameWindow(before, next) && next.Used == 0)
        {
            pending = state!.Pending;
            if (pending is null && before.Used > 0 && next.End > before.End + ClockSlackSeconds
                && next.End - Minutes * 60L >= before.At.ToUnixTimeSeconds() - ClockSlackSeconds)
                pending = new(id.AccountId, id.Email, next.At, before.End);
        }
        var dispatch = pending is not null && canDispatch && IsUsable(snapshot);
        accounts[id] = new(next, dispatch ? null : pending);
        return dispatch ? pending : null;
    }

    internal static bool StillUnused(Recovery recovery, UsageSnapshot snapshot)
        => Identity(snapshot) == (recovery.AccountId, recovery.Email)
            && snapshot.FetchedAt >= recovery.ObservedAt && Read(snapshot) is { Used: 0 } next
            && next.End > recovery.PreviousEnd + ClockSlackSeconds && IsUsable(snapshot);

    private static bool SameWindow(Reading before, Reading next) => before.Plan == next.Plan && before.Slot == next.Slot;
    private static bool IsUsable(UsageSnapshot snapshot)
        => QuotaFailover.Capacity(snapshot, snapshot.FetchedAt, TimeSpan.Zero) is not null;

    internal static (string AccountId, string Email)? Identity(UsageSnapshot snapshot)
        => snapshot.AccountId?.Trim() is { Length: > 0 } id && snapshot.Email?.Trim().ToUpperInvariant() is { Length: > 0 } email
            ? (id, email) : null;

    private static Reading? Read(UsageSnapshot snapshot)
    {
        var now = snapshot.FetchedAt.ToUnixTimeSeconds();
        return UsageStatistics.OrdinaryBucket(snapshot) is { } bucket
            && UsageStatistics.OrdinaryWindow(bucket, Minutes) is { ResetsAt: { } end } window
            && end > now && end <= now + Minutes * 60L + ClockSlackSeconds
            ? new(snapshot.FetchedAt, end, window.UsedPercent, bucket.Plan, window.Kind) : null;
    }
}
