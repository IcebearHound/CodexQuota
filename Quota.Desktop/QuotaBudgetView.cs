using System;
using System.Collections.Generic;
using System.Linq;
using Quota.Core;

namespace Quota.Desktop;

internal sealed class QuotaBudgetView(QuotaBudget budget, DateTimeOffset now, PromotionalReset? notice = null)
{
    public static QuotaBudgetView Create(IEnumerable<AccountGroupViewModel> groups, DateTimeOffset now, int refreshMinutes,
        PromotionalReset? notice = null)
    {
        if (notice is not { IsAnnouncement: true } || notice.ExpectedAt <= now || notice.WatchUntil < now) notice = null;
        var global = notice?.Kind == PromotionalResetKind.Global ? notice.ExpectedAt : null;
        var maxAge = TimeSpan.FromMinutes(Math.Max(15, refreshMinutes + 1));
        IEnumerable<AccountBudget?> Readings()
        {
            foreach (var group in groups)
            {
                if (group.IsApi) continue;
                var workspaces = group.Workspaces;
                if (workspaces.Count == 0) yield return null;
                for (var i = 0; i < workspaces.Count; i++)
                {
                    var account = workspaces[i];
                    // Keep the distinguishing number visible when a narrow meter trims a long name.
                    var name = workspaces.Count == 1 ? group.Name : L.F("工作区 {0} · {1}", "workspace {0} · {1}", i + 1, group.Name);
                    yield return !account.IsCached && !account.HasError && account.Snapshot is { } snapshot &&
                        snapshot.FetchedAt <= now && now - snapshot.FetchedAt <= maxAge
                        ? AccountBudget.Measure(name, snapshot, account.WeeklyTimerPending, now, global) : null;
                }
            }
        }
        return new(new QuotaBudget(Readings()), now, notice);
    }

