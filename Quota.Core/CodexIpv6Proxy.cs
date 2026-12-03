using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Quota.Core;

public sealed record CodexIpv6ProxyIssue(string ProxyHost, string[] Endpoints, Ipv6RefreshAdapter? Adapter);
public sealed record Ipv6RefreshAdapter(string Id, string Name);
public enum Ipv6RefreshOutcome { Completed, ReleaseFailed, RenewFailed, Canceled, Unavailable, ScanChanged, Busy }
public sealed record Ipv6RefreshResult(Ipv6RefreshOutcome Outcome, bool? HasAddress = null, IReadOnlyList<string>? Ipv6Lines = null);

internal sealed record Ipv6Adapter(string Id, string Name, uint Index, bool Managed, IPAddress[] Addresses);

internal static class CodexIpv6Proxy
{
    private static int refreshing;
    private static bool IsConnectionFailure(CodexNetworkCheck result) => result.Status is null && result.Code is
        CodexDiagnosticCode.Network or CodexDiagnosticCode.Timeout or CodexDiagnosticCode.ProxyTunnel;

    internal static async Task<CodexIpv6ProxyIssue[]> InspectAsync(CodexProxy proxy, CodexNetworkCheck[] network, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || proxy.Mode == CodexProxyMode.Direct || !network.Any(IsConnectionFailure))
            return [];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        var stop = deadline.Token;
        try
        {
            return await Task.Run(() => InspectAsync(network, endpoint => EffectiveProxy(proxy, endpoint),
                (host, ct) => Dns.GetHostAddressesAsync(host, ct), ReadAdapters, BestInterface, stop), stop).WaitAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return []; }
        catch (Exception error) when (error is NetworkInformationException or SocketException or Win32Exception or PlatformNotSupportedException) { return []; }
    }

    internal static async Task<CodexIpv6ProxyIssue[]> InspectAsync(CodexNetworkCheck[] network, Func<Uri, Uri?> effectiveProxy,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve, Func<Ipv6Adapter[]> adapters,
        Func<IPAddress, uint?> bestInterface, CancellationToken token)
    {
        var hosts = network.Where(IsConnectionFailure)
            .Select(item => (item.Host, Proxy: effectiveProxy(CodexHealth.ProbeUri(item.Host))))
            .Where(item => item.Proxy is not null)
            .GroupBy(item => item.Proxy!.DnsSafeHost, StringComparer.OrdinalIgnoreCase);
        var issues = new List<CodexIpv6ProxyIssue>();
        Ipv6Adapter[]? snapshot = null;
        foreach (var host in hosts)
        {
            token.ThrowIfCancellationRequested();
            IPAddress[] addresses;
            if (IPAddress.TryParse(host.Key, out var literal)) addresses = [literal];
            else
            {
                try { addresses = await resolve(host.Key, token).ConfigureAwait(false); }
                catch (SocketException) { continue; } // No DNS answer is not evidence of an IPv6-only proxy.
            }
            if (addresses.Length == 0 || addresses.Any(address => !RoutableV6(address))) continue;
            snapshot ??= adapters();
            if (snapshot.Length == 0) continue; // No adapter state to inspect.
            var paths = addresses.Select(bestInterface).Distinct().ToArray();
            var candidates = paths is [uint index] ? snapshot.Where(adapter => adapter.Index == index).ToArray() : snapshot;
            if (candidates.Length == 0 || candidates.Any(adapter => addresses.Any(destination => HasSource(adapter, destination)))) continue;
            // Without an unambiguous route, only a single managed adapter is safe to refresh.
            var managed = candidates.Where(adapter => adapter.Managed && IsExactAdapterName(adapter.Name)).ToArray();
            var target = paths.Length == 1 && managed is [var one]
                ? new Ipv6RefreshAdapter(one.Id, one.Name) : null;
            issues.Add(new(host.Key, host.Select(item => item.Host).ToArray(), target));
        }
        return issues.ToArray();
    }

    private static Uri? EffectiveProxy(CodexProxy proxy, Uri endpoint)
    {
        if (proxy.Mode == CodexProxyMode.Manual) return proxy.Address;
        var automatic = HttpClient.DefaultProxy;
        if (automatic.IsBypassed(endpoint)) return null;
        var route = automatic.GetProxy(endpoint);
        return route == endpoint ? null : route;
    }

    private static bool IsExactAdapterName(string name) => !string.IsNullOrWhiteSpace(name) &&
        name.IndexOfAny(['*', '?', '"', '\\', '/']) < 0 && !name.Any(char.IsControl);

    private static bool RoutableV6(IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6
        && !address.IsIPv4MappedToIPv6 && !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && !address.IsIPv6Multicast
        && !IPAddress.IsLoopback(address) && !address.Equals(IPAddress.IPv6Any);

    private static bool IsUniqueLocal(IPAddress address) => address.IsIPv6UniqueLocal;
    private static bool HasSource(Ipv6Adapter adapter, IPAddress destination) =>
        adapter.Addresses.Any(source => RoutableV6(source) && (IsUniqueLocal(destination) || !IsUniqueLocal(source)));

    internal static async Task<Ipv6RefreshResult> RefreshAsync(Ipv6RefreshAdapter target)
    {
        if (!OperatingSystem.IsWindows() || !IsExactAdapterName(target.Name)) return new(Ipv6RefreshOutcome.Unavailable);
        if (Interlocked.CompareExchange(ref refreshing, 1, 0) != 0) return new(Ipv6RefreshOutcome.Busy);
        try
        {
            if (!ReadAdapters().Any(adapter => adapter.Id == target.Id && adapter.Name == target.Name && adapter.Managed))
                return new(Ipv6RefreshOutcome.ScanChanged);
            // One UAC prompt; after starting the release the elevated helper always attempts renew,
            // even when the release fails or the diagnostics window is closed.
            using var process = Process.Start(CreateRefreshStartInfo(target.Name));
            if (process is null) return new(Ipv6RefreshOutcome.Unavailable);
            await process.WaitForExitAsync().ConfigureAwait(false);
            var outcome = process.ExitCode switch
            {
                0 => Ipv6RefreshOutcome.Completed,
                1 => Ipv6RefreshOutcome.ReleaseFailed,
                2 or 3 => Ipv6RefreshOutcome.RenewFailed,
                _ => Ipv6RefreshOutcome.Unavailable
            };
            var lines = await ReadIpv6LinesAsync().ConfigureAwait(false);
            bool? address = null;
            try
            {
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    address = ReadAdapters().FirstOrDefault(adapter => adapter.Id == target.Id)?.Addresses.Any(RoutableV6);
                    if (address == true || outcome == Ipv6RefreshOutcome.RenewFailed || attempt == 4) break;
                    await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false); // Allow duplicate address detection to complete.
                }
            }
            catch (NetworkInformationException) { }
            return new(outcome, address, lines);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { return new(Ipv6RefreshOutcome.Canceled); }
        catch (Exception error) when (error is IOException or Win32Exception or NetworkInformationException or InvalidOperationException or UnauthorizedAccessException)
        { return new(Ipv6RefreshOutcome.Unavailable); }
        finally { Volatile.Write(ref refreshing, 0); }
    }

    internal static ProcessStartInfo CreateRefreshStartInfo(string adapter)
    {
        if (!IsExactAdapterName(adapter)) throw new ArgumentException("An exact Windows adapter name is required.", nameof(adapter));
        var data = Convert.ToBase64String(Encoding.Unicode.GetBytes(adapter));
        // Only base64 data is interpolated; no shell fragments or raw adapter names become code.
        var script = """
            $adapterName = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('__ADAPTER__'))
            $exe = [IO.Path]::Combine([Environment]::SystemDirectory, 'ipconfig.exe')
            function Invoke-IpConfig([string] $operation) {
                $info = New-Object Diagnostics.ProcessStartInfo
                $info.FileName = $exe
                $info.Arguments = $operation + ' "' + $adapterName + '"'
                $info.UseShellExecute = $false
                $info.CreateNoWindow = $true
                $process = $null
                try {
                    $process = [Diagnostics.Process]::Start($info)
                    if ($process.WaitForExit(25000)) { return ($process.ExitCode -eq 0) }
                    $process.Kill()
                    return $false
                } catch { return $false } finally {
                    if ($null -ne $process) { $process.Dispose() }
                }
            }
            $code = 0
            try { if (!(Invoke-IpConfig '/release6')) { $code = 1 } }
            finally { if (!(Invoke-IpConfig '/renew6')) { $code = $code -bor 2 } }
            exit $code
            """.Replace("__ADAPTER__", data, StringComparison.Ordinal);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Environment.SystemDirectory
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }) start.ArgumentList.Add(arg);
        return start;
    }

    private static async Task<string[]> ReadIpv6LinesAsync()
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                StandardOutputEncoding = CodePagesEncodingProvider.Instance.GetEncoding((int)GetOEMCP()) };
            start.ArgumentList.Add("/all");
            using var process = Process.Start(start);
            if (process is null) return [];
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(deadline.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                return output.Split('\n').Where(line => line.Contains("IPv6", StringComparison.OrdinalIgnoreCase))
                    .Select(line => line.Trim()).Take(30).ToArray();
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(); } catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
                return [];
            }
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException) { return []; }
    }

    private static uint? BestInterface(IPAddress address)
    {
        var endpoint = new IPEndPoint(address, 0).Serialize();
        var bytes = new byte[endpoint.Size];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = endpoint[i];
        return GetBestInterfaceEx(bytes, out var index) == 0 && index != 0 ? index : null;
    }

    private static Ipv6Adapter[] ReadAdapters()
    {
        var flags = ReadManagedInterfaces();
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && nic.Supports(NetworkInterfaceComponent.IPv6))
            .Select(nic =>
            {
                var info = nic.GetIPProperties();
                var index = (uint)(info.GetIPv6Properties()?.Index ?? 0);
                var addresses = info.UnicastAddresses.Where(entry => OperatingSystem.IsWindows() && RoutableV6(entry.Address) &&
                    entry.DuplicateAddressDetectionState is DuplicateAddressDetectionState.Preferred or DuplicateAddressDetectionState.Deprecated)
                    .Select(entry => entry.Address).ToArray();
                return new Ipv6Adapter(nic.Id, nic.Name, index, flags.Contains(index), addresses);
            }).ToArray();
    }

    private static HashSet<uint> ReadManagedInterfaces()
    {
        HashSet<uint> managed = [];
        const uint moreSpace = 111, managedAddress = 0x0200;
        uint size = 15_000;
        for (var retry = 0; retry < 3 && size <= 1_000_000; retry++)
        {
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                var result = GetAdaptersAddresses(23, 0, 0, buffer, ref size); // AF_INET6
                if (result == moreSpace) continue;
                if (result != 0) return managed;
                for (var next = buffer; next != 0;)
                {
                    var entry = Marshal.PtrToStructure<AdapterHeader>(next);
                    if ((entry.Flags & managedAddress) != 0) managed.Add(entry.Ipv6Index);
                    next = entry.Next;
                }
                break;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return managed;
    }

    // Leading fields of IP_ADAPTER_ADDRESSES_LH, through Ipv6IfIndex.
    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterHeader
    {
        public uint Length, IfIndex;
        public nint Next, AdapterName, FirstUnicast, FirstAnycast, FirstMulticast, FirstDns, DnsSuffix, Description, FriendlyName;
        public ulong PhysicalAddress;
        public uint PhysicalAddressLength, Flags, Mtu, IfType, Status, Ipv6Index;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetAdaptersAddresses(uint family, uint flags, nint reserved, nint addresses, ref uint size);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestInterfaceEx(byte[] address, out uint index);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetOEMCP();
}
