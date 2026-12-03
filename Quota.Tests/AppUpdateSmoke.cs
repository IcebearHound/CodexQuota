using System.IO.Compression;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Quota.Core;

internal static class AppUpdateSmoke
{
    public static async Task Run(Func<string, Func<Task>, Task> test, string root)
    {
        await test("update preferences persist while retired transparent mode is removed", () =>
        {
            var store = new AccountStore(Path.Combine(root, "update-preferences"));
            File.WriteAllText(Path.Combine(store.Root, "settings.json"), """{"Material":"glass","TransparentGlass":true,"AutoCheckUpdates":false}""");
            var settings = store.LoadSettings(); Check(!settings.AutoCheckUpdates && settings.Material == "glass");
            settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow; settings.LastUpdateJob = "fixture"; settings.SkippedUpdateVersion = "3.0.0"; store.SaveSettings(settings);
            var saved = store.LoadSettings();
            Check(!saved.AutoCheckUpdates && saved.LastUpdateCheckUtc == settings.LastUpdateCheckUtc && saved.LastUpdateJob == "fixture" && saved.SkippedUpdateVersion == "3.0.0");
            Check(!File.ReadAllText(Path.Combine(store.Root, "settings.json")).Contains("TransparentGlass")); return Task.CompletedTask;
        });
        await test("automatic updates check once per local date rather than once every 24 hours", () =>
        {
            var zone = TimeZoneInfo.CreateCustomTimeZone("UTC+08", TimeSpan.FromHours(8), "UTC+08", "UTC+08");
            var dayStartUtc = new DateTimeOffset(2026, 11, 17, 16, 0, 0, TimeSpan.Zero);
            var settings = new WidgetSettings();
            Check(AppUpdatePolicy.IsDailyCheckDue(settings, dayStartUtc, zone));
            settings.LastUpdateCheckUtc = dayStartUtc.AddMinutes(-1);
            Check(AppUpdatePolicy.IsDailyCheckDue(settings, dayStartUtc, zone));
            settings.LastUpdateCheckUtc = dayStartUtc;
            Check(!AppUpdatePolicy.IsDailyCheckDue(settings, dayStartUtc.AddHours(23), zone));
            settings.AutoCheckUpdates = false;
            Check(!AppUpdatePolicy.IsDailyCheckDue(settings, dayStartUtc.AddDays(1), zone));
            return Task.CompletedTask;
        });
        await test("updates choose newer stable x64 releases and ignore old or prerelease tags", () =>
        {
            Check(AppUpdateClient.Parse(Release(), new(2, 3, 0))?.Version == new Version(3, 0, 0));
            Check(AppUpdateClient.Parse(Release(), new(3, 0, 0, 0)) is null);
            Check(AppUpdateClient.Parse(Release(pre: true), new(2, 3, 0)) is null);
            Check(AppUpdateClient.Parse(Release(tag: "v3.0.0-rc.1"), new(2, 3, 0)) is null);
            return Task.CompletedTask;
        });
        await test("release notes and publication date are optional update metadata", () =>
        {
            var update = AppUpdateClient.Parse(Release(body: "## Fixes\n- Faster startup", publishedAt: "2026-11-18T06:00:00Z"), new(2, 3, 0))!;
            Check(update.ReleaseNotes == "## Fixes\n- Faster startup" && update.PublishedAt == new DateTimeOffset(2026, 11, 18, 6, 0, 0, TimeSpan.Zero));
            update = AppUpdateClient.Parse(Release(body: 123, publishedAt: "unknown"), new(2, 3, 0))!;
            Check(update.ReleaseNotes is null && update.PublishedAt is null);
            return Task.CompletedTask;
        });
        await test("update metadata requires a repository-bound URL and GitHub SHA256 digest", async () =>
        {
            foreach (var release in new[] { Release(digest: ""), Release(url: "https://evil.example/app.zip"), Release(size: AppUpdateClient.MaximumDownload + 1), JsonSerializer.SerializeToElement(new { draft = false }) })
                await Throws<InvalidDataException>(() => Task.FromResult(AppUpdateClient.Parse(release, new(2, 3, 0))));
        });
        await test("rate-limited GitHub checks use the stable release asset until the primary quota resets", async () =>
        {
            var clock = new UpdateClock();
            var reset = clock.GetUtcNow().AddMinutes(10);
            var apiCalls = 0; var feedCalls = 0;
            using var http = new HttpClient(new Handler(request =>
            {
                if (request.RequestUri!.Host == "api.github.com")
                {
                    if (++apiCalls > 1) return ReleaseResponse(Release(body: "API notes"));
                    var limited = new HttpResponseMessage(HttpStatusCode.Forbidden);
                    limited.Headers.Add("X-RateLimit-Remaining", "0");
                    limited.Headers.Add("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString());
                    return limited;
                }
                Check(request.RequestUri.AbsoluteUri == "https://github.com/IcebearHound/CodexQuota/releases/latest/download/CodexQuota-update.json");
                feedCalls++;
                return ReleaseResponse(Release());
            }));
            var client = new AppUpdateClient(http, clock);
            Check((await client.CheckAsync(new(2, 3, 0)))?.Version == new Version(3, 0, 0) && client.WasApiRateLimited);
            Check(await client.CheckAsync(new(3, 0, 0)) is null && client.WasApiRateLimited && apiCalls == 1 && feedCalls == 2);
            clock.Now = reset;
            Check((await client.CheckAsync(new(2, 3, 0)))?.ReleaseNotes == "API notes" && !client.WasApiRateLimited && apiCalls == 2 && feedCalls == 2);
        });
        await test("missing fallback metadata reports throttling and an invalid digest still blocks an update", async () =>
        {
            using var missing = new HttpClient(new Handler(request => request.RequestUri!.Host == "api.github.com"
                ? new(HttpStatusCode.TooManyRequests) : new(HttpStatusCode.NotFound)));
            await Throws<UpdateRateLimitedException>(() => new AppUpdateClient(missing).CheckAsync(new(2, 3, 0)));
            using var bad = new HttpClient(new Handler(request => request.RequestUri!.Host == "api.github.com"
                ? new(HttpStatusCode.TooManyRequests) : ReleaseResponse(Release(digest: ""))));
            await Throws<InvalidDataException>(() => new AppUpdateClient(bad).CheckAsync(new(2, 3, 0)));
            using var forbidden = new HttpClient(new Handler(request =>
            {
                Check(request.RequestUri!.Host == "api.github.com");
                return new(HttpStatusCode.Forbidden);
            }));
            await Throws<HttpRequestException>(() => new AppUpdateClient(forbidden).CheckAsync(new(2, 3, 0)));
        });
        await test("verified downloads report progress without buffering the whole package", async () =>
        {
            var bytes = Encoding.UTF8.GetBytes(new string('q', 150000)); var output = Path.Combine(root, "download-good.zip");
            using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
            var progress = new InlineProgress();
            await new AppUpdateClient(http).DownloadAsync(Update(bytes), output, progress);
            Check(File.ReadAllBytes(output).SequenceEqual(bytes) && progress.Value == 100);
        });
        await test("retries reuse the original verified archive and refuse modified or unrelated downloads", async () =>
        {
            var directory = Path.Combine(root, "cached-update");
            var install = Path.Combine(directory, "install");
            var jobs = Path.Combine(directory, "jobs");
            var data = Encoding.UTF8.GetBytes("verified release bytes");
            var identity = new UpdateArchiveIdentity(data.Length, Convert.ToHexString(SHA256.HashData(data)));
            string Cache(string target, byte[] bytes)
            {
                var job = Directory.CreateDirectory(Path.Combine(jobs, Guid.NewGuid().ToString("N"))).FullName;
                UpdateInstaller.Write(Path.Combine(job, "plan.json"), new UpdatePlan(target, job, "3.0.0", 0, 0, Guid.NewGuid().ToString("N"), []));
                var file = Path.Combine(job, "download.zip"); File.WriteAllBytes(file, bytes); return file;
            }
            var expected = Cache(install, data);
            _ = Cache(Path.Combine(directory, "other-install"), data);
            _ = Cache(install, Encoding.UTF8.GetBytes("modified release bytes"));
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await using var cached = await UpdateCleanup.OpenCachedArchiveAsync(jobs, install, "3.0.0", identity);
                Check(cached is not null && cached.Name == expected && cached.Position == 0);
                if (OperatingSystem.IsWindows()) await Throws<IOException>(() =>
                {
                    using var writer = File.Open(expected, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    return Task.CompletedTask;
                });
            }
            File.WriteAllText(expected, "corrupted before retry");
            Check(await UpdateCleanup.OpenCachedArchiveAsync(jobs, install, "3.0.0", identity) is null && File.Exists(expected));
        });
        await test("tampered truncated and oversized downloads are removed before installation", async () =>
        {
            var expected = Encoding.UTF8.GetBytes("valid package");
            foreach (var actual in new[] { Encoding.UTF8.GetBytes("bad package!!"), expected[..5], expected.Concat(new byte[10]).ToArray() })
            {
                var output = Path.Combine(root, Guid.NewGuid() + ".zip");
                using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(actual) }));
                await Throws<InvalidDataException>(() => new AppUpdateClient(http).DownloadAsync(Update(expected), output));
                Check(!File.Exists(output));
            }
        });
        await test("download cancellation and existing destination files remain safe", async () =>
        {
            var bytes = Encoding.UTF8.GetBytes("download"); var output = Path.Combine(root, "existing.zip"); File.WriteAllText(output, "keep me");
            using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
            await Throws<IOException>(() => new AppUpdateClient(http).DownloadAsync(Update(bytes), output));
            Check(File.ReadAllText(output) == "keep me");
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            var canceled = Path.Combine(root, "canceled.zip");
            await Throws<OperationCanceledException>(() => new AppUpdateClient(http).DownloadAsync(Update(bytes), canceled, cancellation: cancellation.Token));
            Check(!File.Exists(canceled));
        });
        await test("update redirects cannot leave the HTTPS GitHub asset host allowlist", async () =>
        {
            var calls = 0; using var http = new HttpClient(new Handler(_ => { calls++; var response = new HttpResponseMessage(HttpStatusCode.Redirect); response.Headers.Location = new("http://evil.example/payload"); return response; }));
            await Throws<InvalidDataException>(() => new AppUpdateClient(http).DownloadAsync(Update([1, 2, 3]), Path.Combine(root, "redirect.zip")));
            Check(calls == 1);
        });
        await test("update archives require a complete manifest and a single trusted root", async () =>
        {
            var version = new Version(3, 0, 0); var archive = Path.Combine(root, "valid-update.zip");
            Zip(archive, Payload("3.0.0", "new"));
            var stage = Path.Combine(root, "good-stage");
            var manifest = await UpdatePackage.ExtractAsync(archive, stage, version);
            Check(manifest.Version == "3.0.0" && File.ReadAllText(Path.Combine(stage, "CodexQuota.exe")) == "new");
        });
        await test("update extraction rejects traversal duplicate links and unowned data files", async () =>
        {
            foreach (var dangerous in new[] { "../outside.exe", "settings.json", "profiles/auth.json", "C:/outside.exe", "CodexQuota.exe:stream", "folder\\file.exe" })
            {
                var archive = Path.Combine(root, Guid.NewGuid() + ".zip"); var payload = Payload("3.0.0", "new"); payload[dangerous] = "bad"; Zip(archive, payload);
                await Throws<InvalidDataException>(() => UpdatePackage.ExtractAsync(archive, Path.Combine(root, Guid.NewGuid().ToString("N")), new(3, 0, 0)));
            }
            foreach (var kind in new[] { "duplicate", "symlink", "missing", "version" })
            {
                var archive = Path.Combine(root, kind + ".zip"); var payload = Payload("3.0.0", "new");
                if (kind == "missing") payload.Remove("CodexQuota.exe");
                if (kind == "version") payload["install-files.json"] = JsonSerializer.Serialize(new UpdatePayload(1, "9.0.0", ["CodexQuota.exe", "install-files.json"]));
                Zip(archive, payload, kind);
                await Throws<InvalidDataException>(() => UpdatePackage.ExtractAsync(archive, Path.Combine(root, kind + "-stage"), new(3, 0, 0)));
            }
        });
        await test("in-place updates replace only owned files and retain accounts and user files", async () =>
        {
            var plan = Plan(root, "success");
            var result = await UpdateInstaller.ApplyAsync(plan, () => Task.FromResult(File.ReadAllText(Path.Combine(plan.InstallRoot, "CodexQuota.exe")) == "new"));
            Check(result.Status == "success" && File.ReadAllText(Path.Combine(plan.InstallRoot, "settings.json")) == "private data");
            Check(!File.Exists(Path.Combine(plan.InstallRoot, "README.en.md")) && File.Exists(Path.Combine(plan.InstallRoot, "LICENSE.txt")));
            Check(File.ReadAllText(Path.Combine(plan.InstallRoot, "user-file.txt")) == "user file");
        });
        await test("an unwritable installation fails before backup or replacement", async () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var plan = Plan(root, "denied-update-directory");
            var directory = new DirectoryInfo(plan.InstallRoot);
            using var identity = WindowsIdentity.GetCurrent();
            var original = directory.GetAccessControl();
            var denied = directory.GetAccessControl();
            denied.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny));
            directory.SetAccessControl(denied);
            try { await Throws<UpdateInstallAccessException>(() => UpdateInstaller.ApplyAsync(plan, () => Task.FromResult(true))); }
            finally { directory.SetAccessControl(original); }
            Check(!File.Exists(Path.Combine(plan.JobRoot, "transaction.json")) && !Directory.EnumerateFiles(plan.InstallRoot, ".codexquota-write-test-*").Any());
            AssertRestored(plan);
        });
        await test("owned file access denial is distinct from a read-only attribute", async () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var plan = Plan(root, "denied-update-file");
            var file = new FileInfo(Path.Combine(plan.InstallRoot, "README.en.md"));
            using var identity = WindowsIdentity.GetCurrent();
            var original = file.GetAccessControl();
            var denied = file.GetAccessControl();
            denied.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ReadData, AccessControlType.Deny));
            file.SetAccessControl(denied);
            try { await Throws<UpdateInstallAccessException>(() => UpdateInstaller.ApplyAsync(plan, () => Task.FromResult(true))); }
            finally { file.SetAccessControl(original); }
            file.IsReadOnly = true;
            try
            {
                try { await UpdateInstaller.ApplyAsync(plan, () => Task.FromResult(true)); }
                catch (IOException error) when (error is not UpdateInstallAccessException) { AssertRestored(plan); return; }
                throw new InvalidOperationException("Expected a non-permission failure for a read-only file.");
            }
            finally { file.IsReadOnly = false; }
        });
        await test("failed candidate startup rolls back replaced added and removed payload files", async () =>
        {
            var plan = Plan(root, "rollback"); var result = await UpdateInstaller.ApplyAsync(plan, () => Task.FromResult(false));
            Check(result.Status == "rolled-back"); AssertRestored(plan);
        });
        await test("new payload names cannot overwrite pre-existing unowned user files", async () =>
        {
            var plan = Plan(root, "unowned-collision");
            File.WriteAllText(Path.Combine(plan.InstallRoot, "LICENSE.txt"), "user-owned document");
            await Throws<IOException>(() => UpdateInstaller.ApplyAsync(plan, () => Task.FromResult(true)));
            Check(File.ReadAllText(Path.Combine(plan.InstallRoot, "LICENSE.txt")) == "user-owned document"
                && File.ReadAllText(Path.Combine(plan.InstallRoot, "CodexQuota.exe")) == "old");
        });
        await test("candidate launch exceptions use the same rollback path", async () =>
        {
            var plan = Plan(root, "launch-failed"); var result = await UpdateInstaller.ApplyAsync(plan, () => throw new IOException("launch failed"));
            Check(result.Status == "rolled-back"); AssertRestored(plan);
        });
        await test("an independent backup journal recovers an interrupted update", async () =>
        {
            var plan = Plan(root, "recovery"); Check((await UpdateInstaller.ApplyAsync(plan, () => Task.FromResult(true))).Status == "success");
            File.Delete(Path.Combine(plan.InstallRoot, "CodexQuota.exe"));
            UpdateInstaller.Restore(plan); AssertRestored(plan);
            UpdateInstaller.Write(Path.Combine(plan.JobRoot, "transaction.json"), new UpdateJournal([new("../outside.exe", true)]));
            await Throws<InvalidDataException>(() => { UpdateInstaller.Restore(plan); return Task.CompletedTask; });
        });
        await test("only a verified update prunes older jobs and remains independently recoverable", async () =>
        {
            var directory = Path.Combine(root, "update-cleanup");
            var jobs = Path.Combine(directory, "jobs");
            var install = Path.Combine(directory, "install");
            WritePayload(install, Payload("2.3.0", "old", "README.en.md"));
            File.WriteAllText(Path.Combine(install, "settings.json"), "private data");
            string Job(int ageHours, string? target = null, bool marked = false)
            {
                var path = Path.Combine(jobs, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(path);
                if (target is not null)
                    UpdateInstaller.Write(Path.Combine(path, "plan.json"), new UpdatePlan(target, path, "3.0.0", 0, 0, Guid.NewGuid().ToString("N"), []));
                if (marked) File.WriteAllText(Path.Combine(path, UpdateCleanup.StagingLock), "");
                var time = DateTime.UtcNow.AddHours(-ageHours);
                foreach (var file in Directory.EnumerateFiles(path)) File.SetLastWriteTimeUtc(file, time);
                Directory.SetLastWriteTimeUtc(path, time);
                Directory.SetCreationTimeUtc(path, time);
                return path;
            }

            var previous = Job(4, install);
            var other = Job(4, Path.Combine(directory, "other-install"));
            var orphan = Job(4);
            var abandoned = Job(2, marked: true);
            var recent = Job(0);
            var later = Job(0, install);
            var active = Job(4, marked: true);
            var current = Job(1, install);
            var plan = UpdateInstaller.Read<UpdatePlan>(Path.Combine(current, "plan.json"));
            WritePayload(Path.Combine(current, "stage"), Payload("3.0.0", "new", "LICENSE.txt"));
            File.WriteAllText(Path.Combine(current, "download.zip"), "zip");
            File.WriteAllText(Path.Combine(current, "Updater.exe"), "recovery exe");
            File.WriteAllText(Path.Combine(current, "RECOVERY.txt"), "recovery instructions");
            File.WriteAllText(Path.Combine(current, UpdateCleanup.RunningLock), "");
            File.WriteAllText(Path.Combine(current, $"result.json.{Guid.NewGuid():N}.tmp"), "interrupted write");
            Check(!UpdateCleanup.PruneJobs(jobs, current, install, plan.Version) && Directory.Exists(previous));
            Check((await UpdateInstaller.ApplyAsync(plan, () => Task.FromResult(true))).Status == "success");
            var resultFile = Path.Combine(current, "result.json");
            UpdateInstaller.Write(resultFile, new UpdateResult("rolled-back", plan.Version));
            Check(!UpdateCleanup.PruneJobs(jobs, current, install, plan.Version) && Directory.Exists(previous));
            UpdateInstaller.Write(resultFile, new UpdateResult("success", plan.Version));
            var backupExe = Path.Combine(current, "backup", "CodexQuota.exe");
            var held = backupExe + ".held";
            File.Move(backupExe, held);
            Check(!UpdateCleanup.PruneJobs(jobs, current, install, plan.Version) && Directory.Exists(previous));
            File.Move(held, backupExe);
            using (File.Open(Path.Combine(active, UpdateCleanup.StagingLock), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Check(UpdateCleanup.PruneJobs(jobs, current, install, plan.Version));
                Check(Directory.Exists(active));
            }
            Check(!Directory.Exists(previous) && !Directory.Exists(orphan) && !Directory.Exists(abandoned));
            Check(Directory.Exists(other) && Directory.Exists(recent) && Directory.Exists(later));
            Check(Directory.EnumerateFileSystemEntries(current).Select(Path.GetFileName).Order().SequenceEqual(
                new[] { "backup", "plan.json", "RECOVERY.txt", "result.json", "transaction.json", "Updater.exe" }.Order()));
            Check(UpdateCleanup.LatestRecovery(jobs, install) == current);
            File.Delete(Path.Combine(install, "CodexQuota.exe"));
            UpdateInstaller.Restore(plan);
            AssertRestored(plan);
        });
        await test("update cleanup removes only inactive CodexQuota bundle caches and matching updater caches", () =>
        {
            var cacheRoot = Path.Combine(root, "update-runtime-cache");
            string Bundle(string app, string id)
            {
                var bundle = Path.Combine(cacheRoot, app, id);
                Directory.CreateDirectory(bundle);
                File.WriteAllText(Path.Combine(bundle, "PresentationNative_cor3.dll"), "fixture");
                return bundle;
            }
            var active = Bundle("CodexQuota", "live-bundle1");
            var old = Bundle("CodexQuota", "old-bundle01");
            var oldHelper = Bundle("Updater", "old-bundle01");
            var preNet10 = Bundle("CodexQuota", "jRd463i1Pb+jobYWFgNHykl09EIbg44=");
            var unrelated = Bundle("Updater", "other-bundl1");
            var partial = Bundle("CodexQuota", "1b34ff");
            Directory.SetLastWriteTimeUtc(partial, DateTime.UtcNow.AddHours(-2));
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFileName(active) };
            UpdateCleanup.PruneRuntimeCaches(cacheRoot, keep, updaterRunning: true);
            Check(Directory.Exists(oldHelper) && Directory.Exists(old));
            using (File.Open(Path.Combine(oldHelper, "PresentationNative_cor3.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                UpdateCleanup.PruneRuntimeCaches(cacheRoot, keep, updaterRunning: false);
                Check(Directory.Exists(oldHelper) && Directory.Exists(old));
            }
            UpdateCleanup.PruneRuntimeCaches(cacheRoot, keep, updaterRunning: false);
            Check(!Directory.Exists(oldHelper) && !Directory.Exists(old) && !Directory.Exists(preNet10) && !Directory.Exists(partial));
            Check(Directory.Exists(active) && Directory.Exists(unrelated));
            return Task.CompletedTask;
        });
        await test("missing stages invalid old manifests and locked targets never partially install", async () =>
        {
            var missing = Plan(root, "missing-stage"); File.Delete(Path.Combine(missing.JobRoot, "stage", "CodexQuota.exe"));
            await Throws<InvalidDataException>(() => UpdateInstaller.ApplyAsync(missing, () => Task.FromResult(true)));
            AssertRestored(missing);
            var bad = Plan(root, "invalid-old"); File.WriteAllText(Path.Combine(bad.InstallRoot, "install-files.json"), JsonSerializer.Serialize(new UpdatePayload(1, "2.3.0", ["settings.json"])));
            await Throws<InvalidDataException>(() => UpdateInstaller.ApplyAsync(bad, () => Task.FromResult(true)));
            Check(File.ReadAllText(Path.Combine(bad.InstallRoot, "settings.json")) == "private data");
            var locked = Plan(root, "locked");
            using (File.Open(Path.Combine(locked.InstallRoot, "CodexQuota.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
                await Throws<IOException>(() => UpdateInstaller.ApplyAsync(locked, () => Task.FromResult(true)));
            AssertRestored(locked);
        });
        await test("stale update leases never prevent ordinary application startup", () =>
        {
            var plan = Plan(root, "lease"); UpdateInstaller.Write(Path.Combine(plan.InstallRoot, UpdateMaintenance.Marker), new UpdateLease(int.MaxValue, 0, plan.Nonce, plan.JobRoot));
            Check(!UpdateMaintenance.BlocksStartup(plan.InstallRoot)); return Task.CompletedTask;
        });
    }
    private static void AssertRestored(UpdatePlan plan)
    {
        Check(File.ReadAllText(Path.Combine(plan.InstallRoot, "CodexQuota.exe")) == "old");
        Check(File.ReadAllText(Path.Combine(plan.InstallRoot, "settings.json")) == "private data");
        Check(File.Exists(Path.Combine(plan.InstallRoot, "README.en.md")) && !File.Exists(Path.Combine(plan.InstallRoot, "LICENSE.txt")));
    }
    private static UpdatePlan Plan(string root, string name)
    {
        var directory = Path.Combine(root, name); var install = Path.Combine(directory, "install"); var job = Path.Combine(directory, "job");
        WritePayload(install, Payload("2.3.0", "old", "README.en.md")); WritePayload(Path.Combine(job, "stage"), Payload("3.0.0", "new", "LICENSE.txt"));
        File.WriteAllText(Path.Combine(install, "settings.json"), "private data"); File.WriteAllText(Path.Combine(install, "user-file.txt"), "user file");
        return new(install, job, "3.0.0", Environment.ProcessId, 0, Guid.NewGuid().ToString("N"), []);
    }
    private static Dictionary<string, string> Payload(string version, string content, string? extra = null)
    {
        var files = new[] { "CodexQuota.exe", "install-files.json" }.Concat(extra is null ? [] : new[] { extra }).ToArray();
        var payload = new Dictionary<string, string> { ["CodexQuota.exe"] = content, ["install-files.json"] = JsonSerializer.Serialize(new UpdatePayload(1, version, files)) };
        if (extra is not null) payload[extra] = content; return payload;
    }
    private static void WritePayload(string root, Dictionary<string, string> files)
    { Directory.CreateDirectory(root); foreach (var (name, content) in files) File.WriteAllText(Path.Combine(root, name), content); }
    private static void Zip(string path, Dictionary<string, string> files, string? kind = null)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in files)
        {
            var entry = archive.CreateEntry("CodexQuota-3.0.0-win-x64/" + name);
            if (kind == "symlink" && name == "CodexQuota.exe") entry.ExternalAttributes = 0xa000 << 16;
            using var writer = new StreamWriter(entry.Open()); writer.Write(content);
        }
        if (kind == "duplicate") { using var writer = new StreamWriter(archive.CreateEntry("CodexQuota-3.0.0-win-x64/codexquota.exe").Open()); writer.Write("duplicate"); }
    }
    private static AppUpdate Update(byte[] bytes) => new(new(3, 0, 0), "CodexQuota-3.0.0-win-x64.zip", new("https://github.com/IcebearHound/CodexQuota/releases/download/v3.0.0/CodexQuota-3.0.0-win-x64.zip"), bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), new("https://github.com/IcebearHound/CodexQuota/releases/tag/v3.0.0"));
    private static JsonElement Release(string tag = "v3.0.0", bool pre = false, string? url = null, string? digest = null, long size = 10,
        object? body = null, string? publishedAt = null) => JsonSerializer.SerializeToElement(new
    {
        draft = false, prerelease = pre, tag_name = tag, body, published_at = publishedAt,
        assets = new[] { new { name = "CodexQuota-3.0.0-win-x64.zip", size, digest = digest ?? "sha256:" + new string('a', 64), browser_download_url = url ?? "https://github.com/IcebearHound/CodexQuota/releases/download/v3.0.0/CodexQuota-3.0.0-win-x64.zip" } }
    });
    private static HttpResponseMessage ReleaseResponse(JsonElement release) => new(HttpStatusCode.OK) { Content = new StringContent(release.GetRawText()) };
    private sealed class UpdateClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) { cancellation.ThrowIfCancellationRequested(); return Task.FromResult(respond(request)); } }
    private sealed class InlineProgress : IProgress<double> { public double Value; public void Report(double value) => Value = value; }
    private static async Task Throws<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private static void Check(bool value) { if (!value) throw new InvalidOperationException("Update check failed"); }
}
