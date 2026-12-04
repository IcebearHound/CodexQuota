using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using Quota.Core;

internal static class CodexTunSetupRegression
{
    internal static async Task Start()
    {
        var order = new List<string>();
        var proxyReady = true;
        var adapterReady = true;
        var startOutcome = CodexTunnelStart.Started;
        Task<CodexTunOutcome> StartAsync() => CodexTunLauncher.StartPreparedAsync(
            () => { order.Add("proxy-app"); return true; },
            () => { order.Add("probe"); return Task.FromResult(proxyReady); },
            () => { order.Add("install"); return Task.FromResult("sing-box.exe"); },
            engine => { Check(engine == "sing-box.exe"); order.Add("tun"); return Task.FromResult(startOutcome); },
            () => { order.Add("adapter"); return Task.FromResult(adapterReady); },
            () => { order.Add("record"); return Task.CompletedTask; }, CancellationToken.None);
        Check(await StartAsync() == CodexTunOutcome.Ready && order.SequenceEqual(["proxy-app", "probe", "install", "tun", "adapter", "record"]));
        order.Clear(); proxyReady = false;
        Check(await StartAsync() == CodexTunOutcome.ProxyUnavailable && order.SequenceEqual(["proxy-app", "probe"]));
        order.Clear(); proxyReady = true; adapterReady = false;
        Check(await StartAsync() == CodexTunOutcome.TunnelNotReady && !order.Contains("record"));
        order.Clear(); startOutcome = CodexTunnelStart.Cancelled;
        Check(await StartAsync() == CodexTunOutcome.Cancelled && !order.Contains("adapter"));
    }

    internal static async Task Discover(string root)
    {
        var scope = Directory.CreateDirectory(Path.Combine(root, "tun-discovery")).FullName;
        var proxyApp = new WindowsProxyDiscovery.Owner(10, "v2rayN", Path.Combine(scope, "v2rayN", "v2rayN.exe"));
        var unrelated = new WindowsProxyDiscovery.Owner(20, "Mihomo-Party", Path.Combine(scope, "mph", "Mihomo-Party.exe"));
        var core = new WindowsProxyDiscovery.Owner(11, "xray", null, Parent: proxyApp.Id);
        var independent = new WindowsProxyDiscovery.Owner(30, "sing-box", Path.Combine(scope, "sing-box.exe"));
        var owners = new[] { proxyApp, unrelated, core, independent }.ToDictionary(item => item.Id);
        Check(WindowsProxyDiscovery.FindLauncher(core.Id, owners, declared: false) == proxyApp);
        Check(WindowsProxyDiscovery.FindLauncher(independent.Id, owners, declared: false)?.File is null);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        async Task RespondAsync()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            var greeting = new byte[3];
            await stream.ReadExactlyAsync(greeting, deadline.Token);
            Check(greeting is [5, 1, 0]);
            await stream.WriteAsync(new byte[] { 5, 0 }, deadline.Token);
        }
        var server = RespondAsync();
        Check(await WindowsProxyDiscovery.DetectProtocolAsync(IPAddress.Loopback, port, deadline.Token) == "socks5");
        await server;

        var zipPath = Path.Combine(scope, "engine.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            Write(SingBoxInstall.ArchiveRoot + "/sing-box.exe", "fixture exe");
            Write(SingBoxInstall.ArchiveRoot + "/LICENSE", "fixture license");
            Write("../../escape.exe", "ignored");
            void Write(string name, string contents)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(contents);
            }
        }
        var exe = Path.Combine(scope, "sing-box.exe");
        var license = Path.Combine(scope, "LICENSE");
        SingBoxInstall.Extract(zipPath, exe, license);
        Check(File.ReadAllText(exe) == "fixture exe" && File.ReadAllText(license) == "fixture license"
            && !File.Exists(Path.Combine(root, "escape.exe")));

        var route = Path.Combine(scope, "tun-current-route");
        Check(CodexTunLauncher.ReadySinceUtc(scope, () => true, _ => true) is null);
        File.WriteAllText(route, "http://127.0.0.1:7890/");
        bool ManagedEngine(string path) => path == SingBoxInstall.InstalledPath(scope);
        Check(CodexTunLauncher.ReadySinceUtc(scope, () => false, ManagedEngine) is null);
        Check(CodexTunLauncher.ReadySinceUtc(scope, () => true, _ => false) is null);
        var ready = File.GetLastWriteTimeUtc(route);
        Check(CodexTunLauncher.ReadySinceUtc(scope, () => true, ManagedEngine) == ready);
        Check(!CodexDesktopRestart.NeedsTunRestart(ready, [])
            && !CodexDesktopRestart.NeedsTunRestart(ready, [ready.AddSeconds(1)])
            && CodexDesktopRestart.NeedsTunRestart(ready, [ready.AddSeconds(1), ready.AddSeconds(-1)])
            && CodexDesktopRestart.NeedsTunRestart(ready, [null]));
    }

    private static void Check(bool value) { if (!value) throw new Exception("TUN setup regression."); }
}
