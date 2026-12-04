using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Quota.Desktop;

internal sealed class TrayIcon : IDisposable
{
    internal const int CallbackMessage = 0x8001; // WM_APP + 1
    private const uint Add = 0, Modify = 1, Delete = 2, SetVersion = 4;
    private const uint IconId = 1;
    private const int ContextMenu = 0x007B, LeftDoubleClick = 0x0203, RightButtonUp = 0x0205, KeySelect = 0x0401;
    private readonly HwndSource source;
    private readonly nint icon;
    private readonly int taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private readonly Action open;
    private readonly Action menu;
    private bool added, version4, disposed;

    internal TrayIcon(Action open, Action menu)
    {
        this.open = open;
        this.menu = menu;
        // The managed PE contains the project icon in loose builds; in single-file
        // builds the icon is also embedded in the native app host.
        var executable = IconSource();
        ExtractIconExW(executable, 0, 0, out icon, 1);
        // Explorer broadcasts TaskbarCreated to top-level windows only.
        source = new(new HwndSourceParameters("CodexQuota tray") { WindowStyle = unchecked((int)0x80000000) });
        source.AddHook(OnMessage);
        RegisterIcon();
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "Use the native app host when the managed assembly has no location in a bundle.")]
    private static string IconSource() => typeof(TrayIcon).Assembly.Location is { Length: > 0 } path ? path : Environment.ProcessPath!;

    internal nint Handle => source.Handle;
    internal bool UsesVersion4 => version4;
    internal bool TryGetBounds(out MonitorGeometry.Rect bounds)
    {
        var id = new IconIdentifier { Size = Marshal.SizeOf<IconIdentifier>(), Window = source.Handle, Id = IconId };
        return Shell_NotifyIconGetRect(ref id, out bounds) == 0;
    }

    private NotifyIconData Data() => new()
    {
        Size = Marshal.SizeOf<NotifyIconData>(), Window = source.Handle, Id = IconId,
        Tip = "Codex Quota", Info = "", InfoTitle = ""
    };

    private void RegisterIcon()
    {
        var data = Data();
        data.Flags = 0x01 | 0x02 | 0x04 | 0x80; // message, icon, tooltip, and standard tooltip on v4
        data.Callback = CallbackMessage;
        data.Icon = icon;
        added = Shell_NotifyIconW(Add, ref data) || (added && Shell_NotifyIconW(Modify, ref data));
        data.Version = 4;
        version4 = added && Shell_NotifyIconW(SetVersion, ref data);
    }

    private nint OnMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == taskbarCreated && taskbarCreated != 0) RegisterIcon();
        if (message != CallbackMessage || disposed) return 0;
        var payload = unchecked((uint)lParam.ToInt64());
        var id = version4 ? payload >> 16 : unchecked((uint)wParam.ToInt64());
        if (id != IconId) return 0;
        var notification = (int)(payload & 0xffff);
        Action? action = notification switch
        {
            LeftDoubleClick or KeySelect => open,
            ContextMenu => menu,
            RightButtonUp when !version4 => menu,
            _ => null
        };
        if (action is null) return 0;
        handled = true;
        source.Dispatcher.BeginInvoke(() => { if (!disposed) action(); });
        return 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (added) { var data = Data(); Shell_NotifyIconW(Delete, ref data); }
        source.Dispose();
        if (icon != 0) DestroyIcon(icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public nint Window;
        public uint Id, Flags;
        public int Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct IconIdentifier { public int Size; public nint Window; public uint Id; public Guid Guid; }
    [DllImport("shell32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref IconIdentifier id, out MonitorGeometry.Rect bounds);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(string file, int index, nint large, out nint small, uint count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegisterWindowMessageW(string label);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(nint handle);
}
