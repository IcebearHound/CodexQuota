using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace Quota.Core;

public enum CodexTunnelStart { Started, AlreadyRunning, InvalidEngine, Cancelled, Failed, ProxyUnavailable }

public static class CodexWebSocketTunnel
{
    private const string AdapterName = "CodexQuota WebSocket";
    private const string Upstream = "codex-quota-proxy";
    private const string Direct = "direct";
    private static readonly SemaphoreSlim Startup = new(1, 1);
    private static Task? running;

    public static bool IsAdapterUp() => NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
        adapter.Name.Equals(AdapterName, StringComparison.OrdinalIgnoreCase) && adapter.OperationalStatus == OperationalStatus.Up);

    public static bool IsRunning => Volatile.Read(ref running) is { IsCompleted: false } || IsAdapterUp();

    internal static bool IsEngineRunning(string executable)
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
        try
        {
            foreach (var process in processes)
            {
                // A normal CodexQuota process can query the full image path of the elevated engine.
                try { if (UpdateMaintenance.ProcessImage(process).Equals(executable, StringComparison.OrdinalIgnoreCase)) return true; }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
            return false;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public static bool IsEngineFile(string? path) => !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path)
        && Path.GetFileName(path).Equals("sing-box.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path);

    public static Task<CodexTunnelStart?> AutoStartAsync(Func<WidgetSettings> settings, CancellationToken token) =>
        AutoStartAsync(settings, () => IsRunning, CodexWebSocket.DesktopProxyAsync, CodexWebSocket.CheckAsync, StartAsync, token);

    internal static async Task<CodexTunnelStart?> AutoStartAsync(Func<WidgetSettings> settings, Func<bool> isRunning,
        Func<CodexProxy, CancellationToken, Task<CodexProxy?>> resolve, Func<CodexProxy, CancellationToken, Task<CodexWebSocketCheck[]>> check,
        Func<string, CodexProxy, CancellationToken, Task<CodexTunnelStart>> start, CancellationToken token)
    {
        (string? Engine, CodexProxy? Proxy) Read()
        {
            var current = settings();
            return current.WebSocketTunnelAutoStart ? (current.WebSocketTunnelExecutable, current.ReadCodexProxy()) : default;
        }
        var saved = Read();
        if (string.IsNullOrEmpty(saved.Engine) || saved.Proxy?.Mode is not (CodexProxyMode.Automatic or CodexProxyMode.Manual) || isRunning())
            return null;
        if (!IsEngineFile(saved.Engine)) return CodexTunnelStart.InvalidEngine;
        var route = await resolve(saved.Proxy, token);
        if (route is null || !(await check(route, token)).Any(item => item.Target == CodexWebSocketTarget.Responses && item.ReachedService))
            return CodexTunnelStart.ProxyUnavailable;
        token.ThrowIfCancellationRequested();
        if (saved != Read()) return null;
        return await start(saved.Engine, route, token);
    }

    internal static string Configuration(CodexProxy proxy)
    {
        if (proxy.Mode != CodexProxyMode.Manual || proxy.Address is not { } uri || CodexProxy.Parse("manual", uri.AbsoluteUri) is null)
            throw new ArgumentException("An explicit HTTP, HTTPS, or SOCKS5 upstream is required.", nameof(proxy));
        var outbound = new Dictionary<string, object>
        {
            ["tag"] = Upstream,
            ["type"] = uri.Scheme == "socks5" ? "socks" : "http",
            ["server"] = uri.IdnHost.Trim('[', ']'),
            ["server_port"] = uri.Port
        };
        if (uri.Scheme == "socks5") outbound["version"] = "5";
        if (uri.Scheme == "https") outbound["tls"] = new { enabled = true };
        return JsonSerializer.Serialize(new
        {
            log = new { level = "info" },
            dns = new { servers = new[] { new { type = "local", tag = "system-dns" } }, final = "system-dns" },
            inbounds = new[] { new
            {
                type = "tun",
                interface_name = AdapterName,
                address = new[] { "172.31.254.1/30", "fd6b:3f24:13b8::1/126" },
                auto_route = true,
                route_exclude_address = new[] { "127.0.0.0/8", "::1/128", "169.254.0.0/16", "fe80::/10", "224.0.0.0/4", "ff00::/8" }
            } },
            outbounds = new object[] { outbound, new { type = Direct, tag = Direct } },
            route = new
            {
                auto_detect_interface = true,
                default_domain_resolver = "system-dns",
                final = Direct,
                rules = new object[]
                {
                    new { network = "udp", port = 53, action = "hijack-dns" },
                    new { network = "tcp", action = "sniff", sniffer = new[] { "tls", "http", "dns" }, timeout = "300ms" },
                    new { network = "tcp", protocol = "dns", action = "hijack-dns" },
                    // Route known WebSocket names as names, not locally resolved CDN IPs.
                    new { network = "tcp", domain = "chatgpt.com", override_address = "chatgpt.com", outbound = Upstream },
                    new { network = "tcp", domain = "codex-cloud-backend.chatgpt.com", override_address = "codex-cloud-backend.chatgpt.com", outbound = Upstream },
                    new { network = "tcp", domain = "api.openai.com", override_address = "api.openai.com", outbound = Upstream },
                    new { network = "tcp", domain_suffix = new[] { "chatgpt.com", "openai.com" }, outbound = Upstream },
                    // No host or port constraint: custom Codex remote servers are covered.
                    new { network = "tcp", process_path_regex = @"(?i)[\\/](codex|codex-cli|codex-app-server|codex-exec-server|chatgpt)\.exe$", outbound = Upstream }
                }
            }
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    public static async Task<CodexTunnelStart> StartAsync(string executable, CodexProxy proxy, CancellationToken token)
    {
        await Startup.WaitAsync(token).ConfigureAwait(false);
        try { return await StartCoreAsync(executable, proxy, token).ConfigureAwait(false); }
        finally { Startup.Release(); }
    }

    private static async Task<CodexTunnelStart> StartCoreAsync(string executable, CodexProxy proxy, CancellationToken token)
    {
        if (IsRunning) return CodexTunnelStart.AlreadyRunning;
        var folder = Directory.CreateTempSubdirectory("CodexQuota-tun-");
        var config = Path.Combine(folder.FullName, "config.json");
        var keep = false;
        try
        {
            await File.WriteAllTextAsync(config, Configuration(proxy), token).ConfigureAwait(false);
            // Check the installed engine's actual schema without creating an adapter or touching routes.
            using (var validation = Process.Start(StartInfo(executable, config, elevate: false)))
            {
                if (validation is null) return CodexTunnelStart.InvalidEngine;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(6));
                try { await validation.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    if (!validation.HasExited) validation.Kill();
                    token.ThrowIfCancellationRequested();
                    return CodexTunnelStart.InvalidEngine;
                }
                if (validation.ExitCode != 0) return CodexTunnelStart.InvalidEngine;
            }
            token.ThrowIfCancellationRequested();
            if (IsRunning) return CodexTunnelStart.AlreadyRunning;
            Process? process;
            try { process = Process.Start(StartInfo(executable, config, elevate: true)); }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223) { return CodexTunnelStart.Cancelled; }
            if (process is null) return CodexTunnelStart.Failed;
            keep = true;
            var exit = process.WaitForExitAsync();
            Volatile.Write(ref running, exit);
            _ = CleanUpAfterExitAsync(process, exit, config);
            try { await exit.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { return CodexTunnelStart.Started; }
            return CodexTunnelStart.Failed;
        }
        finally { if (!keep) CleanUp(config); }
    }

    internal static ProcessStartInfo StartInfo(string executable, string config, bool elevate)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = elevate,
            CreateNoWindow = !elevate
        };
        if (elevate) start.Verb = "runas";
        start.ArgumentList.Add(elevate ? "run" : "check");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(config);
        return start;
    }

    private static async Task CleanUpAfterExitAsync(Process process, Task exit, string config)
    {
        using (process)
        {
            await exit.ConfigureAwait(false);
            CleanUp(config);
        }
    }

    private static void CleanUp(string config)
    {
        try
        {
            File.Delete(config);
            Directory.Delete(Path.GetDirectoryName(config)!); // Never delete any files the engine didn't ask us to create.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
