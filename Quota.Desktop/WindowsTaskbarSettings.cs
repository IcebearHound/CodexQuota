using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading.Tasks;
using System.Windows.Automation;
using Microsoft.Win32;

namespace Quota.Desktop;

internal static class WindowsTaskbarSettings
{
    private const string ExplorerSettings = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string WidgetsPolicy = @"SOFTWARE\Policies\Microsoft\Dsh";
    private const string WidgetsControl = "SystemSettings_DesktopTaskbar_Da";
    internal enum ChangeResult { Applied, SwitchUnavailable, SettingsUnavailable }

    public static bool SupportsWidgetsSwitch => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
    public static bool? WidgetsVisible => Read("TaskbarDa", 1) is { } value ? value != 0 : null;
    public static bool WidgetsBlockedByPolicy =>
        Read(Registry.LocalMachine, WidgetsPolicy, "AllowNewsAndInterests", 1) == 0 ||
        Read(Registry.LocalMachine, WidgetsPolicy, "DisableWidgetsBoard", 0) == 1;
    public static bool StartAlignedLeft => Read("TaskbarAl", 1) == 0;

    internal static bool OpenTaskbarSettings()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true });
            return true;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { return false; }
    }

    internal static Task<ChangeResult> SetWidgetsVisibleAsync(bool visible) => Task.Run(async () =>
    {
        if (!SupportsWidgetsSwitch || WidgetsBlockedByPolicy) return ChangeResult.SwitchUnavailable;
        if (WidgetsVisible == visible) return ChangeResult.Applied;
        // Windows protects TaskbarDa from direct writes, even when the user can change the native switch.
        // Use the Settings control as-is, including any restrictions Windows applies to it.
        if (!OpenTaskbarSettings()) return ChangeResult.SettingsUnavailable;
        try
        {
            var timeout = Stopwatch.StartNew();
            var desired = visible ? ToggleState.On : ToggleState.Off;
            while (timeout.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (FindWidgetsSwitch() is { } control)
                {
                    if (!control.Current.IsEnabled || !control.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern))
                        return ChangeResult.SwitchUnavailable;
                    var toggle = (TogglePattern)pattern;
                    if (toggle.Current.ToggleState != desired)
                    {
                        if (control.Current.IsOffscreen && control.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scroll))
                            ((ScrollItemPattern)scroll).ScrollIntoView();
                        control.SetFocus();
                        if (toggle.Current.ToggleState != desired) toggle.Toggle();
                    }
                    do
                    {
                        if (WidgetsVisible == visible) return ChangeResult.Applied;
                        await Task.Delay(150);
                    } while (timeout.Elapsed < TimeSpan.FromSeconds(5));
                    break;
                }
                await Task.Delay(150);
            }
        }
        catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or
            UnauthorizedAccessException or COMException or Win32Exception) { }
        return ChangeResult.SwitchUnavailable;
    });

    private static AutomationElement? FindWidgetsSwitch()
    {
        foreach (var process in Process.GetProcessesByName("SystemSettings"))
        using (process)
        {
            var settingsProcess = new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id);
            var frames = AutomationElement.RootElement.FindAll(TreeScope.Children, new OrCondition(settingsProcess,
                new PropertyCondition(AutomationElement.ClassNameProperty, "ApplicationFrameWindow")));
            var widgetsSwitch = new AndCondition(settingsProcess, new OrCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, WidgetsControl + "_ToggleSwitch"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, WidgetsControl + "_CheckBox")));
            foreach (AutomationElement frame in frames)
                if (frame.FindFirst(TreeScope.Descendants, widgetsSwitch) is { } control) return control;
        }
        return null;
    }

    private static int? Read(string name, int fallback) => Read(Registry.CurrentUser, ExplorerSettings, name, fallback);

    private static int? Read(RegistryKey root, string path, string name, int fallback)
    {
        try
        {
            using var key = root.OpenSubKey(path);
            return key?.GetValue(name) is int value ? value : fallback;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { return null; }
    }
}
