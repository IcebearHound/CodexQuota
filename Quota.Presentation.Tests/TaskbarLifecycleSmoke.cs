using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Desktop;
using Forms = System.Windows.Forms;

internal static class TaskbarLifecycleSmoke
{
    // Run the packaged entry point, not an already-warm test Application. Requires
    // an unobscured Explorer taskbar with room for the strip.
    public static async Task CheckStartup(string desktop, string fakeCli, bool background)
    {
        if (!File.Exists(desktop) || !File.Exists(fakeCli)) throw new ArgumentException("Supply the desktop and fake CLI executables.");
        var root = Directory.CreateTempSubdirectory("Quota-first-frame-");
        var home = root.CreateSubdirectory("current");
        var store = new Quota.Core.AccountStore(root.FullName);
        store.SaveSettings(new() { CodexPath = Path.GetFullPath(fakeCli), CloseToTray = false,
            AutoCheckUpdates = false, TaskbarPlacement = "right", GuideVersion = background ? 1 : 0 });
        SwitchingSmoke.WriteAuthentication(home.FullName, "old-current");
        void Mark(string key, string value = "") => File.WriteAllText(Path.Combine(home.FullName, ".quota-test-" + key), value);
        Mark("scenario", "switch-race"); Mark("hold"); Mark("used-percent", "27");
        var start = new ProcessStartInfo(Path.GetFullPath(desktop)) { UseShellExecute = false };
        start.Environment["CODEX_HOME"] = home.FullName;
        start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(root.FullName, "bundle");
        start.ArgumentList.Add("--data-dir"); start.ArgumentList.Add(root.FullName);
        if (background) start.ArgumentList.Add("--background");
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        nint Find(string title)
        {
            nint found = 0;
            EnumWindows((handle, _) =>
            {
                GetWindowThreadProcessId(handle, out var pid);
                if (pid != process.Id || !IsWindowVisible(handle)) return true;
                var name = new StringBuilder(100);
                GetWindowText(handle, name, name.Capacity);
                if (name.ToString() != title || !GetWindowRect(handle, out var area)) return true;
                if (WindowFromPoint(new((area.Left + area.Right) / 2, (area.Top + area.Bottom) / 2)) != handle) return true;
                found = handle;
                return false;
            }, 0);
            return found;
        }
        try
        {
            nint strip;
            while ((strip = Find("Codex Quota Start")) == 0)
            {
                if (process.HasExited || watch.ElapsedMilliseconds > 5000) throw new InvalidOperationException("No clickable startup strip.");
                await Task.Delay(7);
            }
            var elapsed = watch.ElapsedMilliseconds;
            Console.WriteLine($"MEASURE process launch to clickable strip: {elapsed} ms");
            PostMessage(strip, 0x0201, 1, 0xA000A);
            PostMessage(strip, 0x0202, 0, 0xA000A);
            await WaitFor(() => !IsWindowVisible(strip) && Find("Codex Quota Taskbar") != 0 &&
                Find("Codex Quota Accounts") != 0 && File.Exists(Path.Combine(home.FullName, ".quota-test-reading")),
                "The early click must open the full flyout while the quota request is still held.");
            Mark("release");
            await WaitFor(() => store.LoadCache("current")?.Buckets.FirstOrDefault()?.Windows.FirstOrDefault()?.Remaining == 73,
                "The verified reading was not published.");
            if (elapsed >= 1000) throw new InvalidOperationException("Startup exceeded the one-second budget.");
            Console.WriteLine("PASS cold launch, early click, flyout handoff and verified quota");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(); }
            root.Delete(recursive: true);
        }
    }

    private delegate bool Enumerate(nint handle, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Enumerate callback, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out int pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint handle, StringBuilder name, int size);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint handle, out MonitorGeometry.Rect area);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint handle, int message, nint w, nint l);

    public static async Task CheckRecovery(MainWindow main, string[] args)
    {
        var screen = Forms.Screen.PrimaryScreen ?? throw new InvalidOperationException("No primary display available.");
        var full = screen.Bounds;
        var work = screen.WorkingArea;
        var game = FixtureWindow();
        var accounts = (ObservableCollection<AccountGroupViewModel>)typeof(MainWindow).GetField("visibleAccounts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
        var widget = new TaskbarWidget(main, accounts, null);
        var placement = main.GuideSettings.TaskbarPlacement;
        main.GuideSettings.TaskbarPlacement = "right";
        try
        {
            main.Activate();
            var desktopHandle = new WindowInteropHelper(main).Handle;
            widget.Show();
            // Only allow polling for setup. Neither recovery below gets a manual Align or the main window's maintenance timer.
            await WaitFor(() => { widget.Align(); return widget.DockVisible; }, "initial taskbar layout is measured");
            var widgetHandle = new WindowInteropHelper(widget).Handle;
            bool OnTaskbar() => widget.DockVisible && !widget.DockSuppressed && HitTest(widget, widgetHandle);
            await WaitFor(OnTaskbar, "initial widget is on top of the taskbar");

            var host = (TaskbarWindowHost)typeof(TaskbarWidget).GetField("host", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(widget)!;
            void ExpireMeasurement()
            {
                var snapshot = host.GetType().GetField("snapshot", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
                var staleAt = Stopwatch.GetTimestamp() - 30 * Stopwatch.Frequency;
                snapshot.GetType().GetProperty("ReadAt")!.SetValue(snapshot, staleAt);
                host.GetType().GetField("lastProbe", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, staleAt);
            }

            // A busy Explorer can leave a refresh pending while a taskbar menu is open.
            // No dispatcher turn below: the new measurement cannot have arrived yet.
            var priorBounds = host.Bounds;
            ExpireMeasurement();
            widget.Align();
            if (!OnTaskbar() || !host.IsDocked || host.LayoutReady || host.Bounds != priorBounds)
                throw new InvalidOperationException("a pending refresh removed or moved the existing strip");
            await WaitFor(() => host.LayoutReady && OnTaskbar(), "completed refresh updates the dock without manual alignment");
            ExpireMeasurement();
            widget.Align();
            host.GetType().GetField("waitingForLayoutSince", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(host, Stopwatch.GetTimestamp() - 20 * Stopwatch.Frequency);
            widget.Align();
            if (widget.DockVisible || host.IsDocked)
                throw new InvalidOperationException("an unconfirmed placement must not cover Explorer indefinitely");
            await WaitFor(() => host.LayoutReady && OnTaskbar(), "a fresh layout restores the strip after timeout");
            Console.WriteLine("PASS delayed taskbar refresh keeps the strip clickable, expires safely and recovers");

            // A menu host can span the monitor with transparent space around
            // the actual popup. Its bounds alone must not imply fullscreen.
            var popup = FixtureWindow();
            popup.AllowsTransparency = true;
            popup.Background = Brushes.Transparent;
            popup.Content = new Border { Width = 180, Height = 100, Background = Brushes.DimGray };
            try
            {
                var popupHandle = ShowAt(popup, full);
                await WaitFor(() => GetForegroundWindow() == popupHandle, "menu host gains focus");
                await Task.Delay(350);
                if (!OnTaskbar() || GetForegroundWindow() != popupHandle)
                    throw new InvalidOperationException("transparent popup host hid the taskbar strip or lost focus");
                Console.WriteLine("PASS screen-sized transparent popup leaves the strip visible without losing focus");
            }
            finally { popup.Close(); }

            var gameHandle = ShowAt(game, full);
            await WaitFor(() => GetForegroundWindow() == gameHandle && widget.DockSuppressed && !widget.DockVisible,
                "switching to fullscreen hides the widget");
            // Age the real Explorer measurement as if the game had been in fullscreen for a while.
            ExpireMeasurement();
            var watch = Stopwatch.StartNew();
            main.Activate(); game.Hide();
            await WaitFor(() => OnTaskbar() && GetForegroundWindow() == desktopHandle,
                "switching away from fullscreen with an expired layout restores the clickable widget without stealing focus", TimeSpan.FromSeconds(1.5));
            Console.WriteLine($"PASS fullscreen switch with expired layout: widget restored in {watch.ElapsedMilliseconds} ms");
            var preview = Array.IndexOf(args, "--preview-dir");
            if (preview >= 0) { await Task.Delay(100); Capture(widget, args[preview + 1]); }

            gameHandle = ShowAt(game, full);
            await WaitFor(() => GetForegroundWindow() == gameHandle && widget.DockSuppressed && !widget.DockVisible,
                "fullscreen hides the widget again");
            watch.Restart();
            Place(gameHandle, work.Left + 40, work.Top + 40, 480, 320);
            await WaitFor(() => OnTaskbar() && GetForegroundWindow() == gameHandle,
                "the same foreground window can leave fullscreen without a focus event", TimeSpan.FromSeconds(1));
            Console.WriteLine($"PASS fullscreen exit with unchanged focus: widget restored in {watch.ElapsedMilliseconds} ms");
            long slowestHide = 0;
            for (var cycle = 0; cycle < 6; cycle++)
            {
                watch.Restart();
                Place(gameHandle, full.Left, full.Top, full.Width, full.Height);
                await WaitFor(() => widget.DockSuppressed && !widget.DockVisible && GetForegroundWindow() == gameHandle,
                    "entering fullscreen without changing focus removes the native strip", TimeSpan.FromMilliseconds(500));
                slowestHide = Math.Max(slowestHide, watch.ElapsedMilliseconds);
                if (cycle == 0)
                {
                    // The topmost game still obscures Explorer even if a smaller window gets focus.
                    main.Activate();
                    await WaitFor(() => GetForegroundWindow() == desktopHandle, "non-fullscreen window gains focus");
                    await Task.Delay(300);
                    if (!widget.DockSuppressed || widget.DockVisible) throw new InvalidOperationException("overlay focus exposed the strip over fullscreen");
                    game.Activate();
                }
                Place(gameHandle, work.Left + 40, work.Top + 40, 480, 320);
                await WaitFor(() => OnTaskbar() && GetForegroundWindow() == gameHandle,
                    "restoring the same foreground window restores the clickable strip", TimeSpan.FromSeconds(1));
            }
            Console.WriteLine($"PASS six same-window fullscreen cycles, slowest observed hide {slowestHide} ms");
        }
        finally { widget.Close(); game.Close(); main.GuideSettings.TaskbarPlacement = placement; }
    }

    private static nint ShowAt(Window window, System.Drawing.Rectangle bounds)
    {
        window.Show();
        var handle = new WindowInteropHelper(window).Handle;
        Place(handle, bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        window.Activate();
        return handle;
    }

    private static Window FixtureWindow() => new()
    {
        Title = "Taskbar lifecycle fixture", Width = 480, Height = 320, WindowStyle = WindowStyle.None,
        ResizeMode = ResizeMode.NoResize, Topmost = true, ShowInTaskbar = false,
        Background = new SolidColorBrush(Color.FromRgb(24, 31, 37)),
        Content = new TextBlock { Text = "Checking taskbar fullscreen recovery", Foreground = Brushes.White,
            FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
    };

    private static bool HitTest(TaskbarWidget widget, nint handle)
    {
        var center = widget.PointToScreen(new Point(widget.ActualWidth / 2, widget.ActualHeight / 2));
        return WindowFromPoint(new NativePoint((int)center.X, (int)center.Y)) == handle;
    }

    private static void Capture(TaskbarWidget widget, string directory)
    {
        var origin = widget.PointToScreen(new Point());
        var end = widget.PointToScreen(new Point(widget.ActualWidth, widget.ActualHeight));
        using var image = new System.Drawing.Bitmap((int)(end.X - origin.X), (int)(end.Y - origin.Y));
        using var graphics = System.Drawing.Graphics.FromImage(image);
        graphics.CopyFromScreen((int)origin.X, (int)origin.Y, 0, 0, image.Size);
        Directory.CreateDirectory(directory);
        image.Save(Path.Combine(directory, "taskbar-after-fullscreen.png"));
    }

    public static int Run(string[] args)
    {
        var stateIndex = Array.IndexOf(args, "--taskbar-state");
        if (stateIndex < 0 || args.Length <= stateIndex + 1 || !File.Exists(args[stateIndex + 1]))
            throw new ArgumentException("Choose the state file of a running taskbar widget.");
        var statePath = Path.GetFullPath(args[stateIndex + 1]);
        var result = 1;
        var thread = new Thread(() =>
        {
            var app = new Application();
            var window = FixtureWindow();
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(40) };
            timeout.Tick += (_, _) => { Console.Error.WriteLine("FAIL taskbar lifecycle timed out"); app.Shutdown(1); };
            window.Loaded += async (_, _) =>
            {
                try
                {
                    var handle = new WindowInteropHelper(window).Handle;
                    var screen = Forms.Screen.PrimaryScreen ?? throw new InvalidOperationException("No primary display available.");
                    var ordinary = screen.WorkingArea;
                    Place(handle, ordinary.Left + 40, ordinary.Top + 40, 480, 320);
                    window.Activate();
                    await WaitFor(() => GetForegroundWindow() == handle, "fixture becomes foreground");
                    await WaitFor(() => Matches(statePath, visible: true, suppressed: false), "ordinary foreground keeps the taskbar widget visible");
                    Console.WriteLine("PASS real taskbar widget stays visible with an ordinary foreground window");
                    var full = screen.Bounds;
                    Place(handle, full.Left, full.Top, full.Width, full.Height);
                    await WaitFor(() => Matches(statePath, visible: false, suppressed: true), "fullscreen foreground suppresses the taskbar widget");
                    Console.WriteLine("PASS real taskbar widget hides when foreground covers its display");
                    Place(handle, ordinary.Left + 40, ordinary.Top + 40, 480, 320);
                    await WaitFor(() => Matches(statePath, visible: true, suppressed: false), "leaving fullscreen restores the taskbar widget");
                    Console.WriteLine("PASS real taskbar widget recovers after fullscreen exits without a foreground change");
                    result = 0;
                }
                catch (Exception error) { Console.Error.WriteLine("FAIL taskbar lifecycle " + error); }
                finally { timeout.Stop(); app.Shutdown(result); }
            };
            timeout.Start(); app.Run(window);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(45))) { Console.Error.WriteLine("FAIL taskbar lifecycle thread did not finish"); return 1; }
        return result;
    }

    private static void Place(nint handle, int left, int top, int width, int height)
    {
        if (!SetWindowPos(handle, -1, left, top, width, height, 0x0040))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
    }

    private static bool Matches(string statePath, bool visible, bool suppressed)
    {
        try
        {
            using var state = JsonDocument.Parse(File.ReadAllText(statePath));
            return state.RootElement.GetProperty("Visible").GetBoolean() == visible
                && state.RootElement.GetProperty("Suppressed").GetBoolean() == suppressed;
        }
        catch (Exception error) when (error is IOException or JsonException) { return false; }
    }

    private static async Task WaitFor(Func<bool> ready, string message, TimeSpan? timeout = null)
    {
        var watch = Stopwatch.StartNew();
        while (!ready() && watch.Elapsed < (timeout ?? TimeSpan.FromSeconds(10))) await Task.Delay(40);
        if (!ready()) throw new InvalidOperationException(message);
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct NativePoint(int X, int Y);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint window, nint after, int left, int top, int width, int height, uint flags);
}
