using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;

internal sealed class TaskbarWindowHost : IDisposable
{
    private const uint GaRoot = 2, GaRootOwner = 3, GwHwndPrev = 3;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010, SwpShowWindow = 0x0040, SwpNoOwnerZOrder = 0x0200;
    private const int GwlExStyle = -20;
    private const long WsExNoActivate = 0x08000000, WsExLayered = 0x00080000, WsExToolWindow = 0x80, WsExAppWindow = 0x40000;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private nint taskbar;
    private nint handle;
    private PixelRect? menuHome;
    internal bool BesideMenu => menuHome.HasValue;
    private bool probing;
    private long lastProbe;
    private long? waitingForLayoutSince;
    private int layoutRevision;
    private double weatherWidth = 152;
    private LayoutSnapshot? snapshot;
    private sealed record LayoutSnapshot(nint Taskbar, PixelRect Bounds, PixelRect[] Occupied, PixelRect? Widgets, PixelRect? Tray, bool StartAlignedLeft, long ReadAt);

    public bool IsDocked { get; private set; }
    public bool WindowAlive => handle != 0 && IsWindow(handle);
    public bool Visible => WindowAlive && IsWindowVisible(handle);
    public bool Layered => WindowAlive && (GetWindowLongPtr(handle, GwlExStyle).ToInt64() & WsExLayered) != 0;
    public bool HitTestVisible => Visible && WindowAtCenter(Bounds) == handle;
    public bool LayoutReady { get; private set; }
    public bool Suppressed { get; private set; }
    public bool ShowsMetrics { get; private set; }
    public bool ShowsApi { get; private set; }
    public bool ShowsBudget { get; private set; }
    public bool ShowsQuotaPair { get; private set; }
    public PixelRect Bounds { get; private set; }
    public PixelRect TaskbarBounds { get; private set; }
    public PixelRect FlyoutBounds { get; private set; }
    private nint flyoutHandle;
    public bool FlyoutNativeVisible => flyoutHandle != 0 && IsWindow(flyoutHandle) && IsWindowVisible(flyoutHandle);
    public bool FlyoutHitTestVisible => FlyoutNativeVisible && WindowFromPoint(new NativePoint { X = (int)FlyoutBounds.CenterX, Y = (int)FlyoutBounds.CenterY }) == flyoutHandle;
    public PixelRect[] OccupiedBounds { get; private set; } = [];
    public RgbColor? BackgroundColor { get; private set; }
    public event Action? LayoutAvailable;

    // Set the native styles before the first Show, including the flyout warm-up.
    // Explorer supplies geometry only: a foreign owner would join the input queues.
    internal static void ConfigureOverlay(Window window, bool noActivate)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        var overlay = (style & ~WsExAppWindow) | WsExToolWindow;
        if (noActivate) overlay |= WsExNoActivate;
        if (SetWindowLongPtr(hwnd, GwlExStyle, (nint)overlay) == 0 && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    public void Hide()
    {
        IsDocked = false;
        ShowsMetrics = ShowsApi = ShowsBudget = ShowsQuotaPair = false;
        waitingForLayoutSince = null;
        menuHome = null;
        if (Visible) ShowWindow(handle, 0);
    }
    public void InvalidateLayout() { layoutRevision++; lastProbe = 0; snapshot = null; }

    // Measure Explorer while WPF lays out the dashboard. Dock still checks the
    // current shell, bounds and fullscreen state before using the result.
    internal void BeginInitialLayout()
    {
        taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == 0 || !GetWindowRect(taskbar, out var rect) || !MonitorGeometry.FromWindow(taskbar, out var monitor, out _)) return;
        var bounds = new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        if (bounds.Height > 0 && bounds.Width >= bounds.Height && !ShouldSuppress(taskbar, bounds, monitor))
            ProbeLayout(taskbar, bounds);
    }

    public void Dispose()
    {
        InvalidateLayout();
        LayoutAvailable = null;
    }

    public void RaiseFlyout()
    {
        if (FlyoutNativeVisible) RaiseWithoutActivation(flyoutHandle);
    }

