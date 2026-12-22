using Quota.Core;

internal static class StorageCleanupRegression
{
    internal static Task Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "cleanup");
        var profile = Path.Combine(root, "profile");
        var id = Guid.NewGuid().ToString("N");
        var staging = $"tun-engine/{SingBoxInstall.Version}/{Guid.NewGuid():N}";
        var junk = new[] { "last-error.txt", "widget-provider.log", "taskbar-state.json", "widget-snapshot.json", "cache/current.json", "cache/usage-rollouts.json",
            $"cache/{id}.json", $"cache/{id}.json.bak" };
        var keep = new[] { "accounts-v2.json", "accounts-v2.json.bak", "settings.json", "settings.json.bak",
            $"profiles/{id}/auth.json", $"profiles/{id}/api-browser/Default/Network/Cookies", "previous-codex-auth.json",
            "account-quota-history.json", "usage-hours.json", "session-issues.json", "notification-state.json",
            "notification-history.json", "notification-history.json.bak", "cache/user-file.json", "Downloads/my-setup.exe",
            $"tun-engine/{SingBoxInstall.Version}/sing-box.exe", "tun-current-route", "notifications/brand.png" };
        foreach (var file in junk.Concat(keep)) Put(profile, file);
        foreach (var file in new[] { "release.zip", "sing-box.exe", "LICENSE" }) Put(profile, staging + "/" + file);
        using (var locked = File.Open(Path.Combine(profile, "tun-start.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            var first = StorageCleanup.ProfileFiles(profile, default);
            Check(first == new StorageCleanupResult(junk.Length, junk.Length * 4, 1), "Delete only recognized profile files and skip the active TUN stage.");
            Check(File.Exists(Path.Combine(profile, staging, "release.zip")), "An active TUN download is untouched.");
        }
        using (var locked = File.Open(Path.Combine(profile, "notification-history.json.bak"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var blocked = new AccountStore(profile).ClearNotificationHistory();
            Check(blocked == new StorageCleanupResult(0, 0, 1) && File.Exists(Path.Combine(profile, "notification-history.json")),
                "A locked backup must not allow an older inbox to reappear after deleting its primary.");
        }
        Check(keep.All(file => File.ReadAllText(Path.Combine(profile, file)) == "keep"), "Profiles, settings, usage, recovery data and user-created files stay byte-for-byte.");
        var next = StorageCleanup.ProfileFiles(profile, default);
        Check(next == new StorageCleanupResult(3, 12, 0) && !Directory.Exists(Path.Combine(profile, staging)), "An idle TUN stage is removed.");
        Check(new AccountStore(profile).ClearNotificationHistory() == new StorageCleanupResult(2, 8, 0), "The inbox and its old backup are removed.");
        Check(StorageCleanup.ProfileFiles(profile, default) == default, "A second cleanup has nothing to remove.");

        var installation = Path.Combine(root, "install");
        var jobs = Path.Combine(root, "jobs");
        var finished = Job(installation);
        var active = Job(installation);
        var foreign = Job(Path.Combine(root, "elsewhere"));
        Put(finished, "backup/CodexQuota.exe"); Put(finished, "transaction.json"); Put(finished, "Updater.exe"); Put(finished, "RECOVERY.txt");
        Put(finished, "result.json"); Put(finished, "user-note.txt");
        using (var locked = File.Open(Path.Combine(active, UpdateCleanup.StagingLock), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var updates = StorageCleanup.UpdateFiles(jobs, installation, default);
            Check(updates == new StorageCleanupResult(3, 12, 1), "Idle update logs, downloads and extracted staging go; a live job is skipped.");
            Check(File.Exists(Path.Combine(active, "download.zip")) && File.Exists(Path.Combine(foreign, "download.zip")), "An active job and another installation's job are untouched.");
        }
        foreach (var file in new[] { "backup/CodexQuota.exe", "transaction.json", "Updater.exe", "RECOVERY.txt", "result.json", "user-note.txt" })
            Check(File.ReadAllText(Path.Combine(finished, file)) == "keep", "The update and manual recovery records remain usable.");

        var temp = Path.Combine(root, "temp");
        var setup = Path.Combine(temp, "CodexQuotaSetup-ab123456.xyz");
        Put(setup, "setup.log"); Put(setup, "result.txt"); Put(temp, "SomeoneElse/setup.log");
        Check(StorageCleanup.SetupLogs(temp, default) == new StorageCleanupResult(2, 8, 0) && !Directory.Exists(setup)
            && File.Exists(Path.Combine(temp, "SomeoneElse", "setup.log")), "Only the installer's own temp logs are removed.");

        var outside = Path.Combine(root, "outside");
        Put(outside, "current.json");
        var linkedProfile = Directory.CreateDirectory(Path.Combine(root, "linked-profile")).FullName;
        try { Directory.CreateSymbolicLink(Path.Combine(linkedProfile, "cache"), outside); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { return Task.CompletedTask; } // Creating a link can require Windows developer mode.
        Check(StorageCleanup.ProfileFiles(linkedProfile, default).Skipped == 1 && File.ReadAllText(Path.Combine(outside, "current.json")) == "keep",
            "A cache junction cannot redirect deletion outside of the app profile.");
        return Task.CompletedTask;

        string Job(string installRoot)
        {
            var job = Directory.CreateDirectory(Path.Combine(jobs, Guid.NewGuid().ToString("N"))).FullName;
            UpdateInstaller.Write(Path.Combine(job, "plan.json"), new UpdatePlan(installRoot, job, "5.0.1", 0, 0, Guid.NewGuid().ToString("N"), []));
            foreach (var name in new[] { UpdateCleanup.StagingLock, "download.zip", "download-error.json", "stage/CodexQuota.exe" }) Put(job, name);
            return job;
        }
    }

    private static void Put(string root, string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "keep");
    }

    private static void Check(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
}
