using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using Quota.Core;

namespace Quota.Desktop;

public partial class StatisticsDashboard
{
    private readonly Func<IProgress<int>, Task<LocalTokenHistory>>? readTokenHistory;
    private int tokenProgress;
    private LocalTokenHistory? tokenHistory;
    private bool readingTokens;
    private bool tokenReadFailed;
    private UsageGrouping grouping;
    private ConsumptionRow[] displayedRows = [];
    private sealed record ConsumptionRow(string Label, string Tokens, string ShortLoss, string WeekLoss, string Description, string Detail);

    private async Task RefreshTokenHistory()
    {
        if (readTokenHistory is null || readingTokens) return;
        readingTokens = true;
        tokenProgress = 0;
        RenderConsumption();
        var progress = new Progress<int>(percent =>
        {
            if (!readingTokens || tokenHistory is not null || percent <= tokenProgress) return;
            tokenProgress = percent;
            ConsumptionStatus.Text = ReadingStatus();
        });
        try { tokenHistory = await readTokenHistory(progress); tokenReadFailed = false; }
        catch (OperationCanceledException) { return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { tokenReadFailed = true; }
        finally
        {
            readingTokens = false;
            if (ConsumptionTab.IsChecked == true) RenderConsumption();
        }
    }

    private string ReadingStatus() => tokenProgress > 0
        ? L.F("正在读取本机 Token 日志… {0}%", "Reading local token logs… {0}%", tokenProgress)
        : L.F("正在读取本机 Token 日志…", "Reading local token logs…");

    private void GroupingChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        grouping = ReferenceEquals(sender, ByTime) ? UsageGrouping.Time : ReferenceEquals(sender, ByModel) ? UsageGrouping.Model :
            ReferenceEquals(sender, ByProject) ? UsageGrouping.Project : UsageGrouping.Task;
        RenderConsumption();
        if (ConsumptionRows.Items.Count > 0) ConsumptionRows.ScrollIntoView(ConsumptionRows.Items[0]);
    }

