namespace Quota.Core;

// Freeze the recommendation when the picker opens. Later reads decide eligibility,
// not the order the user confirmed.
public sealed record FrenzyPriority(double? FiveHourRemaining, DateTimeOffset? BeforeGlobal, bool Unavailable)
{
    public (bool Unavailable, int Tier, DateTimeOffset Deadline) SortKey =>
        (Unavailable, (FiveHourRemaining > 0 ? 0 : 1) + (BeforeGlobal.HasValue ? 0 : 1), BeforeGlobal ?? DateTimeOffset.MaxValue);

    public static FrenzyPriority Read(UsageSnapshot snapshot, bool weeklyTimerPending, DateTimeOffset now, DateTimeOffset? global)
    {
        if (UsageStatistics.OrdinaryBucket(snapshot) is not { Windows.Count: > 0 } bucket)
            return new(null, null, true);
        var five = UsageStatistics.OrdinaryWindow(bucket, 300);
        var unavailable = snapshot.OrdinaryUsageAllowed == false || bucket.Windows.Any(window =>
            !double.IsFinite(window.UsedPercent) || window.UsedPercent is < 0 or >= 100 || window.ResetsAt <= now.ToUnixTimeSeconds());
        var next = bucket.Windows.Where(window => window.DurationMinutes == 300 || window.DurationMinutes == 10080 && !weeklyTimerPending)
            .Where(window => window.ApiCredit is null && window.ResetsAt > now.ToUnixTimeSeconds()
                && window.ResetsAt < global?.ToUnixTimeSeconds())
            .Min(window => window.ResetsAt);
        return new(five?.Remaining, next is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null, unavailable);
    }
}
