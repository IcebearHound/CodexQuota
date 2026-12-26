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
        var global = now.AddHours(1);
        var early = AccountBudget.Measure("A", half, false, now, global)!;
        Check(early is { Pace: 150, Remaining: 30, NextReset.IsGlobal: true } && early.NextReset.At == global &&
            early.NextScheduledReset!.At == now.AddHours(2.5), "global forecast shortens the planning horizon, not the actual balance");
        var mixed = AccountBudget.Measure("B", Reading(Window(20, .5), Window(40, 84, 10080)), false, now, global)!;
        Check(mixed is { Pace: 200, NextReset.IsGlobal: false, Windows: [{ UsesForecast: false }, { UsesForecast: true }] } &&
            mixed.Windows[1].ReserveAfter(TimeSpan.FromMinutes(30)) == 20, "a natural reset can precede a global weekly refill");
        Check(AccountBudget.Measure("A", half, false, now, now) is { Pace: 60, NextReset.IsGlobal: false } &&
            AccountBudget.Measure("idle", idle, true, now, global) is { Pace: 100, NextReset: null } &&
            AccountBudget.Measure("stale", half, false, now.AddHours(3), now.AddHours(4)) is null,
            "a forecast cannot revive stale readings, start a pending timer or stand in for delivery");

        var depleted = Reading(Window(0, 2));
        depleted.ResetCreditAvailableCount = 3;
        depleted.ResetCredits = [new() { Id = "expired", ExpiryKnown = true, ExpiresAt = now.ToUnixTimeSeconds() },
            new() { Id = "next", ExpiryKnown = true, ExpiresAt = global.ToUnixTimeSeconds() },
            new() { Id = "permanent", ExpiryKnown = true }];
        var cards = AccountBudget.Measure("C", depleted, false, now);
        Check(new QuotaBudget([cards]) is { CardCount: 2, ExpiringCards: 1, Remaining: 0, Available: 100, Pace: 250, FirstChoice: null } &&
            cards!.Cards!.FirstExpiry == global, "expiring cards affect planning but never make a depleted account spendable");
        depleted.ResetCreditAvailableCount = 1;
        depleted.ResetCredits.Clear();
        Check(new QuotaBudget([cards, AccountBudget.Measure("D", depleted, false, now)])
            is { CardCount: 3, ExpiringCards: 1, Remaining: 0, Available: 50, Pace: 125, FirstCards.Name: "C" },
            "counts without details do not affect the planned allowance");

        var dual = Reading(Window(30, 2.5), Window(10, 84, 10080));
        ResetCredit Card(string id, double hours) => new() { Id = id, ExpiryKnown = true, ExpiresAt = now.AddHours(hours).ToUnixTimeSeconds() };
        dual.ResetCreditAvailableCount = 5;
        dual.ResetCredits = [Card("weekly", 24), Card("both", 2.5), Card("later", 90), Card("expired", -1), new() { Id = "unknown" }];
        var projected = AccountBudget.Measure("dual", dual, false, now)!;
        Check(projected is { Remaining: 10, Available: 130, Pace: 260, ExpiringCards: 2, Cards.Count: 4,
            Windows: [{ Available: 130 }, { Available: 210 }] }, "apply the cutoff independently, never sum the two window counts");
        Check(new QuotaBudget([a, projected]) is { Remaining: 20, Available: 80, Pace: 160, ExpiringCards: 2, FirstChoice.Name: "dual" },
            "average actual and projected balances separately across workspaces");
        Check(AccountBudget.Measure("dual", dual, false, now, global) is { ExpiringCards: 0, Available: 10, Pace: 150 },
            "earlier global reset removes later cards from both windows");
        dual.ResetCredits = [Card("weekly", 24)];
        dual.ResetCreditAvailableCount = 1;
        Check(AccountBudget.Measure("dual", dual, false, now) is { Available: 30, Pace: 60, Windows: [{ ExpiringCards: 0 }, { ExpiringCards: 1 }] },
            "a card after the short reset can relieve the weekly limit only");
        idle.ResetCredits = dual.ResetCredits;
        Check(AccountBudget.Measure("idle", idle, true, now) is { ExpiringCards: 0, Available: 100 }, "no invented cutoff for pending windows");
        half.OrdinaryUsageAllowed = false;
        Check(AccountBudget.Measure("blocked", half, false, now) is null, "blocked quota is not spendable");
        Check(Measure("bad", Window(50, 2), Window(60, 3)) is null &&
            Measure("missing", new QuotaWindow { DurationMinutes = 300, UsedPercent = 70 }) is null &&
            Measure("bad", Window(double.NaN, 2)) is null, "ambiguous, undated or invalid usage is excluded");
    }

    private static void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
}
