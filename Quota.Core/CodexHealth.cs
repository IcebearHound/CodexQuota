using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Quota.Core;

public enum CodexDiagnosticCode
{
    Unclassified, Ok, NotChecked, InvalidProxy, DotEnvProxyConflict, Dns, ProxyDns, ProxyAuthentication, ProxyTunnel, ConnectionRefused, Network,
    Tls, Timeout, Blocked, RateLimited, ServiceUnavailable, UnexpectedHttp, CliMissing, Unsupported, ConfigInvalid,
    SignedOut, ApiKey, WorkspaceRouting, AccountMismatch, PathInvalid, PathMissing, PathNotDirectory, PathDenied, PathUnavailable, PathRemote,
    CatalogMissing, CatalogUnsupported, CatalogBusy, CatalogInvalid
}

public sealed record CodexNetworkCheck(string Host, CodexDiagnosticCode Code, int? Status = null);
public sealed record CodexFolderCheck(string Path, CodexDiagnosticCode Code);
public sealed record CodexLocalCheck(CodexDiagnosticCode Home, CodexDiagnosticCode Catalog, CodexFolderCheck? Selected,
    IReadOnlyList<CodexFolderCheck> Projects, bool MoreProjects = false);
public sealed record CodexServerCheck(string? Executable, CodexDiagnosticCode Startup, CodexDiagnosticCode Config,
    CodexDiagnosticCode Account, CodexDiagnosticCode ProjectConfig)
{
    public IReadOnlyList<CodexFolderCheck>? NativeProjects { get; init; }
    public bool MoreNativeProjects { get; init; }
}

