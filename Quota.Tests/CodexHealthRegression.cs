using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Quota.Core;

internal static class CodexHealthRegression
{
    internal static Task Proxy(string root)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "proxy-home")).FullName;
        var start = new ProcessStartInfo(Environment.ProcessPath!);
        start.Environment["HTTPS_PROXY"] = "http://pre-existing.invalid:9000";
        start.Environment["NO_PROXY"] = "*";
        CodexProxy.Automatic.Apply(start, home);
        Check(start.Environment["HTTPS_PROXY"] == "http://pre-existing.invalid:9000" && start.ArgumentList.Count == 0);
        var manual = CodexProxy.Parse("manual", "socks5://[::1]:1080")!;
        manual.Apply(start, home);
        Check(start.Environment["HTTPS_PROXY"] == "socks5://[::1]:1080" && start.Environment["WSS_PROXY"] == start.Environment["HTTPS_PROXY"]);
        Check(start.Environment["NO_PROXY"]!.Contains("127.0.0.1") && start.ArgumentList.SequenceEqual(["-c", "features.respect_system_proxy=false"]));
        var direct = CodexProxy.Parse("direct", null)!;
        direct.Apply(start, home);
        Check(!start.Environment.ContainsKey("HTTPS_PROXY") && !start.Environment.ContainsKey("ALL_PROXY") && start.Environment["NO_PROXY"] == "*");
        using var directHandler = direct.CreateProbeHandler();
        Check(!directHandler.UseProxy);
        foreach (var invalid in new[] { "", "127.0.0.1:7890", "http://user:pass@host", "http://host:70000", "http://host:0", "http://host/a/..", "http://host?data=1", "socks5://host", "file://host", "http:///host" })
            Check(CodexProxy.Parse("manual", invalid) is null, invalid);
        Check(CodexProxy.Parse("manual", "http://host:7890/")?.Address?.Host == "host");
        var store = new AccountStore(home);
        Check(store.LoadSettings().ReadCodexProxy() == CodexProxy.Automatic);
        store.SaveSettings(new() { CodexProxyMode = "manual", CodexProxyAddress = "http://127.0.0.1:7890" });
        Check(store.LoadSettings().ReadCodexProxy()?.Address?.Port == 7890);
        File.WriteAllText(Path.Combine(home, ".env"), "OPENAI_API_KEY=example\nexport https_proxy=http://example.invalid:8000\n");
        try { direct.Apply(start, home); throw new Exception("A conflicting .env must not silently change the selected route."); }
        catch (CodexException e) { Check(e.Diagnostic == CodexDiagnosticCode.DotEnvProxyConflict && !e.Message.Contains("example.invalid")); }
        CodexProxy.Automatic.Apply(start, home);
        return Task.CompletedTask;
    }

    internal static async Task Network()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = stop.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var respond = Task.Run(async () =>
        {
            using var incoming = await listener.AcceptTcpClientAsync(token);
            using var stream = incoming.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            Check((await reader.ReadLineAsync(token))?.StartsWith("CONNECT chatgpt.com:443 ", StringComparison.Ordinal) == true);
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
        }, token);
        var destination = new Uri("https://chatgpt.com/");
        using var viaProxy = new HttpClient(CodexProxy.Parse("manual", address)!.CreateProbeHandler());
        var check = await CodexHealth.ProbeAsync(viaProxy, destination, CodexProxyMode.Manual, false, TimeSpan.FromSeconds(3), token);
        await respond;
        Check(check.Code == CodexDiagnosticCode.ProxyAuthentication, check.ToString());

        async Task<CodexDiagnosticCode> Probe(Func<CancellationToken, Task<HttpResponseMessage>> reply, bool expectsAuth = false, CodexProxyMode mode = CodexProxyMode.Direct)
        {
            using var client = new HttpClient(new Handler(reply));
            return (await CodexHealth.ProbeAsync(client, destination, mode, expectsAuth, TimeSpan.FromMilliseconds(100), token)).Code;
        }
        Task<CodexDiagnosticCode> Status(HttpStatusCode status, bool expectsAuth = false) => Probe(_ => Task.FromResult(new HttpResponseMessage(status)), expectsAuth);
        Check(await Status(HttpStatusCode.Unauthorized, true) == CodexDiagnosticCode.Ok);
        Check(await Status(HttpStatusCode.Unauthorized) == CodexDiagnosticCode.UnexpectedHttp);
        Check(await Status(HttpStatusCode.Forbidden) == CodexDiagnosticCode.Blocked);
        Check(await Status(HttpStatusCode.TooManyRequests) == CodexDiagnosticCode.RateLimited);
        Check(await Status(HttpStatusCode.BadGateway) == CodexDiagnosticCode.ServiceUnavailable);
        Check(await Status(HttpStatusCode.Redirect) == CodexDiagnosticCode.UnexpectedHttp);
        Check(await Probe(_ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "hidden"), mode: CodexProxyMode.Manual) == CodexDiagnosticCode.ProxyDns);
        Check(await Probe(_ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "hidden")) == CodexDiagnosticCode.Dns);
        Check(await Probe(_ => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "hidden")) == CodexDiagnosticCode.Tls);
        Check(await Probe(async ct => { await Task.Delay(Timeout.Infinite, ct); return new(HttpStatusCode.OK); }) == CodexDiagnosticCode.Timeout);
    }

    internal static Task Audit()
    {
        var hosts = CodexNetworkAudit.ParseHosts(new StringReader("# 127.0.0.1 chatgpt.com\n0.0.0.0 AUTH.OPENAI.COM. localhost # ignore\n::1 a.oaistatic.com exopenai.com chatgpt.com.example.org\ninvalid chatgpt.com"));
        Check(hosts.SequenceEqual([new("auth.openai.com", "0.0.0.0", 2), new("a.oaistatic.com", "::1", 3)]));
        var names = CodexNetworkAudit.ParseDotEnvNames(new StringReader(" # HTTPS_PROXY=ignored\nHTTPS_PROXY=http://secret\nexport\tno_proxy=*\nOPENAI_API_KEY=secret\nCODEX_HOME=ignored\n"));
        Check(names.SequenceEqual(["HTTPS_PROXY", "NO_PROXY"]));
        var (complete, env) = CodexNetworkAudit.ReadEnvironment((name, scope) => (name, scope) switch
        {
            ("HTTPS_PROXY", EnvironmentVariableTarget.Process) => "secret-one",
            ("HTTPS_PROXY", EnvironmentVariableTarget.User) => "secret-two",
            ("CURL_CA_BUNDLE", EnvironmentVariableTarget.Machine) => "not-yet-inherited",
            _ => null
        });
        Check(complete && env.Any(row => row is { Name: "HTTPS_PROXY", Process: true, User: true, ProcessDiffersFromSaved: true }));
        Check(env.Any(row => row is { Name: "CURL_CA_BUNDLE", Process: false, Machine: true, ProcessDiffersFromSaved: true }));
        Check(!JsonSerializer.Serialize(env).Contains("secret"));
        return Task.CompletedTask;
    }

    internal static async Task Projects(string root)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "catalog-home")).FullName;
        var active = Directory.CreateDirectory(Path.Combine(home, "active")).FullName;
        var moved = Path.Combine(home, "moved");
        var file = Path.Combine(home, "not-a-directory");
        File.WriteAllText(file, "contents");
        var selected = await CodexHealth.CheckLocalAsync(home, active, default);
        Check(selected is { Home: CodexDiagnosticCode.Ok, Catalog: CodexDiagnosticCode.CatalogMissing, Selected.Code: CodexDiagnosticCode.Ok });
        Check(CodexHealth.CheckFolder(file) == CodexDiagnosticCode.PathNotDirectory && CodexHealth.CheckFolder("relative") == CodexDiagnosticCode.PathInvalid);
        if (!OperatingSystem.IsWindows()) return;
        Check(CodexHealth.CheckFolder(@"\\host\share\folder") == CodexDiagnosticCode.PathRemote);
        var catalog = Path.Combine(home, CodexSidebarGroupSync.DatabaseName);
        using (var fixture = new SessionDatabaseFixture(catalog))
            fixture.Execute("CREATE TABLE settings (scope TEXT, key TEXT, value TEXT)");
        using (var database = new CodexLocalDatabase(catalog, readOnly: false))
            database.Execute("INSERT INTO settings VALUES ('global', 'local-projects', ?)",
                JsonSerializer.Serialize(new { project = new { rootPaths = new[] { active, moved, active } } }));
        var data = File.ReadAllBytes(catalog);
        var result = await CodexHealth.CheckLocalAsync(home, moved, default);
        Check(result.Catalog == CodexDiagnosticCode.Ok && result.Selected?.Code == CodexDiagnosticCode.PathMissing);
        Check(result.Projects.SequenceEqual([new(active, CodexDiagnosticCode.Ok), new(moved, CodexDiagnosticCode.PathMissing)]));
        Check(data.SequenceEqual(File.ReadAllBytes(catalog)));
        using (var database = new CodexLocalDatabase(catalog, readOnly: false))
            database.Execute("UPDATE settings SET value = ?", "not JSON");
        Check((await CodexHealth.CheckLocalAsync(home, null, default)).Catalog == CodexDiagnosticCode.CatalogInvalid);
    }

    internal static async Task Server(string root)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "diagnostic-cli")).FullName;
        var cli = Environment.ProcessPath!;
        async Task<CodexServerCheck> Run(string mode)
        {
            await using var client = new CodexClient(cli, null, ["--fake", mode], false, CodexProxy.Automatic, true, home);
            return await CodexHealth.ReadServerAsync(client, new(cli, CodexDiagnosticCode.NotChecked, CodexDiagnosticCode.NotChecked,
                CodexDiagnosticCode.NotChecked, CodexDiagnosticCode.NotChecked), home, default);
        }
        Check(await Run("normal") is { Startup: CodexDiagnosticCode.Ok, Config: CodexDiagnosticCode.Ok, ProjectConfig: CodexDiagnosticCode.Ok, Account: CodexDiagnosticCode.Ok });
        Check(await Run("bad-project") is { Config: CodexDiagnosticCode.Ok, ProjectConfig: CodexDiagnosticCode.ConfigInvalid, Account: CodexDiagnosticCode.Ok });
        Check((await Run("logged-out")).Account == CodexDiagnosticCode.SignedOut);
        Check((await Run("workspace-routing-error")).Account == CodexDiagnosticCode.WorkspaceRouting);
        Check((await Run("switched-account")).Account == CodexDiagnosticCode.AccountMismatch);
    }

    private static void Check(bool value, string? reason = null) { if (!value) throw new InvalidOperationException(reason ?? "Diagnostic assertion failed."); }

    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => response(cancellationToken);
    }
}