    private void RenderConsumption()
    {
        var now = DateTimeOffset.Now;
        if (demo) tokenHistory ??= DemoTokens(now.LocalDateTime);
        var data = tokenHistory ?? LocalTokenHistory.Empty;
        if (tokenReadFailed) data = data with { Partial = true };
        var report = history.Breakdown(data, now, days, grouping);
        var byTime = grouping == UsageGrouping.Time;
        TokenTotalLabel.Text = L.F("Token 总量", "Total tokens");
        ShortTotalLabel.Text = L.F("5 小时额度下降", "5-hour quota loss");
        WeekTotalLabel.Text = L.F("每周额度下降", "Weekly quota loss");
        TokenTotalValue.Text = Tokens(report.Total.Tokens);
        TokenTotalValue.ToolTip = TokenDetail(report.Total.Tokens);
        ShortTotalValue.Text = Loss(report.Total.ShortLoss, unit: true);
        WeekTotalValue.Text = Loss(report.Total.WeekLoss, unit: true);
        ByTask.Content = L.F("按任务", "Task"); ByProject.Content = L.F("按项目", "Project");
        ByModel.Content = L.F("按模型", "Model"); ByTime.Content = L.F("按时间段", "Time");
        GroupHeader.Text = grouping switch
        {
            UsageGrouping.Task => L.F("任务 / 会话", "Task / chat"),
            UsageGrouping.Project => L.F("项目目录", "Project folder"),
            UsageGrouping.Model => L.F("模型", "Model"),
            _ => days == 1 ? L.F("本地小时", "Local hour") : L.F("本地日期", "Local date")
        };
        TokensHeader.Text = "Tokens";
        ShortHeader.Text = L.F("5 小时", "5-hour"); WeekHeader.Text = L.F("每周", "Weekly");
        AutomationProperties.SetName(ConsumptionRows, GroupHeader.Text + " · " + L.F("Token 与额度下降", "Tokens and quota loss"));
        ConsumptionHint.Text = byTime
            ? L.F("Token 来自本机会话日志；额度是当时活动账号观测到的下降百分点。", "Tokens come from local chat logs. Quota loss is the observed drop for the active account, in percentage points.")
            : L.F("Token 来自本机会话日志。额度按百分点计；只在一个小时内能匹配到单一订阅分组时估算（≈）。",
                "Tokens come from local chat logs. Quota is in percentage points; ≈ marks estimates for hours with just one matching subscription group.");
        var labels = report.Rows.ToDictionary(row => row, row => Label(row, data));
        var duplicateLabels = labels.Where(p => p.Key.Key is { Length: > 0 })
            .GroupBy(p => p.Value, StringComparer.CurrentCultureIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var noData = report.Total == default;
        ConsumptionRow Display(UsageBreakdownRow row)
        {
            var label = labels[row];
            if (duplicateLabels.Contains(label) && row.Key is { Length: > 0 } key)
            {
                if (grouping == UsageGrouping.Task) label += " · " + key[^Math.Min(6, key.Length)..];
                if (grouping == UsageGrouping.Project) label = key;
            }
            var estimated = !byTime && !row.Unattributed;
            var details = TokenDetail(row.Usage.Tokens);
            var shortLoss = Loss(row.Usage.ShortLoss, estimated); var weekLoss = Loss(row.Usage.WeekLoss, estimated);
            var header = row.Key is { Length: > 0 } && grouping == UsageGrouping.Project ? row.Key : label;
            var description = $"{label} · {details} · {ShortHeader.Text} {shortLoss} · {WeekHeader.Text} {weekLoss}";
            return new ConsumptionRow(label, Tokens(row.Usage.Tokens), shortLoss, weekLoss, description, $"{header}\n{details}");
        }
        var rows = report.Rows.Where(row => !row.Unattributed &&
            (!byTime || !noData && (days != 1 || row.Time!.Value.Hour <= now.LocalDateTime.Hour))).Select(Display).ToArray();
        var unattributed = report.Rows.FirstOrDefault(row => row.Unattributed);
        // Until the first read finishes, a blank token table is not evidence of missing attribution.
        var footer = tokenHistory is not null && unattributed is not null ? Display(unattributed) : null;
        if (!Equals(UnattributedUsage.Content, footer)) UnattributedUsage.Content = footer;
        UnattributedRow.Visibility = footer is not null ? Visibility.Visible : Visibility.Collapsed;
        if (!displayedRows.SequenceEqual(rows))
        {
            displayedRows = rows;
            ConsumptionRows.ItemsSource = rows;
        }
        ConsumptionRows.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ConsumptionColumns.Visibility = rows.Length == 0 && footer is null ? Visibility.Collapsed : Visibility.Visible;
        ConsumptionStatus.Text = tokenReadFailed
            ? L.F("暂时无法读取本机 Token 日志，将自动重试。", "Could not read local token logs. Reading will be retried.")
            : readingTokens && tokenHistory is null
                ? ReadingStatus()
                : data.Partial
                    ? L.F("部分日志无法读取。Token 可能不完整，额度暂不归因。", "Some logs could not be read. Token totals may be incomplete and quota attribution is paused.")
                    : report.Total.Tokens.Total == 0
                        ? L.F("此期间没有记录到本机 Token 用量。", "No local token usage was recorded in this period.")
                        : footer is not null && !report.Rows.Any(r => !r.Unattributed && (r.Usage.ShortLoss > 0 || r.Usage.WeekLoss > 0))
                            ? L.F("额度下降的时段都无法匹配到唯一的订阅分组。切换到「按时间段」查看实测下降。", "No hour with a quota drop matched a single subscription group. Select Time to see measured quota loss.")
                            : "";
        ConsumptionStatus.Visibility = ConsumptionStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private string Label(UsageBreakdownRow row, LocalTokenHistory data)
    {
        if (row.Unattributed) return L.F("未归因额度", "Unattributed quota");
        if (row.Time is { } time) return days == 1 ? $"{time:HH}:00–{time.Hour + 1:00}:00" : time.ToString("MM-dd");
        if (row.Key is not { Length: > 0 } id) return grouping == UsageGrouping.Project
            ? L.F("未知项目", "Unknown project") : L.F("未知模型", "Unknown model");
        if (grouping == UsageGrouping.Project) return Path.GetFileName(id) is { Length: > 0 } name ? name : id;
        if (grouping == UsageGrouping.Task) return data.Titles.TryGetValue(id, out var title) && !string.IsNullOrWhiteSpace(title)
            ? title : L.F("会话 {0}", "Chat {0}", id[..Math.Min(8, id.Length)]);
        return id;
    }

    private static string Tokens(TokenTotals tokens) => tokens.Total > 0 ? tokens.Total.ToString("N0") : "—";
    private static string TokenDetail(TokenTotals tokens) => tokens.Total > 0
        ? L.F("{0:N0} Tokens · 输入 {1:N0}（缓存 {2:N0}） · 输出 {3:N0}",
            "{0:N0} tokens · input {1:N0} (cached {2:N0}) · output {3:N0}", tokens.Total, tokens.Input, tokens.CachedInput, tokens.Output)
        : L.F("无 Token 记录", "No token record");
    private static string Loss(double? value, bool estimated = false, bool unit = false) => value is { } loss
        ? (estimated ? "≈" : "") + FormatValue(loss) + (unit ? L.F(" 点", " pp") : "") : "—";

    private static LocalTokenHistory DemoTokens(DateTime now)
    {
        var slices = new List<TokenUsageSlice>();
        string[] titles = ["Dashboard polish", "Usage export", "Quota recovery", "Setup regression", "API client", "Window layout"];
        string[] projects = [@"D:\Work\CodexQuota", @"D:\Work\Workbench", @"D:\Work\Notes"];
        string[] models = ["gpt-5.2-codex", "gpt-5.1-codex", "gpt-5.1"];
        var random = new Random(18);
        for (var offset = 0; offset < UsageStatistics.RetentionDays; offset++)
            for (var h = 8; h <= 20; h += 3)
            {
                var hour = now.Date.AddDays(-offset).AddHours(h);
                if (hour > now) continue;
                var task = random.Next(titles.Length);
                var input = random.Next(5000, 180000); var output = random.Next(700, 24000);
                slices.Add(new(hour, titles[task], projects[task / 2], models[(task + h + offset) % models.Length],
                    true, new(input + output, input, input * 2 / 3, output)));
            }
        return new(slices.ToArray(), titles.ToDictionary(title => title));
    }
}
