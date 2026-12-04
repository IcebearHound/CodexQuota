using System.Text.Json;

namespace Quota.Core;

public static class UpdateCleanup
{
    public const string StagingLock = "staging.lock";
    public const string RunningLock = "running.lock";

    // Call under the installation semaphore, after the helper has closed its job lock.
    public static bool PruneJobs(string jobsRoot, string currentJob, string installRoot, string version)
    {
        try
        {
            var root = new DirectoryInfo(jobsRoot);
            var current = new DirectoryInfo(currentJob);
            if (!SamePath(current.Parent?.FullName, root.FullName) || !Guid.TryParseExact(current.Name, "N", out _))
                return false;
            UpdateInstaller.EnsurePhysical(current.FullName);
            var plan = ReadPlan(current);
            if (plan is null || !SamePath(plan.InstallRoot, installRoot) || plan.Version != version
                || !File.Exists(EntryAt(current, "Updater.exe"))
                || UpdateInstaller.Read<UpdateResult>(EntryAt(current, "result.json")) is not { Status: "success" } result
                || result.Version != version)
                return false;
            var backup = UpdateInstaller.ReadBackup(plan);
            if (!new[] { "CodexQuota.exe", "install-files.json" }.All(name =>
                    backup.Files.Any(file => file.Existed && string.Equals(file.Path, name, StringComparison.OrdinalIgnoreCase))))
                return false;

            var started = current.CreationTimeUtc;
            foreach (var name in new[] { "download.zip", StagingLock, RunningLock })
                Try(() => File.Delete(EntryAt(current, name)));
            Try(() => DeleteTree(new DirectoryInfo(Path.Combine(current.FullName, "stage"))));
            foreach (var file in current.EnumerateFiles("*.tmp"))
                if (Guid.TryParseExact(Path.GetExtension(Path.GetFileNameWithoutExtension(file.Name)).TrimStart('.'), "N", out _))
                    Try(() => File.Delete(EntryAt(current, file.Name)));

            foreach (var job in root.EnumerateDirectories())
            {
                if (SamePath(job.FullName, current.FullName) || job.CreationTimeUtc >= started
                    || !Guid.TryParseExact(job.Name, "N", out _) || IsLink(job)) continue;
                Try(() =>
                {
                    var previous = ReadPlan(job);
                    if (previous is not null)
                    {
                        if (!SamePath(previous.InstallRoot, installRoot)) return;
                    }
                    else if (!File.Exists(EntryAt(job, StagingLock)))
                    {
                        // Old clients did not mark downloads in progress. Leave recent or
                        // locked unassigned jobs alone until they are demonstrably stale.
                        if (job.LastWriteTimeUtc > DateTime.UtcNow.AddHours(-1)
                            || job.EnumerateFileSystemInfos().Any(item => item.LastWriteTimeUtc > DateTime.UtcNow.AddHours(-1))) return;
                    }
                    foreach (var name in new[] { StagingLock, RunningLock, "download.zip" })
                        ProbeUnlocked(job, name);
                    DeleteTree(job);
                });
            }
            return true;
        }
        catch (Exception error) when (IsHousekeepingError(error)) { return false; }
    }

    public static string? LatestRecovery(string jobsRoot, string installRoot)
    {
        try
        {
            UpdateInstaller.EnsurePhysical(jobsRoot);
            var jobs = new DirectoryInfo(jobsRoot);
            if (!jobs.Exists) return null;
            foreach (var job in jobs.EnumerateDirectories().Where(job => Guid.TryParseExact(job.Name, "N", out _) && !IsLink(job))
                         .OrderByDescending(job => job.CreationTimeUtc))
            {
                var matches = false;
                Try(() => matches = ReadPlan(job) is { } plan && SamePath(plan.InstallRoot, installRoot)
                    && File.Exists(EntryAt(job, "transaction.json")) && File.Exists(EntryAt(job, "Updater.exe")));
                if (matches) return job.FullName;
            }
        }
        catch (Exception error) when (IsHousekeepingError(error)) { }
        return null;
    }

