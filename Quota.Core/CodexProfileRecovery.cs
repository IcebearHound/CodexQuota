using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Quota.Core;

public enum ProfileRecoveryResult
{
    Verified, DesktopRunning, Busy, Unavailable, NoProfile, NoBackup, Failed, Interrupted, StartupDialog, Unverified
}

// Only the explicit repair and restore commands enter this path. Switching never resets a profile.
public static class CodexProfileRecovery
{
    private static ProfileBackups Backups => new(CodexDesktopProfile.Root, CodexDesktopProfile.RoamingRoot);

    public static DateTime? LastBackup
    {
        get
        {
            try { return Backups.Latest?.ToLocalTime(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    public static async Task<ProfileRecoveryResult> RunAsync(DateTime? restore = null)
    {
        var changed = false;
        try
        {
            if (CodexSidebarGroupSync.DesktopIsRunning()) return ProfileRecoveryResult.DesktopRunning;
            if (CodexDesktopRestart.InstalledApplicationId() is null) return ProfileRecoveryResult.Unavailable;
            var packaged = CodexDesktopProfile.Root;
            var roaming = CodexDesktopProfile.RoamingRoot;
            if (!await CodexDesktopProfile.WaitForReleaseAsync(packaged, TimeSpan.FromSeconds(5), roaming))
                return ProfileRecoveryResult.Busy;
            var result = Backups.Exchange(restore?.ToUniversalTime(), CodexSidebarGroupSync.DesktopIsRunning);
            if (result != ProfileRecoveryResult.Verified) return result;
            changed = true;
            if (CodexSidebarGroupSync.DesktopIsRunning() || !CodexDesktopRestart.OpenInstalledDesktop())
                return ProfileRecoveryResult.Unverified;
            using var current = Process.GetCurrentProcess();
            var session = current.SessionId;
            var window = await CodexDesktopRestart.WaitForStableWindowAsync(
                () => CodexDesktopRestart.ReadDesktopWindow(session), TimeSpan.FromSeconds(6));
            if (window == DesktopWindow.Dialog) return ProfileRecoveryResult.StartupDialog;
            // Do not mix a stale file from the fallback profile with a new primary database.
            return window == DesktopWindow.Ready && CodexDesktopProfile.HasHistorySchema(packaged)
                && CodexDesktopProfile.HasSchema(packaged, "Web Data")
                ? ProfileRecoveryResult.Verified : ProfileRecoveryResult.Unverified;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or COMException or InvalidOperationException)
        {
            return changed ? ProfileRecoveryResult.Unverified : ProfileRecoveryResult.Failed;
        }
    }
}

internal sealed class ProfileBackups(string packaged, string roaming)
{
    // Keep the two MSIX layers separate. Move only browser state, not the surrounding
    // Codex folder (which also contains artifacts, plugins and updater files).
    private readonly string[] roots = [packaged, roaming];
    private static readonly string[] Names = ["Default", "codex-browser-app", "Local State"];
    private const string Stamp = "yyyyMMddHHmmssfffffff";
    private string Archive(int layer) => roots[layer] + ".QuotaBackups";

    internal DateTime? Latest
    {
        get
        {
            if (!Directory.Exists(Archive(0))) return null;
            RejectLinks(Archive(0));
            return Directory.EnumerateFiles(Archive(0), "*.ready")
                .Select(file => DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), Stamp, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ? (DateTime?)time : null).Max();
        }
    }

    internal ProfileRecoveryResult Exchange(DateTime? restore, Func<bool> running)
    {
        if (running()) return ProfileRecoveryResult.DesktopRunning;
        foreach (var root in roots) { RejectLinks(root); RejectLinks(root + ".QuotaBackups"); }
        if (!Directory.Exists(packaged) && !Directory.Exists(roaming) && !restore.HasValue) return ProfileRecoveryResult.NoProfile;
        Directory.CreateDirectory(Archive(0));
        var lockPath = Path.Combine(Archive(0), "operation.lock");
        RejectLinks(lockPath);
        using var guard = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (Directory.EnumerateFiles(Archive(0), "*.pending").Any()) return ProfileRecoveryResult.Interrupted;
        if (restore.HasValue && restore != Latest) return ProfileRecoveryResult.NoBackup;
        var id = (restore ?? DateTime.UtcNow).ToString(Stamp, CultureInfo.InvariantCulture);
        var marker = Path.Combine(Archive(0), id);
        var active = Inventory(null);
        if (restore is null && !active.Contains('1')) return ProfileRecoveryResult.NoProfile;
        var saved = restore.HasValue ? Inventory(id) : "";
        if (restore.HasValue)
        {
            var manifest = marker + ".ready";
            RejectLinks(manifest);
            if (!saved.Contains('1') || new FileInfo(manifest).Length != saved.Length || File.ReadAllText(manifest) != saved)
                return ProfileRecoveryResult.NoBackup;
        }

        // Back up the current files even on restore. Neither direction overwrites or deletes data.
        var destination = restore.HasValue ? id + ".after-" + Guid.NewGuid().ToString("N") : id;
        for (var layer = 0; layer < roots.Length; layer++)
        {
            if (restore.HasValue && saved.AsSpan(layer * Names.Length, Names.Length).Contains('1'))
                Directory.CreateDirectory(roots[layer]);
            if (!active.AsSpan(layer * Names.Length, Names.Length).Contains('1')) continue;
            var folder = Path.Combine(Archive(layer), destination);
            if (Directory.Exists(folder)) return ProfileRecoveryResult.Failed;
            Directory.CreateDirectory(folder);
        }
        var undo = new Stack<Action>();
        using (var journal = new StreamWriter(File.Open(marker + ".pending", FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            journal.Write(active);
        try
        {
            MoveSet(active, destination, toBackup: true);
            if (restore.HasValue) MoveSet(saved, id, toBackup: false);
            if (running()) throw new IOException("Codex started during recovery.");
            if (restore.HasValue) File.Move(marker + ".ready", marker + ".restored");
            File.Move(marker + ".pending", marker + (restore.HasValue ? ".after-info" : ".ready"));
            return ProfileRecoveryResult.Verified;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try
            {
                while (undo.TryPop(out var revert)) revert();
                if (restore.HasValue && File.Exists(marker + ".restored")) File.Move(marker + ".restored", marker + ".ready");
                File.Move(marker + ".pending", marker + ".cancelled-" + Guid.NewGuid().ToString("N"));
                return ProfileRecoveryResult.Failed;
            }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
            { return ProfileRecoveryResult.Interrupted; }
        }

        void MoveSet(string mask, string slot, bool toBackup)
        {
            for (var i = 0; i < mask.Length; i++)
            {
                if (mask[i] != '1') continue;
                if (running()) throw new IOException("Codex is running.");
                var layer = i / Names.Length;
                var name = Names[i % Names.Length];
                var live = Path.Combine(roots[layer], name);
                var stored = Path.Combine(Archive(layer), slot, name);
                var (from, to) = toBackup ? (live, stored) : (stored, live);
                Action<string, string> move = name == "Local State" ? File.Move : Directory.Move;
                move(from, to);
                undo.Push(() => move(to, from));
            }
        }
    }

    // A fixed presence mask records absent files as well. No path comes from backup metadata.
    private string Inventory(string? id)
    {
        var mask = new List<char>();
        for (var layer = 0; layer < roots.Length; layer++)
        {
            var folder = id is null ? roots[layer] : Path.Combine(Archive(layer), id);
            RejectLinks(folder);
            foreach (var name in Names)
            {
                var path = Path.Combine(folder, name);
                var attributes = Attributes(path);
                if (attributes is { } value && (value.HasFlag(FileAttributes.ReparsePoint)
                    || value.HasFlag(FileAttributes.Directory) != (name != "Local State")))
                    throw new IOException("Unexpected profile entry.");
                mask.Add(attributes is null ? '0' : '1');
            }
        }
        return new string(mask.ToArray());
    }

    private static void RejectLinks(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            if (Attributes(directory.FullName)?.HasFlag(FileAttributes.ReparsePoint) == true)
                throw new IOException("Cannot move a linked profile.");
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }
}
