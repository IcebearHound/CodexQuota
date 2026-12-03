using System.Net;
using System.Text;
using Quota.Core;
using static Quota.Core.CodexDiagnosticCode;

internal static class CodexIpv6Regression
{
    private static readonly Ipv6Adapter Lan = new("lan-id", "Wi-Fi 2", 5, true, [IPAddress.Parse("fe80::1")]);
    private static readonly CodexNetworkCheck[] Failed = [new("chatgpt.com", Network), new("auth.openai.com", Ok)];
    private static readonly Uri Proxy = new("http://proxy.example.test:8080");

    internal static async Task Detector()
    {
        var ipv6 = IPAddress.Parse("2001:db8::20");
        var ipv4 = IPAddress.Parse("192.0.2.20");
        Task<CodexIpv6ProxyIssue[]> Detect(IPAddress[] targets, Ipv6Adapter[] nics, uint? index = null, CodexNetworkCheck[]? probes = null, Uri? proxy = null)
            => CodexIpv6Proxy.InspectAsync(probes ?? Failed, _ => proxy ?? Proxy, (_, _) => Task.FromResult(targets), () => nics, _ => index, default);
        Check(await Detect([ipv6], [Lan]) is [var hit] && hit.Adapter == new Ipv6RefreshAdapter(Lan.Id, Lan.Name)
            && hit.Endpoints.SequenceEqual(["chatgpt.com"]), "A link-local address does not reach a global proxy.");
        Check((await Detect([ipv6, ipv4], [Lan])).Length == 0);
        Check((await Detect([ipv6, IPAddress.Parse("::ffff:192.0.2.20")], [Lan])).Length == 0);
        Check((await Detect([], [Lan])).Length == 0);
        Check((await Detect([ipv6], [Lan], proxy: new Uri("http://[::1]:7890"))).Length == 0);
        Check((await Detect([ipv6], [Lan], probes: [new("chatgpt.com", ConnectionRefused)])).Length == 0);
        Check((await Detect([ipv6], [Lan], probes: [new("chatgpt.com", ProxyTunnel, 503)])).Length == 0);
        Check((await Detect([ipv6], [Lan], probes: [new("chatgpt.com", Ok)])).Length == 0);
        Check((await Detect([ipv6], [Lan with { Addresses = [IPAddress.Parse("2001:db8::abcd")] }])).Length == 0);
        Check((await Detect([ipv6], [Lan with { Addresses = [IPAddress.Parse("fd00::abcd")] }])) is [{ Adapter: not null }]);
        Check((await Detect([IPAddress.Parse("fd00::2")], [Lan with { Addresses = [IPAddress.Parse("fd00::1")] }])).Length == 0);
        Check((await Detect([ipv6], [Lan with { Managed = false }])) is [{ Adapter: null }], "No automatic renew for SLAAC-only interfaces.");
        var second = Lan with { Id = "vpn-id", Index = 7, Name = "VPN" };
        Check((await Detect([ipv6], [Lan, second])) is [{ Adapter: null }]);
        Check((await Detect([ipv6], [Lan, second], second.Index)) is [{ Adapter.Name: "VPN" }]);
        Check((await Detect([ipv6], [Lan with { Name = "*Ethernet*" }])) is [{ Adapter: null }]);
        Check((await Detect([], [Lan], proxy: new Uri("http://[2001:db8::20]:7890"))) is [{ Adapter: not null }]);
        Check((await CodexIpv6Proxy.InspectAsync(Failed, _ => null, (_, _) => throw new Exception("A bypassed proxy is not resolved."),
            () => throw new Exception("No proxy means no adapter scan."), _ => null, default)).Length == 0);
    }

    internal static async Task Repair(string root)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, "ipv6-proxy")).FullName;
        var target = new Ipv6RefreshAdapter(Lan.Id, Lan.Name);
        var issue = new CodexIpv6ProxyIssue(Proxy.Host, ["chatgpt.com"], target);
        int repairs = 0, inspections = 0;
        bool stale = false;
        var workflow = new CodexHealthWorkflow((_, _) => Task.FromResult(Failed),
            (cli, _, _, _, _) => Task.FromResult(new CodexServerCheck(cli, Ok, Ok, CodexDiagnosticCode.Timeout, NotChecked)),
            _ => "fixture.exe", _ => null, _ => new(null, null, NetworkFileState.Read, null, [], true, [], NetworkFileState.Missing, []),
            (_, _, _) => { inspections++; return Task.FromResult(stale ? [] : new[] { issue }); },
            adapter => { Check(adapter == target); repairs++; return Task.FromResult(new Ipv6RefreshResult(Ipv6RefreshOutcome.Completed, true)); });
        var settings = new CodexConnectionPreferences("manual", Proxy.AbsoluteUri, null);
        var offline = await workflow.ScanAsync(settings, path, null, true, null, default);
        Check(offline.Ipv6Issues.Count == 0 && inspections == 0 && repairs == 0);
        var scan = await workflow.ScanAsync(settings, path, null, false, null, default);
        Check(scan.Ipv6Issues.SequenceEqual([issue]) && CodexHealthWorkflow.Options(scan) == CodexRepairOptions.None && repairs == 0);
        stale = true;
        Check((await workflow.RefreshIpv6Async(scan, issue, default)).Outcome == Ipv6RefreshOutcome.ScanChanged && repairs == 0);
        stale = false;
        Check((await workflow.RefreshIpv6Async(scan, issue, default)).HasAddress == true && repairs == 1);

        var alias = "Wi-Fi 测试 & adapter '2'";
        var command = CodexIpv6Proxy.CreateRefreshStartInfo(alias);
        Check(command.Verb == "runas" && command.FileName.EndsWith("powershell.exe") &&
            command.ArgumentList.Contains("-NoProfile") && !command.ArgumentList.Contains(alias));
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(command.ArgumentList[^1]));
        Check(!script.Contains(alias) && script.Contains(Convert.ToBase64String(Encoding.Unicode.GetBytes(alias))) &&
            script.IndexOf("'/release6'", StringComparison.Ordinal) < script.IndexOf("'/renew6'", StringComparison.Ordinal) &&
            script.Contains("finally { if (!(Invoke-IpConfig '/renew6'))") && !script.Contains("ExecutionPolicy"));
        try { _ = CodexIpv6Proxy.CreateRefreshStartInfo("Ethernet*"); throw new Exception("Wildcard adapter should be rejected."); }
        catch (ArgumentException) { }
    }

    private static void Check(bool value, string? message = null)
    { if (!value) throw new InvalidOperationException(message ?? "IPv6 assertion failed."); }
}