    public static async Task<FileStream?> OpenCachedArchiveAsync(string jobsRoot, string installRoot, string version,
        UpdateArchiveIdentity identity, CancellationToken cancellation = default)
    {
        var candidates = new List<string>();
        Try(() =>
        {
            UpdateInstaller.EnsurePhysical(jobsRoot);
            var root = new DirectoryInfo(jobsRoot);
            if (!root.Exists) return;
            foreach (var job in root.EnumerateDirectories().OrderByDescending(job => job.CreationTimeUtc))
                Try(() =>
                {
                    if (Guid.TryParseExact(job.Name, "N", out _) && !IsLink(job)
                        && ReadPlan(job) is { } plan && SamePath(plan.InstallRoot, installRoot) && plan.Version == version
                        && File.Exists(EntryAt(job, "download.zip"))) candidates.Add(EntryAt(job, "download.zip"));
                });
        });
        foreach (var archive in candidates)
        {
            cancellation.ThrowIfCancellationRequested();
            try { return await identity.OpenVerifiedAsync(archive, cancellation); }
            catch (Exception error) when (error is InvalidDataException or FileNotFoundException or DirectoryNotFoundException) { }
        }
        return null;
    }

    public static StorageCleanupResult PruneRuntimeCaches(string cacheRoot, IReadOnlySet<string> liveBundleIds, bool updaterRunning,
        CancellationToken token = default)
    {
        var clean = new JunkFiles(token);
        clean.InDirectory(Path.Combine(cacheRoot, "CodexQuota"), app =>
        {
            foreach (var bundle in app.EnumerateDirectories().Where(folder => IsBundleId(folder.Name)))
                clean.Run(() =>
                {
                    if (JunkFiles.PhysicalAttributes(bundle.FullName) is null) return;
                    if (updaterRunning) { if (!liveBundleIds.Contains(bundle.Name)) clean.Skip(); return; }
                    // "Updater" is generic. Only delete caches paired with a CodexQuota bundle.
                    var companion = Path.Combine(cacheRoot, "Updater", bundle.Name);
                    clean.Tree(companion, probeFiles: true);
                    if (!liveBundleIds.Contains(bundle.Name) && JunkFiles.PhysicalAttributes(companion) is null)
                        clean.Tree(bundle.FullName, probeFiles: true);
                });
            foreach (var partial in app.EnumerateDirectories())
                if (partial.Name.Length <= 8 && partial.Name.All(Uri.IsHexDigit) && partial.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1))
                    clean.Run(() => clean.Tree(partial.FullName, probeFiles: true));
        });
        return clean.Result;
    }

    private static UpdatePlan? ReadPlan(DirectoryInfo job)
    {
        var file = EntryAt(job, "plan.json");
        if (!File.Exists(file)) return null;
        var plan = UpdateInstaller.Read<UpdatePlan>(file);
        if (!SamePath(plan.JobRoot, job.FullName) || !Path.IsPathFullyQualified(plan.InstallRoot))
            throw new InvalidDataException("The update plan does not identify this job.");
        return plan;
    }

    private static void ProbeUnlocked(DirectoryInfo directory, string name)
    {
        var path = EntryAt(directory, name);
        if (File.Exists(path)) { using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None); }
    }

    private static string EntryAt(DirectoryInfo directory, string name)
    {
        var path = Path.Combine(directory.FullName, name);
        UpdateInstaller.EnsurePhysical(path);
        return path;
    }

    private static bool SamePath(string? first, string second) => first is not null
        && Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);

    private static bool IsBundleId(string name) =>
        name.Length == 12 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        // Older .NET bundles used a suffix of padded Base64, with '/' replaced by '_'.
        || name.Length == 32 && name[^1] == '=' && name[..^1].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '_');
    private static bool IsLink(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    private static bool IsPhysicalTree(DirectoryInfo directory)
    {
        if (IsLink(directory)) return false;
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo child ? !IsPhysicalTree(child) : IsLink(entry)) return false;
        }
        return true;
    }

    private static void DeleteTree(DirectoryInfo directory)
    {
        UpdateInstaller.EnsurePhysical(directory.FullName);
        if (!directory.Exists) return;
        if (!IsPhysicalTree(directory)) throw new IOException("Cleanup will not traverse links.");
        directory.Delete(recursive: true);
    }

    private static bool Try(Action action)
    {
        try { action(); return true; }
        catch (Exception error) when (IsHousekeepingError(error)) { return false; }
    }

    private static bool IsHousekeepingError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or NotSupportedException;
}
