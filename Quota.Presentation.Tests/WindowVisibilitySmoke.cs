using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class WindowVisibilitySmoke
{
    public static async Task Run(MainWindow main, string[] args)
    {
        var handle = new WindowInteropHelper(main).Handle;
        await Settle();
        if (args.Contains("--background"))
        {
            Check(!Application.Current.Windows.OfType<GuideWindow>().Any(), "background startup does not open onboarding");
            Check(!main.IsVisible && !IsWindowVisible(handle), $"background startup keeps the WPF content and native glass window hidden (WPF {main.Visibility}/{main.IsVisible}, native {IsWindowVisible(handle)})");
            var tray = (TrayIcon)Field("tray").GetValue(main)!;
            Check(tray.UsesVersion4 && tray.TryGetBounds(out _), "Explorer has registered the background tray icon");
            SendMessage(tray.Handle, TrayIcon.CallbackMessage, 0, 0x1007B); await Settle();
            var menu = (ContextMenu?)Field("trayMenu").GetValue(main);
            Check(menu is { IsOpen: true }, "shell context action opens the tray menu");
            if (Array.IndexOf(args, "--preview-dir") is var preview && preview >= 0) Capture(menu!, args[preview + 1]);
            menu!.IsOpen = false; await Settle();
            SendMessage(tray.Handle, TrayIcon.CallbackMessage, 0, 0x10203); await Settle();
            Check(main.IsVisible && IsWindowVisible(handle) && ((FrameworkElement)main.FindName("FullLayout")).IsVisible,
                "opening the background-started app restores the main window and its content");
        }
        var guide = Application.Current.Windows.OfType<GuideWindow>().Single();
        CheckTaskbarIcon(main);
        CheckTaskbarIcon(guide);
        guide.Hide();
        await CheckPanelOrder(main);

        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        foreach (var material in new[] { "glass", "solid", "glass" })
        {
            settings.Material = material;
            Method("ApplySettings").Invoke(main, null);
            main.Show(); await Settle();
            Check(main.IsVisible && IsWindowVisible(handle), $"showing the main window reveals its content and native surface together ({main.Visibility}, native {IsWindowVisible(handle)})");
            var glass = (bool)typeof(MainWindow).Assembly.GetType("Quota.Desktop.WindowSurface", true)!.GetMethod("IsGlassEnabled", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [main])!;
            Check(glass == (material == "glass"), "restoring a hidden window applies the selected material");
            Check(((FrameworkElement)main.FindName("FullLayout")).IsVisible && ((ItemsControl)main.FindName("AccountList")).HasItems,
                "restored panels contain the account controls as well as their native background");

            Method("MinimizeWindow").Invoke(main, [main, new RoutedEventArgs()]); await Settle();
            Check(!main.IsVisible && !IsWindowVisible(handle), "minimize-to-tray removes the entire native surface");
            Method("ApplySettings").Invoke(main, null); await Settle();
            Check(!main.IsVisible && !IsWindowVisible(handle), "changing settings cannot expose an already hidden panel");

            if (args.Contains("--background"))
            {
                var tray = (TrayIcon)Field("tray").GetValue(main)!;
                SendMessage(tray.Handle, TrayIcon.CallbackMessage, 0, 0x10401); await Settle();
            }
            else { Method("ShowFromTray").Invoke(main, null); await Settle(); }
            Check(main.IsVisible && IsWindowVisible(handle), "tray restore reopens a complete main window");
            CheckTaskbarIcon(main);
            settings.CloseToTray = true; main.Close(); await Settle();
            Check(!main.IsVisible && !IsWindowVisible(handle), "closing to tray hides the native glass layer");

            // Hide after a material update has queued its deferred native work.
            main.Show(); Method("ApplySettings").Invoke(main, null); main.Hide(); await Settle();
            Check(!main.IsVisible && !IsWindowVisible(handle), "deferred material work cannot resurrect a hidden panel");
        }
        main.Show(); await Settle();
        Console.WriteLine("PASS background startup minimize close-to-tray restore and queued-material visibility");
    }
    private static async Task CheckPanelOrder(MainWindow main)
    {
        void OpenSettings() => Method("SettingsClick").Invoke(main, [main, new RoutedEventArgs()]);
        OpenSettings();
        await Settle();
        var settings = (Window)Field("settingsWindow").GetValue(main)!;
        var cover = new Window { Width = 360, Height = 240, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        try
        {
            cover.Show();
            await Settle();
            bool Above(Window first, Window second)
            {
                var target = new WindowInteropHelper(first).Handle;
                for (var h = GetWindow(new WindowInteropHelper(second).Handle, 3); h != 0; h = GetWindow(h, 3))
                    if (h == target) return true;
                return false;
            }
            Check(Above(cover, settings), "fixture covers settings");
            var menu = main.CreateWidgetMenu();
            menu.PlacementTarget = main;
            menu.IsOpen = true;
            await Settle();
            // Model a popup returning focus to the previous app after its command ran.
            var returnedToCover = false;
            menu.Closed += (_, _) => { cover.Activate(); returnedToCover = HasFocus(cover); };
            menu.Items.OfType<MenuItem>().Single(item => AutomationProperties.GetName(item) == L.T("设置"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            await Settle();
            Check(returnedToCover && HasFocus(settings) && Above(settings, cover) && !settings.Topmost,
                "settings regains foreground and keyboard focus after the widget menu closes without pinning");
            cover.Activate();
            var lastInput = WindowPlacementGuard.LastInputTime() ?? throw new InvalidOperationException("No input timestamp");
            WindowPlacementGuard.ConfirmAfterDismissal(settings, menu, unchecked(lastInput - 1));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(HasFocus(cover), "a stale widget command cannot take focus back after newer user input");
            settings.WindowState = WindowState.Minimized;
            await Settle();
            OpenSettings();
            await Settle();
            Check(settings.IsVisible && settings.WindowState == WindowState.Normal && HasFocus(settings) && Above(settings, cover),
                "the main settings button restores the same minimized panel to the front");
            main.ShowNotifications();
            await Settle();
            var center = (Window)Field("notificationCenter").GetValue(main)!;
            Check(Above(center, settings), "notification center opens in front of settings");
            center.Hide();
            main.ShowNotifications();
            await Settle();
            Check(center.IsVisible && Above(center, settings), "a hidden panel reopens in front");
            center.Close();
            Console.WriteLine("PASS settings and notification panels restore to the front without permanent pinning");
        }
        finally { cover.Close(); settings.Close(); }
    }
    private static bool HasFocus(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        return handle != 0 && GetForegroundWindow() == handle && GetFocus() == handle;
    }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern nint GetWindow(nint handle, uint command);

    private static void CheckTaskbarIcon(Window window)
    {
        const int wmGetIcon = 0x007F;
        var handle = new WindowInteropHelper(window).Handle;
        Check(window.ShowInTaskbar && window.Icon is not null && SendMessage(handle, wmGetIcon, 0, 0) != 0 &&
            SendMessage(handle, wmGetIcon, 1, 0) != 0, $"{window.GetType().Name} exposes small and large taskbar icons");
    }
    private static void Capture(ContextMenu menu, string directory)
    {
        var top = menu.PointToScreen(new Point());
        var end = menu.PointToScreen(new Point(menu.ActualWidth, menu.ActualHeight));
        using var image = new System.Drawing.Bitmap((int)(end.X - top.X), (int)(end.Y - top.Y));
        using var graphics = System.Drawing.Graphics.FromImage(image);
        graphics.CopyFromScreen((int)top.X, (int)top.Y, 0, 0, image.Size);
        Directory.CreateDirectory(directory);
        image.Save(Path.Combine(directory, "tray-menu.png"));
    }
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static MethodInfo Method(string name) => typeof(MainWindow).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static async Task Settle() { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); await Task.Delay(250); }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);
}
