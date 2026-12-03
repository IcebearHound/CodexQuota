namespace Quota.Core;

/// <summary>Coordinates one temporary request per account for weekly recovery and scheduled reset boundaries.</summary>
public sealed class QuotaRecovery
{
    private const int WeekMinutes = 10080;
    private const int ClockSlackSeconds = 120;
    private static readonly int[] Durations = [300, WeekMinutes];
    private readonly WeeklyQuotaRecovery weekly = new();
    private readonly Dictionary<(string AccountId, string Email), AccountState> accounts = [];

    internal sealed record Boundary(int Minutes, long End, string? Plan, string? Slot);
    private sealed record Reading(DateTimeOffset At, long End, double Used, string? Plan, string? Slot);
    private sealed record State(Reading Latest, Boundary? Pending, long LastAttempted);
    private sealed class AccountState
    {
        internal readonly Dictionary<int, State> Windows = [];
        internal Attempt? Running;
    }

    public sealed class Attempt
    {
        internal Attempt((string AccountId, string Email) identity, WeeklyQuotaRecovery.Recovery? weekly,
            Boundary[] scheduled, DateTimeOffset observedAt)
            => (Identity, Weekly, Scheduled, ObservedAt) = (identity, weekly, scheduled, observedAt);

        internal (string AccountId, string Email) Identity { get; }
        internal WeeklyQuotaRecovery.Recovery? Weekly { get; }
        internal Boundary[] Scheduled { get; }
        private DateTimeOffset ObservedAt { get; }
        public bool IncludesWeekly => Weekly is not null;
        public bool IncludesScheduled => Scheduled.Length > 0;

        internal bool CanSend(UsageSnapshot snapshot, bool weeklyEnabled, bool scheduledEnabled)
            => WeeklyQuotaRecovery.Identity(snapshot) == Identity && snapshot.FetchedAt >= ObservedAt
                && (weeklyEnabled && Weekly is { } recovery && WeeklyQuotaRecovery.StillUnused(recovery, snapshot)
                    || scheduledEnabled && CanSendScheduled(snapshot, Scheduled));
    }

    public void DiscardWeekly() => weekly.DiscardPending();
    public void DiscardScheduled()
    {
        foreach (var account in accounts.Values)
            foreach (var minutes in Durations)
                if (account.Windows.GetValueOrDefault(minutes) is { Pending: not null } state)
                    account.Windows[minutes] = state with { Pending = null };
    }

    public Attempt? Observe(UsageSnapshot snapshot, bool weeklyEnabled, bool scheduledEnabled, bool canDispatch)
    {
        if (WeeklyQuotaRecovery.Identity(snapshot) is not { } identity || UsageStatistics.OrdinaryBucket(snapshot) is not { } bucket)
            return null;
        if (!accounts.TryGetValue(identity, out var account)) accounts[identity] = account = new();
        var scheduled = new List<Boundary>(2);
        foreach (var minutes in Durations)
        {
            if (Read(bucket, minutes, snapshot.FetchedAt) is not { } next) continue;
            var state = account.Windows.GetValueOrDefault(minutes);
            var before = state?.Latest;
            if (before is not null && (next.At <= before.At || next.End < before.End - ClockSlackSeconds)) continue;
            var lastAttempted = state?.LastAttempted ?? 0;
            var pending = scheduledEnabled ? state?.Pending : null;
            if (pending is null && scheduledEnabled && before is { Used: > 0 } && before.End > lastAttempted
                && before.At.ToUnixTimeSeconds() < before.End && next.At.ToUnixTimeSeconds() >= before.End)
                pending = new(minutes, before.End, before.Plan, before.Slot);
            // A live read must still show the expired window or a new, unused one. A timer alone never sends.
            if (pending is not null && !Matches(pending, next)) pending = null;
            account.Windows[minutes] = new(next, pending, lastAttempted);
            if (pending is not null) scheduled.Add(pending);
        }

        canDispatch &= account.Running is null;
        var recovered = weekly.Observe(snapshot, weeklyEnabled, canDispatch);
        if (recovered is not null && account.Windows.GetValueOrDefault(WeekMinutes)?.LastAttempted >= recovered.PreviousEnd)
            recovered = null;
        if (!canDispatch || !CanSendScheduled(snapshot, scheduled)) scheduled.Clear();
        if (recovered is null && scheduled.Count == 0) return null;

        foreach (var due in scheduled)
            account.Windows[due.Minutes] = account.Windows[due.Minutes] with { Pending = null, LastAttempted = due.End };
        return account.Running = new(identity, recovered, scheduled.ToArray(), snapshot.FetchedAt);
    }

    public void Finished(Attempt attempt)
    {
        if (accounts.TryGetValue(attempt.Identity, out var account) && ReferenceEquals(account.Running, attempt))
            account.Running = null;
    }

    private static Reading? Read(QuotaBucket bucket, int minutes, DateTimeOffset at)
        => UsageStatistics.OrdinaryWindow(bucket, minutes) is { ResetsAt: > 0 } window
            && window.ResetsAt <= at.ToUnixTimeSeconds() + minutes * 60L + ClockSlackSeconds
            ? new(at, window.ResetsAt.Value, window.UsedPercent, bucket.Plan, window.Kind) : null;

    private static bool Matches(Boundary due, Reading next)
        => next.Plan == due.Plan && next.Slot == due.Slot && next.At.ToUnixTimeSeconds() >= due.End
            && (next.End == due.End && next.Used > 0
                || next.End > due.End + ClockSlackSeconds && next.Used == 0
                    && next.End - due.Minutes * 60L >= due.End - ClockSlackSeconds);

    private static bool CanSendScheduled(UsageSnapshot snapshot, IReadOnlyCollection<Boundary> scheduled)
    {
        if (scheduled.Count == 0 || UsageStatistics.OrdinaryBucket(snapshot) is not { } bucket) return false;
        var now = snapshot.FetchedAt.ToUnixTimeSeconds();
        var matches = scheduled.Where(due => Read(bucket, due.Minutes, snapshot.FetchedAt) is { } next && Matches(due, next)).ToArray();
        if (matches.Length == 0) return false;
        // A stale exhausted window may be the reason the read says requests are blocked. Never bypass a still-active limit.
        bool Due(QuotaWindow window) => matches.Any(due => window.DurationMinutes == due.Minutes && window.ResetsAt == due.End);
        var windows = bucket.Windows.Where(window => window.ApiCredit is null);
        return windows.All(window => double.IsFinite(window.UsedPercent) && window.UsedPercent >= 0
                    && (window.UsedPercent < 100 || Due(window) && window.ResetsAt <= now))
            && (snapshot.OrdinaryUsageAllowed != false || windows.Any(window => window.UsedPercent >= 100 && Due(window)));
    }
}
