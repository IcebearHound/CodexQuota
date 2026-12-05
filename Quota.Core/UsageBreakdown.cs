namespace Quota.Core;

public enum UsageGrouping { Task, Project, Model, Time }

public readonly record struct TokenTotals(long Total, long Input, long CachedInput, long Output)
{
    public static TokenTotals operator +(TokenTotals a, TokenTotals b) =>
        new(a.Total + b.Total, a.Input + b.Input, a.CachedInput + b.CachedInput, a.Output + b.Output);
    public static TokenTotals operator -(TokenTotals a, TokenTotals b) =>
        new(a.Total - b.Total, a.Input - b.Input, a.CachedInput - b.CachedInput, a.Output - b.Output);
}

public sealed record TokenUsageSlice(DateTime Hour, string Task, string? Project, string? Model, bool Subscription, TokenTotals Tokens);
public sealed record LocalTokenHistory(TokenUsageSlice[] Slices, IReadOnlyDictionary<string, string> Titles, bool Partial = false)
{
    public static readonly LocalTokenHistory Empty = new([], new Dictionary<string, string>());
}

public readonly record struct Consumption(TokenTotals Tokens, double? ShortLoss = null, double? WeekLoss = null)
{
    public static Consumption operator +(Consumption a, Consumption b) =>
        new(a.Tokens + b.Tokens, Add(a.ShortLoss, b.ShortLoss), Add(a.WeekLoss, b.WeekLoss));
    private static double? Add(double? a, double? b) => a.HasValue || b.HasValue ? a.GetValueOrDefault() + b.GetValueOrDefault() : null;
}

public sealed record UsageBreakdownRow(string? Key, DateTime? Time, bool Unattributed, Consumption Usage);
public sealed record UsageBreakdown(Consumption Total, UsageBreakdownRow[] Rows)
{
    internal static UsageBreakdown Build(LocalTokenHistory data, IReadOnlyDictionary<DateTime, UsageTotals> quotaHours,
        DateTime start, DateTime end, UsageGrouping grouping)
    {
        bool InRange(DateTime hour) => hour.Date >= start && hour.Date <= end;
        var quota = quotaHours.Where(pair => InRange(pair.Key)).ToDictionary();
        var tokens = data.Slices.Where(row => InRange(row.Hour)).ToArray();
        static Consumption Loss(UsageTotals quota) => new(default, quota.ShortSeconds > 0 ? quota.ShortLoss : null,
            quota.WeekSeconds > 0 ? quota.WeekLoss : null);

        var total = tokens.Aggregate(default(Consumption), (sum, row) => sum + new Consumption(row.Tokens));
        total = quota.Values.Aggregate(total, (sum, hour) => sum + Loss(hour));
        if (grouping == UsageGrouping.Time)
        {
            var hourly = start == end;
            var bins = new Consumption[hourly ? 24 : (end - start).Days + 1];
            int Bin(DateTime hour) => hourly ? hour.Hour : (hour.Date - start).Days;
            foreach (var row in tokens) bins[Bin(row.Hour)] += new Consumption(row.Tokens);
            foreach (var (hour, measured) in quota) bins[Bin(hour)] += Loss(measured);
            return new(total, bins.Select((value, i) => new UsageBreakdownRow(null, hourly ? start.AddHours(i) : start.AddDays(i), false, value))
                .Reverse().ToArray());
        }

        // A missing dimension is a real group for tokens, but cannot receive a quota estimate.
        string Key(TokenUsageSlice row) => grouping switch
        {
            UsageGrouping.Task => row.Task,
            UsageGrouping.Project => row.Project ?? "",
            _ => row.Model ?? ""
        };
        var comparer = grouping == UsageGrouping.Project && OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var rows = new Dictionary<string, Consumption>(comparer);
        var candidates = new Dictionary<DateTime, string?>();
        foreach (var token in tokens)
        {
            var key = Key(token);
            rows[key] = rows.GetValueOrDefault(key) + new Consumption(token.Tokens);
            if (!token.Subscription || key.Length == 0 || candidates.TryGetValue(token.Hour, out var prior) && !comparer.Equals(prior, key))
                candidates[token.Hour] = null;
            else candidates[token.Hour] = key;
        }
        var unassigned = default(Consumption);
        foreach (var (hour, measured) in quota)
        {
            var value = Loss(measured);
            // Quota is account-wide. Attribute only hours with one identifiable subscription group,
            // not in proportion to tokens. Retain every other observed decrease in a separate row.
            if (!data.Partial && candidates.GetValueOrDefault(hour) is { } key) rows[key] += value;
            else unassigned += value;
        }
        var result = rows.OrderByDescending(row => row.Value.Tokens.Total).ThenBy(row => row.Key, comparer)
            .Select(row => new UsageBreakdownRow(row.Key, null, false, row.Value)).ToList();
        if (unassigned.ShortLoss > 0 || unassigned.WeekLoss > 0) result.Add(new(null, null, true, unassigned));
        return new(total, result.ToArray());
    }
}
