using System.Text.Json;

namespace Quota.Core;

public sealed record UpdatePlan(string InstallRoot, string JobRoot, string Version, int ParentId,
    long ParentStartedUtcTicks, string Nonce, string[] RestartArguments)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CoordinateElevation { get; init; }
}
public sealed record UpdateBackup(string Path, bool Existed);
public sealed record UpdateJournal(UpdateBackup[] Files);
public sealed record UpdateResult(string Status, string Version, string? Error = null, bool PermissionDenied = false);

// All downloaded contents are staged before the UI exits. Only manifest-owned files
// are replaced; account data and unknown user files never enter this transaction.
public static class UpdateInstaller
{
    public static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? throw new InvalidDataException("Invalid update state.");
    public static void Write<T>(string path, T value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(value, JsonOptions)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public static string FileAt(string root, string relative)
    {
        UpdatePackage.ValidateRelative(relative);
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        EnsurePhysical(path);
        return path;
    }
    public static void EnsurePhysical(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Updates cannot traverse a symbolic link or junction.");
    }
    public static bool HasInstallationManifest(string root) =>
        UpdateInstallAccess.Attributes(Path.Combine(root, "install-files.json")) is { } attributes
        && (attributes & FileAttributes.Directory) == 0;

    public static UpdatePayload Validate(UpdatePlan plan)
    {
        ValidateLocation(plan);
        var version = System.Version.Parse(plan.Version);
        var executable = FileAt(plan.InstallRoot, "CodexQuota.exe");
        if (UpdateInstallAccess.Attributes(executable) is null) throw new IOException("The installed executable is missing.");
        var stage = Path.Combine(plan.JobRoot, "stage"); EnsurePhysical(stage);
        var manifest = UpdatePackage.ReadManifest(File.ReadAllText(Path.Combine(stage, "install-files.json")), version);
        var installed = ReadInstalled(plan.InstallRoot);
        foreach (var file in manifest.Files)
        {
            if (!File.Exists(FileAt(stage, file))) throw new InvalidDataException("Incomplete staged update.");
            var target = FileAt(plan.InstallRoot, file);
            if (UpdateInstallAccess.Attributes(target) is not null && !installed.Files.Contains(file, StringComparer.OrdinalIgnoreCase))
                throw new IOException("A new payload file conflicts with an unowned user file: " + file);
        }
        foreach (var file in installed.Files.Union(manifest.Files, StringComparer.OrdinalIgnoreCase))
        {
            var target = FileAt(plan.InstallRoot, file);
            if (UpdateInstallAccess.Attributes(target) is { } attributes) UpdateInstallAccess.CheckFile(target, attributes);
            if (manifest.Files.Contains(file, StringComparer.OrdinalIgnoreCase))
                UpdateInstallAccess.CheckDestination(Path.GetDirectoryName(target)!);
        }
        var probe = Path.Combine(plan.InstallRoot, ".codexquota-write-test-" + plan.Nonce);
        UpdateInstallAccess.At(probe, () =>
        {
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
        });
        return manifest;
    }
    private static void ValidateLocation(UpdatePlan plan)
    {
        var root = Path.GetFullPath(plan.InstallRoot).TrimEnd(Path.DirectorySeparatorChar);
        var job = Path.GetFullPath(plan.JobRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (!Path.IsPathFullyQualified(plan.InstallRoot) || !Path.IsPathFullyQualified(plan.JobRoot)
            || root.Length < 4 || root == Path.GetPathRoot(root)?.TrimEnd(Path.DirectorySeparatorChar)
            || job.Equals(root, StringComparison.OrdinalIgnoreCase) || job.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(plan.Nonce, "N", out _) || !System.Version.TryParse(plan.Version, out _))
            throw new InvalidDataException("Invalid update location or identity.");
        EnsurePhysical(root); EnsurePhysical(job);
    }
    public static async Task<UpdateResult> ApplyAsync(UpdatePlan plan, Func<Task<bool>> acceptCandidate,
        Func<Task>? backupPrepared = null, Action<string, string>? copyBackup = null)
    {
        var manifest = Validate(plan);
        for (var retry = 0; ; retry++)
        {
            try { CheckExecutableUnlocked(plan); break; }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 && retry < 49) { await Task.Delay(100); }
        }
        var old = ReadInstalled(plan.InstallRoot);
        var entries = old.Files.Union(manifest.Files, StringComparer.OrdinalIgnoreCase)
            .Select(file => new UpdateBackup(file, File.Exists(FileAt(plan.InstallRoot, file)))).ToArray();
        var backup = Path.Combine(plan.JobRoot, "backup");
        Directory.CreateDirectory(backup);
        foreach (var entry in entries.Where(entry => entry.Existed))
        {
            var destination = FileAt(backup, entry.Path); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var source = FileAt(plan.InstallRoot, entry.Path);
            if (copyBackup is null) File.Copy(source, destination, false);
            else copyBackup(source, destination);
        }
        // Publish the complete backup journal before touching any installed file.
        Write(Path.Combine(plan.JobRoot, "transaction.json"), new UpdateJournal(entries));
        if (backupPrepared is not null) await backupPrepared();
        var originals = entries.ToDictionary(entry => entry.Path, StringComparer.OrdinalIgnoreCase);
        var changed = new List<UpdateBackup>();
        UpdateResult result;
        try
        {
            foreach (var file in manifest.Files)
            {
                Replace(FileAt(Path.Combine(plan.JobRoot, "stage"), file), FileAt(plan.InstallRoot, file));
                changed.Add(originals[file]);
            }
            foreach (var file in old.Files.Except(manifest.Files, StringComparer.OrdinalIgnoreCase))
            {
                DeleteInstalledFile(FileAt(plan.InstallRoot, file));
                changed.Add(originals[file]);
            }
            if (!await acceptCandidate()) throw new IOException("The new version did not pass its startup health check.");
            result = new("success", plan.Version);
        }
        catch (Exception error)
        {
            // A failed atomic replacement leaves its destination intact. Avoid
            // turning a transient image lock into a failed rollback of that file.
            try { RestoreFiles(plan, changed.AsEnumerable().Reverse()); result = new("rolled-back", plan.Version, error.Message, error is UpdateInstallAccessException); }
            catch (Exception recovery)
            { result = new("recovery-needed", plan.Version, error.Message + " / Rollback: " + recovery.Message, recovery is UpdateInstallAccessException); }
        }
        Write(Path.Combine(plan.JobRoot, "result.json"), result);
        return result;
    }
    public static UpdatePayload ReadInstalled(string root)
    {
        var path = FileAt(root, "install-files.json");
        var json = UpdateInstallAccess.At(path, () => File.ReadAllText(path));
        var old = JsonSerializer.Deserialize<UpdatePayload>(json) ?? throw new InvalidDataException("Missing installed manifest.");
        if (!System.Version.TryParse(old.Version, out var version)) throw new InvalidDataException("Invalid installed version.");
        return UpdatePackage.ReadManifest(json, version);
    }
    public static void Restore(UpdatePlan plan) => RestoreFiles(plan, ReadBackup(plan).Files);

    private static void RestoreFiles(UpdatePlan plan, IEnumerable<UpdateBackup> entries)
    {
        foreach (var entry in entries)
        {
            var target = FileAt(plan.InstallRoot, entry.Path);
            if (entry.Existed) Replace(FileAt(Path.Combine(plan.JobRoot, "backup"), entry.Path), target);
            else DeleteInstalledFile(target);
        }
    }

    public static void CheckExecutableUnlocked(UpdatePlan plan, bool allowMissing = false)
    {
        var path = FileAt(plan.InstallRoot, "CodexQuota.exe");
        if (allowMissing && UpdateInstallAccess.Attributes(path) is null) return;
        EnsureReplaceable(path);
        using var handle = UpdateInstallAccess.At(path, () => File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
    }
    public static UpdateJournal ReadBackup(UpdatePlan plan)
    {
        ValidateLocation(plan);
        var path = Path.Combine(plan.JobRoot, "transaction.json");
        EnsurePhysical(path);
        var journal = Read<UpdateJournal>(path);
        if (journal.Files is not { Length: > 0 and <= 20 } || journal.Files.Any(entry => entry is null || string.IsNullOrEmpty(entry.Path))
            || journal.Files.Select(entry => entry.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != journal.Files.Length)
            throw new InvalidDataException("Invalid recovery journal.");
        foreach (var entry in journal.Files)
        {
            _ = FileAt(plan.InstallRoot, entry.Path);
            if (entry.Existed && !File.Exists(FileAt(Path.Combine(plan.JobRoot, "backup"), entry.Path))) throw new IOException("Incomplete recovery backup.");
        }
        return journal;
    }
    private static void Replace(string source, string destination)
    {
        var directory = Path.GetDirectoryName(destination)!;
        UpdateInstallAccess.At(directory, () => Directory.CreateDirectory(directory));
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".update";
        try
        {
            using var input = File.OpenRead(source);
            UpdateInstallAccess.At(temporary, () => File.Copy(source, temporary, false));
            EnsureReplaceable(destination);
            for (var retry = 0; ; retry++)
            {
                try { UpdateInstallAccess.At(destination, () => File.Move(temporary, destination, true)); break; }
                catch (IOException error) when (OperatingSystem.IsWindows() && retry < 30
                    && Path.GetFileName(destination).Equals("CodexQuota.exe", StringComparison.OrdinalIgnoreCase)
                    && ((error.HResult & 0xffff) is 32 or 33 || error.InnerException?.HResult == unchecked((int)0x80070005)))
                {
                    // Windows can retain an image mapping briefly after exit,
                    // even when the preceding exclusive file probe succeeded.
                    Thread.Sleep(100);
                }
            }
        }
        finally { if (File.Exists(temporary)) DeleteInstalledFile(temporary); }
    }

    private static void DeleteInstalledFile(string path)
    {
        EnsureReplaceable(path);
        UpdateInstallAccess.At(path, () => File.Delete(path));
    }

    private static void EnsureReplaceable(string path)
    {
        if (UpdateInstallAccess.Attributes(path) is { } attributes
            && (attributes & (FileAttributes.ReadOnly | FileAttributes.Directory)) != 0)
            throw new IOException("An installed file is read-only or is a directory: " + path);
    }
}
