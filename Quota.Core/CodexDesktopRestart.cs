using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Quota.Core;

public enum CodexRestartOutcome { Unavailable, StillRunning, SwitchedWhileOffline, Restarted, SessionRequested, SessionUnavailable, Opened, OtherSessionDetected, ProfileBusy, StartupDialog, WindowNotShown }
public enum CodexExitOutcome { Stopped, DesktopStillRunning, OtherSessionDetected }
internal enum DesktopWindow { Missing, Dialog, Ready, Starting }

public static class CodexDesktopRestart
{
    internal static bool IsDesktopExecutable(string? path)
        => IsDesktopImage(path.AsSpan());

    internal static bool IsDesktopImage(ReadOnlySpan<char> path)
        => path.Contains("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(path).Equals("ChatGPT.exe", StringComparison.OrdinalIgnoreCase);

    public static string? InstalledApplicationId() => CliLocator.FindInstalledDesktop() is { } executable ? FindApplicationId(executable) : null;

    public static bool OpenInstalledDesktop()
    {
        if (InstalledApplicationId() is not { } application) return false;
        ActivateApplication(application);
        return true;
    }
    public static async Task<bool> RestartAsync(CancellationToken cancellationToken)
        => await RestartWithSessionAsync(null, null, allowForce: true, cancellationToken) == CodexRestartOutcome.Restarted;

    public static async Task<bool> ExitDesktopAsync(CancellationToken cancellationToken)
        => await ExitDesktopWorkAsync(cancellationToken) == CodexExitOutcome.Stopped;

    public static async Task<CodexExitOutcome> ExitDesktopWorkAsync(CancellationToken cancellationToken)
    {
        using var current = Process.GetCurrentProcess();
        var sessionId = current.SessionId;
        var processes = Process.GetProcessesByName("ChatGPT");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targets = processes.Where(process => DesktopPath(process, sessionId) is not null).ToArray();
            if (targets.Length != 0 && !await CloseDesktopAsync(targets, sessionId, allowForce: false, cancellationToken)) return CodexExitOutcome.DesktopStillRunning;
            return CodexProcessMonitor.Read().Found ? CodexExitOutcome.OtherSessionDetected : CodexExitOutcome.Stopped;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public static Task<CodexRestartOutcome> RestartWithSessionAsync(Func<CancellationToken, Task<string?>>? captureSession,
        Func<CancellationToken, Task>? switchAuthentication, bool allowForce, CancellationToken cancellationToken)
        => OpenOrRestartCoreAsync(captureSession, switchAuthentication, allowForce, cancellationToken, null);

    public static Task<CodexRestartOutcome> RestartAfterUserExitAsync(Func<CancellationToken, Task<string?>> captureSession,
        Func<CancellationToken, Task> beforeLaunch, CancellationToken cancellationToken)
        => OpenOrRestartCoreAsync(captureSession, beforeLaunch, false, cancellationToken, null, waitForUser: true);

    public static Task<CodexRestartOutcome> OpenForTunAsync(DateTime readySinceUtc,
        Func<CancellationToken, Task<string?>>? captureSession, CancellationToken cancellationToken)
        => OpenOrRestartCoreAsync(captureSession, null, true, cancellationToken, readySinceUtc);

    internal static bool NeedsTunRestart(DateTime readySinceUtc, IEnumerable<DateTime?> startedTimesUtc)
        => startedTimesUtc.Any(started => started is null || started < readySinceUtc);

    private static DateTime? StartedUtc(Process process)
    {
        try { return process.StartTime.ToUniversalTime(); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { return null; }
    }

    private static string? DesktopPath(Process process, int sessionId)
    {
        try
        {
            if (process.SessionId != sessionId || process.HasExited) return null;
            var path = UpdateMaintenance.ProcessImage(process);
            return IsDesktopExecutable(path) ? path : null;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { return null; }
    }

    private static async Task<CodexRestartOutcome> OpenOrRestartCoreAsync(Func<CancellationToken, Task<string?>>? captureSession,
        Func<CancellationToken, Task>? switchAuthentication, bool allowForce, CancellationToken cancellationToken, DateTime? readySinceUtc,
        bool waitForUser = false)
    {
        using var current = Process.GetCurrentProcess();
        var sessionId = current.SessionId;
        var processes = Process.GetProcessesByName("ChatGPT");
        var targets = new List<Process>();
        string? executable = null;
        try
        {
            foreach (var process in processes)
            {
                if (DesktopPath(process, sessionId) is not { } path) continue;
                executable = path; targets.Add(process);
            }
            if (readySinceUtc is { } ready && !NeedsTunRestart(ready, targets.Select(StartedUtc)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return OpenInstalledDesktop() ? CodexRestartOutcome.Opened : CodexRestartOutcome.Unavailable;
            }
            if (executable is null)
            {
                // The desktop does not manage interactive CLI sessions. Leave them and their authentication alone.
                if (switchAuthentication is null) return CodexRestartOutcome.Unavailable;
                if (CodexProcessMonitor.Read().Found) return CodexRestartOutcome.OtherSessionDetected;
                if (!waitForUser)
                {
                    await switchAuthentication(cancellationToken);
                    return CodexRestartOutcome.SwitchedWhileOffline;
                }
            }
            // Resolve the registered entry before closing anything. Starting the EXE
            // directly bypasses packaged activation and can split taskbar grouping.
            var applicationId = executable is null ? InstalledApplicationId() : FindApplicationId(executable);
            if (applicationId is null) return CodexRestartOutcome.Unavailable;
            // Another switch must not force-quit a desktop paused at its startup prompt.
            if (ReadDesktopWindow(sessionId) == DesktopWindow.Dialog) return CodexRestartOutcome.StartupDialog;
            async Task<bool> ProfileAvailable()
            {
                var readyToStart = await CodexDesktopProfile.WaitForReleaseAsync(CodexDesktopProfile.Root, TimeSpan.FromSeconds(8),
                    CodexDesktopProfile.RoamingRoot, TimeSpan.FromSeconds(1), () => DesktopRunning(sessionId));
                if (waitForUser) cancellationToken.ThrowIfCancellationRequested();
                return readyToStart;
            }
            return await RestartPreparedAsync(captureSession, () => CloseDesktopAsync(targets, sessionId, allowForce, cancellationToken, waitForUser),
                switchAuthentication, session => LaunchAsync(session, () => Task.Run(() => ActivateApplication(applicationId)),
                    WaitForDesktopWindowAsync, OpenSession), cancellationToken,
                () => !waitForUser && ReadDesktopWindow(sessionId) == DesktopWindow.Missing, ProfileAvailable);
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private static async Task<bool> CloseDesktopAsync(IReadOnlyList<Process> targets, int sessionId, bool allowForce, CancellationToken token,
        bool waitForUser = false)
    {
        var servers = CodexProcessMonitor.DesktopServers(targets);
        try
        {
            if (waitForUser)
                await WaitForUserExitAsync(targets, servers, token);
            else if (!await CloseAsync(targets, allowForce, token, servers)) return false;
            // A replacement desktop or late app server was not part of our shutdown.
            // Don't kill it or change the login underneath it.
            servers.AddRange(CodexProcessMonitor.DesktopServers(targets));
            if (servers.Any(server => !server.HasExited)) return false;
            return !DesktopRunning(sessionId);
        }
        finally { foreach (var server in servers) server.Dispose(); }
    }

    // Passive by design: neither send a shortcut nor fall back to killing a slow browser.
    internal static async Task WaitForUserExitAsync(IReadOnlyList<Process> targets, IReadOnlyList<Process> servers,
        CancellationToken token)
    {
        await Task.WhenAll(targets.Concat(servers).Select(process => process.WaitForExitAsync(token)));
        token.ThrowIfCancellationRequested();
    }

    internal static bool DesktopRunning(int sessionId)
    {
        var processes = Process.GetProcessesByName("ChatGPT");
        try { return processes.Any(process => DesktopPath(process, sessionId) is not null); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static async Task<bool> CloseAsync(IReadOnlyList<Process> targets, bool allowForce, CancellationToken cancellationToken,
        IReadOnlyList<Process>? servers = null)
    {
        var owners = servers is null ? targets : targets.Concat(servers).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await CodexNativeQuit.RequestAsync(targets, deadline.Token).WaitAsync(deadline.Token);
            await Task.WhenAll(owners.Select(process => process.WaitForExitAsync(deadline.Token)));
        }
        catch (OperationCanceledException)
        {
            if (!allowForce || cancellationToken.IsCancellationRequested) return false;
            // Quit can itself open a dialog. Never force through a prompt that wasn't
            // present when the restart was requested.
            if (CodexNativeQuit.VisibleWindow(targets.Where(p => !p.HasExited).Select(p => p.Id).ToHashSet()) == DesktopWindow.Dialog)
                return false;
            // Only the captured desktop processes and their app servers own this restart.
            // A recursive kill can also terminate independent tools launched from the desktop.
            foreach (var process in owners)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
            // Bound the forced shutdown too, without leaving a fully closed desktop unlaunched on cancellation.
            using var forcedDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try { await Task.WhenAll(owners.Select(process => process.WaitForExitAsync(forcedDeadline.Token))); }
            catch (OperationCanceledException) { return false; }
        }
        return true;
    }

    internal static async Task<CodexRestartOutcome> RestartPreparedAsync(Func<CancellationToken, Task<string?>>? captureSession,
        Func<Task<bool>> close, Func<CancellationToken, Task>? switchAuthentication, Func<Uri?, Task<CodexRestartOutcome>> launch,
        CancellationToken cancellationToken, Func<bool>? windowMissing = null, Func<Task<bool>>? profileAvailable = null)
    {
        var session = captureSession is null ? null : CodexThreadLink.Create(await captureSession(cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        if (!await close())
        {
            // Bring a hidden desktop back into view without handing it the chat or changing credentials.
            if (windowMissing?.Invoke() == true) await launch(null);
            return CodexRestartOutcome.StillRunning;
        }

        // Don't start a second owner or commit a background switch while the profile is locked.
        if (profileAvailable is not null && !await profileAvailable()) return CodexRestartOutcome.ProfileBusy;

        // Sidebar sync and preparing queued work can take seconds. Check again at
        // the actual launch boundary, including when a failed commit needs a reopen.
        CodexRestartOutcome outcome;
        try
        {
            if (switchAuthentication is not null) await switchAuthentication(cancellationToken);
        }
        finally
        {
            outcome = switchAuthentication is not null && profileAvailable is not null && !await profileAvailable()
                ? CodexRestartOutcome.ProfileBusy : await launch(session);
        }
        return outcome;
    }

    internal static async Task<CodexRestartOutcome> LaunchAsync(Uri? session, Func<Task> activate,
        Func<Task<DesktopWindow>> waitForWindow, Action<Uri> openSession)
    {
        // A cold codex: activation can start only the background host. Open the registered
        // desktop first, and don't let session or Frenzy wake links race window creation.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try { await activate(); }
            catch (Exception error) when (attempt == 0 && error is Win32Exception or COMException or InvalidOperationException)
            {
                await Task.Delay(500);
                continue;
            }
            var window = await waitForWindow();
            if (window == DesktopWindow.Dialog) return CodexRestartOutcome.StartupDialog;
            if (window == DesktopWindow.Starting && attempt == 1) return CodexRestartOutcome.WindowNotShown;
            if (window != DesktopWindow.Ready) continue;
            if (session is null) return CodexRestartOutcome.Restarted;
            try
            {
                openSession(session);
                return CodexRestartOutcome.SessionRequested;
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            { return CodexRestartOutcome.SessionUnavailable; }
        }
        throw new InvalidOperationException("Codex did not show a desktop window after activation.");
    }

    private static void OpenSession(Uri session)
    {
        using var launched = Process.Start(new ProcessStartInfo(session.AbsoluteUri) { UseShellExecute = true });
    }

    internal static async Task<DesktopWindow> WaitForDesktopWindowAsync()
    {
        using var current = Process.GetCurrentProcess();
        var sessionId = current.SessionId;
        var startup = new CodexNativeQuit.StartupWindow();
        return await WaitForStableWindowAsync(() => CodexNativeQuit.VisibleWindow(DesktopOwners(sessionId), startup),
            TimeSpan.FromSeconds(1));
    }

    internal static async Task<DesktopWindow> WaitForStableWindowAsync(Func<DesktopWindow> read, TimeSpan stableFor,
        TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        var started = clock.GetTimestamp();
        TimeSpan? readyAt = null;
        while (true)
        {
            var window = read();
            var elapsed = clock.GetElapsedTime(started);
            // Remember a prompt even when it disappears before the main window settles.
            if (window == DesktopWindow.Dialog) return window;
            if (window == DesktopWindow.Ready)
            {
                readyAt ??= elapsed;
                if (elapsed - readyAt >= stableFor) return window;
            }
            else readyAt = null;
            // The Store process may spend tens of seconds initializing before it
            // creates its first window. Don't launch another copy during a cold start.
            if (window == DesktopWindow.Missing && elapsed >= TimeSpan.FromSeconds(10)) return DesktopWindow.Missing;
            if (elapsed >= TimeSpan.FromSeconds(35) + stableFor) return DesktopWindow.Starting;
            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    public static bool HasNewDesktopWindow(DateTimeOffset since)
    {
        using var current = Process.GetCurrentProcess();
        return ReadDesktopWindow(current.SessionId, since.UtcDateTime) == DesktopWindow.Ready;
    }

    internal static DesktopWindow ReadDesktopWindow(int sessionId, DateTime? startedAfter = null)
        => CodexNativeQuit.VisibleWindow(DesktopOwners(sessionId, startedAfter));

    internal static HashSet<int> DesktopOwners(int sessionId, DateTime? startedAfter = null)
    {
        var processes = Process.GetProcessesByName("ChatGPT");
        try
        {
            var owners = new HashSet<int>();
            foreach (var process in processes)
            {
                try
                {
                    if (DesktopPath(process, sessionId) is null) continue;
                    if (startedAfter is { } cutoff && (StartedUtc(process) is not { } start || start <= cutoff)) continue;
                    owners.Add(process.Id);
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
            }
            return owners;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static DesktopWindow ClassifyWindow(string windowClass) => windowClass switch
    {
        "Chrome_WidgetWin_1" => DesktopWindow.Ready,
        "#32770" => DesktopWindow.Dialog,
        _ => DesktopWindow.Missing
    };

    internal static string? FindApplicationId(string executable)
    {
        if (!OperatingSystem.IsWindows() || !IsDesktopExecutable(executable)) return null;
        var root = Directory.GetParent(executable)?.Parent;
        if (root is null) return null;
        var manifestPath = Path.Combine(root.FullName, "AppxManifest.xml");
        if (!File.Exists(manifestPath)) return null;
        try
        {
            var length = 0u;
            if (PackageFamilyNameFromFullName(root.Name, ref length, null) != 122 || length is 0 or > 1024) return null;
            var family = new StringBuilder((int)length);
            if (PackageFamilyNameFromFullName(root.Name, ref length, family) != 0) return null;
            using var reader = XmlReader.Create(manifestPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return ResolveApplicationId(XDocument.Load(reader), root.FullName, executable, family.ToString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException) { return null; }
    }

    internal static string? ResolveApplicationId(XDocument manifest, string packageRoot, string executable, string packageFamily)
    {
        XNamespace schema = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        if ((string?)manifest.Root?.Element(schema + "Identity")?.Attribute("Name") != "OpenAI.Codex") return null;
        foreach (var application in manifest.Root?.Element(schema + "Applications")?.Elements(schema + "Application") ?? [])
        {
            var relative = (string?)application.Attribute("Executable");
            var id = (string?)application.Attribute("Id");
            if (string.IsNullOrWhiteSpace(relative) || string.IsNullOrWhiteSpace(id)) continue;
            var candidate = Path.GetFullPath(Path.Combine(packageRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (candidate.Equals(Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase)) return packageFamily + "!" + id;
        }
        return null;
    }

    private static void ActivateApplication(string applicationId)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), throwOnError: true)!;
        var manager = (IApplicationActivationManager)Activator.CreateInstance(type)!;
        try
        {
            var result = manager.ActivateApplication(applicationId, null, 0, out var processId);
            if (result < 0) throw new Win32Exception(result, "Windows could not activate the registered Codex application.");
            if (processId == 0) throw new InvalidOperationException("Windows did not return an activated Codex process.");
        }
        finally { Marshal.FinalReleaseComObject(manager); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int PackageFamilyNameFromFullName(string packageFullName, ref uint length, StringBuilder? family);

    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string applicationId, [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options, out uint processId);
        [PreserveSig]
        int ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string applicationId, nint items, [MarshalAs(UnmanagedType.LPWStr)] string? verb, out uint processId);
        [PreserveSig]
        int ActivateForProtocol([MarshalAs(UnmanagedType.LPWStr)] string applicationId, nint items, out uint processId);
    }
}
