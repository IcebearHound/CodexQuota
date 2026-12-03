using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Quota.Core;

public enum SidebarGroupSyncResult { Unchanged, Applied, Unavailable, DesktopRunning, Failed }

public static class CodexSidebarGroupSync
{
    internal const string DatabaseName = ".codex-global-state.sqlite";
    private const string SidebarKey = "sidebar-custom-sections-v3";
    private const string ProjectPrefix = "codex:project:";

    public static async Task<SidebarGroupSyncResult> ApplyAsync(string home, string sourceAccount, string targetAccount,
        bool waitForDesktopExit, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || sourceAccount == targetAccount || !File.Exists(Path.Combine(home, DatabaseName)))
            return SidebarGroupSyncResult.Unchanged;
        try
        {
            if (waitForDesktopExit)
            {
                var processes = Process.GetProcessesByName("ChatGPT");
                try
                {
                    await Task.WhenAll(processes.Where(IsCodexDesktop).Select(process => process.WaitForExitAsync(cancellationToken))).ConfigureAwait(false);
                }
                finally { foreach (var process in processes) process.Dispose(); }
            }
            return await Task.Run(() => ApplyToDatabase(home, sourceAccount, targetAccount,
                    () => cancellationToken.IsCancellationRequested || DesktopIsRunning()),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            return SidebarGroupSyncResult.Failed;
        }
    }

    internal static bool DesktopIsRunning()
    {
        // The current Windows desktop (including its helper processes) is ChatGPT.exe.
        // Its global-state store is cached in memory. Never write while it is open.
        var processes = Process.GetProcessesByName("ChatGPT");
        try { return processes.Any(IsCodexDesktop); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private static bool IsCodexDesktop(Process process)
    {
        try
        {
            return !process.HasExited && (process.MainModule?.FileName is not { } path || CodexDesktopRestart.IsDesktopExecutable(path));
        }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return true; } // An unreadable candidate may still own the store.
    }

    internal static SidebarGroupSyncResult ApplyToDatabase(string home, string sourceAccount, string targetAccount, Func<bool> desktopIsRunning)
    {
        if (sourceAccount == targetAccount) return SidebarGroupSyncResult.Unchanged;
        if (desktopIsRunning()) return SidebarGroupSyncResult.DesktopRunning;
        using var database = new CodexLocalDatabase(Path.Combine(home, DatabaseName), readOnly: false);
        if (database.Read("SELECT name, type FROM sqlite_master WHERE name = 'settings' AND type = 'table'").Count == 0) return SidebarGroupSyncResult.Unavailable;
        database.Execute("BEGIN IMMEDIATE");
        var committed = false;
        try
        {
            var rows = database.Read(
                "SELECT scope, value FROM settings WHERE key = ? AND scope LIKE 'electron-owner-atoms:%'", SidebarKey)
                .Select(row => (Scope: row.Key, State: JsonNode.Parse(row.Value) as JsonObject)).ToArray();
            var from = rows.Where(row => row.State?[sourceAccount] is JsonObject).ToArray();
            var to = rows.Where(row => row.State?[targetAccount] is JsonObject).ToArray();
            if (from.Length != 1 || to.Length != 1) return SidebarGroupSyncResult.Unavailable;

            var catalog = database.Read("SELECT scope, value FROM settings WHERE scope = 'global' AND key = ?", "local-projects");
            if (catalog.Count != 1 || JsonNode.Parse(catalog[0].Value) is not JsonObject projects) return SidebarGroupSyncResult.Unavailable;
            var localKeys = projects.Where(entry => entry.Value is JsonObject { } project
                    && GetString(project["id"]) == entry.Key && project["rootPaths"] is JsonArray { Count: > 0 })
                .Select(entry => ProjectPrefix + entry.Key).ToHashSet(StringComparer.Ordinal);
            var pins = database.Read("SELECT scope, value FROM settings WHERE scope = 'global' AND key = ?", "pinned-project-ids");
            if (pins.Count > 0)
            {
                if (JsonNode.Parse(pins[0].Value) is not JsonArray pinnedProjects) return SidebarGroupSyncResult.Unavailable;
                foreach (var id in pinnedProjects.Select(GetString).OfType<string>()) localKeys.Remove(ProjectPrefix + id);
            }

            var source = (JsonObject)from[0].State![sourceAccount]!;
            var destination = (JsonObject)to[0].State![targetAccount]!;
            var changed = FillMissing(source, destination, localKeys);
            if (changed is null) return SidebarGroupSyncResult.Unavailable;
            if (!changed.Value) return SidebarGroupSyncResult.Unchanged;
            if (desktopIsRunning()) return SidebarGroupSyncResult.DesktopRunning;

            database.Execute("UPDATE settings SET value = ? WHERE scope = ? AND key = ?",
                to[0].State!.ToJsonString(), to[0].Scope, SidebarKey);
            database.Execute("COMMIT");
            committed = true;
            return SidebarGroupSyncResult.Applied;
        }
        finally { if (!committed) database.Execute("ROLLBACK"); }
    }

    private static bool? FillMissing(JsonObject source, JsonObject target, HashSet<string> localKeys)
    {
        if (source["sections"] is not JsonArray sourceSections || target["sections"] is not JsonArray targetSections
            || target["sectionOrder"] is not JsonArray targetOrder) return null;
        if (!ValidSections(sourceSections) || !ValidSections(targetSections)) return null;

        var assigned = targetSections.Cast<JsonObject>().SelectMany(section => (JsonArray)section["itemKeys"]!)
            .Select(GetString).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var changed = false;
        foreach (var section in sourceSections.Cast<JsonObject>())
        {
            var additions = ((JsonArray)section["itemKeys"]!).Select(GetString).OfType<string>()
                .Where(key => localKeys.Contains(key) && !assigned.Contains(key)).Distinct(StringComparer.Ordinal).ToArray();
            if (additions.Length == 0) continue;

            var name = GetString(section["name"])!;
            var hostId = LocalSectionId(section);
            var matches = hostId is null ? [] : targetSections.Cast<JsonObject>().Where(candidate => LocalSectionId(candidate) == hostId).ToArray();
            if (matches.Length == 0)
                matches = targetSections.Cast<JsonObject>().Where(candidate => GetString(candidate["name"]) == name).ToArray();
            if (matches.Length > 1) continue; // An ambiguous label is not enough to pick a destination.
            var destination = matches.SingleOrDefault();
            if (destination is null)
            {
                var id = Guid.NewGuid().ToString("D");
                destination = new JsonObject { ["id"] = id, ["name"] = name, ["itemKeys"] = new JsonArray(), ["appearance"] = null };
                if (hostId is not null) destination["hostSectionIds"] = new JsonObject { ["local"] = hostId };
                targetSections.Add(destination);
                targetOrder.Add("custom:" + id);
            }
            var items = (JsonArray)destination["itemKeys"]!;
            foreach (var key in additions) { items.Add(key); assigned.Add(key); }
            changed = true;
        }
        return changed;
    }

    private static bool ValidSections(JsonArray sections) => sections.All(item => item is JsonObject section
        && GetString(section["id"]) is { Length: > 0 } && GetString(section["name"]) is { Length: > 0 } && section["itemKeys"] is JsonArray);

    private static string? LocalSectionId(JsonObject section) =>
        section["hostSectionIds"] is JsonObject hosts ? GetString(hosts["local"]) : null;

    private static string? GetString(JsonNode? value) =>
        value is JsonValue node && node.TryGetValue<string>(out var text) ? text : null;
}
