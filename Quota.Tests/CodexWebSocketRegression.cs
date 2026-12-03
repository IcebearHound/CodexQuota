using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Quota.Core;
using static Quota.Core.CodexWebSocketOutcome;

internal static class CodexWebSocketRegression
{
    internal static async Task Handshake()
    {
        var ws = new Uri("ws://example.invalid:8043/test");
        var wss = new Uri("wss://example.invalid:8443/test");
        await ThroughProxy(ws, async (reader, stream) =>
        {
            var headers = await ReadHeaders(reader);
            // A WebSocket over an HTTP proxy may first use CONNECT, even for non-TLS WS.
            if (headers[0].StartsWith("CONNECT "))
            {
                Check(headers[0] == "CONNECT example.invalid:8043 HTTP/1.1");
                await Respond(stream, "HTTP/1.1 200 Connection Established\r\n\r\n");
                headers = await ReadHeaders(reader);
            }
            Check(headers[0] is "GET /test HTTP/1.1" or "GET http://example.invalid:8043/test HTTP/1.1");
            Check(headers.Contains("Upgrade: websocket", StringComparer.OrdinalIgnoreCase));
            Check(!headers.Any(header => header.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)
                || header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)));
            var key = headers.Single(header => header.StartsWith("Sec-WebSocket-Key: ", StringComparison.OrdinalIgnoreCase)).Split(' ')[1];
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await Respond(stream, $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
        }, Upgraded, 101);

        await ThroughProxy(wss, async (reader, stream) =>
        {
            var headers = await ReadHeaders(reader);
            Check(headers[0] == "CONNECT example.invalid:8443 HTTP/1.1");
            await Respond(stream, "HTTP/1.1 407 Proxy Authentication Required\r\nContent-Length: 0\r\n\r\n");
        }, ProxyAuthentication, 407);

        await ThroughProxy(wss, async (reader, stream) =>
        {
            Check((await ReadHeaders(reader))[0] == "CONNECT example.invalid:8443 HTTP/1.1");
            await Respond(stream, "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\n\r\n");
        }, ProxyTunnel, 401); // A proxy's 401 is not proof that the service was reached.

