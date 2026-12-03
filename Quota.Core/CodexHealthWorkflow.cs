namespace Quota.Core;

public sealed record CodexConnectionPreferences(string Mode, string? Address, string? Executable)
{
    public CodexProxy? Proxy => CodexProxy.Parse(Mode, Address);
}

public sealed record CodexScanReport(CodexConnectionPreferences Preferences, string Home, CodexNetworkCheck[] Network,
    CodexNetworkAudit? Audit, CodexLocalCheck? Local, CodexServerCheck? Server, bool Offline);

[Flags]
public enum CodexRepairOptions { None = 0, Retry = 1, Proxy = 2, Executable = 4 }

public sealed record CodexRepairReview(CodexScanReport Report, CodexConnectionPreferences Recommended, bool CheckedAgain,
    CodexRepairOptions Unverified);

public sealed class CodexHealthWorkflow
{
    private readonly Func<CodexProxy, CancellationToken, Task<CodexNetworkCheck[]>> checkNetwork;
    private readonly Func<string, string, string?, CodexProxy, CancellationToken, Task<CodexServerCheck>> checkServer;
    private readonly Func<string?, string?> findCli, findAlternate;
    private readonly Func<string?, CodexNetworkAudit> inspect;

    public CodexHealthWorkflow() : this(CodexHealth.CheckNetworkAsync, CodexHealth.CheckServerAsync, CliLocator.Find,
        CliLocator.FindAlternative, CodexNetworkAudit.Read) { }

    internal CodexHealthWorkflow(Func<CodexProxy, CancellationToken, Task<CodexNetworkCheck[]>> checkNetwork,
        Func<string, string, string?, CodexProxy, CancellationToken, Task<CodexServerCheck>> checkServer,
        Func<string?, string?> findCli, Func<string?, string?> findAlternate, Func<string?, CodexNetworkAudit> inspect)
    {
        this.checkNetwork = checkNetwork; this.checkServer = checkServer; this.findCli = findCli; this.findAlternate = findAlternate; this.inspect = inspect;
    }

    public async Task<CodexScanReport> ScanAsync(CodexConnectionPreferences preferences, string home, string? folder,
        bool offline, IProgress<int>? progress, CancellationToken token)
    {
        int done = 0;
        async Task<T> Track<T>(Task<T> work)
        {
            var result = await work.ConfigureAwait(false);
            progress?.Report(Interlocked.Increment(ref done));
            return result;
        }
        async Task<CodexNetworkAudit?> Audit()
        {
            try { return await Task.Run(() => inspect(home), token).WaitAsync(TimeSpan.FromSeconds(8), token).ConfigureAwait(false); }
            catch (TimeoutException) { return null; }
        }
        var audit = Track(Audit());
        if (offline) return new(preferences, home, [], await audit.ConfigureAwait(false), null, null, true);

        var route = preferences.Proxy;
        var network = Track(route is null ? Task.FromResult(Array.Empty<CodexNetworkCheck>()) : Task.Run(() => checkNetwork(route, token), token));
        var local = Track(CodexHealth.CheckLocalAsync(home, folder, token));
        var server = Track(Task.Run(async () =>
        {
            var files = await local.ConfigureAwait(false);
            var cli = findCli(preferences.Executable);
            return await ReadServerAsync(cli, home, files, route, token).ConfigureAwait(false);
        }, token));
        await Task.WhenAll(network, audit, local, server).ConfigureAwait(false);
        return new(preferences, home, await network.ConfigureAwait(false), await audit.ConfigureAwait(false),
            await local.ConfigureAwait(false), await server.ConfigureAwait(false), false);
    }

    public static CodexRepairOptions Options(CodexScanReport report)
    {
        if (report.Offline || report.Local is not { Home: CodexDiagnosticCode.Ok } || report.Server is not { } server)
            return CodexRepairOptions.None;
        var selected = report.Preferences;
        var proxyFailure = selected.Proxy is null || report.Network.Any(endpoint => IsProxyFailure(endpoint.Code)) ||
            IsProxyFailure(server.Account) ||
            server.Account == CodexDiagnosticCode.WorkspaceRouting && report.Network.Length > 0 && report.Network.All(endpoint => endpoint.Code == CodexDiagnosticCode.Ok) ||
            server.Startup is CodexDiagnosticCode.DotEnvProxyConflict or CodexDiagnosticCode.InvalidProxy;
        var options = selected.Proxy?.Mode != CodexProxyMode.Automatic && proxyFailure
            ? CodexRepairOptions.Proxy : CodexRepairOptions.None;
        if (selected.Executable is not null &&
            (!SamePath(selected.Executable, server.Executable) || server.Startup is CodexDiagnosticCode.Unclassified or
                CodexDiagnosticCode.CliMissing or CodexDiagnosticCode.Unsupported or CodexDiagnosticCode.Timeout))
            options |= CodexRepairOptions.Executable;
        if (report.Network.Any(endpoint => IsTransient(endpoint.Code)) ||
            IsTransient(server.Account) || server.Account == CodexDiagnosticCode.WorkspaceRouting ||
            IsTransient(server.Startup) || report.Local.Catalog == CodexDiagnosticCode.CatalogBusy)
            options |= CodexRepairOptions.Retry;
        return options;
    }

