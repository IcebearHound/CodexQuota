using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Desktop;

internal static class WeatherWidgetsSmoke
{
    public static async Task Run(GuideWindow guide, MainWindow main, string[] args)
    {
        Check(WindowsTaskbarSettings.SupportsWidgetsSwitch, "Weather Widgets smoke requires Windows 11");
        var original = WindowsTaskbarSettings.WidgetsVisible
            ?? throw new InvalidOperationException("Could not read the current Windows Widgets setting");
        if (!main.GuideDemo) Check(!WindowsTaskbarSettings.WidgetsBlockedByPolicy, "Windows policy blocks Widgets");
        var previewIndex = Array.IndexOf(args, "--preview-dir");
        var output = previewIndex >= 0 ? args[previewIndex + 1] : null;
        if (output is not null) Directory.CreateDirectory(output);

        Descendants<RadioButton>(guide).Single(tab => tab.GroupName == "guide-chapters" &&
            AutomationProperties.GetName(tab) == "Widget placement").IsChecked = true;
        await Settle(guide);
        main.OpenTaskbarSettings();
        var settings = Application.Current.Windows.OfType<Window>().Single(window => window.Title == L.T("设置"));
        await Settle(settings);
        var initial = !main.GuideDemo && original;
        Check(Toggle(guide).IsChecked == initial && Toggle(settings).IsChecked == initial, "Both pages read the same initial state");
        Check(!QuotaWidget(settings).IsChecked.GetValueOrDefault() && Toggle(settings).IsEnabled,
            "The system switch works independently of the Codex taskbar widget");

        try
        {
            await Click(guide, !initial);
            Check(Toggle(settings).IsChecked == !initial, "Guide changes are reflected in Settings");
            if (output is not null) ProductScreenshotSmoke.Capture(guide, output, "guide-weather-en.png");

            main.SetGuideLanguage("zh-CN");
            await Settle(settings);
            Check(Toggle(settings).IsChecked == !initial, "Localized Settings retains the current state");
            if (output is not null) ProductScreenshotSmoke.Capture(settings, output, "settings-weather-zh.png");
            await Click(settings, initial);
            Check(Toggle(guide).IsChecked == initial, "Settings changes are reflected in the Guide");
            if (main.GuideDemo)
                Check(WindowsTaskbarSettings.WidgetsVisible == original, "Demo never changes Windows");
        }
        finally
        {
            if (!main.GuideDemo && WindowsTaskbarSettings.WidgetsVisible != original)
                Check(await WindowsTaskbarSettings.SetWidgetsVisibleAsync(original) == WindowsTaskbarSettings.ChangeResult.Applied,
                    "Could not restore the original Windows Widgets setting");
        }
        Console.WriteLine(main.GuideDemo ? "PASS guide and Settings preview Widgets without system writes"
            : "PASS guide and Settings toggle native Windows Widgets and restore the original state");

        async Task Click(Window window, bool desired)
        {
            window.Activate();
            await Settle(window);
            typeof(ToggleButton).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Toggle(window), null);
            if (!main.GuideDemo)
            {
                for (var attempt = 0; main.ChangingWindowsWidgets && attempt < 80; attempt++) await Task.Delay(100);
                Check(!main.ChangingWindowsWidgets && main.LastWindowsWidgetsChange ==
                    (desired, WindowsTaskbarSettings.ChangeResult.Applied) && WindowsTaskbarSettings.WidgetsVisible == desired,
                    $"Windows did not apply the requested setting: {main.LastWindowsWidgetsChange}");
                var taskbarShowsWidgets = await Task.Run(TaskbarShowsWidgets);
                for (var attempt = 0; taskbarShowsWidgets != desired && attempt < 20; attempt++)
                {
                    await Task.Delay(150);
                    taskbarShowsWidgets = await Task.Run(TaskbarShowsWidgets);
                }
                Check(taskbarShowsWidgets == desired, "The actual taskbar reflects the requested visibility");
            }
            await Settle(window);
            Check(Toggle(window).IsChecked == desired, "The control shows the applied state");
        }
    }

    private static bool TaskbarShowsWidgets()
    {
        var taskbar = FindWindow("Shell_TrayWnd", null);
        Check(taskbar != 0, "The Windows taskbar is available");
        var buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
        return AutomationElement.FromHandle(taskbar).FindAll(TreeScope.Descendants, buttons).Cast<AutomationElement>()
            .Select(button => button.Current)
            .Any(button => !button.IsOffscreen &&
                (button.AutomationId.Contains("Widgets", StringComparison.OrdinalIgnoreCase) ||
                 button.AutomationId.Contains("NewsAndInterests", StringComparison.OrdinalIgnoreCase)));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string? name);

    private static CheckBox Toggle(Window window) => Descendants<CheckBox>(window).Single(box =>
        AutomationProperties.GetName(box) == L.T(TaskbarWeatherPanel.ToggleLabel));

    private static CheckBox QuotaWidget(Window window) => Descendants<CheckBox>(window).Single(box =>
        AutomationProperties.GetName(box) == L.F("放置任务栏小组件", "Show taskbar widget"));

    private static async Task Settle(Window window)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) yield return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(parent, index))) yield return child;
    }

    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
