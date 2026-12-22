using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;

public partial class StatisticsDashboard : UserControl
{
    private readonly UsageStatistics history;
    private readonly bool demo;
    private readonly Func<bool> tpsEnabled, saveFailed;
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly RadioButton[] cards = new RadioButton[4];
    private readonly TextBlock[] captions = new TextBlock[4], numbers = new TextBlock[4], units = new TextBlock[4];
    private static readonly string[] Colors = ["DataTeal", "DataBlue", "DataAmber", "DataViolet"];
    private int days = 7, metric;
    private bool ready;

    internal StatisticsDashboard(UsageStatistics history, bool demo, Func<bool> tpsEnabled, Func<bool> saveFailed,
        AccountQuotaHistory? accountHistory = null, Func<StatisticsAccount[]>? accounts = null,
        Func<IProgress<int>, Task<LocalTokenHistory>>? readTokenHistory = null, Func<QuotaBudgetView>? readBudget = null)
    {
        this.history = history; this.demo = demo; this.tpsEnabled = tpsEnabled; this.saveFailed = saveFailed;
        this.accountHistory = accountHistory ?? new(); this.accounts = accounts ?? (() => []);
        this.readTokenHistory = readTokenHistory;
        this.readBudget = readBudget;
        InitializeComponent();
        BuildMetrics();
        ready = true; Render();
        refresh.Tick += (_, _) => { Render(); if (ConsumptionTab.IsChecked == true) _ = RefreshTokenHistory(); };
        Loaded += (_, _) => { Render(); refresh.Start(); L.LanguageChanged += OnLanguage; };
        Unloaded += (_, _) => { refresh.Stop(); L.LanguageChanged -= OnLanguage; };
        SizeChanged += (_, _) => ApplyWidth();
    }

    private void ApplyWidth()
    {
        var compact = ActualWidth < 490;
        MetricPicker.Columns = compact ? 2 : 4;
        Grid.SetColumn(RangePicker, compact ? 0 : 1);
        Grid.SetRow(RangePicker, compact ? 1 : 0);
        RangePicker.Margin = compact ? new(0, 8, 0, 0) : new(0);
    }