    public async Task<CodexRepairReview> ReviewRepairsAsync(CodexScanReport report, CancellationToken token)
    {
        var options = Options(report);
        var previous = report.Preferences;
        if (options == CodexRepairOptions.None) return new(report, previous, false, options);
        var local = report.Local!;
        var oldServer = report.Server!;
        var route = previous.Proxy;
        var target = previous;
        var results = report;
        var unresolved = options & ~CodexRepairOptions.Retry;
        var alternate = options.HasFlag(CodexRepairOptions.Executable)
            ? !SamePath(previous.Executable, oldServer.Executable) && oldServer.Executable is not null
                ? oldServer.Executable
                : await Task.Run(() => findAlternate(oldServer.Executable), token).ConfigureAwait(false)
            : null;
        var cli = oldServer.Executable;

        if (options.HasFlag(CodexRepairOptions.Proxy))
        {
            var automatic = CodexProxy.Automatic;
            var links = await Task.Run(() => checkNetwork(automatic, token), token).ConfigureAwait(false);
            if (links.Length > 0 && links.All(endpoint => endpoint.Code == CodexDiagnosticCode.Ok))
            {
                var reading = await ReadServerAsync(alternate ?? cli, report.Home, local, automatic, token).ConfigureAwait(false);
                var usedAlternate = alternate is not null;
                if (!VerifiedRoute(reading, oldServer) && usedAlternate && !SamePath(alternate, cli))
                {
                    reading = await ReadServerAsync(cli, report.Home, local, automatic, token).ConfigureAwait(false);
                    usedAlternate = false;
                }
                if (VerifiedRoute(reading, oldServer))
                {
                    route = automatic;
                    target = previous with { Mode = "automatic", Address = null, Executable = usedAlternate ? alternate : previous.Executable };
                    results = results with { Network = links, Server = reading };
                    unresolved &= ~CodexRepairOptions.Proxy;
                    if (usedAlternate) unresolved &= ~CodexRepairOptions.Executable;
                }
            }
        }
        if (unresolved.HasFlag(CodexRepairOptions.Executable) && alternate is not null && route is not null)
        {
            var candidate = await ReadServerAsync(alternate, report.Home, local, route, token).ConfigureAwait(false);
            if (WorkingProgram(candidate) && (oldServer.Account != CodexDiagnosticCode.Ok || candidate.Account == CodexDiagnosticCode.Ok))
            {
                target = target with { Executable = alternate };
                results = results with { Server = candidate };
                unresolved &= ~CodexRepairOptions.Executable;
            }
        }
        if (options.HasFlag(CodexRepairOptions.Retry) && target == previous)
        {
            var refreshed = await ScanAsync(previous, report.Home, local.Selected?.Path, offline: false, null, token).ConfigureAwait(false);
            return new(refreshed, target, true, unresolved);
        }
        return new(results, target, false, unresolved);
    }

    private Task<CodexServerCheck> ReadServerAsync(string? cli, string home, CodexLocalCheck local, CodexProxy? route, CancellationToken token)
    {
        if (cli is not null && route is not null && local.Home == CodexDiagnosticCode.Ok)
            return checkServer(cli, home, local.Selected is { Code: CodexDiagnosticCode.Ok } selected ? selected.Path : null, route, token);
        var startup = cli is null ? CodexDiagnosticCode.CliMissing : route is null ? CodexDiagnosticCode.InvalidProxy : CodexDiagnosticCode.NotChecked;
        return Task.FromResult(new CodexServerCheck(cli, startup, CodexDiagnosticCode.NotChecked, CodexDiagnosticCode.NotChecked, CodexDiagnosticCode.NotChecked));
    }

    private static bool WorkingProgram(CodexServerCheck check) => check is { Startup: CodexDiagnosticCode.Ok, Config: CodexDiagnosticCode.Ok };

    public static bool VerifiesChange(CodexScanReport before, CodexScanReport after)
    {
        if (after.Server is not { } server || before.Server is not { } previous || !WorkingProgram(server)) return false;
        if (!SamePath(before.Preferences.Executable, after.Preferences.Executable) && !SamePath(server.Executable, after.Preferences.Executable)) return false;
        var proxyChanged = before.Preferences.Proxy != after.Preferences.Proxy;
        return proxyChanged
            ? VerifiedRoute(server, previous) && after.Network.Length > 0 && after.Network.All(endpoint => endpoint.Code == CodexDiagnosticCode.Ok)
            : previous.Account != CodexDiagnosticCode.Ok || server.Account == CodexDiagnosticCode.Ok;
    }

    private static bool VerifiedRoute(CodexServerCheck check, CodexServerCheck previous) => WorkingProgram(check) &&
        (check.Account == CodexDiagnosticCode.Ok || (check.Account is CodexDiagnosticCode.SignedOut or CodexDiagnosticCode.ApiKey
            && previous.Account is CodexDiagnosticCode.NotChecked or CodexDiagnosticCode.SignedOut or CodexDiagnosticCode.ApiKey));

    private static bool IsProxyFailure(CodexDiagnosticCode code) => code is CodexDiagnosticCode.Dns or CodexDiagnosticCode.ProxyDns
        or CodexDiagnosticCode.ProxyAuthentication or CodexDiagnosticCode.ProxyTunnel or CodexDiagnosticCode.ConnectionRefused
        or CodexDiagnosticCode.Network or CodexDiagnosticCode.Timeout or CodexDiagnosticCode.DotEnvProxyConflict or CodexDiagnosticCode.InvalidProxy;
    private static bool IsTransient(CodexDiagnosticCode code) => code is CodexDiagnosticCode.Network or CodexDiagnosticCode.Timeout
        or CodexDiagnosticCode.ServiceUnavailable or CodexDiagnosticCode.ConnectionRefused or CodexDiagnosticCode.Dns;
    internal static bool SamePath(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
