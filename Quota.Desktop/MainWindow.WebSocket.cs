using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private bool webSocketAutoStartAttempted;
    private CancellationTokenSource? webSocketAutoStart;

    internal void ConfigureWebSocketFromGuide(Window owner) => ShowWebSocketSetup(owner, settings.ReadCodexProxy());

    internal void EditWebSocketProxyFromGuide()
    {
        if (demo) return;
        ShowCodexHealth();
        codexHealthWindow?.OpenScanSettings();
    }

    internal bool SetWebSocketAutoStart(bool enabled)
    {
        var previous = settings.WebSocketTunnelAutoStart;
        settings.WebSocketTunnelAutoStart = enabled;
        if (SaveSettings())
        {
            if (!enabled) webSocketAutoStart?.Cancel();
            return true;
        }
        settings.WebSocketTunnelAutoStart = previous;
        return false;
    }

    private void ShowWebSocketSetup(Window owner, CodexProxy? proxy)
    {
        if (demo || exiting) return;
        bool Remember(string executable)
        {
            // A test using a draft route must not enroll a different saved route for auto-start.
            if (proxy != settings.ReadCodexProxy()) return false;
            var previous = settings.WebSocketTunnelExecutable;
            settings.WebSocketTunnelExecutable = executable;
            if (SaveSettings()) return true;
            settings.WebSocketTunnelExecutable = previous;
            return false;
        }
        new CodexWebSocketWindow(owner, proxy, lifetime.Token,
            savedEngine: settings.WebSocketTunnelExecutable, rememberEngine: Remember).ShowDialog();
    }

    private async Task TryAutoStartWebSocketAsync()
    {
        if (demo || exiting || webSocketAutoStartAttempted || !settings.WebSocketTunnelAutoStart ||
            settings.WebSocketTunnelExecutable is null) return;
        webSocketAutoStartAttempted = true;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        webSocketAutoStart = attempt;
        try
        {
            var result = await CodexWebSocketTunnel.AutoStartAsync(() => settings, attempt.Token);
            if (exiting || attempt.IsCancellationRequested) return;
            if (result == CodexTunnelStart.ProxyUnavailable)
                ShowNotice(L.F("WebSocket 代理未启动：所选代理不可用。请启动代理客户端，然后在导览中重试。",
                    "WebSocket proxy did not start: the selected proxy is unavailable. Start it and retry from the guide."));
            else if (result is CodexTunnelStart.InvalidEngine or CodexTunnelStart.Failed)
                ShowNotice(L.F("WebSocket 代理未启动：请在导览中检查 sing-box 和独立 TUN 设置。",
                    "WebSocket proxy did not start. Review sing-box and the tunnel setup in the guide."));
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or TimeoutException)
        {
            if (!exiting && !attempt.IsCancellationRequested)
                ShowNotice(L.F("WebSocket 代理未启动。可在导览中检查代理后重试。", "WebSocket proxy did not start. Check the proxy and retry from the guide."));
        }
        finally { webSocketAutoStart = null; }
    }
}