public static class CodexHealth
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private const int ProjectLimit = 40;
    private static readonly Uri LoginProbe = new("https://auth.openai.com/.well-known/openid-configuration");
    private static readonly Uri QuotaProbe = new("https://chatgpt.com/backend-api/wham/usage");
    internal static Uri ProbeUri(string host) => host == LoginProbe.Host ? LoginProbe : QuotaProbe;

    public static async Task<CodexNetworkCheck[]> CheckNetworkAsync(CodexProxy proxy, CancellationToken token)
    {
        using var client = new HttpClient(proxy.CreateProbeHandler());
        return await Task.WhenAll(
            ProbeAsync(client, LoginProbe, proxy.Mode, false, Deadline, token),
            ProbeAsync(client, QuotaProbe, proxy.Mode, true, Deadline, token)).ConfigureAwait(false);
    }

    internal static async Task<CodexNetworkCheck> ProbeAsync(HttpClient client, Uri endpoint, CodexProxyMode mode, bool expectsAuth, TimeSpan timeout, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var code = status switch
            {
                >= 200 and < 300 => CodexDiagnosticCode.Ok,
                401 when expectsAuth => CodexDiagnosticCode.Ok,
                407 => CodexDiagnosticCode.ProxyAuthentication,
                403 or 451 => CodexDiagnosticCode.Blocked,
                429 => CodexDiagnosticCode.RateLimited,
                >= 500 => CodexDiagnosticCode.ServiceUnavailable,
                _ => CodexDiagnosticCode.UnexpectedHttp
            };
            return new(endpoint.Host, code, status);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(endpoint.Host, CodexDiagnosticCode.Timeout); }
        catch (HttpRequestException error)
        {
            var socket = error.GetBaseException() as SocketException;
            var code = error switch
            {
                { StatusCode: HttpStatusCode.ProxyAuthenticationRequired } => CodexDiagnosticCode.ProxyAuthentication,
                { HttpRequestError: HttpRequestError.ProxyTunnelError } when IsProxyAuth(error.Message) => CodexDiagnosticCode.ProxyAuthentication,
                { HttpRequestError: HttpRequestError.ProxyTunnelError } => CodexDiagnosticCode.ProxyTunnel,
                { HttpRequestError: HttpRequestError.NameResolutionError } =>
                    mode == CodexProxyMode.Manual ? CodexDiagnosticCode.ProxyDns : CodexDiagnosticCode.Dns,
                { HttpRequestError: HttpRequestError.SecureConnectionError } => CodexDiagnosticCode.Tls,
                _ when socket?.SocketErrorCode == SocketError.ConnectionRefused => CodexDiagnosticCode.ConnectionRefused,
                _ => CodexDiagnosticCode.Network
            };
            return new(endpoint.Host, code, (int?)error.StatusCode);
        }
    }

    public static async Task<CodexLocalCheck> CheckLocalAsync(string home, string? selected, CancellationToken token)
    {
        var homeCheck = WithFileDeadlineAsync(_ => CheckFolder(home), CodexDiagnosticCode.Timeout, token);
        var selectedCheck = selected is null ? Task.FromResult<CodexFolderCheck?>(null)
            : WithFileDeadlineAsync<CodexFolderCheck?>(_ => new(selected, CheckFolder(selected)), new(selected, CodexDiagnosticCode.Timeout), token);
        var homeCode = await homeCheck.ConfigureAwait(false);
        var (catalog, roots, hasMore) = homeCode == CodexDiagnosticCode.Ok
            ? await WithFileDeadlineAsync(ct => CheckProjects(home, ct), (CodexDiagnosticCode.Timeout, [], false), token).ConfigureAwait(false)
            : (CodexDiagnosticCode.NotChecked, Array.Empty<CodexFolderCheck>(), false);
        return new(homeCode, catalog, await selectedCheck.ConfigureAwait(false), roots, hasMore);
    }

    private static async Task<T> WithFileDeadlineAsync<T>(Func<CancellationToken, T> run, T timeout, CancellationToken token)
    {
        // Windows path enumeration can block on a disconnected drive. Return to the UI even then,
        // and stop examining further roots as soon as the outstanding OS call completes.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Deadline);
        var stop = deadline.Token;
        try { return await Task.Run(() => run(stop), stop).WaitAsync(stop).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return timeout; }
    }

    private static (CodexDiagnosticCode, CodexFolderCheck[], bool) CheckProjects(string home, CancellationToken token)
    {
        var (code, roots) = ReadProjects(home);
        var results = new List<CodexFolderCheck>();
        foreach (var root in roots.Take(ProjectLimit))
        {
            token.ThrowIfCancellationRequested();
            results.Add(new(root, CheckFolder(root)));
        }
        return (code, results.ToArray(), roots.Length > ProjectLimit);
    }

    private static (CodexDiagnosticCode, string[]) ReadProjects(string home)
    {
        var path = Path.Combine(home, CodexSidebarGroupSync.DatabaseName);
        try
        {
            _ = File.GetAttributes(path);
            using var database = new CodexLocalDatabase(path, readOnly: true);
            if (database.Read("SELECT name, type FROM sqlite_master WHERE name = 'settings' AND type = 'table'").Count == 0)
                return (CodexDiagnosticCode.CatalogUnsupported, []);
            var rows = database.Read("SELECT scope, value FROM settings WHERE scope = 'global' AND key = ?", "local-projects");
            if (rows.Count == 0) return (CodexDiagnosticCode.CatalogMissing, []);
            using var document = JsonDocument.Parse(rows.Single().Value);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return (CodexDiagnosticCode.CatalogInvalid, []);
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var invalid = false;
            foreach (var project in document.RootElement.EnumerateObject())
            {
                if (project.Value.ValueKind != JsonValueKind.Object || !project.Value.TryGetProperty("rootPaths", out var paths)
                    || paths.ValueKind != JsonValueKind.Array || paths.GetArrayLength() == 0) { invalid = true; continue; }
                foreach (var root in paths.EnumerateArray())
                    if (root.ValueKind == JsonValueKind.String && root.GetString() is { Length: > 0 } value) roots.Add(value);
                    else invalid = true;
                if (roots.Count > ProjectLimit) break;
            }
            return (invalid ? CodexDiagnosticCode.CatalogInvalid : CodexDiagnosticCode.Ok, roots.Take(ProjectLimit + 1).ToArray());
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return (CodexDiagnosticCode.CatalogMissing, []); }
        catch (UnauthorizedAccessException) { return (CodexDiagnosticCode.PathDenied, []); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return (CodexDiagnosticCode.CatalogUnsupported, []); }
        catch (CodexDatabaseException error) when ((error.Code & 255) is 5 or 6) { return (CodexDiagnosticCode.CatalogBusy, []); }
        catch (CodexDatabaseException error) when ((error.Code & 255) is 8 or 10 or 14) { return (CodexDiagnosticCode.PathUnavailable, []); }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException) { return (CodexDiagnosticCode.CatalogInvalid, []); }
    }

    internal static CodexDiagnosticCode PathScope(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return CodexDiagnosticCode.PathInvalid;
        if (!OperatingSystem.IsWindows()) return CodexDiagnosticCode.Ok;
        var windowsPath = path.Replace('/', '\\');
        if (windowsPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return CodexDiagnosticCode.PathRemote;
        if (windowsPath.StartsWith(@"\\?\", StringComparison.Ordinal)) windowsPath = windowsPath[4..];
        if (windowsPath.StartsWith(@"\\.\", StringComparison.Ordinal)) return CodexDiagnosticCode.PathInvalid;
        if (windowsPath.StartsWith(@"\\", StringComparison.Ordinal)) return CodexDiagnosticCode.PathRemote;
        if (Path.GetPathRoot(windowsPath) is not { Length: 3 } drive) return CodexDiagnosticCode.PathInvalid;
        return new DriveInfo(drive).DriveType == DriveType.Network ? CodexDiagnosticCode.PathRemote : CodexDiagnosticCode.Ok;
    }

    internal static CodexDiagnosticCode CheckFolder(string path)
    {
        try
        {
            if (PathScope(path) is var scope && scope != CodexDiagnosticCode.Ok) return scope;
            var attributes = File.GetAttributes(path);
            if (!attributes.HasFlag(FileAttributes.Directory)) return CodexDiagnosticCode.PathNotDirectory;
            using var entries = Directory.EnumerateFileSystemEntries(path, "*", new EnumerationOptions { IgnoreInaccessible = false }).GetEnumerator();
            _ = entries.MoveNext();
            return CodexDiagnosticCode.Ok;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException) { return CodexDiagnosticCode.PathMissing; }
        catch (UnauthorizedAccessException) { return CodexDiagnosticCode.PathDenied; }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return CodexDiagnosticCode.PathInvalid; }
        catch (IOException) { return CodexDiagnosticCode.PathUnavailable; }
    }

    public static async Task<CodexServerCheck> CheckServerAsync(string cli, string home, string? project, CodexProxy proxy, CancellationToken token)
    {
        var result = new CodexServerCheck(cli, CodexDiagnosticCode.NotChecked, CodexDiagnosticCode.NotChecked,
            CodexDiagnosticCode.NotChecked, CodexDiagnosticCode.NotChecked);
        try
        {
            await using var client = new CodexClient(cli, null, null, false, proxy, diagnoseStartup: true, codexHome: home);
            return await ReadServerAsync(client, result, project, token, readProjects: true).ConfigureAwait(false);
        }
        catch (CodexException e) { return result with { Startup = e.Diagnostic }; }
    }

    internal static async Task<CodexServerCheck> ReadServerAsync(CodexClient client, CodexServerCheck result, string? project, CancellationToken token,
        bool readProjects = false)
    {
        var startup = await CheckStepAsync(async ct => { await client.InitializeAsync(ct, experimentalApi: true).ConfigureAwait(false); return CodexDiagnosticCode.Ok; }, token).ConfigureAwait(false);
        if (startup != CodexDiagnosticCode.Ok) return result with { Startup = startup };
        async Task<CodexDiagnosticCode> ReadConfig(string? cwd) =>
            await CheckStepAsync(async ct =>
            {
                var data = await client.RequestAsync("config/read", new { includeLayers = false, cwd }, ct).ConfigureAwait(false);
                return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object
                    ? CodexDiagnosticCode.Ok : CodexDiagnosticCode.Unclassified;
            }, token).ConfigureAwait(false);
        var config = ReadConfig(null);
        var native = readProjects ? ReadNativeProjectsAsync(client, token) : Task.FromResult<(CodexFolderCheck[]?, bool)>((null, false));
        // These are read-only RPCs: no turn, token refresh request, trust change, or workspace write.
        var account = CheckStepAsync(async ct =>
        {
            var accountData = await client.RequestAsync("account/read", new { refreshToken = false }, ct).ConfigureAwait(false);
            if (accountData.ValueKind != JsonValueKind.Object || !accountData.TryGetProperty("account", out var info))
                return CodexDiagnosticCode.Unclassified;
            if (info.ValueKind == JsonValueKind.Null) return CodexDiagnosticCode.SignedOut;
            if (info.Str("type") == "apiKey") return CodexDiagnosticCode.ApiKey;
            if (info.Str("type") != "chatgpt") return CodexDiagnosticCode.Unclassified;
            var usage = await client.RequestAsync("account/rateLimits/read", new { excludeResetCreditDetails = true }, ct).ConfigureAwait(false);
            if (accountData.TryGetProperty("workspaceRouting", out var routing) && routing.Str("chatgptAccountId") is { } expected
                && usage.Str("accountId") is { } actual && expected != actual) return CodexDiagnosticCode.AccountMismatch;
            return UsageSnapshot.Parse(usage, accountData).Buckets.Count > 0 ? CodexDiagnosticCode.Ok : CodexDiagnosticCode.Unclassified;
        }, token);
        var configResult = await config.ConfigureAwait(false);
        var projectResult = configResult == CodexDiagnosticCode.Ok && project is not null
            ? await ReadConfig(project).ConfigureAwait(false) : CodexDiagnosticCode.NotChecked;
        var (folders, more) = await native.ConfigureAwait(false);
        return result with { Startup = startup, Config = configResult, Account = await account.ConfigureAwait(false), ProjectConfig = projectResult,
            NativeProjects = folders, MoreNativeProjects = more };
    }

    private static async Task<(CodexFolderCheck[]?, bool)> ReadNativeProjectsAsync(CodexClient client, CancellationToken token)
    {
        JsonElement data;
        try { data = await client.RequestAsync("project/list", new { limit = ProjectLimit }, token, Deadline).ConfigureAwait(false); }
        catch (CodexException) { return (null, false); } // Older and desktop-only registries are still checked by the local scan.
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("data", out var projects) || projects.ValueKind != JsonValueKind.Array)
            return (null, false);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in projects.EnumerateArray())
        {
            if (!CodexProjectRepair.TryReadRoots(entry, out var roots)) return (null, false);
            foreach (var root in roots) paths.Add(root);
            if (paths.Count > ProjectLimit) break;
        }
        return await WithFileDeadlineAsync(ct =>
        {
            var checkedPaths = new List<CodexFolderCheck>();
            foreach (var root in paths.Take(ProjectLimit))
            {
                ct.ThrowIfCancellationRequested();
                checkedPaths.Add(new(root, CheckFolder(root)));
            }
            return (checkedPaths.ToArray(), paths.Count > ProjectLimit || data.Str("nextCursor") is not null);
        }, ((CodexFolderCheck[]?)null, false), token).ConfigureAwait(false);
    }

    private static async Task<CodexDiagnosticCode> CheckStepAsync(Func<CancellationToken, Task<CodexDiagnosticCode>> run, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Deadline);
        try { return await run(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return CodexDiagnosticCode.Timeout; }
        catch (CodexException error) { return error.IsTimeout ? CodexDiagnosticCode.Timeout : error.Diagnostic; }
        catch (Exception error) when (error is IOException or JsonException) { return CodexDiagnosticCode.Unclassified; }
    }

    internal static CodexDiagnosticCode ClassifyMessage(string message)
    {
        bool Has(string text) => message.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (IsProxyAuth(message)) return CodexDiagnosticCode.ProxyAuthentication;
        if (Has("dns error") || Has("name resolution") || Has("no such host") || Has("resolver_error")) return CodexDiagnosticCode.Dns;
        if (Has("certificate") || Has("tls_error") || Has("tls handshake")) return CodexDiagnosticCode.Tls;
        if (Has("connection refused")) return CodexDiagnosticCode.ConnectionRefused;
        if (Has("proxy tunnel") || Has("proxy_resolution_unavailable")) return CodexDiagnosticCode.ProxyTunnel;
        if (Has("invalid_proxy_config") || Has("unsupported_proxy_scheme")) return CodexDiagnosticCode.InvalidProxy;
        if (Has("config.toml") || Has("toml parse") || Has("failed to load config")) return CodexDiagnosticCode.ConfigInvalid;
        if (Has("not logged in") || Has("unauthorized") || Has("401 Unauthorized")) return CodexDiagnosticCode.SignedOut;
        if (Has("403 Forbidden") || Has("blocked-by-")) return CodexDiagnosticCode.Blocked;
        if (Has("429 Too Many Requests")) return CodexDiagnosticCode.RateLimited;
        if (Has("timed out") || Has("timeout")) return CodexDiagnosticCode.Timeout;
        if (Has("workspace routing") || Has("accounts/check")) return CodexDiagnosticCode.WorkspaceRouting;
        if (Has("network is unreachable") || Has("error sending request") || Has("connection reset")) return CodexDiagnosticCode.Network;
        return CodexDiagnosticCode.Unclassified;
    }

    private static bool IsProxyAuth(string message) => message.Contains("proxy_407", StringComparison.OrdinalIgnoreCase)
        || message.Contains("proxy authentication", StringComparison.OrdinalIgnoreCase)
        || (message.Contains("407", StringComparison.Ordinal) && message.Contains("proxy", StringComparison.OrdinalIgnoreCase));
}
