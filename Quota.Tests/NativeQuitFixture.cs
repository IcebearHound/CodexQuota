using System.Runtime.InteropServices;

// A separate process with an invisible Electron-style window. Only Quit is a
// clean exit: WM_CLOSE, a bare Q and a forced termination must fail this test.
internal static class NativeQuitFixture
{
    private static readonly WindowProc Handler = Receive;

    internal static int Run(string? mode)
    {
        if (mode == "preferences")
        {
            var dialog = CreateWindowExW(0x08000080, "#32770", "发生个人资料错误", 0x10000000, -2000, -2000, 240, 90, 0, 0, 0, 0);
            if (dialog == 0 || CreateWindowExW(0, "Static", "系统无法读取您的偏好设置。某些功能可能无法使用，并且对偏好设置所做的更改不会保存。",
                0x50000000, 0, 0, 230, 80, dialog, 0, 0, 0) == 0) return 1;
        }
        var type = new WindowClass
        {
            Name = "Chrome_WidgetWin_1", Instance = GetModuleHandleW(null),
            Procedure = Marshal.GetFunctionPointerForDelegate(Handler)
        };
        if (RegisterClassW(ref type) == 0 ||
            CreateWindowExW(0, type.Name, "CodexQuota startup test", mode == "hang" ? 0x10000000 : 0, -2000, -2000, 260, 60, 0, 0, type.Instance, 0) == 0) return 1;
        Console.WriteLine("ready");
        if (mode == "hang") Console.ReadLine();
        while (GetMessageW(out var message, 0, 0, 0) > 0) DispatchMessageW(ref message);
        return 2;
    }

    private static nint Receive(nint window, uint message, nint key, nint data)
    {
        if (message == 0x0010) Environment.Exit(3);
        if (message == 0x0100 && key == 'Q') Environment.Exit(GetKeyState(0x11) < 0 ? 0 : 4);
        return DefWindowProcW(window, message, key, data);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Brush, Menu;
        public string Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint Key, Data;
        public uint Time, X, Y, Reserved;
    }

    private delegate nint WindowProc(nint window, uint message, nint key, nint data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll")] private static extern ushort RegisterClassW(ref WindowClass type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(int flags, string type, string title, int style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Message message, nint window, uint first, uint last);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref Message message);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint window, uint message, nint key, nint data);
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);
}
