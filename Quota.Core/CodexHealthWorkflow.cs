namespace Quota.Core;

public sealed record CodexConnectionPreferences(string Mode, string? Address, string? Executable)
{
    public CodexProxy? Proxy => CodexProxy.Parse(Mode, Address);
}

public sealed record CodexScanReport(CodexConnectionPreferences Preferences, string Home, CodexNetworkCheck[] Network,
    CodexNetworkAudit? Audit, CodexLocalCheck? Local, CodexServerCheck? Server, bool Offline)
{
    public IReadOnlyList<CodexIpv6ProxyIssue> Ipv6Issues { get; init; } = [];
    public CodexProfileCheck Profile { get; init; }
}

[Flags]
public enum CodexRepairOptions { None = 0, Retry = 1, Proxy = 2, Executable = 4 }

public sealed record CodexRepairReview(CodexScanReport Report, CodexConnectionPreferences Recommended, bool CheckedAgain,
    CodexRepairOptions Unverified);

public enum CodexScanCheck { System, Network, Runtime, Account, Workspaces, Profile }
public enum CodexScanState { Waiting, Checking, Passed, Attention, Skipped }
public sealed record CodexScanUpdate(CodexScanCheck Check, CodexScanState State);

public sealed class CodexHealthWorkflow
{
    private readonly Func<CodexProxy, CancellationToken, Task<CodexNetworkCheck[]>> checkNetwork;
    private readonly Func<string, string, string?, CodexProxy, CancellationToken, Task<CodexServerCheck>> checkServer;
    private readonly Func<string?, string?> findCli, findAlternate;
    private readonly Func<string?, CodexNetworkAudit> inspect;
    private readonly Func<CodexProxy, CodexNetworkCheck[], CancellationToken, Task<CodexIpv6ProxyIssue[]>> inspectIpv6;
    private readonly Func<Ipv6RefreshAdapter, Task<Ipv6RefreshResult>> refreshIpv6;
    private readonly Func<CodexProfileCheck> inspectProfile;

    public CodexHealthWorkflow() : this(new CodexProfileDiagnostics()) { }

    public CodexHealthWorkflow(CodexProfileDiagnostics profile) : this(CodexHealth.CheckNetworkAsync, CodexHealth.CheckServerAsync,
        CliLocator.Find, CliLocator.FindAlternative, CodexNetworkAudit.Read, CodexIpv6Proxy.InspectAsync,
        CodexIpv6Proxy.RefreshAsync, profile.Read) { }

    internal CodexHealthWorkflow(Func<CodexProxy, CancellationToken, Task<CodexNetworkCheck[]>> checkNetwork,
        Func<string, string, string?, CodexProxy, CancellationToken, Task<CodexServerCheck>> checkServer,
        Func<string?, string?> findCli, Func<string?, string?> findAlternate, Func<string?, CodexNetworkAudit> inspect,
        Func<CodexProxy, CodexNetworkCheck[], CancellationToken, Task<CodexIpv6ProxyIssue[]>>? inspectIpv6 = null,
        Func<Ipv6RefreshAdapter, Task<Ipv6RefreshResult>>? refreshIpv6 = null, Func<CodexProfileCheck>? inspectProfile = null)
    {
        this.checkNetwork = checkNetwork; this.checkServer = checkServer; this.findCli = findCli; this.findAlternate = findAlternate; this.inspect = inspect;
        this.inspectIpv6 = inspectIpv6 ?? ((_, _, _) => Task.FromResult(Array.Empty<CodexIpv6ProxyIssue>()));
        this.refreshIpv6 = refreshIpv6 ?? (_ => Task.FromResult(new Ipv6RefreshResult(Ipv6RefreshOutcome.Unavailable)));
        this.inspectProfile = inspectProfile ?? (() => CodexProfileCheck.Unknown);
    }

