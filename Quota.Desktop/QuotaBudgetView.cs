using System;
using System.Collections.Generic;
using System.Linq;
using Quota.Core;

namespace Quota.Desktop;

internal sealed class QuotaBudgetView(QuotaBudget budget, DateTimeOffset now)
{
    public static QuotaBudgetView Create(IEnumerable<AccountGroupViewModel> groups, DateTimeOffset now, int refreshMinutes)
    {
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
                    var name = workspaces.Count == 1 ? group.Name : L.F("{0} · 工作区 {1}", "{0} · workspace {1}", group.Name, i + 1);
                    yield return !account.IsCached && !account.HasError && account.Snapshot is { } snapshot &&
                        snapshot.FetchedAt <= now && now - snapshot.FetchedAt <= maxAge
                        ? AccountBudget.Measure(name, snapshot, account.WeeklyTimerPending, now) : null;
                }
            }
        }
        return new(new QuotaBudget(Readings()), now);
    }

    private static string Percent(double? value) => value switch
    {
        null => "—", > 0 and < 1 => "<1%", > 999 => ">999%", _ => $"{value:0}%"
    };
    private static string Window(int minutes) => minutes == 300 ? L.F("5 小时", "5-hour") : L.F("周", "weekly");
    public string Balance => L.F("实际剩余 {0}", "{0} left", Remaining) + (Coverage.Length == 0 ? "" : " · " + Coverage);
    public string PaceCaption => HasPace ? L.F("总额度节奏 {0}", "Quota pace {0}", Pace) : L.F("总额度", "Total quota");
    public string Hint => HasPace
        ? Priority + Environment.NewLine + Balance + Environment.NewLine +
          L.F("中线为均速 100%。点击查看账号额度。", "The center marks an even pace (100%). Click for account quotas.")
        : L.F("暂无有效读数，请刷新额度。", "No live readings. Refresh quota to try again.");
    public string AccessibleName => L.F("查看账号额度：{0}，{1}，{2}，{3}", "View account quotas: {0}, {1}, {2}, {3}", Priority, Action, PaceCaption, Countdown);
    public bool HasPace => budget.Pace.HasValue;
    public double PaceValue => budget.Pace ?? 0;
    public string Remaining => Percent(budget.Remaining);
    public string Pace => Percent(budget.Pace);
    public string Coverage => budget.Included == budget.Total ? "" :
        L.F("计入 {0}/{1}", "{0}/{1} counted", budget.Included, budget.Total);
    private bool LowBalance => budget.FirstChoice?.Remaining <= WindowViewModel.AlertThreshold;
    public string Action => budget.Pace switch
    {
        null => L.F("等待读数", "Awaiting data"),
        0 => L.F("等待重置", "Wait for reset"),
        _ when LowBalance => L.F("只做短任务", "Small tasks only"),
        < 90 => L.F("放慢使用", "Slow down"),
        > 110 => L.F("可多用一些", "Room to spare"),
        _ => L.F("均匀使用", "On track")
    };
    public string Color => budget.Pace switch
    {
        null => ThemeService.SecondaryColor, 0 => ThemeService.DangerColor,
        < 90 => ThemeService.WarningColor, _ => LowBalance ? ThemeService.WarningColor : ThemeService.AccentColor
    };
    public string Priority => budget.FirstChoice is { } first ? L.F("先用「{0}」", "Use {0} first", first.Name)
        : budget.Included == 0 ? L.F("请刷新额度", "Refresh quota") : L.F("可用额度已耗尽", "No quota left");
    public string PaceLabel => L.F("总节奏", "Pace");
    public string StripHint => HasPace
        ? $"{PaceCaption} · {Action}{Environment.NewLine}{Priority}{Environment.NewLine}{Balance}{Environment.NewLine}" +
          L.F("中线为均速 100%，顶端为 200% 或更高。", "The midpoint is an even pace (100%); the top is 200% or more.")
        : Hint;
    public bool Caution => budget.Pace < 90 || LowBalance;
    public string PriorityLabel => L.F("优先使用", "Use first");
    public string PriorityName => budget.FirstChoice?.Name ?? Priority;
    public string Countdown => budget.NextReset is { } next
        ? L.F("{0} 后重置", "Reset in {0}", WindowViewModel.CompactCountdown(next.At - now))
        : HasPace ? L.F("重置时间未定", "Reset unknown") : "";
    public bool HasChoice => budget.FirstChoice is not null;
    public string QuotaLegend => L.F("剩余额度", "Quota left");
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
        public string TimeText => Percent(Time);
    }
    public string Guidance
    {
        get
        {
            if (budget.NextReset is not { } next) return HasPace ? Countdown : Priority;
            var sameAccount = next.Name == budget.FirstChoice?.Name;
            var reset = sameAccount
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
            return reset + (sameAccount
                ? L.F("此前建议至少保留{0}。", " Until then, keep at least {0}.", amounts)
                : L.F("此前建议为「{0}」至少保留{1}。", " Until then, keep at least {1} on {0}.", first.Name, amounts));
        }
    }
    public string Explanation => Guidance + Environment.NewLine +
        L.F("节奏 = 剩余额度比例 ÷ 剩余时间比例。中线为均速 100%，最右端为 200% 或更高。",
            "Pace = quota left ÷ time left, both as percentages. The center marks 100% (even pace), the right end 200% or more.") + Environment.NewLine +
        L.F("每个账号的剩余和节奏各取 5 小时与周额度中的较低值，再按账号等权平均。",
            "Take the lower balance and the lower pace across each account’s limits, then average accounts equally.") +
        (budget.Included == budget.Total ? "" : Environment.NewLine +
            L.F("未核实、过期或缺少重置数据的账号未计入。", "Unverified, stale or incomplete readings are excluded."));
}
