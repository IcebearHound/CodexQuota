using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;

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
    private static readonly string[] ProfileFolders = ["Default", "codex-browser-app", @"Default\Partitions\codex-browser-app"];
    private static readonly string[] Preferences = ["Local State",
        .. ProfileFolders.SelectMany(folder => new[] { Path.Combine(folder, "Preferences"), Path.Combine(folder, "Secure Preferences") })];
    private static readonly string[] StartupFiles = ["lockfile", "Local State",
        .. ProfileFolders.SelectMany(folder => ProfileFiles.Select(file => Path.Combine(folder, file)))];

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

    // Inspect only existing databases, not a fresh install. A sharing violation,
    // an in-flight transaction or a just-created file isn't evidence of damage.
    internal static CodexProfileCheck InspectClosed(string root, string roaming)
    {
        var passed = false;
        var uncertain = false;
        var cutoff = DateTime.UtcNow.AddSeconds(-10);
        foreach (var relative in Preferences)
        {
            // Prefer the package overlay. Never report a missing optional file or
            // read the legacy copy in place of an inaccessible primary file.
            foreach (var layer in new[] { root, roaming })
            {
                var path = Path.Combine(layer, relative);
                try
                {
                    using var file = OpenHeader(path);
                    if (File.GetLastWriteTimeUtc(path) >= cutoff || file.Length > 8 * 1024 * 1024)
                    {
                        uncertain = true;
                        break;
                    }
                    using var json = JsonDocument.Parse(file, new() { MaxDepth = 200 });
                    if (json.RootElement.ValueKind != JsonValueKind.Object) return CodexProfileCheck.InvalidPreferences;
                    passed = true;
                    break;
                }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
                catch (JsonException) { return CodexProfileCheck.InvalidPreferences; }
                catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
                {
                    uncertain = true;
                    break;
                }
                catch (Exception error) when (error is UnauthorizedAccessException or IOException)
                {
                    return CodexProfileCheck.PreferencesUnreadable;
                }
            }
        }
        foreach (var folder in ProfileFolders)
        foreach (var name in new[] { "History", "Web Data" })
        {
            var path = Path.Combine(root, folder, name);
            if (!File.Exists(path)) path = Path.Combine(roaming, folder, name);
            if (!File.Exists(path)) continue;
            try
            {
                var wal = new FileInfo(path + "-wal");
                var journal = new FileInfo(path + "-journal");
                if (File.GetLastWriteTimeUtc(path) >= cutoff || wal.Exists && wal.Length > 0 || journal.Exists && journal.Length > 0)
                {
                    uncertain = true;
                    continue;
                }
                // Do not take an exclusive handle: a new desktop may start mid-check.
                using var file = OpenHeader(path);
                if (file.Length < 108 || !HasSchema(file)) return CodexProfileCheck.InvalidDatabase;
                passed = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { uncertain = true; }
        }
        return passed && !uncertain ? CodexProfileCheck.Ready : CodexProfileCheck.Unknown;
    }

    private static FileStream OpenHeader(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);

    internal static bool HasSchema(string root, string database)
    {
        // Chromium may hold an exclusive SQLite lock. Read just the database header
        // and sqlite_schema root page header, never browsing records or a live journal.
        try
        {
            using var file = OpenHeader(Path.Combine(root, "Default", database));
            return HasSchema(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool HasSchema(FileStream file)
    {
        Span<byte> header = stackalloc byte[108];
        file.ReadExactly(header);
        return header.StartsWith("SQLite format 3\0"u8)
            && BinaryPrimitives.ReadUInt32BigEndian(header[28..]) > 1
            && header[100] is 5 or 13 && BinaryPrimitives.ReadUInt16BigEndian(header[103..]) > 0;
    }
}