    private static string Percent(double? value, bool estimated = false) => value switch
    {
        null => "—", > 999 => ">999%",
        >= .1 and < 1 when estimated => $"≈{value:0.0}%",
        > 0 and < 1 => "<1%", > 0 when estimated => $"≈{value:0}%", _ => $"{value:0}%"
    };
    private static string Window(int minutes) => minutes == 300 ? L.F("5 小时", "5-hour") : L.F("周", "weekly");
    public bool IncludesCards => budget.ExpiringCards > 0;
    public string ActualBalance => L.F("实际剩余 {0}", "{0} left", Remaining);
    public string CardBalance => FormatCardBalance("含 {0} 张临期卡累计可用 {1}");
    public string CompactCardBalance => FormatCardBalance("含{0}张临期卡累计 {1}");
    private string FormatCardBalance(string format) => IncludesCards
        ? L.F(format, budget.ExpiringCards == 1 ? "Total with {0} expiring card: {1}" : "Total with {0} expiring cards: {1}",
            budget.ExpiringCards, Percent(budget.Available, true)) : "";
    public string Balance => ActualBalance + (IncludesCards ? " · " + CardBalance : "") + (Coverage.Length == 0 ? "" : " · " + Coverage);
    public string PaceCaption => IncludesCards ? L.F("含卡节奏 {0}", "Pace with cards {0}", Pace)
        : HasPace ? L.F("总额度节奏 {0}", "Quota pace {0}", Pace) : L.F("总额度", "Total quota");
    public string MeterCaption => IncludesCards ? L.F("节奏 {0}", "Pace {0}", Pace) : PaceCaption;
    public string MeterDetail => IncludesCards ? L.F("实际 {0}", "{0} left", Remaining) : Priority;
    public string MeterCards => IncludesCards
        ? L.F("含{0}张卡 {1}", budget.ExpiringCards == 1 ? "With 1 card {1}" : "With {0} cards {1}", budget.ExpiringCards, Percent(budget.Available, true))
        : CardLabel;
    public string ResetIcon => budget.NextReset?.IsGlobal == true ? "globe" : "rotate-cw";
    public bool ShowMeter5h => budget.NextReset is { IsGlobal: false, Minutes: 300 };
    public bool ShowFlyout5h => ShowMeter5h && notice?.Kind != PromotionalResetKind.Global;
    // The aggregate selects the actual deadline from a workspace. Display names can be identical or masked.
    private bool PriorityResetsNext => ReferenceEquals(budget.NextScheduledReset, budget.FirstChoice?.NextScheduledReset);
    public string? MeterResetOwner => budget.NextReset is { IsGlobal: false } next && (IncludesCards || !PriorityResetsNext)
        ? next.Name : null;
    public bool ShowMeterResetOwner => MeterResetOwner is not null;
    private QuotaDeadline? OtherReset => PriorityResetsNext ? null : budget.NextScheduledReset;
    public string FlyoutPriority => OtherReset is null ? PriorityName : Priority;
    public string FlyoutDetail => OtherReset switch
    {
        { Minutes: 300 } next => next.Name,
        { } next => $"{next.Name} · {Window(next.Minutes)}",
        null => HasChoice ? L.F("优先使用", "Use first") : ""
    };
    public string MeterCountdown => budget.NextReset is { } next
        ? (next.IsGlobal ? "≈" : "") + WindowViewModel.CompactCountdown(next.At - now)
        : L.F("未定", "TBD");
    public string Hint => HasPace
        ? Priority + Environment.NewLine + Balance + Environment.NewLine + ResetSummary + ResetDetails + Environment.NewLine +
          L.F("中线为均速 100%。点击查看账号额度。", "The center marks an even pace (100%). Click for account quotas.")
        : L.F("暂无有效读数，请刷新额度。", "No live readings. Refresh quota to try again.");
    public string AccessibleName => L.F("查看账号额度：{0}，{1}，{2}，{3}", "View account quotas: {0}, {1}, {2}, {3}", Priority, Action, PaceCaption, ResetSummary) + Environment.NewLine + Balance + ResetDetails;
    public bool HasPace => budget.Pace.HasValue;
    public double PaceValue => budget.Pace ?? 0;
    public string Remaining => Percent(budget.Remaining);
    public string Pace => Percent(budget.Pace, budget.UsesForecast || IncludesCards);
    public string Coverage => budget.Included == budget.Total ? "" :
        L.F("计入 {0}/{1}", "{0}/{1} counted", budget.Included, budget.Total);
    private bool LowBalance => budget.Remaining == 0 || budget.FirstChoice?.Remaining <= WindowViewModel.AlertThreshold;
    public string Action => budget.Pace switch
    {
        null => L.F("等待读数", "Awaiting data"),
        _ when budget.Remaining == 0 && budget.CardCount > 0 => L.F("可手动重置", "Use a reset card"),
        0 => L.F("等待重置", "Wait for reset"),
        _ when LowBalance && budget.FirstChoice?.ExpiringCards > 0 => L.F("留意用卡时间", "Check card expiry"),
        _ when LowBalance => L.F("只做短任务", "Small tasks only"),
        < 90 => L.F("放慢使用", "Slow down"),
        > 110 => L.F("可多用一些", "Room to spare"),
        _ => L.F("均匀使用", "On track")
    };
    public string Color => budget.Pace switch
    {
        null => ThemeService.SecondaryColor, _ when budget.Remaining == 0 => ThemeService.DangerColor,
        < 90 => ThemeService.WarningColor, _ => LowBalance ? ThemeService.WarningColor : ThemeService.AccentColor
    };
    public string PriorityName => budget.FirstChoice?.Name ?? (budget.Included == 0
        ? L.F("请刷新额度", "Refresh quota") : L.F("当前额度已耗尽", "No quota left"));
    public string Priority => HasChoice ? L.F("先用「{0}」", "Use {0} first", PriorityName) : PriorityName;
    public string PaceLabel => IncludesCards ? L.F("含卡", "+ cards") : L.F("总节奏", "Pace");
    public string StripHint => HasPace
        ? $"{PaceCaption} · {Action}{Environment.NewLine}{Priority}{Environment.NewLine}{Balance}{Environment.NewLine}{ResetSummary}{ResetDetails}{Environment.NewLine}" +
          L.F("中线为均速 100%，顶端为 200% 或更高。", "The midpoint is an even pace (100%); the top is 200% or more.")
        : Hint;
    public bool Caution => budget.Pace < 90 || LowBalance;
    public string Countdown
    {
        get
        {
            if (!HasPace) return "";
            var cycle = budget.NextScheduledReset is { } next ? WindowViewModel.CompactCountdown(next.At - now) : null;
            if (notice is not { Kind: PromotionalResetKind.Global })
                return cycle is null ? L.F("重置时间未定", "Reset unknown") : L.F("{0} 后重置", "Reset in {0}", cycle);
            var global = notice.ExpectedAt is { } at
                ? L.F("全局 ≈{0}", "Global ≈{0}", WindowViewModel.CompactCountdown(at - now))
                : L.F("全局未定", "Global TBD");
            if (cycle is null) return global;
            // With both clocks visible, keep the window label on the natural one regardless of their order.
            var scheduled = budget.NextScheduledReset?.Minutes == 300
                ? L.F("自然(5h) {0}", "Cycle (5h) {0}", cycle) : L.F("自然 {0}", "Cycle {0}", cycle);
            return budget.NextReset?.IsGlobal == true ? global + " · " + scheduled : scheduled + " · " + global;
        }
    }
    private string ResetSummary
    {
        get
        {
            if (budget.NextScheduledReset is not { } next) return Countdown;
            var summary = notice?.Kind == PromotionalResetKind.Global
                ? Countdown + Environment.NewLine + ScheduledReset(next)
                : L.F("「{0}」的{1}额度 · {2}（{3:MM-dd HH:mm}）", "{0} · {1} quota · {2} ({3:MMM d HH:mm})",
                    next.Name, Window(next.Minutes), Countdown, next.At.ToLocalTime());
            if (!PriorityResetsNext && budget.FirstChoice?.NextScheduledReset is { } recommended)
                summary += Environment.NewLine + L.F("推荐账号 · {0}（{1}）· {2:MM-dd HH:mm} 重置",
                    "Recommended · {0} ({1}) · Resets {2:MMM d HH:mm}",
                    recommended.Name, Window(recommended.Minutes), recommended.At.ToLocalTime());
            return summary;
        }
    }
    private static string ScheduledReset(QuotaDeadline next) =>
        L.F("自然重置 · {0:MM-dd HH:mm} · {1}（{2}）", "Cycle reset · {0:MMM d HH:mm} · {1} ({2})",
            next.At.ToLocalTime(), next.Name, Window(next.Minutes));
    public bool HasCardLabel => budget.CardCount > 0 || HasPace && notice?.Kind == PromotionalResetKind.Banked;
    public string CardLabel => budget.CardCount > 0 ? L.F("重置卡 ×{0}", "Cards ×{0}", budget.CardCount)
        : HasCardLabel ? L.F("重置卡预告", "Cards announced") : "";
    private string ResetDetails
    {
        get
        {
            if (!HasPace) return "";
            var details = "";
            if (notice is not null)
            {
                var title = notice.Kind == PromotionalResetKind.Global ? L.F("全局重置", "Global reset") : L.F("重置卡发放", "Card grant");
                details += Environment.NewLine + (notice.ExpectedAt is { } at
                    ? L.F("{0} · 预计 {1:MM-dd HH:mm}", "{0} · Expected {1:MMM d HH:mm}", title, at.ToLocalTime())
                    : L.F("{0} · 时间未定", "{0} · Time TBD", title));
                if (budget.UsesForecast)
                    details += Environment.NewLine + L.F("各周期按较早的重置时间估算节奏，到账以刷新为准。",
                        "Pace uses the earlier reset per window. Refresh to verify delivery.");
                if (notice.Kind == PromotionalResetKind.Banked && budget.CardCount == 0)
                    details += Environment.NewLine + L.F("发放后需在 Codex 手动使用。", "Redeem manually in Codex after the grant.");
            }
            if (budget.FirstCards is { } cards)
            {
                details += Environment.NewLine + L.F("重置卡 {0} 张", "Reset cards: {0}", budget.CardCount);
                details += cards.FirstExpiry is { } expiry
                    ? L.F(" · 最早到期 {0:MM-dd HH:mm}（{1}）", " · First expiry: {0:MMM d HH:mm} ({1})", expiry.ToLocalTime(), cards.Name)
                    : L.F(" · {0} 可用", " · Available on {0}", cards.Name);
                details += Environment.NewLine + (IncludesCards
                    ? L.F("累计可用按每次用完再手动重置估算，提前用卡会损失余量。",
                        "Totals assume you spend each allowance before manually resetting. Resetting early forfeits the rest.")
                    : L.F("请在 Codex 手动使用，本周期未计入节奏。", "Redeem manually in Codex. Not counted toward this cycle’s pace."));
            }
            return details;
        }
    }
    public bool HasChoice => budget.FirstChoice is not null;
    public string QuotaLegend => IncludesCards ? L.F("实际剩余", "Left now") : L.F("剩余额度", "Quota left");
    public string TimeLegend => L.F("剩余时间", "Time left");
    public IEnumerable<WindowComparison> Comparisons => budget.FirstChoice?.Windows.OrderBy(w => w.Minutes)
        .Select(w => new WindowComparison(w)) ?? [];

