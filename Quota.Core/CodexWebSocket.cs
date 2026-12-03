using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace Quota.Core;

public enum CodexWebSocketTarget { Responses, CloudTasks, RemoteControl }
public enum CodexWebSocketOutcome { Upgraded, SignInRequired, RemoteHandshakeIncomplete, NoProxy, Rejected, ProxyAuthentication, ProxyTunnel, Dns, Refused, Tls, Timeout, Network }
public sealed record CodexWebSocketCheck(CodexWebSocketTarget Target, CodexWebSocketOutcome Outcome, int? Status = null)
{
    public bool ReachedService => Outcome is CodexWebSocketOutcome.Upgraded or CodexWebSocketOutcome.SignInRequired;
}

public static class CodexWebSocket
{
    private static readonly (CodexWebSocketTarget Target, Uri Endpoint)[] Endpoints =
    [
        (CodexWebSocketTarget.Responses, new("wss://chatgpt.com/backend-api/codex/responses")),
        (CodexWebSocketTarget.CloudTasks, new("wss://codex-cloud-backend.chatgpt.com/")),
        (CodexWebSocketTarget.RemoteControl, new("wss://chatgpt.com/backend-api/wham/remote/control/server"))
    ];

    public static async Task<CodexWebSocketCheck[]> CheckAsync(CodexProxy proxy, CancellationToken token) =>
        await Task.WhenAll(Endpoints.Select(async item =>
        {
            CodexProxy? route;
            try
            {
                route = proxy.Mode == CodexProxyMode.Automatic
                    ? await Task.Run(() => ResolveProxy(item.Endpoint, HttpClient.DefaultProxy), token)
                        .WaitAsync(TimeSpan.FromSeconds(8), token).ConfigureAwait(false)
                    : proxy;
            }
            catch (TimeoutException) { return new(item.Target, CodexWebSocketOutcome.Timeout); }
            return proxy.Mode == CodexProxyMode.Automatic && route is null
                ? new(item.Target, CodexWebSocketOutcome.NoProxy)
                : await ProbeAsync(item.Target, item.Endpoint, route!, TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
        })).ConfigureAwait(false);

    // PAC and system proxies are resolved for the HTTPS CONNECT destination. A bypass is
    // not a successful proxy check, and must never silently turn into a direct request.
    internal static CodexProxy? ResolveProxy(Uri endpoint, IWebProxy systemProxy)
    {
        var destination = new UriBuilder(endpoint) { Scheme = Uri.UriSchemeHttps }.Uri;
        if (systemProxy.IsBypassed(destination) || systemProxy.GetProxy(destination) is not { } address || address == destination)
            return null;
        return CodexProxy.Parse("manual", address.AbsoluteUri);
    }

    public static async Task<CodexProxy?> DesktopProxyAsync(CodexProxy proxy, CancellationToken token)
    {
        if (proxy.Mode != CodexProxyMode.Automatic) return proxy.Mode == CodexProxyMode.Manual ? proxy : null;
        var routes = await Task.Run(() => Endpoints.Select(item => ResolveProxy(item.Endpoint, HttpClient.DefaultProxy)).Distinct().ToArray(), token)
            .WaitAsync(TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
        // A single process environment cannot represent per-destination PAC rules.
        return routes.Length == 1 ? routes[0] : null;
    }

    public static ProcessStartInfo DesktopStartInfo(string executable, CodexProxy proxy, string home)
    {
        if (proxy.Mode != CodexProxyMode.Manual || proxy.Address is not { } uri)
            throw new ArgumentException("An explicit proxy is required to launch Codex Desktop.", nameof(proxy));
        var address = uri.GetLeftPart(UriPartial.Authority);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        proxy.ApplyEnvironment(start, home);
        // Chromium, Node's global HTTP agent (where supported), and the Rust child
        // process use different proxy inputs. TUN is needed for sockets ignoring all three.
        start.ArgumentList.Add("--proxy-server=" + address);
        if (uri.Scheme is "http" or "https") start.Environment["NODE_USE_ENV_PROXY"] = "1";
        else start.Environment.Remove("NODE_USE_ENV_PROXY");
        return start;
    }

    internal static async Task<CodexWebSocketCheck> ProbeAsync(CodexWebSocketTarget target, Uri endpoint,
        CodexProxy proxy, TimeSpan timeout, CancellationToken token)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = proxy.Mode != CodexProxyMode.Direct };
        if (proxy.Mode == CodexProxyMode.Manual) handler.Proxy = new WebProxy(proxy.Address!);
        using var invoker = new HttpMessageInvoker(handler);
        using var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(timeout);
        try
        {
            await ws.ConnectAsync(endpoint, invoker, stop.Token).ConfigureAwait(false);
            return new(target, CodexWebSocketOutcome.Upgraded, 101);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(target, CodexWebSocketOutcome.Timeout); }
        catch (WebSocketException error)
        {
            token.ThrowIfCancellationRequested();
            if (stop.IsCancellationRequested) return new(target, CodexWebSocketOutcome.Timeout);
            var request = error.InnerException as HttpRequestException;
            var status = (int?)request?.StatusCode ?? (ws.HttpStatusCode != 0 ? (int)ws.HttpStatusCode : null);
            var outcome = status switch
            {
                407 => CodexWebSocketOutcome.ProxyAuthentication,
                _ when request?.HttpRequestError == HttpRequestError.ProxyTunnelError => CodexWebSocketOutcome.ProxyTunnel,
                401 => CodexWebSocketOutcome.SignInRequired,
                400 when target == CodexWebSocketTarget.RemoteControl => CodexWebSocketOutcome.RemoteHandshakeIncomplete,
                not null => CodexWebSocketOutcome.Rejected,
                _ when request?.HttpRequestError == HttpRequestError.NameResolutionError => CodexWebSocketOutcome.Dns,
                _ when request?.HttpRequestError == HttpRequestError.SecureConnectionError => CodexWebSocketOutcome.Tls,
                _ when error.GetBaseException() is SocketException { SocketErrorCode: SocketError.ConnectionRefused } => CodexWebSocketOutcome.Refused,
                _ => CodexWebSocketOutcome.Network
            };
            return new(target, outcome, status);
        }
    }

}
