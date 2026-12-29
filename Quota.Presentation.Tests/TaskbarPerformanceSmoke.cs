using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class TaskbarPerformanceSmoke
{
    public static async Task Run(MainWindow main)
    {
        Application.Current.Windows.OfType<GuideWindow>().Single().Dismiss();
        var bar = new PixelRect(0, 900, 1440, 48);
        var fast = TaskbarWindowHost.CheckInterval(bar, 130, 924, 20);
        Check(fast.TotalMilliseconds <= 16 && TaskbarWindowHost.CheckInterval(bar, 130, 890, 20) == fast, "approaching and using the taskbar shortens the overlay recovery interval");
        Check(TaskbarWindowHost.CheckInterval(bar, 130, 924, 1500) == TaskbarWindowHost.IdleInterval
            && TaskbarWindowHost.CheckInterval(bar, 130, 400, 20) == TaskbarWindowHost.IdleInterval, "a parked pointer or activity elsewhere leaves the clock at idle speed");
        PixelRect[] buttons = [new(100, 900, 60, 48)];
        Check(TaskbarWindowHost.ShouldDeferRefresh(buttons, TimeSpan.FromSeconds(6), 130, 924), "defer periodic UIA and screen reads over a taskbar button");
        Check(!TaskbarWindowHost.ShouldDeferRefresh(buttons, TimeSpan.FromSeconds(6), 160, 924), "resume refresh away from Explorer buttons");
        Check(!TaskbarWindowHost.ShouldDeferRefresh(buttons, TimeSpan.FromSeconds(10), 130, 924), "a parked pointer cannot starve layout refresh");
        var work = new PixelRect(0, 0, 2560, 1528);
        var start = new PixelRect(636, 193, 1287, 1335);
        var home = new PixelRect(0, 1528, 417, 72);
        var lifted = TaskbarWindowHost.BesideShellMenu(home, work, start);
        Check(lifted.Left > 0 && lifted.Right < start.Left && lifted.Bottom < home.Top && lifted.Width == home.Width,
            "Start leaves the left strip just above the taskbar");
        var shifted = TaskbarWindowHost.BesideShellMenu(home with { Left = 1650 }, work, start);
        Check(shifted.Left > start.Right && shifted.Right < work.Right, "avoid the right edge of Start");
        var upper = TaskbarWindowHost.BesideShellMenu(new(-960, 0, 260, 48), new(-960, 48, 960, 690), new(-960, 48, 960, 500));
        Check(upper.Left < 0 && upper.Right <= 0 && upper.Top > 548 && upper.Bottom <= 738,
            "a full-width menu on a negative-origin screen leaves room below it");
        Check(TaskbarWindowHost.BesideShellMenu(home, work, work) == home, "never move outside the work area when Start fills it");
        var groups = (ObservableCollection<AccountGroupViewModel>)typeof(MainWindow).GetField("visibleAccounts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
        var settings = (WidgetSettings)typeof(MainWindow).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
        var hostType = typeof(MainWindow).Assembly.GetType("Quota.Desktop.TaskbarWindowHost", true)!;
        var panelField = typeof(TaskbarWidget).GetField("flyout", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var close = typeof(TaskbarWidget).GetMethod("CloseAccounts", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var (originalLayout, originalPlacement) = (settings.DetailedTaskbar, settings.TaskbarPlacement);
        settings.TaskbarPlacement = "right";
        var widget = new TaskbarWidget(main, groups, null);
        try
        {
            widget.Show();
            await WaitForDock(widget);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var panel = (TaskbarFlyout?)panelField.GetValue(widget) ?? throw new InvalidOperationException("Idle preparation did not create a flyout.");
            Check(!panel.IsVisible && !IsWindowVisible(new WindowInteropHelper(panel).Handle), "idle preparation leaves its native flyout hidden");
            CheckOverlay(widget, noActivate: true);
            CheckOverlay(panel, noActivate: false);
            var host = typeof(TaskbarWidget).GetField("host", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(widget)!;
            var bounds = (PixelRect)hostType.GetProperty("Bounds")!.GetValue(host)!;
            await CheckRecoveryDuringApiRefresh(widget, bounds, fast);
            await CheckClickAboveOverlay(widget, panel);
            await CheckSettingsHandoff(main, widget, panel);
            var sample = hostType.GetMethod("SampleBackground", BindingFlags.Static | BindingFlags.NonPublic)!;
            var watch = new Stopwatch();
            var samples = new List<double>();
            using var process = Process.GetCurrentProcess();
            var graphicsBefore = GetGuiResources(process.Handle, 0);
            for (var index = 0; index < 30; index++)
            {
                watch.Restart();
                Check(sample.Invoke(null, [bounds]) is RgbColor, "batched screen sampling produces a color");
                samples.Add(watch.Elapsed.TotalMilliseconds);
            }
            Check(GetGuiResources(process.Handle, 0) <= graphicsBefore + 2, "repeated sampling releases its GDI resources");
            var median = samples.Order().ElementAt(samples.Count / 2);
            Check(median < 50, "batched gutter sampling avoids per-pixel desktop synchronization stalls");
            Console.WriteLine($"MEASURE screen sampling median {median:0.0} ms");
            var gaps = new List<double>();
            var opens = new List<double>();
            var last = Stopwatch.GetTimestamp();
            var pulse = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
            pulse.Tick += (_, _) => { var now = Stopwatch.GetTimestamp(); gaps.Add(Stopwatch.GetElapsedTime(last, now).TotalMilliseconds); last = now; };
            pulse.Start();
            try
            {
                foreach (var statusBar in new[] { false, true })
                {
                    settings.DetailedTaskbar = statusBar;
                    for (var index = 0; index < 3; index++)
                    {
                        await WaitForDock(widget);
                        watch.Restart(); widget.ShowAccounts(); opens.Add(watch.Elapsed.TotalMilliseconds);
                        Check(ReferenceEquals(panel, panelField.GetValue(widget)) && panel.IsVisible, "clicks reuse the prepared flyout in both taskbar layouts");
                        await Task.Delay(300);
                        close.Invoke(widget, null); await Task.Delay(220);
                        Check(!panel.IsVisible, "each repeated click cycle finishes its hide animation");
                    }
                }
            }
            finally { pulse.Stop(); }
            Console.WriteLine($"MEASURE open handlers {string.Join(", ", opens.Select(value => value.ToString("0.0")))} ms");
            Console.WriteLine($"MEASURE dispatcher largest gap {gaps.Max():0.0} ms");
            Check(opens.Max() < 100, "prepared click handlers complete within the responsiveness regression budget");
            var menu = (ContextMenu)typeof(MainWindow).GetMethod("CreateWidgetMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, null)!;
            menu.PlacementTarget = widget; menu.IsOpen = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            try
            {
                var captions = menu.Items.OfType<MenuItem>().Select(item => ((Grid)item.Header).Children.OfType<TextBlock>().Single()).ToArray();
                Console.WriteLine("MEASURE taskbar menu font " + captions[0].FontFamily.Source);
                Check(captions.All(caption => caption.FontFamily.Source == "Microsoft YaHei UI, Segoe UI"), "taskbar popup captions use the common Chinese UI font");
                var typeface = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                Check(typeface.TryGetGlyphTypeface(out var glyphs) && glyphs.CharacterToGlyphMap.ContainsKey('额'), "the menu UI typeface contains Chinese glyphs");
            }
            finally { menu.IsOpen = false; }
            Console.WriteLine("PASS prepared native flyout reuse, both taskbar layouts, click latency, sampling resource lifetime and popup fonts");
        }
        finally { (settings.DetailedTaskbar, settings.TaskbarPlacement) = (originalLayout, originalPlacement); widget.Close(); }
    }

    private static void CheckOverlay(Window window, bool noActivate)
    {
        const long toolWindow = 0x80, appWindow = 0x40000, nonActivating = 0x08000000;
        var style = GetWindowLongPtr(new WindowInteropHelper(window).Handle, -20).ToInt64();
        Check(!window.ShowInTaskbar && (style & (toolWindow | appWindow)) == toolWindow &&
            ((style & nonActivating) != 0) == noActivate, $"{window.Title} has no taskbar button and preserves its activation behavior");
    }

    private static async Task CheckRecoveryDuringApiRefresh(TaskbarWidget widget, PixelRect bounds, TimeSpan fast)
    {
        // Hold the synchronous profile work until Explorer has covered and uncovered
        // the strip. A UI-thread permission write used to block this entire cycle.
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = ApiBillingBrowser.PrepareProfileAsync(() =>
        {
            entered.SetResult(!widget.Dispatcher.CheckAccess());
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Profile work blocked the dispatcher.");
            return "unused";
        }, cancel.Token);
        try
        {
            Check(await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)), "API browser permissions are prepared off the taskbar dispatcher");
            await CheckTaskbarZOrder(widget, bounds, fast);
        }
        finally
        {
            cancel.Cancel();
            release.Set();
            try { await opening; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        Check(opening.IsCanceled, "cancelling a pending profile prevents a late WebView2 launch");
        Console.WriteLine("PASS taskbar remains interactive during slow API profile preparation");
    }

    private static async Task CheckSettingsHandoff(MainWindow main, TaskbarWidget widget, TaskbarFlyout panel)
    {
        var field = typeof(MainWindow).GetField("settingsWindow", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cover = new Window { Width = 360, Height = 240, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        try
        {
            cover.Show();
            var previous = new WindowInteropHelper(cover).Handle;
            foreach (var pinned in new[] { false, true })
            {
                cover.Activate();
                widget.ShowAccounts(activate: pinned);
                await Task.Delay(250);
                Check(panel.IsVisible && (pinned || GetForegroundWindow() == previous), "preview leaves focus with the other window");
                // Exercise a late foreground restoration as the native flyout disappears.
                void RestoreFocus(object sender, DependencyPropertyChangedEventArgs args) => cover.Activate();
                panel.IsVisibleChanged += RestoreFocus;
                panel.FlyoutSettingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(250);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                panel.IsVisibleChanged -= RestoreFocus;
                var dialog = (Window)field.GetValue(main)!;
                Check(!panel.IsVisible && !widget.FlyoutPinned && !dialog.Topmost && dialog.WindowState == WindowState.Normal &&
                    GetForegroundWindow() == new WindowInteropHelper(dialog).Handle, "gear transfers foreground to unpinned settings after dismissal");
                if (!pinned) dialog.WindowState = WindowState.Minimized;
            }
            Console.WriteLine("PASS hover and pinned gear clicks foreground new and minimized settings after flyout dismissal");
        }
        finally { (field.GetValue(main) as Window)?.Close(); cover.Close(); }
    }

    private static async Task CheckClickAboveOverlay(TaskbarWidget widget, TaskbarFlyout panel)
    {
        var overlay = new Window
        {
            Width = 60, Height = 60, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, ShowActivated = false, Topmost = true, Background = Brushes.Black
        };
        void Click() => widget.Bar.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        try
        {
            var foreground = GetForegroundWindow();
            widget.ShowAccounts(activate: false);
            await Task.Delay(250);
            var handle = new WindowInteropHelper(panel).Handle;
            var center = panel.PointToScreen(new Point(panel.ActualWidth / 2, panel.ActualHeight / 2));
            var point = new NativePoint { X = (int)center.X, Y = (int)center.Y };
            overlay.Show();
            var cover = new WindowInteropHelper(overlay).Handle;
            Check(SetWindowPos(cover, -1, point.X - 30, point.Y - 30, 60, 60, 0x0010) && WindowFromPoint(point) == cover,
                "another topmost window covers the preview");
            Check(GetForegroundWindow() == foreground && !widget.FlyoutPinned, "hover does not steal focus");
            // Simulate a shell demotion, keeping the exact same flyout coordinates.
            Check(SetWindowPos(handle, -2, 0, 0, 0, 0, 0x0013), "preview drops out of the topmost band");
            Click();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(widget.FlyoutPinned && WindowFromPoint(point) == handle, "pinning the preview raises it above the overlay");
            CheckOverlay(panel, noActivate: false);
            Click();
            await Task.Delay(220);
            Check(!widget.FlyoutPinned && !panel.IsVisible, "second click dismisses the pinned panel");
            Click();
            await Task.Delay(250);
            Check(widget.FlyoutPinned && WindowFromPoint(point) == handle, "reopening at unchanged bounds is topmost");
            Click();
            await Task.Delay(220);
            Console.WriteLine("PASS hover focus, click-to-pin above another topmost window, dismiss and reopen");
        }
        finally { overlay.Close(); }
    }

    private static async Task CheckTaskbarZOrder(TaskbarWidget widget, PixelRect bounds, TimeSpan activeInterval)
    {
        const uint noActivate = 0x0010, noOwnerZOrder = 0x0200, keepBounds = 0x0001 | 0x0002;
        var handle = new WindowInteropHelper(widget).Handle;
        var taskbar = FindWindow("Shell_TrayWnd", null);
        var owner = GetWindow(handle, 4); // GW_OWNER; WPF may use its own hidden window.
        Check(taskbar != 0 && GetAncestor(handle, 2) == handle, "widget is a top-level window next to the native taskbar");
        if (owner != 0)
        {
            GetWindowThreadProcessId(owner, out var processId);
            Check(processId == Environment.ProcessId, "widget input queue must not be attached to a foreign owner");
        }
        var center = new NativePoint { X = (int)bounds.CenterX, Y = (int)bounds.CenterY };
        Check(WindowFromPoint(center) == handle, "independent widget begins above the taskbar");

        var overlay = new Window
        {
            Width = 40, Height = 40, Left = -10000, Top = -10000,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, ShowActivated = false, Background = Brushes.Black
        };
        try
        {
            overlay.Show();
            var overlayHandle = new WindowInteropHelper(overlay).Handle;
            Check(SetWindowPos(overlayHandle, -1, center.X - 6, center.Y - 20, 12, 40, noActivate), "fixture covers the widget with another window");
            Check(WindowFromPoint(center) == overlayHandle, "fixture overlay is above the widget");
            await Task.Delay(300);
            Check(WindowFromPoint(center) == overlayHandle, "visibility checks do not raise the widget over another overlay");
            widget.Align();
            Check(WindowFromPoint(center) == overlayHandle, "widget does not raise over an unrelated overlay");

            // A menu can own the center hit-test while Explorer covers the rest.
            var side = new NativePoint { X = bounds.Left + bounds.Width / 4, Y = center.Y };
            var menuForeground = GetForegroundWindow();
            Check(SetWindowPos(handle, taskbar, 0, 0, 0, 0, keepBounds | noActivate | noOwnerZOrder)
                && WindowFromPoint(center) == overlayHandle && GetAncestor(WindowFromPoint(side), 2) == taskbar,
                "menu remains above Explorer and the strip");
            var wait = Stopwatch.StartNew();
            while (WindowFromPoint(side) != handle && wait.ElapsedMilliseconds < 600) await Task.Delay(15);
            Check(WindowFromPoint(side) == handle && WindowFromPoint(center) == overlayHandle,
                "restore the strip above Explorer but beneath the open menu before it closes");
            Check(GetForegroundWindow() == menuForeground, "restoring beneath a menu does not take focus");
            Console.WriteLine("PASS taskbar recovery beneath a menu that covers the hit-test point");
        }
        finally { overlay.Close(); }

        // Pause only the widget's clock. Shell reorders (e.g. opening a jump list)
        // must not trigger any competing z-order writes from an event callback.
        var timer = (DispatcherTimer)typeof(TaskbarWidget).GetField("visibilityCheck", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(widget)!;
        Check(timer.IsEnabled, "docked widget checks visibility on its own clock");
        var foreground = GetForegroundWindow();
        timer.Stop();
        try
        {
            Check(SetWindowPos(handle, taskbar, 0, 0, 0, 0, keepBounds | noActivate | noOwnerZOrder), "fixture puts the widget behind Explorer");
            Check(IsWindowVisible(handle) && GetAncestor(WindowFromPoint(center), 2) == taskbar, "Explorer covers the widget while it still reports visible");
            await Task.Delay(200);
            Check(GetAncestor(WindowFromPoint(center), 2) == taskbar, "shell reorder must not immediately raise the widget while its timer is stopped");
        }
        finally
        {
            timer.Interval = activeInterval;
            timer.Start();
        }
        var watch = Stopwatch.StartNew();
        while (WindowFromPoint(center) != handle && watch.ElapsedMilliseconds < 500) await Task.Delay(15);
        Check(WindowFromPoint(center) == handle, "a shell z-order change restores the covered widget without a focus change or manual alignment");
        Check(GetForegroundWindow() == foreground, "restoring the widget does not steal foreground focus");
        Console.WriteLine($"PASS no cross-process ownership; automatic taskbar z-order recovery in {watch.ElapsedMilliseconds} ms without input or focus changes");
    }

    private static async Task WaitForDock(TaskbarWidget widget)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(12))
        {
            widget.Align();
            if (widget.DockVisible) return;
            await Task.Delay(100);
        }
        throw new InvalidOperationException("Performance fixture requires a visible taskbar widget.");
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint relationship);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string className, string? name);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint relationship);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern uint GetGuiResources(nint process, uint flags);
}