    private void OnLanguage(object? sender, EventArgs e) => Render();
    private void RangeChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        days = int.Parse((string)((RadioButton)sender).Tag, CultureInfo.InvariantCulture); Render();
    }
    private void BuildMetrics()
    {
        for (int i = 0; i < cards.Length; i++)
        {
            var index = i;
            var caption = captions[i] = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            var dot = new Border { Width = 7, Height = 7, CornerRadius = new(2), Margin = new(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(Border.BackgroundProperty, Colors[i]);
            var label = new DockPanel(); label.Children.Add(dot); label.Children.Add(caption);
            var number = numbers[i] = new() { FontSize = 27, FontWeight = FontWeights.SemiBold };
            var unit = units[i] = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Bottom, Margin = new(5, 0, 0, 5) };
            unit.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var row = new WrapPanel { Margin = new(0, 3, 0, 0) }; row.Children.Add(number); row.Children.Add(unit);
            var content = new StackPanel(); content.Children.Add(label); content.Children.Add(row);
            var card = cards[i] = new() { GroupName = "Metric", Content = content, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new(9, 6, 4, 5), Margin = new(2, 1, 2, 1), Style = (Style)FindResource("StatChoice") };
            card.Checked += (_, _) => { metric = index; if (ready) Render(); };
            MetricPicker.Children.Add(card);
        }
        cards[0].IsChecked = true;
    }

    private void Render()
    {
        var report = history.Report(DateTimeOffset.Now, days);
        var totals = report.Total;
        var comparing = AccountsTab.IsChecked == true;
        var breakingDown = ConsumptionTab.IsChecked == true;
        OverviewTab.Content = L.F("本机概览", "Device overview"); AccountsTab.Content = L.F("账号额度", "Account quotas");
        ConsumptionTab.Content = L.F("消耗明细", "Usage breakdown");
        OverviewPage.Visibility = comparing || breakingDown ? Visibility.Collapsed : Visibility.Visible;
        AccountsPage.Visibility = comparing ? Visibility.Visible : Visibility.Collapsed;
        ConsumptionPage.Visibility = breakingDown ? Visibility.Visible : Visibility.Collapsed;
        OverviewTitle.Text = L.T("使用统计"); AutomationProperties.SetHeadingLevel(OverviewTitle, AutomationHeadingLevel.Level1);
        var activeDays = days == 1 ? (totals.Working > 0 ? 1 : 0) : report.Trend.Count(bin => bin.Working > 0);
        var endDate = report.End.ToString(report.Start.Year == report.End.Year ? "MM.dd" : "yyyy.MM.dd");
        DateRange.Text = (days == 1 ? report.End.ToString("yyyy.MM.dd") : $"{report.Start:yyyy.MM.dd}  —  {endDate}")
            + (!comparing && !breakingDown && days > 1 && totals.Observed > 0 ? L.F("   ·   活跃 {0} 天", activeDays == 1 ? "   ·   1 active day" : "   ·   {0} active days", activeDays) : "")
            + (demo ? L.F("   ·   演示数据", "   ·   Demo data") : "");
        DateRange.TextWrapping = TextWrapping.Wrap;
        Today.Content = L.F("今天", "Today"); Week.Content = L.F("近 7 天", "7 days"); Month.Content = L.F("近 30 天", "30 days");
        StorageNote.Text = saveFailed()
            ? L.F("统计暂未能写入磁盘，将自动重试。", "Could not save statistics to disk. Saving will be retried.")
            : breakingDown
                ? L.F("仅查看最近 30 天的本机数据。未采样时段留空。", "Shows the last 30 days of local data. Unsampled periods are blank.")
                : L.F("仅在本机保留最近 30 天的统计。未采样时段留空。", "Statistics stay on this device for 30 days. Unsampled periods are blank.");
        if (comparing) { RenderAccounts(); return; }
        if (breakingDown) { RenderConsumption(); return; }
        string[] names = [L.F("运行时长", "Working time"), L.F("工作时平均 TPS", "Working TPS"), L.F("5 小时额度下降", "5-hour quota loss"), L.F("每周额度下降", "Weekly quota loss")];
        var minutes = totals.Working < 3600;
        double?[] values = [totals.Observed > 0 ? totals.Working / (minutes ? 60 : 3600) : null, totals.AverageTps, totals.ShortPace, totals.WeekPace];
        var paceUnit = L.F("百分点/h", "pp/h");
        string[] suffixes = [minutes ? L.F("分钟", "min") : L.F("小时", "h"), "token/s", paceUnit, paceUnit];
        for (int i = 0; i < cards.Length; i++)
        {
            captions[i].Text = names[i]; numbers[i].Text = values[i] is { } v ? FormatValue(v, i < 2) : "—";
            units[i].Text = suffixes[i];
            AutomationProperties.SetName(cards[i], $"{names[i]}: {numbers[i].Text} {suffixes[i]}");
        }
        var perHour = days == 1;
        TrendTitle.Text = names[metric] + (perHour ? L.F(" · 按小时", " by hour") : L.F(" · 按天", " by day"));
        TrendHint.Text = metric switch
        {
            0 => L.F("至少一个本机会话正在执行的时长，并行任务不重复计时。", "Time with at least one local chat running. Parallel tasks count once."),
            1 => L.F("按运行时长加权的本机输出速率，取自最近 60 秒的日志读数。", "Local 60-second output readings, averaged over sampled working time."),
            _ => L.F("只比较当时活动账号同一周期的读数；0 表示未观测到下降。", "Only comparable readings from the active sign-in are counted. Zero means no loss was observed.")
        };
        if (metric == 1 && !tpsEnabled()) TrendHint.Text += L.F(" TPS 采样已关闭。", " TPS sampling is off.");
        var series = report.Trend.Select(bin => metric switch
        {
            0 => bin.Observed > 0 ? bin.Working / (perHour ? 60 : 3600) : null,
            1 => bin.AverageTps, 2 => bin.ShortPace, _ => bin.WeekPace
        }).ToArray();
        var ticks = Enumerable.Range(0, series.Length).Select(i => perHour ? $"{i:00}:00" : report.Start.AddDays(i).ToString("MM/dd")).ToArray();
        TrendUnit.Text = metric == 0 ? (perHour ? L.F("分钟", "min") : L.F("小时", "h")) : suffixes[metric];
        Trend.SetSeries(series, ticks, metric == 0, TrendUnit.Text, Colors[metric]);
        NoTrend.Visibility = series.Any(v => v.HasValue) ? Visibility.Collapsed : Visibility.Visible;
        NoTrend.Text = metric switch
        {
            0 => L.F("这段时间还没有活动采样", "No activity sampled in this period"),
            1 when !tpsEnabled() => L.F("在「设置 → 额度监测」开启本机输出速率即可记录", "Turn on local output rate in Settings → Quota monitoring to record TPS"),
            1 => L.F("等待运行中会话的输出读数", "Waiting for output readings from a running chat"),
            _ => L.F("需要同一账号、同一重置周期内的两次额度读数", "Two readings from the same account and reset period are needed")
        };
        RenderHeat(report);
    }

    private void RenderHeat(UsageReport report)
    {
        HeatTitle.Text = L.F("工作时段", "Working hours");
        HeatHint.Text = L.F("按本地时间查看一周各时段累计运行了多久。", "Total working time by weekday and local hour.");
        var cells = report.Heatmap;
        var topHour = Enumerable.Range(0, 24).Select(h => (Hour: h, Sum: Enumerable.Range(0, 7).Sum(d => cells[d, h].Working))).MaxBy(p => p.Sum);
        PeakTime.Text = topHour.Sum > 0 ? L.F("最活跃  {0:00}:00–{1:00}:00", "Busiest  {0:00}:00–{1:00}:00", topHour.Hour, topHour.Hour + 1) : "";
        var max = cells.Cast<UsageTotals>().Max(v => v.Working);
        HeatGrid.Children.Clear(); HeatGrid.ColumnDefinitions.Clear(); HeatGrid.RowDefinitions.Clear();
        HeatGrid.ColumnDefinitions.Add(new() { Width = new(34) });
        for (int h = 0; h < 24; h++) HeatGrid.ColumnDefinitions.Add(new());
        void Place(UIElement el, int row, int col, int span = 1)
        { Grid.SetRow(el, row); Grid.SetColumn(el, col); Grid.SetColumnSpan(el, span); HeatGrid.Children.Add(el); }
        string[] weekdays = L.IsEnglish ? ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"] : ["周一", "周二", "周三", "周四", "周五", "周六", "周日"];
        HeatGrid.RowDefinitions.Add(new() { Height = new(18) });
        for (int h = 0; h < 24; h += 3) Place(Small($"{h:00}"), 0, h + 1, 3);
        for (int day = 0; day < 7; day++)
        {
            if (days == 1 && day != ((int)report.End.DayOfWeek + 6) % 7) continue;
            var row = HeatGrid.RowDefinitions.Count;
            HeatGrid.RowDefinitions.Add(new() { Height = new(19) });
            Place(Small(weekdays[day]), row, 0);
            for (int h = 0; h < 24; h++)
            {
                var cell = cells[day, h];
                var block = Swatch(cell.Observed > 0, max > 0 ? cell.Working / max : 0);
                block.ToolTip = $"{weekdays[day]}  {h:00}:00–{h + 1:00}:00  ·  " + (cell.Observed > 0
                    ? L.F("运行 {0:0.#} 分钟", "{0:0.#} min working", cell.Working / 60) : L.F("无采样", "No sample"));
                AutomationProperties.SetName(block, (string)block.ToolTip);
                Place(block, row, h + 1);
            }
        }
        HeatLegend.Children.Clear();
        void Key(bool observed, double ratio)
        { var swatch = Swatch(observed, ratio); swatch.Width = 15; swatch.Height = 13; HeatLegend.Children.Add(swatch); }
        Key(false, 0); HeatLegend.Children.Add(Small(L.F(" 无采样     少 ", " No sample     Less ")));
        foreach (double level in new[] { 0d, .25, .5, .75, 1d }) Key(true, level);
        HeatLegend.Children.Add(Small(L.F(" 多", " More")));
    }
    private static Border Swatch(bool observed, double ratio)
    {
        var block = new Border { Margin = new(1.5), CornerRadius = new(2), BorderThickness = new(observed ? 0 : 1), Background = Brushes.Transparent };
        block.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        if (observed)
        {
            var fill = new Border { CornerRadius = new(2), Opacity = .13 + .87 * Math.Sqrt(Math.Clamp(ratio, 0, 1)) };
            fill.SetResourceReference(Border.BackgroundProperty, "DataTeal"); block.Child = fill;
        }
        return block;
    }
    private static TextBlock Small(string text)
    {
        var result = new TextBlock { Text = text, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        result.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); return result;
    }
    internal static string FormatValue(double value, bool oneDecimal = false)
    {
        var step = oneDecimal ? .1 : .01;
        return value > 0 && value < step ? $"<{step}" : value.ToString(oneDecimal ? "0.#" : "0.##");
    }
}
