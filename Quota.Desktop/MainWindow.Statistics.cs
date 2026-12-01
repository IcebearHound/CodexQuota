using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private readonly UsageStatistics usageStatistics;
    private StatisticsWindow? statisticsWindow;
    private DateTimeOffset nextStatisticsSave;
    private bool statisticsSaveFailed;

    private void StatisticsClick(object sender, RoutedEventArgs e) => ShowStatistics();
    private void ShowStatistics()
    {
        if (exiting) return;
        if (statisticsWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate(); return;
        }
        var window = new StatisticsWindow(usageStatistics, demo, () => settings.ShowTokenRate, () => statisticsSaveFailed)
            { Topmost = Topmost };
        statisticsWindow = window;
        window.Closed += (_, _) => statisticsWindow = null;
        window.Show();
    }

    private void SaveStatistics(bool closing = false)
    {
        var now = DateTimeOffset.UtcNow;
        if (demo || (!closing && now < nextStatisticsSave)) return;
        nextStatisticsSave = now.AddMinutes(2);
        usageStatistics.Prune(now);
        try { usageStatistics.Save(store); statisticsSaveFailed = false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { statisticsSaveFailed = true; }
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
