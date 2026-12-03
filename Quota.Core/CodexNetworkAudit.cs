using System.Net;
using System.Security;

namespace Quota.Core;

public enum NetworkFileState { Read, Missing, Unavailable }

public sealed record HostsOverride(string Host, string Address, int Line);
public sealed record NetworkEnvironmentVariable(string Name, bool Process, bool User, bool Machine, bool ProcessDiffersFromSaved);
public sealed record WindowsProxyAudit(bool AutomaticDetection, bool PacScript, bool ManualServer, bool BypassList);
public sealed record CodexNetworkAudit(WindowsProxyAudit? WindowsUserProxy, bool? WinHttpStaticProxy,
    NetworkFileState HostsState, DateTimeOffset? HostsModified, IReadOnlyList<HostsOverride> HostsOverrides,
    bool EnvironmentRead, IReadOnlyList<NetworkEnvironmentVariable> Environment, NetworkFileState DotEnvState, IReadOnlyList<string> DotEnvNames)
{
    internal static readonly string[] ProxyVariables = ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "WS_PROXY", "WSS_PROXY", "NO_PROXY"];
    private static readonly string[] WatchedVariables =
        [.. ProxyVariables, "OPENAI_BASE_URL", "CODEX_HOME", "CODEX_CA_CERTIFICATE", "SSL_CERT_FILE", "SSL_CERT_DIR",
            "CURL_CA_BUNDLE", "REQUESTS_CA_BUNDLE", "NODE_EXTRA_CA_CERTS"];
    private static readonly string[] HostZones = ["openai.com", "chatgpt.com", "oaistatic.com", "oaiusercontent.com"];

    public static CodexNetworkAudit Read(string? codexHome)
    {
        var windows = WindowsProxySettings.Read();
        var userProxy = windows is null ? null : new WindowsProxyAudit(windows.AutoDetect, !string.IsNullOrWhiteSpace(windows.Script),
            !string.IsNullOrWhiteSpace(windows.Server), !string.IsNullOrWhiteSpace(windows.Bypass));
        var hostsPath = OperatingSystem.IsWindows() ? Path.Combine(System.Environment.SystemDirectory, "drivers", "etc", "hosts") : "/etc/hosts";
        var (hostsState, hosts) = ReadFile(hostsPath, ParseHosts);
        DateTimeOffset? modified = null;
        if (hostsState == NetworkFileState.Read)
            try { modified = File.GetLastWriteTimeUtc(hostsPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        var (envRead, env) = ReadEnvironment(System.Environment.GetEnvironmentVariable);
        var (fileState, names) = InspectDotEnv(codexHome);
        return new(userProxy, WindowsProxySettings.HasWinHttpStaticProxy(), hostsState, modified, hosts, envRead, env, fileState, names);
    }

    internal static (bool, IReadOnlyList<NetworkEnvironmentVariable>) ReadEnvironment(Func<string, EnvironmentVariableTarget, string?> get)
    {
        var complete = true;
        string? Read(string name, EnvironmentVariableTarget scope)
        {
            try { return get(name, scope); }
            catch (Exception error) when (error is SecurityException or UnauthorizedAccessException) { complete = false; return null; }
        }
        var rows = new List<NetworkEnvironmentVariable>();
        foreach (var name in WatchedVariables)
        {
            var process = Read(name, EnvironmentVariableTarget.Process) ?? Read(name.ToLowerInvariant(), EnvironmentVariableTarget.Process);
            var user = Read(name, EnvironmentVariableTarget.User);
            var machine = Read(name, EnvironmentVariableTarget.Machine);
            var saved = user ?? machine;
            if (process is not null || saved is not null)
                rows.Add(new(name, process is not null, user is not null, machine is not null,
                    saved is not null && !string.Equals(process, System.Environment.ExpandEnvironmentVariables(saved), StringComparison.Ordinal)));
        }
        return (complete, rows);
    }

    internal static (NetworkFileState, IReadOnlyList<string>) InspectDotEnv(string? codexHome)
    {
        try
        {
            return string.IsNullOrEmpty(codexHome) || CodexHealth.PathScope(codexHome) != CodexDiagnosticCode.Ok
                ? (NetworkFileState.Unavailable, []) : ReadFile(Path.Combine(codexHome, ".env"), ParseDotEnvNames);
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        { return (NetworkFileState.Unavailable, []); }
    }

    private static (NetworkFileState, IReadOnlyList<T>) ReadFile<T>(string path, Func<TextReader, IReadOnlyList<T>> parse)
    {
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > 1_048_576) return (NetworkFileState.Unavailable, []);
            using var reader = new StreamReader(file);
            return (NetworkFileState.Read, parse(reader));
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return (NetworkFileState.Missing, []); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        { return (NetworkFileState.Unavailable, []); }
    }

    internal static IReadOnlyList<HostsOverride> ParseHosts(TextReader reader)
    {
        var entries = new List<HostsOverride>();
        for (var line = 1; reader.ReadLine() is { } text; line++)
        {
            var parts = text.Split('#', 2)[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !IPAddress.TryParse(parts[0], out var ip)) continue;
            foreach (var alias in parts.Skip(1))
            {
                var host = alias.TrimEnd('.').ToLowerInvariant();
                if (Uri.CheckHostName(host) != UriHostNameType.Dns) continue;
                if (HostZones.Any(zone => host == zone || host.EndsWith("." + zone, StringComparison.Ordinal)))
                    entries.Add(new(host, ip.ToString(), line));
            }
        }
        return entries;
    }

    internal static IReadOnlyList<string> ParseDotEnvNames(TextReader reader)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        // Only keep recognized assignment names, not paths, values, tokens, or user information.
        while (reader.ReadLine() is { } text)
        {
            text = text.TrimStart();
            if (text.StartsWith("export ") || text.StartsWith("export\t")) text = text[7..].TrimStart();
            var delimiter = text.IndexOf('=');
            if (delimiter < 1) continue;
            var name = text[..delimiter].TrimEnd().ToUpperInvariant();
            if (!name.StartsWith("CODEX_", StringComparison.Ordinal) && WatchedVariables.Contains(name)) names.Add(name);
        }
        return names.Order(StringComparer.Ordinal).ToArray();
    }
}