    public async Task<CodexScanReport> ScanAsync(CodexConnectionPreferences preferences, string home, string? folder,
        bool offline, IProgress<CodexScanUpdate>? progress, CancellationToken token)
    {
        void Update(CodexScanCheck check, CodexScanState state) => progress?.Report(new(check, state));
        void Begin(CodexScanCheck check) => Update(check, CodexScanState.Checking);
        void Finish(CodexScanCheck check, bool passed) => Update(check, passed ? CodexScanState.Passed : CodexScanState.Attention);
        async Task<CodexNetworkAudit?> Audit()
        {
            Begin(CodexScanCheck.System);
            CodexNetworkAudit? result;
            try { result = await Task.Run(() => inspect(home), token).WaitAsync(TimeSpan.FromSeconds(8), token).ConfigureAwait(false); }
            catch (TimeoutException) { result = null; }
            Finish(CodexScanCheck.System, result is { HostsOverrides.Count: 0, EnvironmentRead: true, WindowsUserProxy: not null,
                WinHttpStaticProxy: not null } && result.HostsState != NetworkFileState.Unavailable && !result.Environment.Any(item => item.ProcessDiffersFromSaved));
            return result;
        }
        var audit = Audit();
        Begin(CodexScanCheck.Profile);
        var profile = await Task.Run(inspectProfile, token).ConfigureAwait(false);
        if (profile is CodexProfileCheck.Unknown or CodexProfileCheck.InUse) Update(CodexScanCheck.Profile, CodexScanState.Skipped);
        else Finish(CodexScanCheck.Profile, profile == CodexProfileCheck.Ready);
        if (offline) return new(preferences, home, [], await audit.ConfigureAwait(false), null, null, true) { Profile = profile };

        var route = preferences.Proxy;
        Begin(CodexScanCheck.Network);
        Begin(CodexScanCheck.Workspaces);
        var network = Task.Run(async () =>
        {
            var endpoints = route is null ? [] : await checkNetwork(route, token).ConfigureAwait(false);
            var ipv6 = route is null ? [] : await inspectIpv6(route, endpoints, token).ConfigureAwait(false);
            Finish(CodexScanCheck.Network, endpoints.Length > 0 && endpoints.All(item => item.Code == CodexDiagnosticCode.Ok));
            return (endpoints, ipv6);
        }, token);
        var local = CodexHealth.CheckLocalAsync(home, folder, token);
        var server = Task.Run(async () =>
        {
            var cli = findCli(preferences.Executable);
            var files = await local.ConfigureAwait(false);
            Begin(CodexScanCheck.Runtime);
            Begin(CodexScanCheck.Account);
            var reading = await ReadServerAsync(cli, home, files, route, token).ConfigureAwait(false);
            if (reading.Startup == CodexDiagnosticCode.NotChecked) Update(CodexScanCheck.Runtime, CodexScanState.Skipped);
            else Finish(CodexScanCheck.Runtime, WorkingProgram(reading) && (preferences.Executable is null || SamePath(preferences.Executable, cli)));
            if (reading.Account is CodexDiagnosticCode.NotChecked or CodexDiagnosticCode.ApiKey) Update(CodexScanCheck.Account, CodexScanState.Skipped);
            else Finish(CodexScanCheck.Account, reading.Account == CodexDiagnosticCode.Ok);
            Finish(CodexScanCheck.Workspaces, files.Home == CodexDiagnosticCode.Ok && (files.Selected is null ||
                files.Selected.Code == CodexDiagnosticCode.Ok && reading.ProjectConfig == CodexDiagnosticCode.Ok) &&
                (reading.NativeProjects is { Count: > 0 } || files.Catalog is CodexDiagnosticCode.Ok or CodexDiagnosticCode.CatalogMissing or CodexDiagnosticCode.CatalogUnsupported) &&
                (reading.NativeProjects is { Count: > 0 } native ? native : files.Projects).All(path => path.Code is CodexDiagnosticCode.Ok or CodexDiagnosticCode.PathRemote));
            return reading;
        }, token);
        await Task.WhenAll(network, audit, local, server).ConfigureAwait(false);
        var (endpoints, ipv6) = await network.ConfigureAwait(false);
        return new(preferences, home, endpoints, await audit.ConfigureAwait(false),
            await local.ConfigureAwait(false), await server.ConfigureAwait(false), false) { Ipv6Issues = ipv6, Profile = profile };
    }

    public async Task<Ipv6RefreshResult> RefreshIpv6Async(CodexScanReport report, CodexIpv6ProxyIssue issue, CancellationToken token)
    {
        if (report.Offline || report.Preferences.Proxy is not { } route || issue.Adapter is not { } adapter || !report.Ipv6Issues.Contains(issue))
            return new(Ipv6RefreshOutcome.ScanChanged);
        var current = await inspectIpv6(route, report.Network, token).ConfigureAwait(false);
        if (!current.Any(item => item.ProxyHost == issue.ProxyHost && item.Adapter == adapter && issue.Endpoints.All(item.Endpoints.Contains)))
            return new(Ipv6RefreshOutcome.ScanChanged);
        token.ThrowIfCancellationRequested();
        // Do not cancel a lease refresh after it starts: /renew6 must follow /release6.
        return await refreshIpv6(adapter).ConfigureAwait(false);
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
        var options = selected.Proxy?.Mode != CodexProxyMode.Automatic && proxyFailure && report.Ipv6Issues.Count == 0
            ? CodexRepairOptions.Proxy : CodexRepairOptions.None;
        if (selected.Executable is not null &&
            (!SamePath(selected.Executable, server.Executable) || server.Startup is CodexDiagnosticCode.Unclassified or
                CodexDiagnosticCode.CliMissing or CodexDiagnosticCode.Unsupported or CodexDiagnosticCode.Timeout))
            options |= CodexRepairOptions.Executable;
        if (report.Network.Any(endpoint => IsTransient(endpoint.Code) && !report.Ipv6Issues.Any(issue => issue.Endpoints.Contains(endpoint.Host))) ||
            report.Ipv6Issues.Count == 0 && (IsTransient(server.Account) || server.Account == CodexDiagnosticCode.WorkspaceRouting || IsTransient(server.Startup)) ||
            report.Local.Catalog == CodexDiagnosticCode.CatalogBusy)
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
