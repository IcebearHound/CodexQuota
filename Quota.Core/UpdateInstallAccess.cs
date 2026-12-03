using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Quota.Core;

public sealed class UpdateInstallAccessException(string path, Exception error)
    : IOException("Access denied to the installed application: " + path + " (" + error.Message + ")", error);

// Classify installation I/O separately from downloads, staging, and app startup.
internal static class UpdateInstallAccess
{
    private const uint AddFile = 2, AddDirectory = 4, Delete = 0x10000, GenericRead = 0x80000000;
    private const uint BackupSemantics = 0x02000000;

    internal static T At<T>(string path, Func<T> operation)
    {
        try { return operation(); }
        catch (Exception error) when (error.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070522))
        { throw new UpdateInstallAccessException(path, error); }
    }

    internal static void At(string path, Action operation) => At(path, () => { operation(); return true; });

    internal static FileAttributes? Attributes(string path)
    {
        try { return At(path, () => File.GetAttributes(path)); }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal static void CheckFile(string path, FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.ReadOnly | FileAttributes.Directory)) != 0)
            throw new IOException("An installed file is read-only or is a directory: " + path);
        if (!OperatingSystem.IsWindows()) return;
        CheckWindowsAccess(path, GenericRead, 0);
        CheckWindowsAccess(path, Delete, 0);
    }

    internal static void CheckDestination(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        var access = AddFile;
        var attributes = Attributes(directory);
        while (attributes is null)
        {
            directory = Path.GetDirectoryName(directory) ?? throw new DirectoryNotFoundException(directory);
            access = AddDirectory;
            attributes = Attributes(directory);
        }
        if ((attributes & FileAttributes.Directory) == 0) throw new IOException("Not an installation directory: " + directory);
        CheckWindowsAccess(directory, access, BackupSemantics);
    }

    private static void CheckWindowsAccess(string path, uint access, uint flags)
    {
        // Use the actual Windows token and rights. A sharing violation can clear
        // once the old process exits and is not grounds to suggest elevation.
        using var handle = CreateFileW(Path.GetFullPath(path), access, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return;
        var error = Marshal.GetLastPInvokeError();
        if (error is 5 or 1314) throw new UpdateInstallAccessException(path, new Win32Exception(error));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode disposition, uint flags, IntPtr template);
}
