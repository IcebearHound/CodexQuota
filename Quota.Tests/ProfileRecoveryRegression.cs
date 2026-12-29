using Quota.Core;

internal static class ProfileRecoveryRegression
{
    internal static async Task Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "profile-recovery");
        var store = Path.Combine(root, "Store", "Codex");
        var legacy = Path.Combine(root, "Roaming", "Codex");
        var backups = new ProfileBackups(store, legacy);
        static bool Offline() => false;
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }
        static string Write(string folder, string name, string value)
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, value);
            return path;
        }
        static string[] Profile(string folder, string value) =>
        [
            Write(Path.Combine(folder, "Default", "Partitions", "codex-browser-app"), "Web Data", value),
            Write(Path.Combine(folder, "codex-browser-app"), "Preferences", value),
            Write(folder, "Local State", value)
        ];
        Check(backups.Exchange(null, Offline) == ProfileRecoveryResult.NoProfile, "no profile to reset");
        var originals = Profile(store, "store");
        var fallback = Profile(legacy, "legacy");
        var artifact = Write(Path.Combine(store, "artifact-sessions"), "example", "keep");
        var chat = Write(Path.Combine(root, ".codex", "sessions"), "example", "keep");
        using (File.Open(fallback[0], FileMode.Open, FileAccess.Read, FileShare.None))
            Check(!await CodexDesktopProfile.WaitForReleaseAsync(store, TimeSpan.Zero, legacy), "legacy partition is locked");
        Check(await CodexDesktopProfile.WaitForReleaseAsync(store, TimeSpan.Zero, legacy), "both layers released");
        Check(backups.Exchange(null, () => true) == ProfileRecoveryResult.DesktopRunning, "refuse a live profile");
        Check(backups.Exchange(null, () => !File.Exists(fallback[0])) == ProfileRecoveryResult.Failed
            && backups.Latest is null && originals.Concat(fallback).All(File.Exists), "undo partial moves on concurrent launch");

        Check(backups.Exchange(null, Offline) == ProfileRecoveryResult.Verified && !originals.Concat(fallback).Any(File.Exists)
            && File.ReadAllText(artifact) == "keep" && File.ReadAllText(chat) == "keep", "move browser state only");
        var backup = backups.Latest?.ToLocalTime().ToUniversalTime() ?? throw new Exception("missing backup");
        Profile(store, "rebuilt");
        var archive = store + ".QuotaBackups";
        var slot = Directory.GetFiles(archive, "*.ready").Single();
        var state = Path.Combine(Path.ChangeExtension(slot, null), "Local State");
        File.Move(state, state + ".missing");
        Check(backups.Exchange(backup, Offline) == ProfileRecoveryResult.NoBackup
            && File.ReadAllText(originals[2]) == "rebuilt", "incomplete backup must not displace new data");
        File.Move(state + ".missing", state);
        Check(backups.Exchange(backup, () => File.Exists(fallback[0])) == ProfileRecoveryResult.Failed
            && backups.Latest == backup && originals.All(file => File.ReadAllText(file) == "rebuilt")
            && !fallback.Any(File.Exists), "restore is reversible and retryable if the desktop starts");
        Check(backups.Exchange(backup, Offline) == ProfileRecoveryResult.Verified && backups.Latest is null
            && originals.All(file => File.ReadAllText(file) == "store") && fallback.All(file => File.ReadAllText(file) == "legacy")
            && Directory.GetDirectories(archive, "*.after-*").Any(path => File.Exists(Path.Combine(path, "Local State"))
                && File.ReadAllText(Path.Combine(path, "Local State")) == "rebuilt"), "preserve both versions on restore");
        Check(backups.Exchange(backup, Offline) == ProfileRecoveryResult.NoBackup, "do not reuse a consumed backup");
        Write(archive, "partial.pending", "");
        Check(backups.Exchange(null, Offline) == ProfileRecoveryResult.Interrupted && originals.All(File.Exists), "stop on an unfinished journal");

        var calls = 0;
        var window = await CodexDesktopRestart.WaitForStableWindowAsync(
            () => ++calls == 2 ? DesktopWindow.Dialog : DesktopWindow.Ready, TimeSpan.FromSeconds(1));
        Check(window == DesktopWindow.Dialog && calls == 2, "do not mistake a browser behind a startup prompt for success");
    }
}
