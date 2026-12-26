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
    private const uint GaRoot = 2;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010, SwpShowWindow = 0x0040, SwpNoOwnerZOrder = 0x0200;
    private const int GwlExStyle = -20;
    private const long WsExNoActivate = 0x08000000, WsExLayered = 0x00080000;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private nint taskbar;
    private nint handle;
    private bool probing;
    private long lastProbe;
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

    public void Hide()
    {
        IsDocked = false;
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
        IsDocked = false;
        LayoutReady = false;
        Suppressed = false;
        ShowsMetrics = false;
        ShowsApi = ShowsBudget = ShowsQuotaPair = false;
        var shell = FindWindow("Shell_TrayWnd", null);
        if (shell != taskbar)
        {
            taskbar = shell;
            InvalidateLayout();
        }
        if (shell == 0 || widget == 0 || !IsWindow(widget)) { Hide(); return false; }
        if (!GetWindowRect(shell, out var nativeBounds) || !GetClientRect(shell, out var client)) { Hide(); return false; }
        if (client.Right <= 0 || client.Bottom <= 0 || client.Bottom > client.Right) { Hide(); return false; }
        if (handle != widget)
        {
            // Explorer supplies geometry only. A cross-process owner or parent
            // implicitly joins the input queues, so either UI thread can stall the other.
            if (window?.ShowInTaskbar != true)
            {
                var extended = GetWindowLongPtr(widget, GwlExStyle).ToInt64();
                var previous = SetWindowLongPtr(widget, GwlExStyle, (nint)(extended | WsExNoActivate));
                if (previous == 0 && Marshal.GetLastPInvokeError() != 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            handle = widget;
        }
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
        LayoutReady = measured is not null && measured.Taskbar == shell && measured.Bounds == TaskbarBounds && age <= TimeSpan.FromSeconds(15);
        // Let Explorer handle input over its buttons before refreshing cached data.
        // Leave five seconds for a new measurement even if the pointer stays put.
        var deferRefresh = LayoutReady && GetCursorPos(out var mouse) && ShouldDeferRefresh(measured!.Occupied, age, mouse.X, mouse.Y);
        if (!deferRefresh) ProbeLayout(shell, TaskbarBounds);
        if (!LayoutReady) { Hide(); return false; }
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
        else if (CoveredByTaskbar(shell, target) && !RaiseWithoutActivation(handle))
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
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        if (!IsDocked || !GetCursorPos(out var mouse) || !GetLastInputInfo(ref input)) return IdleInterval;
        return CheckInterval(TaskbarBounds, mouse.X, mouse.Y, unchecked(GetTickCount() - input.Time));
    }

    internal static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(125);
    internal static TimeSpan CheckInterval(PixelRect bar, int x, int y, uint idleMs)
        => idleMs < 1000 && x >= bar.Left && x < bar.Right
            && y >= bar.Top - bar.Height && y < bar.Bottom + bar.Height
            ? TimeSpan.FromMilliseconds(15) : IdleInterval;

    public void RestoreIfCovered()
    {
        // Explorer may have risen above the strip without any change in focus or geometry.
        // Leave other overlays alone and avoid a full alignment (UIA and screen readback).
        if (IsDocked && Visible && CoveredByTaskbar(taskbar, Bounds))
            RaiseWithoutActivation(handle); // Normal alignment can retry and report a native failure.
    }

    private static bool CoveredByTaskbar(nint shell, PixelRect bounds) => GetAncestor(WindowAtCenter(bounds), GaRoot) == shell;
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
        if (CoversScreen(foreground, shell, monitor)) return true;
        // A popup or a window on another monitor can take focus while a fullscreen
        // surface still covers Explorer. Look through the strip's transparent gutter.
        var atBar = GetAncestor(WindowFromPoint(new NativePoint { X = (int)bar.CenterX, Y = bar.Top + 1 }), GaRoot);
        return atBar != foreground && CoversScreen(atBar, shell, monitor);
    }

    private bool CoversScreen(nint window, nint shell, PixelRect monitor)
    {
        if (window == 0 || window == shell || window == handle || window == flyoutHandle || IsIconic(window) || !IsWindowVisible(window)) return false;
        if (!GetWindowRect(window, out var bounds) ||
            !TaskbarLayout.CoversMonitor(new(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top), monitor)) return false;
        var className = new StringBuilder(128);
        GetClassName(window, className, className.Capacity);
        return className.ToString() is not ("Progman" or "WorkerW");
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
    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Time; }
    [DllImport("kernel32.dll")] private static extern uint GetTickCount();
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput input);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder className, int length);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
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