    internal sealed class WindowComparison(WindowBudget window)
    {
        public string Label => window.Minutes == 300 ? L.F("5 小时", "5-hour") : L.F("每周", "Weekly");
        public double Remaining => window.Remaining;
        public double Time => 100 * window.TimeLeft.TotalMinutes / window.Minutes;
        public bool Behind => Remaining < Time;
        public string QuotaText => Percent(Remaining);
        public string CardText => window.ExpiringCards > 0 ? $"{Label} {Percent(window.Available, true)}" : "";
        public string TimeText => Percent(Time, window.UsesForecast);
    }
    private string CycleGuidance
    {
        get
        {
            if (budget.NextScheduledReset is not { } next) return HasPace ? L.F("自然重置时间未定", "Cycle reset unknown") : Priority;
            if (budget.NextReset?.IsGlobal == true) return ScheduledReset(next);
            var reset = PriorityResetsNext
                ? L.F("{1}额度将在 {0:MM-dd HH:mm} 重置。", "{1} quota resets {0:MM-dd HH:mm}.", next.At.ToLocalTime(), Window(next.Minutes))
                : L.F("「{0}」的{1}额度将在 {2:MM-dd HH:mm} 重置。", "{0} · {1} quota resets {2:MM-dd HH:mm}.",
                    next.Name, Window(next.Minutes), next.At.ToLocalTime());
            if (budget.FirstChoice is not { } first) return reset;
            var reserves = new List<string>();
            foreach (var window in first.Windows)
            {
                var reserve = window.ReserveAfter(next.At - now);
                if (reserve > 0)
                    reserves.Add(L.F("{0}额度 {1:0.#}%", "{1:0.#}% of the {0} quota", Window(window.Minutes), Math.Ceiling(reserve * 10) / 10));
            }
            if (reserves.Count == 0) return reset;
            var amounts = string.Join(L.F("、", " and "), reserves);
            return reset + (PriorityResetsNext
                ? L.F("此前建议至少保留{0}。", " Until then, keep at least {0}.", amounts)
                : L.F("此前建议为「{0}」至少保留{1}。", " Until then, keep at least {1} on {0}.", first.Name, amounts));
        }
    }
    public string Guidance
    {
        get
        {
            var projection = string.Join(" · ", Comparisons.Select(w => w.CardText).Where(text => text.Length > 0));
            return (projection.Length == 0 ? "" : L.F("含卡累计可用：{0}", "Total with cards: {0}", projection) + Environment.NewLine)
                + CycleGuidance + ResetDetails;
        }
    }
    public string Explanation => Guidance + Environment.NewLine +
        (IncludesCards ? L.F("含卡节奏 =（实际剩余 + 本周期内到期的卡数 × 100%）÷ 剩余时间比例。",
            "Pace with cards = (quota left + 100% per card expiring within the window) ÷ fraction of time left.")
            : L.F("节奏 = 剩余额度比例 ÷ 剩余时间比例。中线为均速 100%，最右端为 200% 或更高。",
            "Pace = quota left ÷ time left, both as percentages. The center marks 100% (even pace), the right end 200% or more.")) + Environment.NewLine +
        L.F("每个账号的剩余和节奏各取 5 小时与周额度中的较低值，再按账号等权平均。",
            "Take the lower balance and the lower pace across each account’s limits, then average accounts equally.") +
        (budget.Included == budget.Total ? "" : Environment.NewLine +
            L.F("未核实、过期或缺少重置数据的账号未计入。", "Unverified, stale or incomplete readings are excluded."));
}
