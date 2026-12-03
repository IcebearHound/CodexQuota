using System.Text.Json;

namespace Quota.Core;

public enum CodexProjectRepairResult { Repaired, DesktopRunning, FolderChanged, Unsupported, NoMatch, Conflict, ConfigFailed, NotVerified }

public static class CodexProjectRepair
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);

    public static async Task<CodexProjectRepairResult> RelinkAsync(string cli, string home, CodexProxy proxy, string oldFolder,
        string newFolder, CancellationToken token)
    {
        if (CodexSidebarGroupSync.DesktopIsRunning()) return CodexProjectRepairResult.DesktopRunning;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            await using var client = new CodexClient(cli, null, null, false, proxy, diagnoseStartup: true, codexHome: home);
            await client.InitializeAsync(deadline.Token, experimentalApi: true).ConfigureAwait(false);
            return await RelinkAsync((method, args, ct) => client.RequestAsync(method, args, ct, Deadline),
                CodexSidebarGroupSync.DesktopIsRunning, oldFolder, newFolder, deadline.Token).ConfigureAwait(false);
        }
        catch (CodexException e) when (e.Diagnostic == CodexDiagnosticCode.Unsupported) { return CodexProjectRepairResult.Unsupported; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return CodexProjectRepairResult.NotVerified; }
        catch (Exception e) when (e is CodexException or IOException or UnauthorizedAccessException or JsonException) { return CodexProjectRepairResult.NotVerified; }
    }

    internal static async Task<CodexProjectRepairResult> RelinkAsync(Func<string, object, CancellationToken, Task<JsonElement>> request,
        Func<bool> desktopIsRunning, string oldFolder, string newFolder, CancellationToken token)
    {
        if (desktopIsRunning()) return CodexProjectRepairResult.DesktopRunning;
        if (CodexHealth.CheckFolder(oldFolder) != CodexDiagnosticCode.PathMissing || CodexHealth.CheckFolder(newFolder) != CodexDiagnosticCode.Ok)
            return CodexProjectRepairResult.FolderChanged;

        var listing = await request("project/list", new { limit = 100 }, token).ConfigureAwait(false);
        if (listing.ValueKind != JsonValueKind.Object || !listing.TryGetProperty("data", out var projects) ||
            projects.ValueKind != JsonValueKind.Array) return CodexProjectRepairResult.Unsupported;
        if (listing.Str("nextCursor") is not null) return CodexProjectRepairResult.Conflict; // Uniqueness would be unknown.
        var found = new List<string>();
        foreach (var project in projects.EnumerateArray())
        {
            if (!TryReadRoots(project, out var roots)) return CodexProjectRepairResult.Unsupported;
            if (roots.Any(root => SameFolder(root, newFolder))) return CodexProjectRepairResult.Conflict;
            if (!roots.Any(root => SameFolder(root, oldFolder))) continue;
            if (roots.Length != 1 || project.Str("id") is not { Length: > 0 } id) return CodexProjectRepairResult.Conflict;
            found.Add(id);
        }
        if (found.Count == 0) return CodexProjectRepairResult.NoMatch;
        if (found.Count != 1) return CodexProjectRepairResult.Conflict;
        var projectId = found[0];

        JsonElement config;
        try { config = await request("config/read", new { cwd = newFolder, includeLayers = false }, token).ConfigureAwait(false); }
        catch (CodexException e) when (e.Diagnostic == CodexDiagnosticCode.ConfigInvalid) { return CodexProjectRepairResult.ConfigFailed; }
        if (config.ValueKind != JsonValueKind.Object || !config.TryGetProperty("config", out var resolved) || resolved.ValueKind != JsonValueKind.Object)
            return CodexProjectRepairResult.ConfigFailed;
        async Task<bool> ReadsAs(string path)
        {
            var response = await request("project/read", new { projectId }, token).ConfigureAwait(false);
            return response.ValueKind == JsonValueKind.Object && response.TryGetProperty("project", out var project)
                && project.Str("id") == projectId && TryReadRoots(project, out var roots) && roots.Length == 1 && SameFolder(roots[0], path);
        }
        if (!await ReadsAs(oldFolder).ConfigureAwait(false)) return CodexProjectRepairResult.Conflict;
        if (desktopIsRunning()) return CodexProjectRepairResult.DesktopRunning;
        if (CodexHealth.CheckFolder(oldFolder) != CodexDiagnosticCode.PathMissing || CodexHealth.CheckFolder(newFolder) != CodexDiagnosticCode.Ok)
            return CodexProjectRepairResult.FolderChanged;
        token.ThrowIfCancellationRequested();
        // Only the roots field changes. Do not edit Electron's SQLite/JSON, move files, or rewrite chat cwd/history.
        try { await request("project/update", new { projectId, roots = new[] { new { path = newFolder } } }, token).ConfigureAwait(false); }
        catch (CodexException e) when (e.Diagnostic != CodexDiagnosticCode.Unsupported && !token.IsCancellationRequested)
        {
            // An RPC may time out after committing. Read back rather than blindly writing it again.
        }
        return await ReadsAs(newFolder).ConfigureAwait(false) ? CodexProjectRepairResult.Repaired : CodexProjectRepairResult.NotVerified;
    }

    internal static bool TryReadRoots(JsonElement project, out string[] roots)
    {
        roots = [];
        if (project.ValueKind != JsonValueKind.Object || !project.TryGetProperty("roots", out var values) || values.ValueKind != JsonValueKind.Array)
            return false;
        roots = values.EnumerateArray().Select(value => value.Str("path")).OfType<string>().ToArray();
        return roots.Length == values.GetArrayLength();
    }

    private static bool SameFolder(string left, string right) =>
        string.Equals(left.TrimEnd('\u005c', '/'), right.TrimEnd('\u005c', '/'), StringComparison.OrdinalIgnoreCase);
}
