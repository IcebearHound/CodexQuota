using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private readonly UsageStatistics usageStatistics;
    private readonly AccountQuotaHistory accountQuotaHistory;
    private readonly CodexUsageRollouts usageRollouts;
    internal const string StatisticsPage = "使用统计";
    private StatisticsDashboard? statisticsDashboard;
    private DateTimeOffset nextStatisticsSave;
    private bool statisticsSaveFailed;

    private void StatisticsClick(object sender, RoutedEventArgs e) => ShowStatistics();
    private void BudgetClick(object sender, RoutedEventArgs e) => ShowBudget();
    internal void ShowBudget()
    {
        if (exiting) return;
        ShowStatistics();
        GetStatisticsDashboard().AccountsTab.IsChecked = true;
        settingsScroll?.ScrollToTop();
    }

    private void ShowStatistics()
    {
        if (!exiting) ShowSettingsPage(StatisticsPage);
    }

    private QuotaBudgetView ReadQuotaBudget() =>
        QuotaBudgetView.Create(visibleAccounts, DateTimeOffset.UtcNow, settings.RefreshMinutes, ResetStatus.Current);

    private void UpdateBudget()
    {
        var budget = ReadQuotaBudget();
        BudgetSummary.Content = budget;
        statisticsDashboard?.RefreshBudget(budget);
    }

    private StatisticsDashboard GetStatisticsDashboard() =>
        statisticsDashboard ??= new(usageStatistics, demo, () => settings.ShowTokenRate, () => statisticsSaveFailed, accountQuotaHistory, StatisticsAccounts,
            demo ? null : progress => usageRollouts.ReadAsync(DateTimeOffset.Now, lifetime.Token, progress), ReadQuotaBudget);

    private void SaveStatistics(bool closing = false)
    {
        var now = DateTimeOffset.UtcNow;
        if (demo || (!closing && now < nextStatisticsSave)) return;
        nextStatisticsSave = now.AddMinutes(2);
        usageStatistics.Prune(now);
        accountQuotaHistory.Prune(now);
        statisticsSaveFailed = false;
        try { usageStatistics.Save(store); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { statisticsSaveFailed = true; }
        try { accountQuotaHistory.Save(store); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { statisticsSaveFailed = true; }
    }

    private void RecordAccountQuota(AccountViewModel source, UsageSnapshot snapshot)
    {
        var key = AccountQuotaHistory.KeyFor(source.Record.Id, snapshot);
        if (key is null) return;
        // Use a single healthy source for a workspace; a slightly older mirror can report a lower used
        // percentage than the local login. Alternating between them would count the same loss twice.
        if (!source.Record.IsCurrent && accounts.Any(other => other != source && !other.Record.IsApi &&
            (other.Record.IsCurrent || string.CompareOrdinal(other.Record.Id, source.Record.Id) < 0) &&
            !other.HasError && !other.IsCached && other.Snapshot is { } seen &&
            snapshot.FetchedAt - seen.FetchedAt <= QuotaPaceHistory.Lookback && AccountQuotaHistory.KeyFor(other.Record.Id, seen) == key)) return;
        accountQuotaHistory.Observe(source.Record.Id, snapshot, !source.IsCached && !source.HasError &&
            AccountQuotaHistory.KeyFor(source.Record.Id, source.Snapshot) == key);
    }

    private StatisticsAccount[] StatisticsAccounts()
    {
        var rows = accounts.Where(a => !a.Record.IsApi)
            .GroupBy(a => AccountQuotaHistory.KeyFor(a.Record.Id, a.Snapshot) ?? "source/" + a.Record.Id)
            .Select(g =>
            {
                var label = g.OrderByDescending(a => a.Record.CustomName).ThenByDescending(a => a.Managed).First();
                var name = label.Record.IsCurrent && !label.Record.CustomName && !demo && label.Snapshot?.Email is { Length: > 0 } email
                    ? settings.Privacy ? AccountViewModel.MaskEmail(email) : email : label.Name;
                return new StatisticsAccount(g.Key, name, g.Any(a => a.Record.IsCurrent && !a.IsCached && !a.HasError && a.Snapshot != null));
            }).ToList();
        var known = rows.Select(r => r.Key).ToHashSet();
        foreach (var key in accountQuotaHistory.Keys.Where(k => !known.Contains(k)))
            rows.Add(new(key, L.F("历史账号", "Past account") + " · " + key[..6], false));
        var duplicates = rows.GroupBy(row => row.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return rows.Select(r => duplicates.Contains(r.Name) ? r with { Name = r.Name + " · " + r.Key[^Math.Min(6, r.Key.Length)..] } : r)
            .OrderByDescending(r => r.Current).ToArray();
    }

    private void SeedDemoQuota(string id, Func<DateTimeOffset, double, double, UsageSnapshot> snapshot, DateTimeOffset now, double shortUsed, double weekUsed)
    {
        var end = now.AddHours(-2); var start = end.AddDays(-6);
        var shortDue = start.AddHours(5); var weekDue = start.AddDays(5.5);
        double shortCount = 0, weeklyCount = 0;
        var n = 0;
        for (var at = start; at <= end; at = at.AddMinutes(30), n++)
        {
            if (n == 225 || at >= shortDue) { shortDue = at.AddHours(5); shortCount = 0; }
            if (n == 225) { weekDue = at.AddDays(7); weeklyCount = 0; }
            var work = (at.LocalDateTime.Hour is >= 8 and < 21 ? 1 : .14) * (.72 + .28 * Math.Cos(n / 42d + shortUsed));
            shortCount += work * shortUsed / 11; weeklyCount += work * weekUsed / 220;
            var sample = snapshot(at, shortCount, weeklyCount);
            sample.Buckets[0].Windows[0].ResetsAt = shortDue.ToUnixTimeSeconds();
            sample.Buckets[0].Windows[1].ResetsAt = weekDue.ToUnixTimeSeconds();
            accountQuotaHistory.Observe(id, sample, n != 0);
        }
        accountQuotaHistory.Observe(id, snapshot(now, shortUsed, weekUsed), false);
    }

    private static UsageStatistics DemoStatistics(DateTime localNow)
    {
        var hours = new Dictionary<DateTime, UsageTotals>();
        var random = new Random(41);
        for (var day = localNow.Date.AddDays(1 - UsageStatistics.RetentionDays); day <= localNow.Date; day = day.AddDays(1))
        {
            var intensity = 0.45 + random.NextDouble() * 0.55;
            for (int h = 0; h < 24; h++)
            {
                var hour = day.AddHours(h);
                if (hour >= localNow || h < 6 || h > 22 || random.NextDouble() < .07) continue;
                var observed = Math.Min(3600, (localNow - hour).TotalSeconds);
                var working = Math.Max(0, (1 - Math.Min(Math.Abs(h - 10) / 4d, Math.Abs(h - 16) / 5d)))
                    * intensity * (.25 + random.NextDouble() * .75) * observed;
                var tps = 9 + random.NextDouble() * 18;
                hours[hour] = new(observed, working, working, working * tps, observed, working / 570, observed, working / 5200);
            }
        }
        return new(hours);
    }
}
