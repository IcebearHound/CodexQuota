using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Quota.Core;

namespace Quota.Desktop;

internal static class MonitorGeometry
{
    private const uint Nearest = 2;

    internal static bool FromWindow(nint window, out PixelRect bounds, out PixelRect workArea)
        => Read(MonitorFromWindow(window, Nearest), out bounds, out workArea);

    internal static bool FromPoint(int x, int y, out PixelRect workArea)
        => Read(MonitorFromPoint(new(x, y), Nearest), out _, out workArea);

    internal static bool FromBounds(PixelRect bounds, out PixelRect workArea)
    {
        var rect = new Rect { Left = bounds.Left, Top = bounds.Top, Right = checked((int)bounds.Right), Bottom = checked((int)bounds.Bottom) };
        return Read(MonitorFromRect(ref rect, Nearest), out _, out workArea);
    }

    internal static PixelRect[] WorkAreas()
    {
        var areas = new List<PixelRect>();
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            if (Read(monitor, out _, out var area)) areas.Add(area);
            return true;
        }, 0);
        return areas.ToArray();
    }

    private static bool Read(nint monitor, out PixelRect bounds, out PixelRect workArea)
    {
        bounds = workArea = default;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info)) return false;
        bounds = info.Monitor.Pixels;
        workArea = info.Work.Pixels;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)] internal struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly PixelRect Pixels => new(Left, Top, Right - Left, Bottom - Top);
    }
    [StructLayout(LayoutKind.Sequential)] internal readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [return: MarshalAs(UnmanagedType.Bool)] private delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(ref Rect rect, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
}
