using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Quota.Core;

internal static class CodexNativeQuit
{
    // The packaged desktop registers Ctrl+Q for Quit. WM_CLOSE only closes a window
    // and can leave both the tray host and its app server running.
    internal static Task RequestAsync(IReadOnlyList<Process> desktop, CancellationToken deadline)
    {
        var ids = desktop.Where(process => !process.HasExited).Select(process => process.Id).ToHashSet();
        return Task.Run(() =>
        {
            var windows = new Dictionary<int, nint>();
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out var pid);
                if (!ids.Contains(pid) || GetWindow(window, 4 /* GW_OWNER */) != 0) return true;
                if (WindowClass(window) != "Chrome_WidgetWin_1") return true;
                // One accelerator per browser process. A tray-hidden window still handles Quit.
                if (!windows.TryGetValue(pid, out var best) || !IsWindowVisible(best) && IsWindowVisible(window))
                    windows[pid] = window;
                return true;
            }, 0);
            foreach (var (pid, window) in windows)
            {
                if (deadline.IsCancellationRequested) return;
                Request(window, pid, deadline);
            }
        }, deadline);
    }

    internal static string WindowClass(nint window)
    {
        var name = new StringBuilder(64);
        return GetClassNameW(window, name, name.Capacity) == 0 ? "" : name.ToString();
    }

    // Only a requested launch may show a window. Routine process/usage checks and
    // shutdown probes must leave tray-hidden and minimized windows alone.
    internal sealed class StartupWindow
    {
        private nint candidate;
        private long since;
        private nint restored;

        internal void Observe(nint window, int pid)
        {
            if (window != candidate)
            {
                candidate = window;
                since = Stopwatch.GetTimestamp();
                return;
            }
            // Give the app time to finish laying out its own window. A queued show
            // request isn't evidence of success; the next polls must see it on screen.
            if (window == 0 || window == restored || Stopwatch.GetElapsedTime(since) < TimeSpan.FromSeconds(2)) return;
            if (GetWindowThreadProcessId(window, out var owner) == 0 || owner != pid || !IsMainWindow(window)) return;
            if (ShowWindowAsync(window, IsIconic(window) ? 9 /* SW_RESTORE */ : 5 /* SW_SHOW */)) restored = window;
        }

        internal static bool IsMainWindow(nint window)
        {
            const int toolOrNoActivate = 0x80 | 0x08000000;
            return GetWindow(window, 4 /* GW_OWNER */) == 0 && WindowClass(window) == "Chrome_WidgetWin_1"
                && (GetWindowLongW(window, -20 /* GWL_EXSTYLE */) & toolOrNoActivate) == 0
                && GetWindowTextLengthW(window) > 0 && GetWindowRect(window, out var bounds)
                && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
        }
    }

    // MainWindowHandle can point at the browser even while a profile warning is open.
    internal static DesktopWindow VisibleWindow(HashSet<int> owners, StartupWindow? startup = null)
    {
        if (owners.Count == 0) return DesktopWindow.Missing;
        var result = DesktopWindow.Missing;
        nint hidden = 0;
        var hiddenPid = 0;
        EnumWindows((window, _) =>
        {
            var visible = IsWindowVisible(window);
            if (!visible && startup is null) return true;
            GetWindowThreadProcessId(window, out var pid);
            if (!owners.Contains(pid)) return true;
            var kind = CodexDesktopRestart.ClassifyWindow(WindowClass(window));
            if (visible && kind == DesktopWindow.Dialog) { result = kind; return false; }
            if (kind != DesktopWindow.Ready || GetWindow(window, 4) != 0) return true;
            if (startup is null) result = kind;
            else if (StartupWindow.IsMainWindow(window))
            {
                if (visible && !IsIconic(window)) result = kind;
                else if (hidden == 0) { hidden = window; hiddenPid = pid; }
            }
            return true;
        }, 0);
        if (result != DesktopWindow.Missing || startup is null) return result;
        startup.Observe(hidden, hiddenPid);
        return DesktopWindow.Starting;
    }

    private static void Request(nint window, int pid, CancellationToken deadline)
    {
        var thread = GetWindowThreadProcessId(window, out var owner);
        if (thread == 0 || owner != pid) return;
        var worker = GetCurrentThreadId();
        // Share only this worker's keyboard state with the verified window thread.
        // Never activate a window or inject a shortcut into the global input stream.
        if (!AttachThreadInput(worker, thread, true)) return;
        try
        {
            var saved = new byte[256];
            if (!GetKeyboardState(saved)) return;
            // Do not combine the accelerator with any modifiers the user is holding.
            var ctrl = new byte[256];
            ctrl[0x11] = ctrl[0xA2] = 0x80; // VK_CONTROL, VK_LCONTROL
            if (!SetKeyboardState(ctrl)) return;
            try
            {
                // SendMessageTimeout ignores its timeout on an attached input queue.
                // Use a separate sender, and restore the modifier even on a hung window.
                Task.Factory.StartNew(() => SendQuit(window, thread, pid, deadline), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
            }
            finally { SetKeyboardState(saved); }
        }
        finally { AttachThreadInput(worker, thread, false); }
    }

    private static void SendQuit(nint window, uint thread, int pid, CancellationToken deadline)
    {
        bool StillOwned() => GetWindowThreadProcessId(window, out var id) == thread && id == pid;
        if (deadline.IsCancellationRequested || !StillOwned()) return;
        const uint flags = 0x0002 | 0x0020; // SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT
        const int scan = 0x00100001; // Q: scan code 0x10, repeat count 1
        if (SendMessageTimeoutW(window, 0x0100, 'Q', scan, flags, 500, out _) != 0 && StillOwned())
            SendMessageTimeoutW(window, 0x0101, 'Q', unchecked((int)0xC0000000) | scan, flags, 500, out _);
    }

    private delegate bool EnumWindow(nint window, nint data);
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out WindowRect bounds);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowTextLengthW(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, nint data);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint window, StringBuilder name, int length);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint source, uint target, bool attach);
    [DllImport("user32.dll")] private static extern bool GetKeyboardState([Out] byte[] keys);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] keys);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint window, uint message, nint key,
        nint data, uint flags, uint timeout, out nint result);
}
