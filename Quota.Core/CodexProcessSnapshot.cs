using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Quota.Core;

internal static class CodexProcessSnapshot
{
    internal static unsafe List<(int Id, bool Desktop)> Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            List<(int, bool)> fallback = [];
            foreach (var (name, desktop) in new[] { ("codex", false), ("ChatGPT", true) })
                foreach (var process in Process.GetProcessesByName(name))
                    using (process) fallback.Add((process.Id, desktop));
            return fallback;
        }

        // One process-only snapshot. In particular, don't enumerate system threads or
        // allocate a managed string for every process merely to check its name.
        using var snapshot = CreateToolhelp32Snapshot(0x00000002, 0);
        if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        ProcessEntry entry = default;
        entry.Size = (uint)sizeof(ProcessEntry);
        List<(int, bool)> result = [];
        var hasEntry = Process32FirstW(snapshot, ref entry);
        while (hasEntry)
        {
            var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(entry.Executable);
            if (IsNamed(name, "codex")) result.Add((entry.Id, false));
            else if (IsNamed(name, "ChatGPT")) result.Add((entry.Id, true));
            hasEntry = Process32NextW(snapshot, ref entry);
        }
        const int noMoreFiles = 18;
        var error = Marshal.GetLastPInvokeError();
        if (error != noMoreFiles) throw new Win32Exception(error);
        return result;
    }

    private static bool IsNamed(ReadOnlySpan<char> name, string expected)
        => (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name)
            .Equals(expected, StringComparison.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct ProcessEntry
    {
        public uint Size, Usage;
        public int Id;
        public nint DefaultHeapId;
        public uint ModuleId, Threads, ParentId;
        public int Priority;
        public uint Flags;
        public fixed char Executable[260];
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
}
