using System;
using System.Globalization;
using System.Linq;
using System.Windows.Controls;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    public HeaderMetricsViewModel HeaderMetrics { get; } = new();
    public TokenRateViewModel TokenRate => HeaderMetrics.TokenRate;

    internal void BuildMonitoringOptions(Panel parent, bool inGuide = false)
    {
        var section = SettingsControls.Section(parent, L.F("顶栏速率", "Header metrics"), "activity", inGuide ? "" :
            L.F("两项默认开启，显示在主面板和精简小组件的顶栏；任务栏有空位时也会显示。", "Both are on by default. They appear in the dashboard and compact widget headers, and on the taskbar when there is room."));
        var tokenHint = inGuide ? L.F("最近 60 秒的平均输出速度。", "Average output over the last 60 seconds.") : TokenRateViewModel.Explanation;
        var quotaHint = inGuide ? L.F("当前账号每小时平均消耗的额度。", "Average hourly quota use for the active account.") :
            L.F("当前账号同一额度窗口最近一小时的平均消耗。接口读数不变时显示「未见变化」；重置或采样不足时显示「—」。",
                "Average quota use for the active account over the last hour. If readings stay the same, shows “No change”. A dash indicates a reset or too few samples.");
        SettingsControls.Toggle(section, L.F("本机输出速率（TPS）", "Local output rate (TPS)"), "activity", settings.ShowTokenRate,
            on => SetMonitoringOption(true, on, inGuide), tokenHint);
        SettingsControls.Toggle(section, L.F("额度消耗速率", "Quota consumption rate"), "minus", settings.ShowQuotaPace,
            on => SetMonitoringOption(false, on, inGuide), quotaHint);
        if (!inGuide) BuildQuotaRecoveryOptions(parent);
    }

    private void SetMonitoringOption(bool tokenRate, bool enabled, bool fromGuide)
    {
        if (tokenRate)
        {
            settings.ShowTokenRate = enabled;
            if (!demo && !enabled) activity = activity with { OutputTokensPerSecond = null };
        }
        else settings.ShowQuotaPace = enabled;
        ApplyMonitoringOptions();
        taskbarWidget?.QueueAlignment();
        SaveSettings();
        if (tokenRate && enabled && !demo) _ = ReadActivityAsync();
        if (fromGuide && settingsPage == "额度监测") QueueSettingsRender();
        else if (!fromGuide) guideWindow?.RefreshMonitoringOptions();
    }

    private void ApplyMonitoringOptions()
    {
        UpdateTokenRate();
        UpdateActiveQuotaPace();
    }

    private void UpdateTokenRate() => TokenRate.Update(settings.ShowTokenRate, activity.OutputTokensPerSecond);
    private void UpdateActiveQuotaPace() => HeaderMetrics.QuotaPace.Update(settings.ShowQuotaPace,
        accounts.FirstOrDefault(account => account.Record.IsCurrent));
}

public sealed class HeaderMetricsViewModel
{
    public TokenRateViewModel TokenRate { get; } = new();
    public ActiveQuotaPaceViewModel QuotaPace { get; } = new();
}

public sealed class ActiveQuotaPaceViewModel : Observable
{
    public bool Enabled { get; private set; }
    public string CompactValue { get; private set; } = "—";
    public string Hint { get; private set; } = "";

    public void Update(bool enabled, AccountViewModel? active)
    {
        var window = active is { HasError: false, IsCached: false, Record.IsCurrent: true }
            ? active.FocusWindow : null;
        var title = L.F("当前活动账号 · 额度消耗速率", "Active account · quota consumption rate");
        var reading = window?.CurrentQuotaPace;
        var value = reading is { } measured ? FormatRate(measured.PercentagePointsPerHour) : "—";
        var detail = reading is { } sample ? DescribeReading(sample, value)
            : L.F("等待同一额度窗口的有效采样。", "Waiting for valid readings from the same quota window.");
        var hint = window is null ? $"{title}\n{detail}" : $"{title}\n{active!.Name} · {window.Label}\n{detail}";
        if ((Enabled, CompactValue, Hint) == (enabled, value, hint)) return;
        (Enabled, CompactValue, Hint) = (enabled, value, hint);
        Raise("");
    }

    private static string FormatRate(double rate)
    {
        if (rate == 0) return L.F("未见变化", "No change");
        var hourly = rate.ToString("0.00", CultureInfo.InvariantCulture);
        if (hourly != "0.00") return hourly + "/h";
        var daily = (rate * 24).ToString("0.00", CultureInfo.InvariantCulture);
        return daily == "0.00" ? "<0.01/d" : daily + "/d";
    }

    private static string DescribeReading(QuotaPaceReading reading, string value)
    {
        var minutes = (int)reading.ObservedFor.TotalMinutes;
        var period = reading.ObservedFor == QuotaPaceHistory.Lookback ? L.F("近 1 小时", "Last hour")
            : minutes > 0 ? L.F("近 {0} 分钟", "Last {0} min", minutes)
            : L.F("采样不足 1 分钟", "Less than 1 min sampled");
        return reading.PercentagePointsPerHour == 0
            ? L.F("{0}：未观测到变化。", "{0}: no change observed.", period)
            : L.F("{0}平均：{1}", "{0} average: {1}", period, value);
    }
}

public sealed class TokenRateViewModel : Observable
{
    internal static string Explanation => L.F("按本机会话日志统计最近 60 秒的平均输出 token/s。日志按批更新，不代表实时生成速度。",
        "Output tokens per second, averaged over the last 60 seconds of local Codex logs. Logs update in batches, not as tokens are generated.");
    public bool Enabled { get; private set; }
    public string Label { get; private set; } = "";
    public string Value { get; private set; } = "—";
    public string CompactValue { get; private set; } = "TPS —";
    public string Hint { get; private set; } = "";

    internal void Update(bool enabled, double? rate)
    {
        if (!enabled)
        {
            if (Enabled) { Enabled = false; Raise(nameof(Enabled)); }
            return;
        }
        var label = L.F("本机输出 TPS", "Local output TPS");
        var value = rate is { } measured ? L.F("{0:0.##} token/s", "{0:0.##} tokens/s", measured) : "—";
        var compactValue = rate is { } output ? $"TPS {output:0.##}" : "TPS —";
        var hint = rate is null ? Explanation + L.F(" 正在等待可用的用量样本。", " Waiting for usable usage samples.") : value + "\n" + Explanation;
        if (Enabled && Label == label && Value == value && Hint == hint) return;
        (Enabled, Label, Value, CompactValue, Hint) = (true, label, value, compactValue, hint);
        Raise("");
    }
}
