using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Quota.Desktop;

internal sealed class TaskbarWeatherPanel : ContentControl
{
    internal const string ToggleLabel = "显示系统小组件（天气）";

    public TaskbarWeatherPanel(MainWindow main)
    {
        var content = new StackPanel();
        Content = SettingsControls.Card(content);
        var toggle = SettingsControls.CreateToggle(ToggleLabel, "sun", false, main.GuideDemo
            ? L.F("演示模式，仅预览开关，不修改 Windows 设置。", "Demo mode. This switch previews the change without changing Windows settings.")
            : L.F("显示或隐藏 Windows 任务栏上的天气入口。切换时会打开系统任务栏设置。",
                "Show or hide the weather entry on the Windows taskbar. Changing this opens Windows Taskbar settings."));
        content.Children.Add(toggle);
        var feedback = DialogLayout.Text("", 12, true);
        feedback.Margin = new Thickness(25, 4, 0, 0);
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        content.Children.Add(feedback);
        var openSettings = SettingsControls.Action("打开 Windows 任务栏设置", "settings-2", () =>
        {
            if (!WindowsTaskbarSettings.OpenTaskbarSettings()) ShowFeedback(L.T("无法打开 Windows 任务栏设置，请从 Windows 设置中打开个性化和任务栏。"));
        });
        openSettings.Margin = new Thickness(25, 6, 0, 0);
        content.Children.Add(openSettings);

        Window? owner = null;
        Loaded += (_, _) =>
        {
            main.WindowsWidgetsChanged += Refresh;
            owner = Window.GetWindow(this);
            if (owner is not null) owner.Activated += Activated;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            main.WindowsWidgetsChanged -= Refresh;
            if (owner is not null) owner.Activated -= Activated;
            owner = null;
        };
        toggle.Click += async (_, _) => await main.SetWindowsWidgetsVisibleAsync(toggle.IsChecked == true);
        Refresh();

        void Activated(object? sender, System.EventArgs args) => Refresh();
        void ShowFeedback(string message)
        {
            feedback.Text = message;
            feedback.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        void Refresh()
        {
            var managed = !main.GuideDemo && WindowsTaskbarSettings.WidgetsBlockedByPolicy;
            var visible = main.GuideDemo ? main.PreviewWindowsWidgets : managed ? false : WindowsTaskbarSettings.WidgetsVisible;
            var pending = main.ChangingWindowsWidgets;
            toggle.IsChecked = visible;
            toggle.IsEnabled = !pending && !managed && visible.HasValue;
            var failure = main.LastWindowsWidgetsChange is { } change && change.Visible != visible
                ? change.Result : WindowsTaskbarSettings.ChangeResult.Applied;
            openSettings.Visibility = !pending && !managed && (!visible.HasValue || failure != WindowsTaskbarSettings.ChangeResult.Applied)
                ? Visibility.Visible : Visibility.Collapsed;
            ShowFeedback(pending ? L.F("正在切换 Windows 小组件…", "Changing Windows Widgets…")
                : managed ? L.F("Windows 策略已关闭此入口。", "Windows policy has turned off this entry.")
                : !visible.HasValue ? L.T("无法读取系统设置，请使用 Windows 任务栏设置调整。")
                : failure == WindowsTaskbarSettings.ChangeResult.SettingsUnavailable ? L.T("无法打开 Windows 任务栏设置，请从 Windows 设置中打开个性化和任务栏。")
                : failure == WindowsTaskbarSettings.ChangeResult.SwitchUnavailable ? L.T("Windows 未能修改该设置，请使用 Windows 任务栏设置调整。")
                : "");
        }
    }
}
