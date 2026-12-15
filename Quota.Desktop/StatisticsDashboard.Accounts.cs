using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Quota.Core;

namespace Quota.Desktop;

internal sealed record StatisticsAccount(string Key, string Name, bool Current);

public partial class StatisticsDashboard
{
    private readonly AccountQuotaHistory accountHistory;
    private readonly Func<StatisticsAccount[]> accounts;
    private readonly Func<QuotaBudgetView>? readBudget;
    internal void RefreshBudget(QuotaBudgetView? current = null)
    {
        if (AccountsTab.IsChecked != true) return;
        BudgetPanel.DataContext = current ?? readBudget?.Invoke();
        BudgetPanel.Visibility = BudgetPanel.DataContext is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed record AccountRow(string Key, string Name, string Stamp, string Remaining, double Percent,
        bool HasReading, string Loss, string Pace, UsageReport Report);
    private sealed record ResetRow(string Due, string Early, string Detail);
    private bool renderingAccounts;
    private int Minutes => LongWindow.IsChecked == true ? 10080 : 300;
    internal void RefreshAccountPage() { if (ready && AccountsTab.IsChecked == true) RenderAccounts(); }
    private void PageChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        Render();
        if (ReferenceEquals(sender, ConsumptionTab)) _ = RefreshTokenHistory();
    }
    private void AccountSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ready && !renderingAccounts && AccountRows.SelectedItem is AccountRow row) RenderAccountTrend(row);
    }
    private void RenderAccounts()
    {
        RefreshBudget();
        var now = DateTimeOffset.Now; var weekly = Minutes == 10080;
        CompareTitle.Text = L.F("账号对比", "Compare accounts");
        ShortWindow.Content = L.F("5 小时", "5-hour"); LongWindow.Content = L.F("每周", "Weekly");
        string[] headings = [L.F("账号 / 读取时间", "Account / last read"), L.F("上次剩余", "Last remaining"),
            L.F("下降（百分点）", "Loss (pp)"), L.F("速率（百分点/h）", "Rate (pp/h)")];
        ColumnHeadings.Children.Clear(); ColumnHeadings.ColumnDefinitions.Clear();
        for (var i = 0; i < headings.Length; i++)
        {
            ColumnHeadings.ColumnDefinitions.Add(new() { Width = new(i == 0 ? 1.6 : 1, GridUnitType.Star) });
            var label = Small(headings[i]); label.TextWrapping = TextWrapping.Wrap;
            Grid.SetColumn(label, i); ColumnHeadings.Children.Add(label);
        }
        var rows = accounts().Select(a =>
        {
            var rep = accountHistory.Report(a.Key, now, days);
            var last = accountHistory.Latest(a.Key, Minutes);
            var pace = weekly ? rep.Total.WeekPace : rep.Total.ShortPace;
            var stamp = (a.Current ? L.F("当前 · ", "Active · ") : "") + (last is null ? L.F("等待采样", "Awaiting sample") : At(last.At));
            return new AccountRow(a.Key, a.Name, stamp, last is null ? "—" : $"{last.Remaining:0.#}%", last?.Remaining ?? 0, last != null,
                pace.HasValue ? FormatValue(weekly ? rep.Total.WeekLoss : rep.Total.ShortLoss) : "—",
                pace.HasValue ? FormatValue(pace.Value) : "—", rep);
        }).ToArray();
        var key = AccountRows.SelectedValue as string;
        renderingAccounts = true;
        AccountRows.ItemsSource = rows;
        AccountRows.SelectedItem = rows.FirstOrDefault(r => r.Key == key) ?? rows.FirstOrDefault();
        renderingAccounts = false;
        AccountsEmpty.Text = L.F("等待 Codex 订阅账号的额度读数。", "Waiting for a Codex subscription account.");
        AccountsEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        AccountDetail.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (AccountRows.SelectedItem is AccountRow row) RenderAccountTrend(row);
    }
    private void RenderAccountTrend(AccountRow row)
    {
        var weekly = Minutes == 10080; var rep = row.Report;
        var pace = weekly ? rep.Total.WeekPace : rep.Total.ShortPace;
        AccountTrendTitle.Text = row.Name + "  ·  " + (weekly ? L.F("每周额度下降速率", "Weekly quota loss rate") : L.F("5 小时额度下降速率", "5-hour quota loss rate"));
        AccountTrendHint.Text = pace.HasValue
            ? L.F("可比读数覆盖 {0:0.#} 小时 · 速率按观测时长加权", "{0:0.#} hours of comparable readings · time-weighted rate",
                (weekly ? rep.Total.WeekSeconds : rep.Total.ShortSeconds) / 3600)
            : L.F("等待同一周期的可比读数后，才计算下降百分点和每小时速率。", "Loss and hourly rate need comparable readings from the same cycle.");
        var marks = new List<ChartResetMark>();
        var cycles = accountHistory.Cycles(row.Key, Minutes, rep).ToArray();
        var natural = L.F("原定自然重置", "Scheduled reset");
        var early = L.F("非自然重置", "Early reset");
        NaturalLegend.Text = "○  " + natural; EarlyLegend.Text = "◆  " + early;
        DueHeader.Text = natural; EarlyHeader.Text = L.F("非自然重置 · 首次观测", "Early reset · first observed");
        void Mark(DateTimeOffset at, bool isEarly)
        {
            var position = (at.LocalDateTime - rep.Start).TotalDays / days;
            if (position >= 0 && position < 1)
                marks.Add(new(position, isEarly, (isEarly ? EarlyHeader.Text : natural) + " · " + At(at)));
        }
        foreach (var c in cycles)
        {
            Mark(DateTimeOffset.FromUnixTimeSeconds(c.ScheduledAt), false);
            if (c.EarlyObservedAt is { } seen) Mark(seen, true);
        }
        var series = rep.Trend.Select(v => weekly ? v.WeekPace : v.ShortPace).ToArray();
        var ticks = Enumerable.Range(0, series.Length).Select(i => days == 1 ? $"{i:00}:00" : rep.Start.AddDays(i).ToString("MM/dd")).ToArray();
        AccountTrend.SetSeries(series, ticks, false, L.F("百分点/h", "pp/h"), weekly ? "DataViolet" : "DataTeal", marks.ToArray());
        var latest = accountHistory.Latest(row.Key, Minutes);
        ResetLedger.ItemsSource = cycles.Select(c => new ResetRow(At(DateTimeOffset.FromUnixTimeSeconds(c.ScheduledAt))
            + (c.EarlyObservedAt is null && latest?.ResetsAt is { } due && Math.Abs((double)due - c.ScheduledAt) <= 120 &&
                due > DateTimeOffset.Now.ToUnixTimeSeconds() ? L.F(" · 最新计划", " · latest schedule") : ""),
            c.EarlyObservedAt is { } e ? "◆  " + At(e) : "—",
            c.EarlyAfter is { } lower && c.EarlyObservedAt is { } upper
                ? L.F("在 {0} 至 {1} 两次读取之间观测到提前重置。", "Reset observed between the readings at {0} and {1}.", At(lower), At(upper))
                : L.F("服务端报告的计划时间，未观测到提前重置。", "Server schedule; no early reset observed."))).ToArray();
        NoCycles.Text = L.F("此期间没有重置时间记录。", "No reset times recorded in this period.");
        NoCycles.Visibility = cycles.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private static string At(DateTimeOffset time) => time.ToLocalTime().ToString("MM-dd HH:mm");
}
