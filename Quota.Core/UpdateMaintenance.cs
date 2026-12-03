using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Quota.Core;

public sealed record UpdateLease(int ProcessId, long StartedUtcTicks, string Nonce, string JobRoot);
public static class UpdateMaintenance
{
    public const string Marker = ".codexquota-update.json";
    public static void WriteLease(string installRoot, UpdateLease lease)
    {
        var path = Path.Combine(installRoot, Marker);
        UpdateInstaller.EnsurePhysical(path);
        UpdateInstallAccess.At(path, () => UpdateInstaller.Write(path, lease));
    }

    public static bool BlocksStartup(string installRoot, string? healthNonce = null)
    {
        var path = Path.Combine(installRoot, Marker);
        if (!File.Exists(path)) return false;
        try
        {
            if (new FileInfo(path).Length > 4096) return false;
            var lease = UpdateInstaller.Read<UpdateLease>(path);
            if (!Guid.TryParseExact(lease.Nonce, "N", out _)) return false;
            using var owner = Process.GetProcessById(lease.ProcessId);
            var live = owner.StartTime.ToUniversalTime().Ticks == lease.StartedUtcTicks
                && ProcessImage(owner).Equals(Path.Combine(lease.JobRoot, "Updater.exe"), StringComparison.OrdinalIgnoreCase);
            return live && lease.Nonce != healthNonce;
        }
        catch (Exception error) when (error is IOException or ArgumentException or System.Text.Json.JsonException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    public static string ProcessImage(Process process)
    {
        if (!OperatingSystem.IsWindows()) return Path.GetFullPath(process.MainModule!.FileName);
        using var handle = OpenProcess(0x1000, false, process.Id); // PROCESS_QUERY_LIMITED_INFORMATION
        var path = new StringBuilder(32768);
        var length = path.Capacity;
        if (handle.IsInvalid || !QueryFullProcessImageNameW(handle, 0, path, ref length))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        return Path.GetFullPath(path.ToString());
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder imageName, ref int size);
}
