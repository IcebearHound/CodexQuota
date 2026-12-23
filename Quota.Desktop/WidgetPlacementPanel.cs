using System.Windows;
using System.Windows.Controls;

namespace Quota.Desktop;

public sealed class WidgetPlacementPanel : StackPanel
{
    public WidgetPlacementPanel(MainWindow main, bool showFlyoutAction = false, bool inGuide = false)
    {
        var settings = main.GuideSettings;
        var placement = inGuide ? new StackPanel() : SettingsControls.Section(this, L.F("任务栏小组件", "Taskbar widget"), "panel-bottom",
            L.F("位置与布局实时生效，独立于主面板精简布局。", "Position and layout apply immediately, independently of the main compact layout."));
        if (inGuide) Children.Add(SettingsControls.Card(placement));
        var taskbar = SettingsControls.CreateToggle(L.F("放置任务栏小组件", "Show taskbar widget"), "monitor", settings.TaskbarWidgetEnabled);
        placement.Children.Add(taskbar);
        if (!inGuide)
            SettingsControls.Toggle(placement, L.F("显示账号建议", "Show account recommendation"), "chart-column", settings.ShowTaskbarBudget,
                main.SetTaskbarBudgetVisibility, L.F("有空位时，在任务栏常驻条显示「先用…」和总额度节奏。展开面板仍显示建议。",
                    "When space allows, show which account to use first and the overall quota pace on the taskbar strip. The flyout still shows the recommendation."));
        SettingsControls.Divider(placement);
        var title = L.F("任务栏位置", "Taskbar position");
        placement.Children.Add(SettingsControls.Heading(title, "pin"));
        var choices = SettingsControls.Choices(placement, title, [L.F("自动", "Auto"), L.F("靠左", "Left"), L.F("靠右", "Right")],
            ["auto", "left", "right"], ["monitor", "chevron-left", "chevron-right"], settings.TaskbarPlacement,
            side => main.SetGuideTaskbar(settings.TaskbarWidgetEnabled, side), compact: inGuide);
        choices.IsEnabled = settings.TaskbarWidgetEnabled;
        Button? flyout = null;
        if (showFlyoutAction)
        {
            flyout = SettingsControls.Action("展开任务栏账号面板", "layers", main.ShowWidgetAccounts);
            flyout.Margin = new Thickness(0, 6, 0, 0);
            flyout.IsEnabled = settings.TaskbarWidgetEnabled;
            placement.Children.Add(flyout);
        }
        void ToggleWidget(bool enabled)
        {
            main.SetGuideTaskbar(enabled, settings.TaskbarPlacement);
            choices.IsEnabled = enabled;
            if (flyout is not null) flyout.IsEnabled = enabled;
        }
        taskbar.Checked += (_, _) => ToggleWidget(true);
        taskbar.Unchecked += (_, _) => ToggleWidget(false);
        if (!inGuide && WindowsTaskbarSettings.SupportsWidgetsSwitch) Children.Add(new TaskbarWeatherPanel(main));
        var layout = inGuide ? placement : SettingsControls.Section(this, L.T("任务栏布局"), "layout-grid",
            L.F("任务栏小组件和展开面板使用同一种布局。", "The taskbar widget and its expanded panel use the same layout."));
        if (inGuide)
        {
            SettingsControls.Divider(layout);
            layout.Children.Add(SettingsControls.Heading(L.T("任务栏布局"), "layout-grid"));
        }
        SettingsControls.Choices(layout, "任务栏布局", ["圆环模式", "状态条模式"], ["ring", "bar"], ["rotate-cw", "activity"], settings.DetailedTaskbar ? "bar" : "ring", value => main.SetTaskbarLayout(value == "bar"), compact: inGuide);
        if (inGuide && WindowsTaskbarSettings.SupportsWidgetsSwitch) Children.Add(new TaskbarWeatherPanel(main));
    }
}
