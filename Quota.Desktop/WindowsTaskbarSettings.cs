using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading.Tasks;
using System.Windows.Automation;
using Microsoft.Win32;

namespace Quota.Desktop;

internal static class WindowsTaskbarSettings
{
    internal const string FreshInstallMarker = "first-launch-weather-default";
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
        var previousForeground = GetForegroundWindow();
        nint settingsWindow = 0;
        var existingWindows = new HashSet<nint>();
        var openedSettings = false;
        try
        {
            var frames = SettingsFrames();
            foreach (var frame in frames) existingWindows.Add(frame.Current.NativeWindowHandle);
            var desired = visible ? ToggleState.On : ToggleState.Off;
            // Reuse the native control when its page is already open, without navigating Settings.
            if (FindWidgetsSwitch(frames) is { } current && !current.Control.Current.IsOffscreen)
            {
                settingsWindow = current.Window;
                if (!ToggleWidgetsSwitch(current.Control, desired, focus: false)) return ChangeResult.SwitchUnavailable;
                if (await WaitForVisibility(visible, TimeSpan.FromMilliseconds(350))) return ChangeResult.Applied;
            }

            // Protected versions of Windows require the native Settings control.
            if (!OpenTaskbarSettings()) return ChangeResult.SettingsUnavailable;
            openedSettings = true;
            var timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (FindWidgetsSwitch(SettingsFrames()) is { } match)
                {
                    settingsWindow = match.Window;
                    return ToggleWidgetsSwitch(match.Control, desired, focus: true)
                        && await WaitForVisibility(visible, TimeSpan.FromSeconds(2))
                        ? ChangeResult.Applied : ChangeResult.SwitchUnavailable;
                }
                await Task.Delay(150);
            }
        }
        catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or
            UnauthorizedAccessException or COMException or Win32Exception) { }
        finally
        {
            // Do not take focus if the user switched elsewhere, or close a pre-existing Settings window.
            if (settingsWindow != 0 && GetForegroundWindow() == settingsWindow)
            {
                var newWindow = openedSettings && !existingWindows.Contains(settingsWindow);
                if (newWindow)
                    PostMessage(settingsWindow, 0x0010, 0, 0); // WM_CLOSE
                if (previousForeground != 0 && previousForeground != settingsWindow &&
                    !SetForegroundWindow(previousForeground) && !newWindow && GetForegroundWindow() == settingsWindow)
                    ShowWindowAsync(settingsWindow, 6); // SW_MINIMIZE, preserve the existing window.
            }
        }
        return ChangeResult.SwitchUnavailable;
    });

    private static bool ToggleWidgetsSwitch(AutomationElement control, ToggleState desired, bool focus)
    {
        if (!control.Current.IsEnabled || !control.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern)) return false;
        var toggle = (TogglePattern)pattern;
        if (toggle.Current.ToggleState != desired)
        {
            if (focus)
            {
                if (control.Current.IsOffscreen && control.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scroll))
                    ((ScrollItemPattern)scroll).ScrollIntoView();
                control.SetFocus();
            }
            if (toggle.Current.ToggleState != desired) toggle.Toggle();
        }
        return true;
    }

    private static async Task<bool> WaitForVisibility(bool visible, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (WidgetsVisible != visible && elapsed.Elapsed < timeout) await Task.Delay(100);
        return WidgetsVisible == visible;
    }

    private static AutomationElement[] SettingsFrames()
    {
        List<Condition> conditions = [new PropertyCondition(AutomationElement.ClassNameProperty, "ApplicationFrameWindow")];
        foreach (var process in Process.GetProcessesByName("SystemSettings"))
            using (process) conditions.Add(new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id));
        return AutomationElement.RootElement.FindAll(TreeScope.Children,
            conditions.Count > 1 ? new OrCondition(conditions.ToArray()) : conditions[0]).Cast<AutomationElement>().ToArray();
    }

    private static (AutomationElement Control, nint Window)? FindWidgetsSwitch(AutomationElement[] frames)
    {
        var widgetsSwitch = new OrCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, WidgetsControl + "_ToggleSwitch"),
            new PropertyCondition(AutomationElement.AutomationIdProperty, WidgetsControl + "_CheckBox"));
        foreach (var frame in frames)
        {
            if (frame.FindFirst(TreeScope.Descendants, widgetsSwitch) is not { } control) continue;
            try
            {
                using var process = Process.GetProcessById(control.Current.ProcessId);
                if (process.ProcessName.Equals("SystemSettings", StringComparison.OrdinalIgnoreCase))
                    return (control, frame.Current.NativeWindowHandle);
            }
            catch (ArgumentException) { } // The window closed during enumeration.
        }
        return null;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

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
