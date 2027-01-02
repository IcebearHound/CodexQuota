using System.Windows;
using System.Windows.Controls;

namespace Quota.Desktop;

public sealed class WidgetPlacementPanel : StackPanel
{
    public WidgetPlacementPanel(MainWindow main, bool showFlyoutAction = false, bool inGuide = false)
    {
        var settings = main.GuideSettings;
        var section = inGuide ? new StackPanel() : SettingsControls.Section(this, L.F("任务栏小组件", "Taskbar widget"), "panel-bottom");
        if (inGuide) Children.Add(SettingsControls.Card(section));
        var taskbar = SettingsControls.Toggle(section, L.F("放置任务栏小组件", "Show taskbar widget"), "monitor",
            settings.TaskbarWidgetEnabled, enabled => main.SetGuideTaskbar(enabled, settings.TaskbarPlacement, inGuide),
            inGuide ? "" : L.F("开启后可调整位置、布局和额度节奏。", "Turn on to choose position, layout and quota pace."));
        var options = new StackPanel();
        SettingsControls.RevealWhenChecked(options, taskbar);
        section.Children.Add(options);

        SettingsControls.Divider(options);
        var title = L.F("任务栏位置", "Taskbar position");
        options.Children.Add(SettingsControls.Heading(title, "pin"));
        SettingsControls.Choices(options, title, [L.F("自动", "Auto"), L.F("靠左", "Left"), L.F("靠右", "Right")],
            ["auto", "left", "right"], ["monitor", "chevron-left", "chevron-right"], settings.TaskbarPlacement,
            side => main.SetGuideTaskbar(settings.TaskbarWidgetEnabled, side, inGuide), compact: inGuide);
        SettingsControls.Divider(options);
        options.Children.Add(SettingsControls.Heading("任务栏布局", "layout-grid", inGuide ? "" :
            L.F("同时应用于任务栏和展开面板，不影响主面板。", "Applies to the taskbar and flyout, not the main panel.")));
        SettingsControls.Choices(options, "任务栏布局", ["圆环模式", "状态条模式"], ["ring", "bar"], ["rotate-cw", "activity"],
            settings.DetailedTaskbar ? "bar" : "ring", value => main.SetTaskbarLayout(value == "bar"), compact: inGuide);

        if (!inGuide)
            SettingsControls.Toggle(options, L.F("显示总额度节奏", "Show overall quota pace"), "chart-column", settings.ShowTaskbarBudget,
                main.SetTaskbarBudgetVisibility, L.F("有空位时显示节奏竖条，中线代表均速 100%。悬停查看推荐账号和实际剩余。",
                    "Show a pace bar when space allows. The midpoint is 100%. Hover for the recommended account and quota left."));
        if (showFlyoutAction)
        {
            var flyout = SettingsControls.Action("展开任务栏账号面板", "layers", main.ShowWidgetAccounts);
            flyout.Margin = new Thickness(0, 6, 0, 0);
            options.Children.Add(flyout);
        }
        if (WindowsTaskbarSettings.SupportsWidgetsSwitch) Children.Add(new TaskbarWeatherPanel(main));
    }
}
