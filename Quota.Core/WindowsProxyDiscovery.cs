using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Quota.Core;

public sealed record CodexTunProxy(string Name, string Address, string? Executable = null)
{
    public CodexProxy? Route => CodexProxy.Parse("manual", Address);
}

public static class WindowsProxyDiscovery
{
    private static readonly string[] Clients = ["v2rayn", "clash", "clash verge", "clash-verge", "clash-verge-rev", "clashverge",
        "clash for windows", "clash-nyanpasu", "clash-party", "mihomo-party", "flclash", "nekoray", "nekobox", "hiddify",
        "shadowsocks", "dae-wing", "throne", "qv2ray"];
    private static readonly string[] Cores = ["mihomo", "clash", "sing-box", "xray", "v2ray", "hysteria", "hysteria2", "naive", "shadowsocks"];
    internal sealed record Listener(IPAddress Address, int Port, int Owner);
    internal sealed record Owner(int Id, string Name, string? File, int Parent = 0);

    public static async Task<CodexTunProxy[]> DiscoverAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return [];
        var (listeners, processes) = await Task.Run(() => (ReadListeners(), ReadOwners()), token).ConfigureAwait(false);
        CodexProxy? system = null;
        try { system = await CodexWebSocket.DesktopProxyAsync(CodexProxy.Automatic, token).ConfigureAwait(false); }
        catch (TimeoutException) { }
        var methods = new List<CodexTunProxy>();
        if (system?.Address is { } address)
        {
            var listener = listeners.FirstOrDefault(item => item.Port == address.Port
                && (address.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && IPAddress.IsLoopback(item.Address)
                    || string.Equals(item.Address.ToString(), address.DnsSafeHost, StringComparison.OrdinalIgnoreCase)));
            var owner = listener is null ? null : FindLauncher(listener.Owner, processes, declared: true);
            methods.Add(new(owner?.Name ?? "", address.GetLeftPart(UriPartial.Authority), owner?.File));
        }
        // Only probe listeners belonging to known proxy implementations. A private client is
        // discoverable via its declared system proxy; arbitrary local services are not scanned.
        var likely = listeners.Where(item => processes.TryGetValue(item.Owner, out var owner)
                && (IsKnownClient(owner.Name) || IsKnownCore(owner.Name)) && !IsOwnEngine(owner.File))
            .GroupBy(item => (item.Owner, item.Port)).Select(group => group.OrderBy(item => item.Address.AddressFamily).First())
            .Where(item => !methods.Any(proxy => proxy.Route?.Address is { } current && current.Port == item.Port
                && (current.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || current.DnsSafeHost == item.Address.ToString())))
            .Take(32).ToArray();
        using var slots = new SemaphoreSlim(8);
        var advertised = await Task.WhenAll(likely.Select(async item =>
        {
            await slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var scheme = await DetectProtocolAsync(item.Address, item.Port, token).ConfigureAwait(false);
                if (scheme is null) return null;
                var owner = FindLauncher(item.Owner, processes, declared: false);
                var uri = new UriBuilder(scheme, item.Address.ToString(), item.Port).Uri;
                return new CodexTunProxy(owner?.Name ?? processes[item.Owner].Name, uri.GetLeftPart(UriPartial.Authority), owner?.File);
            }
            finally { slots.Release(); }
        })).ConfigureAwait(false);
        return methods.Concat(advertised.OfType<CodexTunProxy>()).DistinctBy(item => item.Route?.Address)
            .DistinctBy(item => item.Executable ?? item.Address, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsOwnEngine(string? path) =>
        path?.Contains(Path.DirectorySeparatorChar + "tun-engine" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsKnownClient(string name) => Clients.Contains(name, StringComparer.OrdinalIgnoreCase);
    private static bool IsKnownCore(string name) => Cores.Any(core => name.Equals(core, StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(core + "-", StringComparison.OrdinalIgnoreCase));

    internal static Owner? FindLauncher(int id, IReadOnlyDictionary<int, Owner> owners, bool declared)
    {
        if (!owners.TryGetValue(id, out var origin)) return null;
        if (IsKnownClient(origin.Name) && origin.File is not null) return origin;
        if (IsKnownCore(origin.Name))
        {
            for (int parent = origin.Parent, hops = 0; parent != 0 && hops < 5 && owners.TryGetValue(parent, out var ancestor); hops++, parent = ancestor.Parent)
                if (IsKnownClient(ancestor.Name) && ancestor.File is not null) return ancestor;
            var siblings = owners.Values.Where(candidate => candidate.File is not null && IsKnownClient(candidate.Name)).ToArray();
            var related = siblings.Where(candidate => origin.File is { } core && candidate.File is { } user &&
                core.StartsWith(Path.GetDirectoryName(user) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (related.Length == 1) return related[0];
            // Proxy service executables normally need their original launch arguments.
            return origin with { File = null };
        }
        if (!declared || origin.File is not { } path) return origin with { File = null };
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return windows.Length > 0 && path.StartsWith(windows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || origin.Name.Equals("System", StringComparison.OrdinalIgnoreCase) ? origin with { File = null } : origin;
    }

    internal static async Task<string?> DetectProtocolAsync(IPAddress address, int port, CancellationToken token)
    {
        async Task<bool> Probe(string scheme)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(850));
            var stop = deadline.Token;
            try
            {
                using var client = new TcpClient(address.AddressFamily);
                await client.ConnectAsync(address, port, stop).ConfigureAwait(false);
                var stream = client.GetStream();
                if (scheme == "socks5")
                {
                    await stream.WriteAsync(new byte[] { 5, 1, 0 }, stop).ConfigureAwait(false);
                    var response = new byte[2];
                    await stream.ReadExactlyAsync(response, stop).ConfigureAwait(false);
                    return response is [5, 0];
                }
                await stream.WriteAsync("CONNECT chatgpt.com:443 HTTP/1.1\r\nHost: chatgpt.com:443\r\n\r\n"u8.ToArray(), stop).ConfigureAwait(false);
                var first = new byte[12];
                await stream.ReadExactlyAsync(first, stop).ConfigureAwait(false);
                var status = Encoding.ASCII.GetString(first);
                return status is "HTTP/1.0 200" or "HTTP/1.1 200";
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
            catch (Exception error) when (error is SocketException or IOException) { return false; }
        }
        // A SOCKS greeting has no remote side effects and mixed listeners can use either protocol.
        if (await Probe("socks5").ConfigureAwait(false)) return "socks5";
        return await Probe("http").ConfigureAwait(false) ? "http" : null;
    }

    private static Dictionary<int, Owner> ReadOwners()
    {
        var current = Process.GetCurrentProcess();
        using (current)
        {
            var rows = new Dictionary<int, Owner>();
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId != current.SessionId && !IsKnownCore(process.ProcessName)) continue;
                        string? file;
                        try { file = process.MainModule?.FileName; }
                        catch (Win32Exception) { file = null; }
                        rows[process.Id] = new(process.Id, process.ProcessName, file, CodexProcessMonitor.ReadParentId(process.Id));
                    }
                    catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
                }
            }
            return rows;
        }
    }

    private static Listener[] ReadListeners()
    {
        var listeners = new List<Listener>();
        foreach (var family in new[] { 2, 23 }) // AF_INET, AF_INET6
        {
            var size = 0;
            if (GetExtendedTcpTable(0, ref size, false, family, 3, 0) != 122) continue; // OWNER_PID_LISTENER
            for (var retry = 0; retry < 3 && size is > 0 and <= 8_000_000; retry++)
            {
                var capacity = size;
                var buffer = Marshal.AllocHGlobal(capacity);
                try
                {
                    var result = GetExtendedTcpTable(buffer, ref size, false, family, 3, 0);
                    if (result == 122) continue;
                    if (result != 0 || capacity < 4) break;
                    var v6 = family == 23;
                    var width = v6 ? 56 : 24;
                    var count = Marshal.ReadInt32(buffer);
                    if (count < 0 || count > (capacity - 4) / width) break;
                    for (var i = 0; i < count; i++)
                    {
                        var row = buffer + 4 + i * width;
                        var bytes = new byte[v6 ? 16 : 4];
                        Marshal.Copy(row + (v6 ? 0 : 4), bytes, 0, bytes.Length);
                        var ip = new IPAddress(bytes);
                        if (ip.Equals(IPAddress.Any)) ip = IPAddress.Loopback;
                        if (ip.Equals(IPAddress.IPv6Any)) ip = IPAddress.IPv6Loopback;
                        if (!IPAddress.IsLoopback(ip)) continue;
                        var offset = v6 ? 20 : 8;
                        var port = (Marshal.ReadByte(row, offset) << 8) | Marshal.ReadByte(row, offset + 1);
                        if (port != 0) listeners.Add(new(ip, port, Marshal.ReadInt32(row, width - 4)));
                    }
                    break;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
        return listeners.ToArray();
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedTcpTable(nint table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool ordered,
        int family, int tableClass, uint reserved);
}
