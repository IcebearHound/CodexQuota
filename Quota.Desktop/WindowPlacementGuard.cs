using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;
internal static class WindowPlacementGuard
{
    // Explicit user actions only. Hover previews and background refreshes must not take focus.
    public static void ShowInFront(Window window)
    {
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        EnsureVisible(window);
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || !window.IsVisible || !window.IsEnabled) return;

        // A click on a non-activating taskbar surface can leave Windows' foreground
        // lock with another app. Raise the panel even when Activate cannot take focus.
        window.Activate();
        // A desktop-only widget is an Explorer child, not a floating panel.
        if ((GetWindowLongPtr(handle, -16).ToInt64() & 0x40000000L) != 0) return;
        const uint noMoveSizeOrOwnerChange = 0x0001 | 0x0002 | 0x0010 | 0x0200;
        if (GetForegroundWindow() != handle && !window.Topmost)
        {
            if (SetWindowPos(handle, -1, 0, 0, 0, 0, noMoveSizeOrOwnerChange))
                SetWindowPos(handle, -2, 0, 0, 0, 0, noMoveSizeOrOwnerChange);
        }
        else SetWindowPos(handle, 0, 0, 0, 0, 0, noMoveSizeOrOwnerChange);
    }

    // Explorer can drop WS_EX_TOPMOST while WPF is restoring the window's native owner.
    internal static void ConfirmPinAfterDetach(Window window)
    {
        window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (!window.Topmost || !window.IsVisible || !IsAlive(window)) return;
            var handle = new WindowInteropHelper(window).Handle;
            const long child = 0x40000000, topmost = 0x0008;
            if ((GetWindowLongPtr(handle, -16).ToInt64() & child) != 0 || (GetWindowLongPtr(handle, -20).ToInt64() & topmost) != 0) return;
            const uint noMoveSizeOrOwnerChange = 0x0001 | 0x0002 | 0x0010 | 0x0200;
            SetWindowPos(handle, -1, 0, 0, 0, 0, noMoveSizeOrOwnerChange);
        });
    }

    internal static uint? LastInputTime()
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref input) ? input.Time : null;
    }

    // Closing a popup can restore its previous foreground window after Activate
    // succeeded. Recheck once after dismissal, unless the user has moved on.
    internal static void ConfirmAfterDismissal(Window target, FrameworkElement source, uint inputTime)
    {
        if (source.IsVisible) source.IsVisibleChanged += Dismissed;
        else Confirm();

        void Dismissed(object sender, DependencyPropertyChangedEventArgs args)
        {
            source.IsVisibleChanged -= Dismissed;
            Confirm();
        }

        void Confirm() => target.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (!target.IsVisible || !target.IsEnabled || target.WindowState == WindowState.Minimized ||
                source.IsVisible || LastInputTime() != inputTime) return;
            var handle = new WindowInteropHelper(target).Handle;
            if (handle != 0 && GetForegroundWindow() != handle && IsWindowEnabled(handle))
                ShowInFront(target);
        });
    }

    public static bool IsAlive(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        return handle != 0 && IsWindow(handle);
    }
    public static bool EnsureVisible(Window window)
    {
        if (!window.IsVisible || window.WindowState != WindowState.Normal || !TryGetBounds(window, out var current)) return false;
        var workAreas = MonitorGeometry.WorkAreas();
        if (workAreas.Length == 0) return false;
        var adjusted = ScreenLayout.EnsureVisible(current, workAreas);
        return adjusted != current && SetBounds(window, adjusted);
    }
    public static bool RestorePosition(Window window, int left, int top)
    {
        if (!TryGetBounds(window, out var bounds)) return false;
        var workAreas = MonitorGeometry.WorkAreas();
        if (workAreas.Length == 0) return false;
        var adjusted = ScreenLayout.EnsureVisible(bounds with { Left = left, Top = top }, workAreas);
        return SetBounds(window, adjusted);
    }
    public static PixelRect SnapBounds(Window window, PixelRect proposed)
    {
        if (!MonitorGeometry.FromBounds(proposed, out var work)) return proposed;
        var dpi = GetDpiForWindow(new WindowInteropHelper(window).Handle);
        var threshold = (int)Math.Round(16 * (dpi > 0 ? dpi / 96d : 1));
        return ScreenLayout.SnapToEdges(proposed, work, threshold);
    }
    public static bool SnapToEdges(Window window)
    {
        if (!window.IsVisible || window.WindowState != WindowState.Normal || !TryGetBounds(window, out var current)) return false;
        var snapped = SnapBounds(window, current);
        return current != snapped && SetBounds(window, snapped);
    }
    public static bool TryGetBounds(Window window, out PixelRect bounds)
    {
        bounds = default;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || !GetWindowRect(handle, out var native)) return false;
        var width = (long)native.Right - native.Left; var height = (long)native.Bottom - native.Top;
        if (width is <= 0 or > int.MaxValue || height is <= 0 or > int.MaxValue) return false;
        bounds = new(native.Left, native.Top, (int)width, (int)height); return true;
    }
    public static bool SetBounds(Window window, PixelRect bounds, uint extraFlags = 0)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || bounds.Width <= 0 || bounds.Height <= 0) return false;
        var point = new NativePoint { X = bounds.Left, Y = bounds.Top };
        var parent = GetParent(handle);
        if (((long)GetWindowLongPtr(handle, -16) & 0x40000000L) != 0 && parent != 0) MapWindowPoints(0, parent, ref point, 1);
        return SetWindowPos(handle, 0, point.X, point.Y, bounds.Width, bounds.Height, 0x0004 | 0x0010 | extraFlags);
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Time; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput input);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] private static extern nint GetParent(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern int MapWindowPoints(nint from, nint to, ref NativePoint point, uint count);
}
