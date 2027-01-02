using System.Diagnostics;

namespace Quota.Core;

public enum CodexProfileCheck
{
    Unknown, InUse, Ready, StartupError, InvalidDatabase, Unresponsive, PreferencesUnreadable, InvalidPreferences
}

// Shared by the background observer and local/full scans. All checks are read-only.
public sealed class CodexProfileDiagnostics
{
    private readonly object gate = new();
    private readonly TimeProvider clock;
    private int warningOwner, stalledOwner;
    private CodexProfileCheck warning;
    private long stalledSince, lastProbe;
    private int timeouts;
    private long? closedAt;
    private CodexProfileCheck closedState;

    public CodexProfileDiagnostics() : this(TimeProvider.System) { }
    internal CodexProfileDiagnostics(TimeProvider clock) => this.clock = clock;

    public CodexProfileCheck Read() => Read(refresh: true);

    public CodexProfileCheck Read(bool refresh)
    {
        lock (gate)
        {
            using var current = Process.GetCurrentProcess();
            var owners = CodexDesktopRestart.DesktopOwners(current.SessionId);
            var (owner, state) = CodexNativeQuit.InspectWindows(owners);
            var live = Observe(owners, owner, state);
            if (owners.Count != 0)
            {
                closedAt = null;
                return live;
            }

            // Avoid parsing preference files on each two-second background tick.
            if (refresh || closedAt is not { } last || clock.GetElapsedTime(last) >= TimeSpan.FromSeconds(30))
            {
                closedState = CodexDesktopProfile.InspectClosed(CodexDesktopProfile.Root, CodexDesktopProfile.RoamingRoot);
                if (CodexDesktopRestart.DesktopRunning(current.SessionId)) return CodexProfileCheck.InUse;
                closedAt = clock.GetTimestamp();
            }
            return closedState is CodexProfileCheck.Ready or CodexProfileCheck.Unknown && live != CodexProfileCheck.Unknown
                ? live : closedState;
        }
    }

    internal CodexProfileCheck Observe(HashSet<int> owners, int owner, CodexProfileCheck state)
    {
        // Keep a dismissed warning actionable after Ctrl+Q until a new instance starts.
        if (owners.Count != 0 && !owners.Contains(warningOwner)) warningOwner = 0;
        if (state is CodexProfileCheck.StartupError or CodexProfileCheck.PreferencesUnreadable)
        {
            if (warningOwner != owner || state == CodexProfileCheck.PreferencesUnreadable) warning = state;
            warningOwner = owner;
        }

        // Isolated timeouts occur during loading. Require repeated failures on
        // the same desktop over at least five seconds, not two clicks on Scan.
        var now = clock.GetTimestamp();
        if (state != CodexProfileCheck.Unresponsive) stalledOwner = timeouts = 0;
        else
        {
            if (stalledOwner != owner || clock.GetElapsedTime(lastProbe, now) > TimeSpan.FromSeconds(8))
            {
                stalledSince = now;
                stalledOwner = owner;
                timeouts = 0;
            }
            lastProbe = now;
            if (++timeouts >= 3 && clock.GetElapsedTime(stalledSince, now) >= TimeSpan.FromSeconds(5))
                return CodexProfileCheck.Unresponsive;
        }
        if (warningOwner != 0) return warning;
        return owners.Count == 0 ? CodexProfileCheck.Unknown : CodexProfileCheck.InUse;
    }
}