    public void PositionFlyout(Window window)
    {
        if (!MonitorGeometry.FromPoint(Bounds.Left, Bounds.Top, out var pixels)) return;
        var scale = GetDpiForWindow(handle) / 96d;
        if (scale <= 0) scale = 1;
        var maximum = TaskbarLayout.PlaceFlyout(TaskbarBounds, Bounds, pixels, scale, pixels.Height / scale);
        window.MaxWidth = maximum.Width / scale;
        window.MaxHeight = maximum.Height / scale;
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(window.MaxWidth, window.MaxHeight));
        var target = TaskbarLayout.PlaceFlyout(TaskbarBounds, Bounds, pixels, scale, Math.Max(1, content.DesiredSize.Height));
        flyoutHandle = new WindowInteropHelper(window).Handle;
        GetWindowRect(flyoutHandle, out var current);
        if (!IsWindowVisible(flyoutHandle) || current.Left != target.Left || current.Top != target.Top || current.Right - current.Left != target.Width || current.Bottom - current.Top != target.Height)
            if (!SetWindowPos(flyoutHandle, -1, target.Left, target.Top, target.Width, target.Height, 0x0010 | 0x0040)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        GetWindowRect(flyoutHandle, out var actual);
        FlyoutBounds = new(actual.Left, actual.Top, actual.Right - actual.Left, actual.Bottom - actual.Top);
    }

    public bool Dock(Window window, bool detailed, string position, bool includeMetrics, bool includeApi, bool includeBudget, bool includeQuotaPair)
        => DockHandle(new WindowInteropHelper(window).Handle, window, detailed, position, includeMetrics, includeApi, includeBudget, includeQuotaPair);

