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
    public string Balance => L.F("剩余 {0}", "{0} left", Remaining);
    public string PaceLabel => L.F("总额度节奏", "Quota pace");
    public string Benchmark => L.F("均速 100%", "100% · Even pace");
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
    public string Countdown => budget.NextReset is { } next
        ? L.F("{0} 后重置", "Reset in {0}", WindowViewModel.CompactCountdown(next.At - now))
        : L.F("重置时间未定", "Reset unknown");
    public bool HasChoice => budget.FirstChoice is not null;
    public string? ChoiceName => budget.FirstChoice is { } first ? L.F("推荐账号 · {0}", "Suggested · {0}", first.Name) : null;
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
            var lines = new List<string>();
            if (budget.NextReset is { } next)
            {
                lines.Add(L.F("「{0}」的{1}额度将在 {2:MM-dd HH:mm} 重置。", "{0} · {1} quota resets {2:MM-dd HH:mm}.",
                    next.Name, Window(next.Minutes), next.At.ToLocalTime()));
                if (budget.FirstChoice is { } first)
                {
                    foreach (var window in first.Windows)
                    {
                        var reserve = window.ReserveAfter(next.At - now);
                        if (reserve > 0)
                            lines.Add(L.F("在此之前，建议「{0}」的{1}额度至少保留 {2:0.#}%。",
                                "Until then, keep at least {2:0.#}% of the {1} quota on {0}.",
                                first.Name, Window(window.Minutes), Math.Ceiling(reserve * 10) / 10));
                    }
                }
            }
            return string.Join(Environment.NewLine, lines);
        }
    }
    public string Explanation => (Guidance is { Length: > 0 } hint ? hint + Environment.NewLine : "") +
        L.F("节奏 = 剩余额度比例 ÷ 剩余时间比例。中线为均速 100%，最右端为 200% 或更高。",
            "Pace = quota left ÷ time left, both as percentages. The center marks 100% (even pace), the right end 200% or more.") + Environment.NewLine +
        L.F("每个账号的剩余和节奏各取 5 小时与周额度中的较低值，再按账号等权平均。",
            "Take the lower balance and the lower pace across each account’s limits, then average accounts equally.") +
        (budget.Included == budget.Total ? "" : Environment.NewLine +
            L.F("未核实、过期或缺少重置数据的账号未计入。", "Unverified, stale or incomplete readings are excluded."));
}
