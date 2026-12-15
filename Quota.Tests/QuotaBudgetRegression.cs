using Quota.Core;

internal static class QuotaBudgetRegression
{
    public static void Run()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        QuotaWindow Window(double left, double hours, int minutes = 300) => new()
        {
            DurationMinutes = minutes, UsedPercent = 100 - left, ResetsAt = now.AddHours(hours).ToUnixTimeSeconds()
        };
        UsageSnapshot Reading(params QuotaWindow[] windows) => new()
        {
            FetchedAt = now, Buckets = [new() { LimitId = "codex", Windows = [.. windows] },
                new() { LimitId = "other", Windows = [Window(0, .1)] }]
        };
        AccountBudget? Measure(string name, params QuotaWindow[] windows) =>
            AccountBudget.Measure(name, Reading(windows), false, now);
        var half = Reading(Window(30, 2.5));
        var a = AccountBudget.Measure("A", half, false, now);
        Check(a is { Remaining: 30, Pace: 60 }, "30% left with half the cycle left means 60% pace");
        Check(AccountBudget.Measure("A", half, false, now.AddHours(1)) is { Remaining: 30, Pace: 100 },
            "time alone changes pace, not reported balance");
        Check(AccountBudget.Measure("A", half, false, now.AddHours(2.5)) is null, "no assumed reset");

        var b = Measure("B", Window(20, .5), Window(40, 84, 10080))!;
        Check(b is { Remaining: 20, Pace: 80, NextReset.Minutes: 300 },
            "short window sets the balance but the weekly allowance limits pace");
        var empty = Measure("C", Window(70, 2), Window(0, .25, 10080));
        var total = new QuotaBudget([a, b, empty, null]);
        Check(total is { Total: 4, Included: 3, FirstChoice.Name: "B", NextReset.Name: "C" } &&
            total.Remaining == 50d / 3 && total.Pace == 140d / 3, "count exhausted accounts, not missing data");
        var until = total.NextReset!.At - now;
        Check(b.Windows[0].ReserveAfter(until) == 10 && Math.Abs(b.Windows[1].ReserveAfter(until) - 40 * 83.75 / 84) < 1e-9,
            "reserve both windows beyond the next reset");
        Check(new QuotaBudget([empty]) is { Remaining: 0, Pace: 0, FirstChoice: null }, "no unusable recommendation");
        Check(new QuotaBudget([null]) is { Remaining: null, Pace: null, NextReset: null }, "unknown is not zero");
        Check(new QuotaBudget([Measure("later", Window(90, 2)), Measure("soon", Window(30, 1)), b])
            is { FirstChoice.Name: "soon", NextReset.Name: "B" }, "prioritize surplus expiring soon over a tighter earlier reset");

        var idle = Reading(Window(100, 167, 10080));
        Check(AccountBudget.Measure("idle", idle, true, now) is { Pace: 100, NextReset: null }, "moving weekly timer is not a deadline");
        half.OrdinaryUsageAllowed = false;
        Check(AccountBudget.Measure("blocked", half, false, now) is null, "blocked quota is not spendable");
        Check(Measure("bad", Window(50, 2), Window(60, 3)) is null &&
            Measure("missing", new QuotaWindow { DurationMinutes = 300, UsedPercent = 70 }) is null &&
            Measure("bad", Window(double.NaN, 2)) is null, "ambiguous, undated or invalid usage is excluded");
    }

    private static void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
}