    internal bool DockHandle(nint widget, Window? window, bool detailed, string position, bool includeMetrics, bool includeApi, bool includeBudget, bool includeQuotaPair)
    {
        var alreadyDocked = IsDocked && widget == handle;
        LayoutReady = false;
        Suppressed = false;
        var shell = FindWindow("Shell_TrayWnd", null);
        if (shell != taskbar)
        {
            taskbar = shell;
            InvalidateLayout();
        }
        if (shell == 0 || widget == 0 || !IsWindow(widget)) { Hide(); return false; }
        if (!GetWindowRect(shell, out var nativeBounds) || !GetClientRect(shell, out var client)) { Hide(); return false; }
        if (client.Right <= 0 || client.Bottom <= 0 || client.Bottom > client.Right) { Hide(); return false; }
        handle = widget;
        TaskbarBounds = new(nativeBounds.Left, nativeBounds.Top, nativeBounds.Right - nativeBounds.Left, nativeBounds.Bottom - nativeBounds.Top);
        var dpi = GetDpiForWindow(shell);
        var scale = dpi > 0 ? dpi / 96d : 1;
        if (!MonitorGeometry.FromWindow(shell, out var monitor, out _)) { Hide(); return false; }
        if (ShouldSuppress(shell, TaskbarBounds, monitor))
        {
            Suppressed = true; Hide(); return false;
        }
        var measured = snapshot;
        var age = measured is null ? TimeSpan.MaxValue : Stopwatch.GetElapsedTime(measured.ReadAt);
        var sameTaskbar = measured is not null && measured.Taskbar == shell && measured.Bounds == TaskbarBounds;
        LayoutReady = sameTaskbar && age <= TimeSpan.FromSeconds(15);
        if (menuHome.HasValue)
        {
            if (!alreadyDocked || !sameTaskbar || !Visible) menuHome = null;
            else if (UpdateMenuPosition()) return true;
        }
        // Let Explorer handle input over its buttons before refreshing cached data.
        // Leave five seconds for a new measurement even if the pointer stays put.
        var deferRefresh = LayoutReady && GetCursorPos(out var mouse) && ShouldDeferRefresh(measured!.Occupied, age, mouse.X, mouse.Y);
        if (!deferRefresh) ProbeLayout(shell, TaskbarBounds);
        if (!LayoutReady)
        {
            // Explorer can delay UIA while tracking a menu. Keep only the existing
            // placement for a bounded wait; never dock a new strip on stale data.
            if (alreadyDocked && sameTaskbar && Visible &&
                Stopwatch.GetElapsedTime(waitingForLayoutSince ??= Stopwatch.GetTimestamp()) < TimeSpan.FromSeconds(15))
            {
                RestoreIfCovered();
                return true;
            }
            Hide();
            return false;
        }
        waitingForLayoutSince = null;
        OccupiedBounds = measured!.Occupied;
        if (measured.Widgets is { Width: > 0 } widgets && widgets.Width / scale >= 96) weatherWidth = widgets.Width / scale;
        var (placement, showsMetrics, showsApi, showsBudget, showsQuotaPair) = TaskbarLayout.FindQuotaStripSpace(TaskbarBounds, scale, measured.StartAlignedLeft, measured.Widgets, measured.Tray, OccupiedBounds,
            detailed ? weatherWidth : 44, detailed, includeMetrics, position, includeApi, includeBudget, includeQuotaPair);
        if (placement is null) { Hide(); return false; }
        var target = placement.Value;
        if (window is not null)
        {
            if (Math.Abs(window.Width - target.Width / scale) > 0.1) window.Width = target.Width / scale;
            if (Math.Abs(window.Height - target.Height / scale) > 0.1) window.Height = target.Height / scale;
        }
        GetWindowRect(handle, out var current);
        var moved = current.Left != target.Left || current.Top != target.Top;
        var resized = current.Right - current.Left != target.Width || current.Bottom - current.Top != target.Height;
        var newBackground = moved || resized ? SampleBackground(target) : null;
        if (moved || resized || !Visible)
        {
            if (!SetWindowPos(handle, -1, target.Left, target.Top, target.Width, target.Height, SwpNoActivate | SwpShowWindow | SwpNoOwnerZOrder)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        else if (!EnsureAboveTaskbar(target))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        GetWindowRect(handle, out var actual);
        Bounds = new(actual.Left, actual.Top, actual.Right - actual.Left, actual.Bottom - actual.Top);
        if (!deferRefresh || moved || resized || BackgroundColor is null)
            BackgroundColor = newBackground ?? SampleBackground(Bounds) ?? BackgroundColor;
        IsDocked = Visible;
        ShowsMetrics = IsDocked && showsMetrics;
        ShowsApi = IsDocked && showsApi;
        ShowsBudget = IsDocked && showsBudget;
        ShowsQuotaPair = IsDocked && showsQuotaPair;
        return IsDocked;
    }

    internal static bool ShouldDeferRefresh(PixelRect[] occupied, TimeSpan age, int x, int y)
        => age < TimeSpan.FromSeconds(10) && occupied.Any(button =>
            x >= button.Left && x < button.Right && y >= button.Top && y < button.Bottom);

    // A jump list can briefly lift Explorer over the strip. Check more often
    // while the pointer approaches the bar, but not while it is parked there.
    internal TimeSpan CheckInterval()
    {
        if (!IsDocked || !GetCursorPos(out var mouse) || WindowPlacementGuard.LastInputTime() is not { } inputTime) return IdleInterval;
        return CheckInterval(TaskbarBounds, mouse.X, mouse.Y, unchecked(GetTickCount() - inputTime));
    }

    internal static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(125);
    internal static TimeSpan CheckInterval(PixelRect bar, int x, int y, uint idleMs)
        => idleMs < 1000 && x >= bar.Left && x < bar.Right
            && y >= bar.Top - bar.Height && y < bar.Bottom + bar.Height
            ? TimeSpan.FromMilliseconds(15) : IdleInterval;

    public void RestoreIfCovered()
    {
        if (!IsDocked || !Visible || menuHome.HasValue && UpdateMenuPosition()) return;
        if (WindowAtCenter(Bounds) == handle) return;
        EnsureAboveTaskbar(Bounds);
        // With Start open Explorer can be above even HWND_TOPMOST. Only move
        // if the taskbar itself still covers us after a normal stacking repair.
        if (GetAncestor(WindowAtCenter(Bounds), GaRoot) == taskbar) UpdateMenuPosition();
    }

    private bool UpdateMenuPosition()
    {
        var home = menuHome ?? Bounds;
        var target = home;
        var menu = GetForegroundWindow();
        if (menu != 0 && menu != taskbar && GetWindowRect(menu, out var rect) &&
            (Math.Abs(rect.Bottom - home.Top) <= home.Height || Math.Abs(rect.Top - home.Bottom) <= home.Height))
        {
            var name = new StringBuilder(64);
            GetClassName(menu, name, name.Capacity);
            if (name.ToString() == "Windows.UI.Core.CoreWindow" && IsWindowVisible(menu) &&
                DwmGetWindowAttribute(menu, 14, out var cloaked, sizeof(int)) == 0 && cloaked == 0 &&
                MonitorGeometry.FromWindow(taskbar, out _, out var work))
                target = BesideShellMenu(home, work, new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top));
        }
        if (target != Bounds)
        {
            if (!SetWindowPos(handle, -1, target.Left, target.Top, 0, 0, SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder))
                return BesideMenu;
            Bounds = target;
        }
        menuHome = target == home ? null : home;
        return BesideMenu;
    }

    internal static PixelRect BesideShellMenu(PixelRect home, PixelRect work, PixelRect menu)
    {
        var gap = Math.Max(1, home.Height / 8);
        if (work.Width < home.Width + 2 * gap || work.Height < home.Height + 2 * gap) return home;
        var bottom = home.CenterY > work.CenterY;
        var top = bottom ? work.Bottom - home.Height - gap : work.Top + gap;
        var left = Math.Clamp((long)home.Left, work.Left + gap, work.Right - home.Width - gap);
        if (left < menu.Right + gap && left + home.Width + gap > menu.Left)
        {
            var before = menu.Left - home.Width - gap;
            var after = menu.Right + gap;
            if (before >= work.Left + gap && (after + home.Width + gap > work.Right || left - before <= after - left))
                left = before;
            else if (after + home.Width + gap <= work.Right) left = after;
            else top = bottom ? menu.Top - home.Height - gap : menu.Bottom + gap;
        }
        if (top < work.Top || top + home.Height > work.Bottom) return home;
        return home with { Left = (int)left, Top = (int)top };
    }

    private bool EnsureAboveTaskbar(PixelRect bounds)
    {
        var hit = WindowAtCenter(bounds);
        if (hit == handle) return true;
        // A menu or its input surface may own the hit-test even when Explorer
        // has risen above the strip. Check the stack, not just the center pixel.
        if (GetAncestor(hit, GaRoot) != taskbar)
        {
            var above = handle;
            // Bound the walk in case windows are being reordered concurrently.
            for (var i = 0; i < 64 && above != taskbar; i++)
            {
                above = GetWindow(above, GwHwndPrev);
                if (above == 0) return true;
            }
            if (above != taskbar) return true;
        }

        // Insert immediately above Explorer, leaving the menu in front and focused.
        var previous = GetWindow(taskbar, GwHwndPrev);
        return previous == handle || SetWindowPos(handle, previous == 0 ? -1 : previous, 0, 0, 0, 0,
            SwpNoSize | SwpNoMove | SwpNoActivate | SwpNoOwnerZOrder);
    }

    private static bool RaiseWithoutActivation(nint window) => SetWindowPos(window, -1, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate | SwpNoOwnerZOrder);

    private static RgbColor? SampleBackground(PixelRect bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;
        var context = GetDC(0);
        if (context == 0) return null;
        nint memory = 0, bitmap = 0, previous = 0;
        try
        {
            memory = CreateCompatibleDC(context);
            if (memory == 0) return null;
            var header = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(), Width = bounds.Width, Height = -2, Planes = 1, BitCount = 32 };
            bitmap = CreateDIBSection(context, ref header, 0, out var pixels, 0, 0);
            if (bitmap == 0 || pixels == 0) return null;
            previous = SelectObject(memory, bitmap);
            if (previous == 0 || previous == -1) return null;
            // Copy the two transparent gutters together. Reading individual desktop
            // pixels repeatedly synchronizes with DWM and stalls the UI dispatcher.
            var inset = Math.Max(3, (int)Math.Ceiling(GetDpiForWindow(FindWindow("Shell_TrayWnd", null)) / 48d));
            if (!BitBlt(memory, 0, 0, bounds.Width, 1, context, bounds.Left, bounds.Top + inset, 0x00CC0020)
                || !BitBlt(memory, 0, 1, bounds.Width, 1, context, bounds.Left, (int)(bounds.Bottom - inset - 1), 0x00CC0020)) return null;
            GdiFlush();
            var colors = new List<RgbColor>(26);
            for (var row = 0; row < 2; row++)
                for (var column = 0; column < 13; column++)
                {
                    var x = (int)((column + 0.5) * bounds.Width / 13);
                    var pixel = (uint)Marshal.ReadInt32(pixels, (row * bounds.Width + x) * sizeof(int));
                    colors.Add(new((byte)(pixel >> 16), (byte)(pixel >> 8), (byte)pixel));
                }
            return ContrastColors.AverageBackground(colors);
        }
        finally
        {
            if (previous != 0 && previous != -1) SelectObject(memory, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            ReleaseDC(0, context);
        }
    }

    // This fast path never probes UI Automation or samples the desktop. Only a state
    // change needs the full layout pass, even while the foreground window is resizing.
    public bool VisibilityChanged()
    {
        if (!IsDocked && !Suppressed) return false;
        if (!GetWindowRect(taskbar, out var rect) || !MonitorGeometry.FromWindow(taskbar, out var monitor, out _)) return true;
        var bounds = new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        return ShouldSuppress(taskbar, bounds, monitor) != Suppressed || (!Suppressed && bounds != TaskbarBounds);
    }

    private bool ShouldSuppress(nint shell, PixelRect bar, PixelRect monitor)
    {
        const int dwmwaCloaked = 14;
        if (!IsWindowVisible(shell) || bar.Left < monitor.Left || bar.Top < monitor.Top ||
            bar.Right > monitor.Right || bar.Bottom > monitor.Bottom ||
            DwmGetWindowAttribute(shell, dwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
        var foreground = GetForegroundWindow();
        // A popup or a window on another monitor can take focus while a fullscreen
        // surface still covers Explorer. Look through the strip's transparent gutter.
        var atBar = GetAncestor(WindowFromPoint(new NativePoint { X = (int)bar.CenterX, Y = bar.Top + 1 }), GaRoot);
        if (CoversScreen(atBar, shell, monitor)) return true;
        if (atBar == foreground || !CoversScreen(foreground, shell, monitor)) return false;
        // A layered popup can span the monitor but be transparent over the taskbar.
        return atBar != shell || (GetWindowLongPtr(foreground, GwlExStyle).ToInt64() & WsExLayered) == 0;
    }

    private bool CoversScreen(nint window, nint shell, PixelRect monitor)
    {
        if (window == 0 || window == shell || window == handle || window == flyoutHandle || IsIconic(window) || !IsWindowVisible(window)) return false;
        if (!GetWindowRect(window, out var bounds) ||
            !TaskbarLayout.CoversMonitor(new(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top), monitor)) return false;
        if (GetAncestor(window, GaRootOwner) == shell) return false;
        var className = new StringBuilder(128);
        GetClassName(window, className, className.Capacity);
        return className.ToString() is not ("Progman" or "WorkerW" or "#32768" or "Xaml_WindowedPopupClass");
    }

    private void ProbeLayout(nint parent, PixelRect bounds)
    {
        if (probing || lastProbe != 0 && Stopwatch.GetElapsedTime(lastProbe) < TimeSpan.FromSeconds(LayoutReady ? 5 : 1)) return;
        probing = true;
        lastProbe = Stopwatch.GetTimestamp();
        var revision = layoutRevision;
        // UI Automation can wait on Explorer. Keep it off the WPF dispatcher.
        _ = Task.Run(() =>
        {
            LayoutSnapshot? measured = null;
            try
            {
                var controlTypes = new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton));
                var outsideProcess = new NotCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, Environment.ProcessId));
                var condition = new AndCondition(controlTypes, outsideProcess);
                var root = AutomationElement.FromHandle(parent);
                // Do not query CodexQuota's own UI while measuring Explorer.
                var branches = root.FindAll(TreeScope.Children, outsideProcess).Cast<AutomationElement>().ToArray();
                var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.None };
                cache.Add(AutomationElement.ProcessIdProperty); cache.Add(AutomationElement.IsOffscreenProperty);
                cache.Add(AutomationElement.BoundingRectangleProperty); cache.Add(AutomationElement.AutomationIdProperty);
                var controls = new List<AutomationElement>();
                using (cache.Activate())
                    foreach (var branch in branches) controls.AddRange(branch.FindAll(TreeScope.Subtree, condition).Cast<AutomationElement>());
                var visible = controls.Select(element => element.Cached)
                    .Where(info => info.ProcessId != Environment.ProcessId && !info.IsOffscreen)
                    .Where(info => !info.BoundingRectangle.IsEmpty && info.BoundingRectangle.Width > 0 && info.BoundingRectangle.Height > 0 && info.BoundingRectangle.IntersectsWith(new Rect(bounds.Left, bounds.Top, bounds.Width, bounds.Height))).ToArray();
                var occupied = visible.Select(info => Pixels(info.BoundingRectangle)).ToArray();
                var scale = GetDpiForWindow(parent) / 96d;
                if (scale <= 0) scale = 1;
                var leftAligned = WindowsTaskbarSettings.StartAlignedLeft || visible.Any(info => info.AutomationId.Equals("StartButton", StringComparison.OrdinalIgnoreCase) && info.BoundingRectangle.Left <= bounds.Left + 48 * scale);
                var leftControls = visible.Where(info => info.BoundingRectangle.Left <= bounds.Left + 48 * scale).ToArray();
                PixelRect? widgets = leftControls.Where(info => info.AutomationId.Contains("Widgets", StringComparison.OrdinalIgnoreCase) || info.AutomationId.Contains("NewsAndInterests", StringComparison.OrdinalIgnoreCase))
                    .Select(info => (PixelRect?)Pixels(info.BoundingRectangle)).FirstOrDefault();
                if (widgets is null && !leftAligned && WindowsTaskbarSettings.WidgetsVisible == true)
                    widgets = leftControls.Where(info => !info.AutomationId.Contains("Start", StringComparison.OrdinalIgnoreCase)).Select(info => (PixelRect?)Pixels(info.BoundingRectangle)).FirstOrDefault();
                PixelRect? tray = null;
                var trayWindow = FindWindowEx(parent, 0, "TrayNotifyWnd", null);
                if (trayWindow != 0 && GetWindowRect(trayWindow, out var trayBounds) && trayBounds.Right > trayBounds.Left && trayBounds.Bottom > trayBounds.Top)
                    tray = new(trayBounds.Left, trayBounds.Top, trayBounds.Right - trayBounds.Left, trayBounds.Bottom - trayBounds.Top);
                if (tray is null)
                {
                    var frame = branches.Select(branch => branch.FindFirst(TreeScope.Subtree, new PropertyCondition(AutomationElement.AutomationIdProperty, "SystemTrayFrame"))).FirstOrDefault(element => element is not null);
                    if (frame is not null && frame.Current.BoundingRectangle is { IsEmpty: false } frameBounds) tray = Pixels(frameBounds);
                }
                if (occupied.Length > 0) measured = new(parent, bounds, occupied, widgets, tray, leftAligned, Stopwatch.GetTimestamp());
            }
            catch (Exception error) when (error is ElementNotAvailableException or COMException or InvalidOperationException or UnauthorizedAccessException)
            {
                // A recent measured layout remains usable while the next probe retries.
            }
            finally
            {
                dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    probing = false;
                    if (measured is null || revision != layoutRevision) return;
                    snapshot = measured;
                    // A hidden strip waiting for its first usable measurement can dock now.
                    if (!Suppressed && !LayoutReady) LayoutAvailable?.Invoke();
                });
            }
        });
    }

    private static PixelRect Pixels(Rect rect) => new((int)Math.Floor(rect.Left), (int)Math.Floor(rect.Top), (int)Math.Ceiling(rect.Right) - (int)Math.Floor(rect.Left), (int)Math.Ceiling(rect.Bottom) - (int)Math.Floor(rect.Top));
    private static nint WindowAtCenter(PixelRect bounds) => WindowFromPoint(new NativePoint { X = (int)bounds.CenterX, Y = (int)bounds.CenterY });

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint context);
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint context);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint context, ref BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint context, nint value);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint target, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint operation);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint context);
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("kernel32.dll")] private static extern uint GetTickCount();
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder className, int length);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativePoint point);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string className, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string className, string? name);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowLongPtr(nint window, int index, nint value);
}
