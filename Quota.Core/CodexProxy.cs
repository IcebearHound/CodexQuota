using System.Diagnostics;
using System.Net;

namespace Quota.Core;

public enum CodexProxyMode { Automatic, Direct, Manual }

public sealed record CodexProxy(CodexProxyMode Mode, Uri? Address)
{
    public static CodexProxy Automatic { get; } = new(CodexProxyMode.Automatic, null);

    public static CodexProxy? Parse(string? mode, string? address)
    {
        if (mode == "automatic") return Automatic;
        if (mode == "direct") return new(CodexProxyMode.Direct, null);
        if (mode != "manual" || string.IsNullOrWhiteSpace(address)) return null;
        address = address.Trim();
        var schemeEnd = address.IndexOf("://", StringComparison.Ordinal);
        var slash = address.IndexOf('/', schemeEnd + 3);
        if (schemeEnd < 0 || slash == schemeEnd + 3 || (slash >= 0 && slash != address.Length - 1)
            || address.Any(char.IsWhiteSpace) || address.IndexOfAny(['\\', '@', '?', '#', '%']) >= 0
            || !Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https" or "socks5")
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || uri.AbsolutePath != "/" || uri.Port is < 1 or > 65535)
            return null;
        return new(CodexProxyMode.Manual, uri);
    }

    // App-server options are scoped to the process CodexQuota starts.
    internal void Apply(ProcessStartInfo start, string? home = null)
    {
        if (Mode == CodexProxyMode.Automatic) return;
        ApplyEnvironment(start, home);
        // In newer Codex versions platform/PAC settings otherwise take precedence over the environment.
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("features.respect_system_proxy=false");
    }

    // Also used by the explicit desktop launcher; Electron does not accept Codex CLI flags.
    internal void ApplyEnvironment(ProcessStartInfo start, string? home)
    {
        (NetworkFileState state, IReadOnlyList<string> names) inspection;
        try { inspection = CodexNetworkAudit.InspectDotEnv(home ?? AccountSwitcher.CurrentHome); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        { inspection = (NetworkFileState.Unavailable, []); }
        var (state, names) = inspection;
        if (state == NetworkFileState.Unavailable || names.Any(CodexNetworkAudit.ProxyVariables.Contains))
            throw new CodexException("Codex 的 .env 可能覆盖代理设置。请检查其中的代理变量，或改用自动模式。")
                { Diagnostic = CodexDiagnosticCode.DotEnvProxyConflict };
        foreach (var key in CodexNetworkAudit.ProxyVariables)
        {
            start.Environment.Remove(key);
            start.Environment.Remove(key.ToLowerInvariant());
        }
        start.Environment["NO_PROXY"] = Mode == CodexProxyMode.Direct ? "*" : "localhost,127.0.0.1,::1";
        if (Mode == CodexProxyMode.Manual)
            foreach (var key in CodexNetworkAudit.ProxyVariables.Where(key => key != "NO_PROXY"))
                start.Environment[key] = Address!.GetLeftPart(UriPartial.Authority);
    }

    internal HttpClientHandler CreateProbeHandler()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (Mode == CodexProxyMode.Direct) handler.UseProxy = false;
        if (Mode == CodexProxyMode.Manual) handler.Proxy = new WebProxy(Address!) { BypassProxyOnLocal = true };
        return handler;
    }
}
