using System.Buffers.Binary;
using System.Diagnostics;

namespace Quota.Core;

internal static class CodexDesktopProfile
{
    // This is the Store desktop's Chromium profile, not CODEX_HOME or a Quota account.
    internal static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Packages", CliLocator.PackageFamily, "LocalCache", "Roaming", "Codex", "web", "Codex");

    // MSIX can fall back to files in the unvirtualized Roaming directory.
    internal static string RoamingRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Codex", "web", "Codex");

    private static readonly string[] ProfileFiles = ["Preferences", "Secure Preferences",
        .. new[] { "History", "Favicons", "Web Data", "Account Web Data" }
            .SelectMany(database => new[] { database, database + "-journal", database + "-wal", database + "-shm" })];
    private static readonly string[] StartupFiles = ["lockfile", "Local State",
        .. new[] { "Default", "codex-browser-app", @"Default\Partitions\codex-browser-app" }
            .SelectMany(folder => ProfileFiles.Select(file => Path.Combine(folder, file)))];

    internal static async Task<bool> WaitForReleaseAsync(string root, TimeSpan timeout, string? roaming = null,
        TimeSpan quietFor = default, Func<bool>? desktopRunning = null)
    {
        var elapsed = Stopwatch.StartNew();
        TimeSpan? freeSince = null;
        while (true)
        {
            // A late file owner can appear after the first successful probe. Never keep
            // probing for exclusive access if another desktop is already starting up.
            if (desktopRunning?.Invoke() == true) return false;
            if (Released(root) && (roaming is null || Released(roaming)))
            {
                freeSince ??= elapsed.Elapsed;
                if (elapsed.Elapsed - freeSince >= quietFor) return desktopRunning?.Invoke() != true;
            }
            else freeSince = null;
            if (elapsed.Elapsed >= timeout) return false;
            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    private static bool Released(string root)
    {
        foreach (var relative in StartupFiles)
        {
            try
            {
                // Probe sharing only. Never create a lockfile, read content or discard a journal.
                using var handle = File.OpenHandle(Path.Combine(root, relative), FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
        return true;
    }

    internal static bool HasHistorySchema(string root) => HasSchema(root, "History");

    internal static bool HasSchema(string root, string database)
    {
        // Chromium may hold an exclusive SQLite lock. Read just the database header
        // and sqlite_schema root page header, never browsing records or a live journal.
        try
        {
            using var file = new FileStream(Path.Combine(root, "Default", database), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            Span<byte> header = stackalloc byte[108];
            file.ReadExactly(header);
            return header.StartsWith("SQLite format 3\0"u8)
                && BinaryPrimitives.ReadUInt32BigEndian(header[28..]) > 1
                && header[100] is 5 or 13 && BinaryPrimitives.ReadUInt16BigEndian(header[103..]) > 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
