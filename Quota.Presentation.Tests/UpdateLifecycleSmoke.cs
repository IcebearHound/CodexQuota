using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using Quota.Core;
using Quota.Desktop;

internal static class UpdateLifecycleSmoke
{
    public static async Task<int> Run(string[] args)
    {
        var directory = Path.GetFullPath(args[1]); var app = Path.GetFullPath(args[2]);
        var options = args[3..].ToList();
        var fromIndex = options.IndexOf("--from");
        if (fromIndex >= 0 && fromIndex + 1 >= options.Count) throw new ArgumentException("--from requires the previous portable executable.");
        var previous = fromIndex >= 0 ? Path.GetFullPath(options[fromIndex + 1]) : app;
        if (fromIndex >= 0) options.RemoveRange(fromIndex, 2);
        if (Directory.Exists(directory)) throw new ArgumentException("Choose a fresh lifecycle fixture directory.");
        Directory.CreateDirectory(directory);
        await Scenario(directory, previous, app, "success", false, true);
        await Scenario(directory, previous, app, "rollback", true, false);
        await Scenario(directory, app, app, "permission-denied", false, false, denyInstallation: true);
        var archive = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(app))!, $"CodexQuota-{FileVersionInfo.GetVersionInfo(app).ProductVersion}-win-x64.zip");
        if (File.Exists(archive))
        {
            await Scenario(directory, app, app, "admin-handoff", false, false, elevationArchive: archive);
            await Scenario(directory, app, app, "admin-rollback", true, false, elevationArchive: archive);
            await Scenario(directory, app, app, "admin-tampered", false, false, elevationArchive: archive, tamperArchive: true);
        }
        if (options.Count > 0) await Scenario(directory, previous, app, "health-failure", false, false, Path.GetFullPath(options[0]));
        Console.WriteLine("PASS real executable handoff, original-directory replacement, healthy restart, independent recovery and failed-launch rollback");
        return 0;
    }
    private static async Task Scenario(string directory, string previous, string app, string name, bool broken, bool recover, string? healthFailure = null,
        bool denyInstallation = false, string? elevationArchive = null, bool tamperArchive = false)
    {
        var root = Path.Combine(directory, name, "install"); var job = Path.Combine(directory, name, "job"); var profile = Path.Combine(directory, name, "profile");
        Directory.CreateDirectory(root); Directory.CreateDirectory(Path.Combine(job, "stage"));
        UpdatePayload CopyPayload(string executable, string destination)
        {
            var source = Path.GetDirectoryName(executable)!;
            var payload = UpdateInstaller.Read<UpdatePayload>(Path.Combine(source, "install-files.json"));
            foreach (var file in payload.Files)
            {
                var target = UpdateInstaller.FileAt(destination, file); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(UpdateInstaller.FileAt(source, file), target);
            }
            return payload;
        }
        var previousManifest = CopyPayload(previous, root);
        var manifest = CopyPayload(app, Path.Combine(job, "stage"));
        File.Copy(previous, Path.Combine(job, "Updater.exe"));
        File.WriteAllText(Path.Combine(root, "README.md"), "old readme");
        File.WriteAllText(Path.Combine(root, "user-file.txt"), "keep this user file");
        File.WriteAllText(Path.Combine(job, "stage", "README.md"), "new readme");
        if (broken) File.WriteAllText(Path.Combine(job, "stage", "CodexQuota.exe"), "deliberately invalid executable");
        if (healthFailure is not null) File.Copy(healthFailure, Path.Combine(job, "stage", "CodexQuota.exe"), true);
        var store = new AccountStore(profile);
        store.SaveSettings(new() { GuideVersion = 1, LayoutVersion = 4, TaskbarVersion = 1, TaskbarWidgetEnabled = false, CloseToTray = false, AutoCheckUpdates = false, LowQuotaThreshold = 12.5, Language = name == "success" ? "zh-CN" : "en", Material = recover ? "glass" : "solid", Topmost = recover });
        File.WriteAllText(Path.Combine(profile, "auth-sentinel.txt"), "untouched account data");
        var parentNonce = Guid.NewGuid().ToString("N"); var nonce = Guid.NewGuid().ToString("N");
        using var parentHealth = new EventWaitHandle(false, EventResetMode.ManualReset, Event(parentNonce, "Health"));
        using var parentStop = new EventWaitHandle(false, EventResetMode.ManualReset, Event(parentNonce, "Stop"));
        var installedExe = Path.Combine(root, "CodexQuota.exe");
        var start = new ProcessStartInfo(installedExe) { UseShellExecute = false };
        foreach (var arg in new[] { "--demo", "--data-dir", profile, "--update-health", parentNonce }) start.ArgumentList.Add(arg);
        var startup = Stopwatch.StartNew(); using var parent = Process.Start(start)!;
        Check(await Task.Run(() => parentHealth.WaitOne(TimeSpan.FromSeconds(25))), "fixture parent starts and renders");
        Console.WriteLine($"MEASURE {name} startup to rendered UI {startup.Elapsed.TotalMilliseconds:0} ms");
        string[] launchArgs = ["--demo", "--data-dir", profile];
        // An update started from settings while the main panel is hidden restarts in the tray.
        var plan = new UpdatePlan(root, job, manifest.Version, parent.Id, parent.StartTime.ToUniversalTime().Ticks, nonce,
            recover ? [.. launchArgs, "--background"] : launchArgs) { CoordinateElevation = elevationArchive is not null };
        var planPath = Path.Combine(job, "plan.json"); UpdateInstaller.Write(planPath, plan);
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, Event(nonce, "Ready"));
        if (elevationArchive is not null)
        {
            var protectedJob = Directory.CreateDirectory(Path.Combine(directory, name, "protected-job")).FullName;
            await using var zip = File.OpenRead(elevationArchive);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(zip));
            var identity = new UpdateArchiveIdentity(zip.Length, tamperArchive ? new string('0', 64) : hash);
            var launcher = await UpdateElevation.BuildLauncherAsync(plan, elevationArchive, identity, CancellationToken.None);
            Check(launcher.UseShellExecute && launcher.Verb == "runas" && Path.IsPathFullyQualified(launcher.FileName)
                && !launcher.ArgumentList.Contains(elevationArchive), "explicit elevation uses the fixed Windows entry point with encoded data");
            var outside = Path.Combine(job, UpdateElevation.RequestName);
            UpdateInstaller.Write(outside, new ElevatedUpdateRequest(plan with { JobRoot = protectedJob }, elevationArchive, identity, "", ""));
            var untrusted = new ProcessStartInfo(Path.Combine(job, "Updater.exe")) { UseShellExecute = false };
            untrusted.ArgumentList.Add("--apply-update"); untrusted.ArgumentList.Add(outside);
            using (var bypass = Process.Start(untrusted)!)
            {
                await bypass.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Check(bypass.ExitCode == 1 && !File.Exists(Path.Combine(job, "result.json")),
                    "the administrator request cannot run from an ordinary writable job");
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            var userPlan = UpdateInstaller.Read<UpdatePlan>(planPath);
            Check(userPlan.CoordinateElevation, "the ordinary helper plan identifies its coordinator role");
            var coordinator = UpdateElevation.CoordinateAsync(userPlan, protectedJob, timeout.Token, broken ? _ => Task.FromResult(false) : null);
            var request = new ElevatedUpdateRequest(plan with { JobRoot = protectedJob, RestartArguments = [] }, elevationArchive, identity, "", "");
            var worker = UpdateElevation.RunWorkerAsync(request);
            var stopped = false;
            try
            {
                if (tamperArchive)
                {
                    Check(await coordinator.WaitAsync(timeout.Token) == 1 && await worker.WaitAsync(timeout.Token) == 0
                        && !ready.WaitOne(0) && !parent.HasExited
                        && !File.Exists(Path.Combine(root, UpdateMaintenance.Marker))
                        && !File.Exists(Path.Combine(job, "transaction.json")), "mismatched cached bytes are refused before handoff");
                    Console.WriteLine("PASS administrator worker refuses tampered cached bytes without closing the app");
                    return;
                }
                var signaled = Task.Run(() => ready.WaitOne(TimeSpan.FromSeconds(25)));
                await Task.WhenAny(signaled, coordinator);
                var details = Path.Combine(job, "result.json");
                Check(ready.WaitOne(0), "elevated preparation reached readiness: " + (File.Exists(details) ? File.ReadAllText(details) : ""));
                parentStop.Set(); await parent.WaitForExitAsync().WaitAsync(timeout.Token);
                stopped = true; parent.Dispose();
                Check(await coordinator.WaitAsync(timeout.Token) == (broken ? 1 : 0) && await worker.WaitAsync(timeout.Token) == 0,
                    "protected worker and original-user coordinator completed: " + File.ReadAllText(details));
                var outcome = UpdateInstaller.Read<UpdateResult>(details);
                Check(outcome.Status == (broken ? "rolled-back" : "success"), "expected protected update outcome");
                Check(File.ReadAllText(Path.Combine(job, "backup", "README.md")) == "old readme"
                    && (File.ReadAllText(Path.Combine(root, "README.md")) == "old readme") == broken
                    && File.ReadAllText(Path.Combine(root, "user-file.txt")) == "keep this user file",
                    "protected worker preserved recovery and installed or restored the expected files");
                await CloseFixture(root);
                Console.WriteLine(broken ? "PASS administrator retry rolls back and restarts through the original-user coordinator"
                    : "PASS administrator retry protocol reuses the archive, saves recovery and restarts through the original-user coordinator");
                return;
            }
            finally { if (!stopped && !parent.HasExited) { parentStop.Set(); await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); } }
        }
        var helperStart = new ProcessStartInfo(Path.Combine(job, "Updater.exe")) { UseShellExecute = false, CreateNoWindow = true };
        helperStart.ArgumentList.Add("--apply-update"); helperStart.ArgumentList.Add(planPath);
        if (denyInstallation)
        {
            var target = new DirectoryInfo(root);
            using var identity = WindowsIdentity.GetCurrent();
            var original = target.GetAccessControl();
            var denied = target.GetAccessControl();
            denied.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny));
            target.SetAccessControl(denied);
            try
            {
                using var blocked = Process.Start(helperStart)!;
                await blocked.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
                var refused = UpdateInstaller.Read<UpdateResult>(Path.Combine(job, "result.json"));
                Check(blocked.ExitCode != 0 && refused.Status == "failed" && refused.PermissionDenied, "the helper persists a permission-specific result");
                Check(!ready.WaitOne(0) && !parent.HasExited && !File.Exists(Path.Combine(root, UpdateMaintenance.Marker)),
                    "a denied upgrade does not release the parent or publish a maintenance lease");
                Check(File.ReadAllText(Path.Combine(root, "README.md")) == "old readme"
                    && !File.Exists(Path.Combine(job, "transaction.json")), "a denied upgrade does not start replacing files");
            }
            finally
            {
                target.SetAccessControl(original);
                if (!parent.HasExited) { parentStop.Set(); await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            }
            Console.WriteLine("PASS external updater reports access denial without closing the running application");
            return;
        }
        using var helper = Process.Start(helperStart)!;
        Check(await Task.Run(() => ready.WaitOne(TimeSpan.FromSeconds(25))), "external updater validates and signals readiness");
        Check(UpdateMaintenance.BlocksStartup(root) && !UpdateMaintenance.BlocksStartup(root, nonce), "update lease prevents accidental old-app relaunch but permits the health candidate");
        parentStop.Set(); await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        parent.Dispose();
        await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
        var result = UpdateInstaller.Read<UpdateResult>(Path.Combine(job, "result.json"));
        Check(result.Status == (broken || healthFailure is not null ? "rolled-back" : "success"), "expected update result: " + result.Status + " " + result.Error);
        var installedVersion = result.Status == "success" ? manifest.Version : previousManifest.Version;
        Check(FileVersionInfo.GetVersionInfo(installedExe).ProductVersion == installedVersion, "installed executable matches the expected version");
        Check(File.ReadAllText(Path.Combine(root, "README.md")) == (broken || healthFailure is not null ? "old readme" : "new readme"), "payload content matches the outcome");
        Check(File.ReadAllText(Path.Combine(profile, "auth-sentinel.txt")) == "untouched account data" && store.LoadSettings().LowQuotaThreshold == 12.5, "account data and preferences survive");
        Check(File.ReadAllText(Path.Combine(root, "user-file.txt")) == "keep this user file", "unknown install files survive");
        Check(!UpdateMaintenance.BlocksStartup(root), "completed jobs release their maintenance lease");
        if (recover) await WakeAndCloseFixture(checkHidden: true);
        else await CloseFixture(root);
        if (recover)
        {
            // Windows can briefly retain an executable handle after its process exits.
            for (var retry = 0; ; retry++)
            {
                try { File.Delete(installedExe); break; }
                catch (IOException error) when ((error.HResult & 0xffff) == 32 && retry < 20) { await Task.Delay(100); }
            }
            var restore = new ProcessStartInfo(Path.Combine(job, "Updater.exe")) { UseShellExecute = false, CreateNoWindow = true };
            restore.ArgumentList.Add("--recover-update"); restore.ArgumentList.Add(planPath);
            using var recovery = Process.Start(restore)!; await recovery.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Check(recovery.ExitCode == 0 && File.ReadAllText(Path.Combine(root, "README.md")) == "old readme", "external recovery restores and restarts the previous payload");
            Check(FileVersionInfo.GetVersionInfo(installedExe).ProductVersion == previousManifest.Version, "external recovery restores the previous executable version");
            await WakeAndCloseFixture(checkHidden: false);
        }
        Console.WriteLine("PASS update lifecycle " + name + (recover ? " and external recovery" : ""));

        async Task WakeAndCloseFixture(bool checkHidden)
        {
            using var candidate = FindFixtureProcess(root);
            Check(candidate is not null, "the background restart is still running");
            var wasHidden = candidate!.MainWindowHandle == 0;
            var wakeStart = new ProcessStartInfo(installedExe) { UseShellExecute = false };
            foreach (var argument in launchArgs) wakeStart.ArgumentList.Add(argument);
            using var wake = Process.Start(wakeStart)!;
            await wake.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await CloseFixture(root);
            if (checkHidden)
            {
                Check(wasHidden, "the background update leaves no visible native main window before wake");
                Console.WriteLine("PASS background update restart stays hidden until explicitly opened");
            }
        }
    }
    private static Process? FindFixtureProcess(string root)
    {
        Process? process = null;
        foreach (var candidate in Process.GetProcessesByName("CodexQuota"))
        {
            try
            {
                if (process is null && candidate.MainModule?.FileName.Equals(Path.Combine(root, "CodexQuota.exe"), StringComparison.OrdinalIgnoreCase) == true)
                    process = candidate;
            }
            catch (System.ComponentModel.Win32Exception) { }
            if (!ReferenceEquals(candidate, process)) candidate.Dispose();
        }
        return process;
    }
    internal static async Task CloseFixture(string root)
    {
        root = Path.GetFullPath(root);
        Process? process = null;
        for (var retry = 0; retry < 100; retry++)
        {
            process = FindFixtureProcess(root);
            if (process is not null && process.MainWindowHandle != 0) break;
            process?.Dispose(); process = null; await Task.Delay(100);
        }
        using (process)
        {
            Check(process is not null, "restarted fixture app has a visible main window");
            _ = PostMessage(process!.MainWindowHandle, 0x0010, 0, 0);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }
    private static string Event(string nonce, string suffix) => @"Local\CodexQuota.Update." + nonce + "." + suffix;
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);
}
