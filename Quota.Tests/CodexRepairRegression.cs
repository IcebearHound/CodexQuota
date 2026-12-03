using System.Text.Json;
using Quota.Core;
using static Quota.Core.CodexDiagnosticCode;

internal static class CodexRepairRegression
{
    private static readonly CodexNetworkAudit CleanAudit = new(new(false, false, false, false), false, NetworkFileState.Read,
        null, [], true, [], NetworkFileState.Missing, []);

    internal static async Task Connection(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "repair-flow")).FullName;
        var stale = Path.Combine(folder, "stale.exe");
        var verified = Path.Combine(folder, "current.exe");
        var preferences = new CodexConnectionPreferences("manual", "http://127.0.0.1:7890", stale);
        int probes = 0, saves = 0;
        var workflow = new CodexHealthWorkflow((proxy, _) =>
            {
                probes++;
                return Task.FromResult(new[] { new CodexNetworkCheck("chatgpt.com", proxy.Mode == CodexProxyMode.Manual ? ProxyAuthentication : Ok) });
            },
            (cli, _, _, proxy, _) => Task.FromResult(new CodexServerCheck(cli, Ok, Ok, proxy.Mode == CodexProxyMode.Manual ? WorkspaceRouting : Ok, NotChecked)),
            _ => verified, _ => null, _ => CleanAudit);
        var offline = await workflow.ScanAsync(preferences, folder, null, true, null, default);
        Check(offline.Offline && offline.Server is null && probes == 0);
        var before = await workflow.ScanAsync(preferences, folder, null, false, null, default);
        Check(CodexHealthWorkflow.Options(before).HasFlag(CodexRepairOptions.Proxy | CodexRepairOptions.Executable));
        var candidate = await workflow.ReviewRepairsAsync(before, default);
        Check(candidate.Recommended == new CodexConnectionPreferences("automatic", null, verified) && saves == 0);
        Check(candidate.Report.Server?.Account == Ok && candidate.Unverified == CodexRepairOptions.None);
        var recheck = await workflow.ScanAsync(candidate.Recommended, folder, null, false, null, default);
        if (CodexHealthWorkflow.VerifiesChange(before, recheck)) saves++;
        Check(saves == 1 && probes == 3 && CodexHealthWorkflow.Options(recheck) == CodexRepairOptions.None);
        Check(!CodexHealthWorkflow.VerifiesChange(before, recheck with { Network = [new("chatgpt.com", ProxyTunnel)] }));
        Check(!CodexHealthWorkflow.VerifiesChange(before, recheck with { Server = recheck.Server! with { Executable = stale } }));

        // An executable that starts but cannot load configuration does not become the saved replacement.
        var brokenConfig = new CodexHealthWorkflow((_, _) => Task.FromResult(new[] { new CodexNetworkCheck("chatgpt.com", Ok) }),
            (cli, _, _, _, _) => Task.FromResult(new CodexServerCheck(cli, Ok, ConfigInvalid, Ok, NotChecked)),
            _ => verified, _ => null, _ => CleanAudit);
        var bad = await brokenConfig.ScanAsync(preferences, folder, null, false, null, default);
        Check((await brokenConfig.ReviewRepairsAsync(bad, default)).Recommended == preferences);
    }

    internal static async Task RefuseUnsafeRoute(string root)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "repair-proxy")).FullName;
        var current = new CodexConnectionPreferences("manual", "http://127.0.0.1:9000", null);
        var calls = 0;
        var issue = Blocked;
        var autoAccount = SignedOut;
        var flow = new CodexHealthWorkflow((proxy, _) =>
            {
                if (proxy.Mode == CodexProxyMode.Automatic) calls++;
                return Task.FromResult(new[] { new CodexNetworkCheck("auth.openai.com", proxy.Mode == CodexProxyMode.Manual ? issue : Ok) });
            },
            (cli, _, _, proxy, _) => Task.FromResult(new CodexServerCheck(cli, Ok, Ok, proxy.Mode == CodexProxyMode.Automatic ? autoAccount : Ok, NotChecked)),
            _ => Path.Combine(home, "codex.exe"), _ => null, _ => CleanAudit);
        var scan = await flow.ScanAsync(current, home, null, false, null, default);
        Check((await flow.ReviewRepairsAsync(scan, default)).Recommended == current && calls == 0);
        issue = Tls;
        scan = await flow.ScanAsync(current, home, null, false, null, default);
        Check((await flow.ReviewRepairsAsync(scan, default)).Recommended == current && calls == 0);
        issue = ProxyDns;
        scan = await flow.ScanAsync(current, home, null, false, null, default);
        Check((await flow.ReviewRepairsAsync(scan, default)).Recommended == current && calls == 1, "Public HTTPS alone does not prove the same account works.");
        autoAccount = Ok;
        var success = await flow.ReviewRepairsAsync(scan, default);
        Check(success.Recommended.Mode == "automatic" && calls == 2);
        var routing = scan with { Network = [new("auth.openai.com", Ok)], Server = scan.Server! with { Account = WorkspaceRouting } };
        Check((await flow.ReviewRepairsAsync(routing, default)).Recommended.Mode == "automatic" && calls == 3,
            "A reachable public endpoint does not rule out a workspace-specific routing failure.");
        var tlsWithRouting = routing with { Network = [new("auth.openai.com", Tls)] };
        Check(!CodexHealthWorkflow.Options(tlsWithRouting).HasFlag(CodexRepairOptions.Proxy), "A routing error does not override a TLS check.");
    }

    internal static async Task Project(string root)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "repair-project")).FullName;
        var old = Path.Combine(home, "old");
        var replacement = Directory.CreateDirectory(Path.Combine(home, "replacement")).FullName;
        var extra = Directory.CreateDirectory(Path.Combine(home, "other")).FullName;
        var state = old;
        var writes = 0;
        bool desktop = false, multi = false, duplicate = false, writeTimesOut = false, race = false;
        Task<JsonElement> Reply(string method, object parameters, CancellationToken token)
        {
            JsonElement J(object value) => JsonSerializer.SerializeToElement(value);
            object Project(string id, params string[] paths) => new { id, roots = paths.Select(path => new { path }), name = "Original name" };
            var input = J(parameters);
            switch (method)
            {
                case "project/list":
                    return Task.FromResult(J(new { data = new[] { Project("target", multi ? [old, extra] : [old]), Project("other", duplicate ? replacement : extra) } }));
                case "config/read":
                    Check(input.Str("cwd") == replacement);
                    if (race) state = extra;
                    return Task.FromResult(J(new { config = new { } }));
                case "project/read": return Task.FromResult(J(new { project = Project("target", state) }));
                case "project/update":
                    Check(input.Str("projectId") == "target" && input.EnumerateObject().Count() == 2);
                    state = input.GetProperty("roots")[0].Str("path")!;
                    writes++;
                    if (writeTimesOut) throw new CodexException("timed out after writing", true);
                    return Task.FromResult(J(new { }));
                default: throw new Exception("Unexpected request: " + method);
            }
        }
        Task<CodexProjectRepairResult> Relink() => CodexProjectRepair.RelinkAsync(Reply, () => desktop, old, replacement, default);
        desktop = true;
        Check(await Relink() == CodexProjectRepairResult.DesktopRunning);
        desktop = false; multi = true;
        Check(await Relink() == CodexProjectRepairResult.Conflict);
        multi = false; duplicate = true;
        Check(await Relink() == CodexProjectRepairResult.Conflict);
        duplicate = false; race = true;
        Check(await Relink() == CodexProjectRepairResult.Conflict && writes == 0);
        state = old; race = false; writeTimesOut = true;
        Check(await Relink() == CodexProjectRepairResult.Repaired && state == replacement && writes == 1);
        Check(Directory.Exists(replacement) && !Directory.Exists(old));
    }

    private static void Check(bool condition, string? message = null)
    { if (!condition) throw new InvalidOperationException(message ?? "Repair assertion failed."); }
}
