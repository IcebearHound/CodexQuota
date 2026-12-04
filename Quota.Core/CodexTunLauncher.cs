using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;

namespace Quota.Core;

public enum CodexTunOutcome { Ready, ProxyUnavailable, ProxyAppUnavailable, InstallFailed, TunnelNotReady, Cancelled, Busy, DifferentTunnel }

public static class CodexTunLauncher
{
    private static string RouteFile(string root) => Path.Combine(root, "tun-current-route");

    public static DateTime? ReadySinceUtc(string root) => ReadySinceUtc(root, CodexWebSocketTunnel.IsAdapterUp, CodexWebSocketTunnel.IsEngineRunning);

    internal static DateTime? ReadySinceUtc(string root, Func<bool> adapterUp, Func<string, bool> engineRunning)
    {
        var route = new FileInfo(RouteFile(root));
        try
        {
            return route.Exists && adapterUp() && engineRunning(SingBoxInstall.InstalledPath(root)) ? route.LastWriteTimeUtc : null;
        }
        catch (NetworkInformationException) { return null; }
    }

    public static async Task<CodexTunOutcome> StartAsync(string root, CodexTunProxy selection, CancellationToken token)
    {
        // The settings page and launcher shortcuts may run concurrently in different processes.
        var lockPath = Path.Combine(root, "tun-start.lock");
        FileStream? gate = null;
        var waiting = Stopwatch.StartNew();
        while (gate is null)
        {
            token.ThrowIfCancellationRequested();
            try { gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            {
                if (waiting.Elapsed >= TimeSpan.FromSeconds(45)) return CodexTunOutcome.Busy;
                await Task.Delay(250, token).ConfigureAwait(false);
            }
        }
        using (gate)
        {
            if (selection.Route is not { Address: { } address } route) return CodexTunOutcome.ProxyUnavailable;
            var session = RouteFile(root);
            if (CodexWebSocketTunnel.IsAdapterUp())
            {
                if (ReadySinceUtc(root) is null || await File.ReadAllTextAsync(session, token).ConfigureAwait(false) != address.AbsoluteUri)
                    return CodexTunOutcome.DifferentTunnel;
                if (!OpenProxy(selection.Executable)) return CodexTunOutcome.ProxyAppUnavailable;
                return await WaitForProxyAsync(route, selection.Executable is not null, token).ConfigureAwait(false)
                    && ReadySinceUtc(root) is not null ? CodexTunOutcome.Ready : CodexTunOutcome.ProxyUnavailable;
            }
            var installedEngine = SingBoxInstall.InstalledPath(root);
            // Keep the active route if the engine is still alive and its adapter
            // is temporarily down. Starting a second engine would not fix that.
            if (CodexWebSocketTunnel.IsEngineRunning(installedEngine)) return CodexTunOutcome.TunnelNotReady;
            File.Delete(session);
            return await StartPreparedAsync(
                () => OpenProxy(selection.Executable),
                () => WaitForProxyAsync(route, selection.Executable is not null, token),
                async () => await SingBoxInstall.EnsureAsync(root, route, token).ConfigureAwait(false),
                engine => CodexWebSocketTunnel.StartAsync(engine, route, token),
                () => WaitForAdapterAsync(installedEngine, token),
                () => File.WriteAllTextAsync(session, address.AbsoluteUri, token), token).ConfigureAwait(false);
        }
    }

    internal static async Task<CodexTunOutcome> StartPreparedAsync(Func<bool> openProxy, Func<Task<bool>> checkProxy,
        Func<Task<string>> install, Func<string, Task<CodexTunnelStart>> start, Func<Task<bool>> waitReady,
        Func<Task> record, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!openProxy()) return CodexTunOutcome.ProxyAppUnavailable;
        if (!await checkProxy().ConfigureAwait(false)) return CodexTunOutcome.ProxyUnavailable;
        string engine;
        try { engine = await install().ConfigureAwait(false); }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
            || error is OperationCanceledException && !token.IsCancellationRequested) { return CodexTunOutcome.InstallFailed; }
        token.ThrowIfCancellationRequested();
        var result = await start(engine).ConfigureAwait(false);
        if (result == CodexTunnelStart.Cancelled) return CodexTunOutcome.Cancelled;
        if (result != CodexTunnelStart.Started)
            return result == CodexTunnelStart.AlreadyRunning ? CodexTunOutcome.DifferentTunnel : CodexTunOutcome.TunnelNotReady;
        if (!await waitReady().ConfigureAwait(false)) return CodexTunOutcome.TunnelNotReady;
        await record().ConfigureAwait(false);
        return CodexTunOutcome.Ready;
    }

    private static bool OpenProxy(string? executable)
    {
        if (executable is null) return true; // Remote proxy or externally managed process.
        if (!Path.IsPathFullyQualified(executable) || !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(executable)) return false;
        try
        {
            var peers = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
            try
            {
                foreach (var peer in peers)
                {
                    try
                    {
                        if (string.Equals(executable, peer.MainModule?.FileName, StringComparison.OrdinalIgnoreCase) && !peer.HasExited)
                            return true;
                    }
                    catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
                }
            }
            finally { foreach (var peer in peers) peer.Dispose(); }
            using var launched = Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(executable)! });
            return launched is not null;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<bool> WaitForProxyAsync(CodexProxy proxy, bool canLaunch, CancellationToken token)
    {
        var address = proxy.Address!;
        if (canLaunch && address.IsLoopback)
        {
            // Waiting for the listener is cheap and avoids five WebSocket attempts while the client boots.
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(14));
            try
            {
                while (true)
                {
                    using var socket = new System.Net.Sockets.TcpClient();
                    try { await socket.ConnectAsync(address.DnsSafeHost, address.Port, startup.Token).ConfigureAwait(false); break; }
                    catch (System.Net.Sockets.SocketException)
                    { await Task.Delay(350, startup.Token).ConfigureAwait(false); }
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        }
        var check = await CodexWebSocket.ProbeAsync(CodexWebSocketTarget.Responses,
            new("wss://chatgpt.com/backend-api/codex/responses"), proxy, TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
        return check.ReachedService;
    }

    private static async Task<bool> WaitForAdapterAsync(string engine, CancellationToken token)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { if (CodexWebSocketTunnel.IsAdapterUp() && CodexWebSocketTunnel.IsEngineRunning(engine)) return true; }
            catch (NetworkInformationException) { return false; }
            if (!CodexWebSocketTunnel.IsRunning) return false;
            await Task.Delay(350, token).ConfigureAwait(false);
        }
        return false;
    }
}