        foreach (var (status, outcome) in new[] { (401, SignInRequired), (403, Rejected), (302, Rejected), (200, Rejected), (400, RemoteHandshakeIncomplete) })
            await ThroughProxy(ws, async (reader, stream) =>
            {
                var headers = await ReadHeaders(reader);
                if (headers[0].StartsWith("CONNECT "))
                {
                    await Respond(stream, "HTTP/1.1 200 Connection Established\r\n\r\n");
                    await ReadHeaders(reader);
                }
                await Respond(stream, $"HTTP/1.1 {status} Fixture\r\nContent-Length: 0\r\nLocation: http://example.invalid/other\r\n\r\n");
            }, outcome, status, status == 400 ? CodexWebSocketTarget.RemoteControl : CodexWebSocketTarget.Responses);
    }

    internal static async Task Settings(string root)
    {
        var endpoint = new Uri("wss://example.invalid:8443/test");
        var automatic = new WebProxy("http://127.0.0.1:7890") { BypassList = ["example[.]invalid"] };
        Check(CodexWebSocket.ResolveProxy(endpoint, automatic) is null);
        automatic.BypassList = [];
        var route = CodexWebSocket.ResolveProxy(endpoint, automatic)!;
        var home = Directory.CreateDirectory(Path.Combine(root, "websocket-home")).FullName;
        var environment = Environment.GetEnvironmentVariable("WSS_PROXY");
        var start = CodexWebSocket.DesktopStartInfo(Path.Combine(home, "ChatGPT.exe"), route, home);
        Check(!start.UseShellExecute && start.ArgumentList.SequenceEqual(["--proxy-server=http://127.0.0.1:7890"]));
        Check(new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "WS_PROXY", "WSS_PROXY" }
            .All(key => start.Environment[key] == "http://127.0.0.1:7890"));
        Check(start.Environment["NODE_USE_ENV_PROXY"] == "1" && start.Environment["NO_PROXY"] == "localhost,127.0.0.1,::1");
        Check(Environment.GetEnvironmentVariable("WSS_PROXY") == environment);
        await File.WriteAllTextAsync(Path.Combine(home, ".env"), "HTTPS_PROXY=http://other.example:8080");
        try { CodexWebSocket.DesktopStartInfo(Path.Combine(home, "ChatGPT.exe"), route, home); throw new Exception("Conflicting .env must not be overridden."); }
        catch (CodexException error) { Check(error.Diagnostic == CodexDiagnosticCode.DotEnvProxyConflict); }
        foreach (var (url, type) in new[] { ("http://127.0.0.1:7890", "http"), ("https://example.invalid:8080", "http"), ("socks5://[::1]:1080", "socks") })
        {
            using var config = JsonDocument.Parse(CodexWebSocketTunnel.Configuration(CodexProxy.Parse("manual", url)!));
            var proxy = config.RootElement.GetProperty("outbounds")[0];
            var usesTls = proxy.TryGetProperty("tls", out var tls);
            Check(proxy.GetProperty("type").GetString() == type && usesTls == url.StartsWith("https:"));
            if (url.StartsWith("https:")) Check(tls.GetProperty("enabled").GetBoolean() && !tls.TryGetProperty("insecure", out _));
            if (type == "socks") Check(proxy.GetProperty("version").GetString() == "5" && proxy.GetProperty("server").GetString() == "::1");
            var routing = config.RootElement.GetProperty("route");
            Check(routing.GetProperty("final").GetString() == "direct" && routing.GetProperty("auto_detect_interface").GetBoolean());
            var process = routing.GetProperty("rules").EnumerateArray().Single(rule => rule.TryGetProperty("process_path_regex", out _));
            var pattern = process.GetProperty("process_path_regex").GetString()!;
            Check(new[] { @"C:\Apps\ChatGPT.exe", @"D:\Microsoft Store\CODEX.EXE", @"C:\Apps\codex-exec-server.exe" }.All(path => Regex.IsMatch(path, pattern))
                && !Regex.IsMatch(@"C:\Apps\sing-box.exe", pattern));
            Check(process.GetProperty("outbound").GetString() == "codex-quota-proxy" &&
                process.GetProperty("network").GetString() == "tcp" && !process.TryGetProperty("port", out _));
        }
        var engine = Path.Combine(home, "trusted engine", "sing-box.exe");
        var pathWithSpaces = Path.Combine(home, "sample config.json");
        var validate = CodexWebSocketTunnel.StartInfo(engine, pathWithSpaces, elevate: false);
        var launch = CodexWebSocketTunnel.StartInfo(engine, pathWithSpaces, elevate: true);
        Check(!validate.UseShellExecute && validate.ArgumentList.SequenceEqual(["check", "-c", pathWithSpaces]));
        Check(launch.UseShellExecute && launch.Verb == "runas" && launch.ArgumentList.SequenceEqual(["run", "-c", pathWithSpaces]));
    }

    internal static async Task AutoStart(string root)
    {
        var directory = Path.Combine(root, "websocket-startup");
        var store = new AccountStore(directory);
        var settings = store.LoadSettings();
        Check(settings.WebSocketTunnelAutoStart && settings.WebSocketTunnelExecutable is null);
        var engine = Path.Combine(directory, "sing-box.exe");
        await File.WriteAllTextAsync(engine, "Fixture. Never executed.");
        var upstream = CodexProxy.Parse("manual", "http://127.0.0.1:7890")!;
        var resolutions = 0;
        var probes = 0;
        var launches = 0;
        var alreadyRunning = false;
        var reachable = true;
        var turnOffDuringCheck = false;
        Task<CodexTunnelStart?> Run() => CodexWebSocketTunnel.AutoStartAsync(() => settings, () => alreadyRunning,
            (_, _) => { resolutions++; return Task.FromResult<CodexProxy?>(upstream); },
            (_, _) =>
            {
                probes++;
                if (turnOffDuringCheck) settings.WebSocketTunnelAutoStart = false;
                return Task.FromResult(new[] { new CodexWebSocketCheck(CodexWebSocketTarget.Responses, reachable ? SignInRequired : CodexWebSocketOutcome.Timeout) });
            },
            (path, proxy, _) =>
            {
                launches++;
                Check(path == engine && proxy == upstream);
                return Task.FromResult(CodexTunnelStart.Started);
            }, CancellationToken.None);

        Check(await Run() is null && resolutions == 0 && launches == 0, "Default preference alone must not request UAC.");
        settings.WebSocketTunnelExecutable = engine;
        store.SaveSettings(settings); settings = store.LoadSettings();
        Check(await Run() == CodexTunnelStart.Started && probes == 1 && launches == 1, "A configured default starts the checked proxy.");
        alreadyRunning = true;
        Check(await Run() is null && probes == 1 && launches == 1, "A running tunnel must not be started again.");
        alreadyRunning = false;
        reachable = false;
        Check(await Run() == CodexTunnelStart.ProxyUnavailable && probes == 2 && launches == 1, "An unavailable route must not request UAC.");
        reachable = true; turnOffDuringCheck = true;
        Check(await Run() is null && probes == 3 && launches == 1, "Turning off the option during preflight prevents launch.");
        store.SaveSettings(settings); settings = store.LoadSettings();
        Check(await Run() is null && probes == 3 && launches == 1, "The opt-out persists.");
        settings.WebSocketTunnelAutoStart = true;
        settings.CodexProxyMode = "direct";
        Check(await Run() is null && probes == 3 && launches == 1, "Explicit direct mode stays direct.");
    }

    private static async Task ThroughProxy(Uri endpoint, Func<StreamReader, NetworkStream, Task> serve, CodexWebSocketOutcome expected,
        int status, CodexWebSocketTarget target = CodexWebSocketTarget.Responses)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        async Task ServerAsync()
        {
            using var connection = await listener.AcceptTcpClientAsync(stop.Token);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await serve(reader, stream).WaitAsync(stop.Token);
        }
        var server = ServerAsync();
        var proxy = CodexProxy.Parse("manual", $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}")!;
        var result = await CodexWebSocket.ProbeAsync(target, endpoint, proxy, TimeSpan.FromSeconds(4), stop.Token);
        await server;
        Check(result.Outcome == expected && result.Status == status, $"Expected {expected}/{status}, received {result.Outcome}/{result.Status}.");
        Check(!listener.Pending(), "The proxy should be contacted once.");
    }

    private static async Task<string[]> ReadHeaders(StreamReader reader)
    {
        var headers = new List<string>();
        while (await reader.ReadLineAsync() is { Length: > 0 } line) headers.Add(line);
        return headers.ToArray();
    }

    private static Task Respond(Stream stream, string response) => stream.WriteAsync(Encoding.ASCII.GetBytes(response)).AsTask();
    private static void Check(bool value, string message = "WebSocket proxy regression.") { if (!value) throw new Exception(message); }
}
