using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using Quota.Core;

namespace Quota.Desktop;

internal sealed class CodexWebSocketWindow : Window
{
    private readonly CodexProxy? proxy;
    private readonly Func<CodexProxy, CancellationToken, Task<CodexWebSocketCheck[]>> check;
    private readonly Func<bool> tunnelReady;
    private readonly Func<string, bool>? rememberEngine;
    private readonly CancellationTokenSource lifetime;
    private readonly Panel actions = new WrapPanel(), tunActions = new WrapPanel();
    private readonly StackPanel results = new();
    private readonly TextBlock feedback = DialogLayout.Text("", 12, muted: true);
    private bool closed;
    private string? enginePath;

    internal CodexWebSocketWindow(Window owner, CodexProxy? proxy, CancellationToken token,
        Func<CodexProxy, CancellationToken, Task<CodexWebSocketCheck[]>>? check = null, Func<bool>? tunnelReady = null,
        string? savedEngine = null, Func<string, bool>? rememberEngine = null)
    {
        this.proxy = proxy;
        this.check = check ?? CodexWebSocket.CheckAsync;
        this.tunnelReady = tunnelReady ?? CodexWebSocketTunnel.IsAdapterUp;
        this.rememberEngine = rememberEngine;
        enginePath = CodexWebSocketTunnel.IsEngineFile(savedEngine) ? savedEngine : null;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Closed += (_, _) => { closed = true; lifetime.Cancel(); lifetime.Dispose(); };
        DialogLayout.Configure(this, owner, L.F("WebSocket 代理", "WebSocket proxy"), 660);
        if (Owner is null) { Owner = owner; WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        var content = new StackPanel { Margin = new Thickness(20, 12, 20, 14) };
        DialogLayout.Frame(this, content);

        var route = proxy?.Mode switch
        {
            CodexProxyMode.Manual => L.F("当前代理：{0}", "Selected proxy: {0}", proxy.Address!.GetLeftPart(UriPartial.Authority)),
            CodexProxyMode.Automatic => L.F("当前代理：自动检测", "Selected proxy: automatic"),
            CodexProxyMode.Direct => L.F("当前是直连模式。请先在扫描设置中选择代理。", "Direct mode is selected. Choose a proxy in Scan settings first."),
            _ => L.F("代理地址无效，请先更正扫描设置。", "The proxy address is invalid. Correct it in Scan settings first.")
        };
        var probe = new StackPanel();
        probe.Children.Add(SettingsControls.Heading(L.F("检查代理与启动", "Test proxy and launch"), "activity", route));
        var test = SettingsControls.Action(L.F("测试代理", "Test proxy"), "activity", async () => await CheckAsync(proxy!, throughTun: false));
        var launch = SettingsControls.Action(L.F("用代理启动 Codex", "Launch Codex with proxy"), "play", async () => await LaunchAsync());
        launch.IsEnabled = test.IsEnabled = proxy?.Mode is CodexProxyMode.Manual or CodexProxyMode.Automatic;
        actions.Children.Add(test);
        actions.Children.Add(launch);
        probe.Children.Add(actions);
        probe.Children.Add(DialogLayout.Text(L.F("启动前请完全退出 Codex。启动设置只影响新进程；不读取代理设置的连接请使用下方 TUN 方案。",
            "Fully quit Codex before launching. This only changes the new process; use TUN below for connections that ignore app proxy settings."), 12, muted: true));
        content.Children.Add(SettingsControls.Card(probe));

        var tun = new StackPanel();
        tun.Children.Add(SettingsControls.Heading(L.F("独立 TUN", "Independent TUN"), "globe",
            L.F("用 sing-box 接管 Codex、ChatGPT 和远程连接的 TCP 流量，转给当前代理。不依赖代理软件的 TUN 开关。",
                "Use sing-box to forward TCP from Codex, ChatGPT, and remote connections to the selected proxy, regardless of your proxy app’s TUN settings.")));
        tun.Children.Add(DialogLayout.Text(L.F(
            "请准备可信的 sing-box.exe 和免认证的 HTTP、HTTPS 或 SOCKS5 入口。先停用其他 TUN/VPN；要停止独立 TUN，请在 sing-box 窗口按 Ctrl+C。",
            "Requires a proxy endpoint without credentials (HTTP, HTTPS, or SOCKS5) and a trusted sing-box.exe. Stop other TUN/VPN sessions first. Press Ctrl+C in the sing-box console to stop."), 12, muted: true));
        var enable = SettingsControls.Action(L.F("启动独立 TUN", "Start independent TUN"), "zap", async () => await StartTunnelAsync());
        enable.IsEnabled = test.IsEnabled;
        tunActions.Children.Add(enable);
        if (enginePath is not null)
        {
            var change = SettingsControls.Action(L.F("更换 sing-box", "Change sing-box"), "folder-search", async () =>
            {
                var previous = enginePath;
                enginePath = null;
                await StartTunnelAsync();
                enginePath ??= previous;
            });
            change.IsEnabled = test.IsEnabled;
            tunActions.Children.Add(change);
        }
        tunActions.Children.Add(SettingsControls.Action(L.F("TUN 已开启，复查", "Recheck with TUN on"), "activity",
            async () =>
            {
                if (!this.tunnelReady())
                {
                    feedback.Text = L.F("独立 TUN 网卡尚未就绪。请查看 sing-box 窗口。", "The independent TUN adapter is not up. Check the sing-box console.");
                    results.Children.Clear();
                    return;
                }
                await CheckAsync(new(CodexProxyMode.Direct, null), throughTun: true);
            }));
        tun.Children.Add(tunActions);
        content.Children.Add(SettingsControls.Card(tun));
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        content.Children.Add(feedback);
        content.Children.Add(results);
    }

    private Task CheckAsync(CodexProxy route, bool throughTun) => RunAsync(async token =>
    {
        var checks = await check(route, token);
        if (closed) return;
        feedback.Text = throughTun
            ? L.F("已按当前系统路由探测。请在 sing-box 窗口核对命中 codex-quota-proxy，再到 Codex 中验证实际会话和远程连接。",
                "Probed using the current network route. Check the sing-box console for codex-quota-proxy, then verify a chat and a remote connection in Codex.")
            : L.F("这是匿名探测。只有 HTTP 101 表示 WebSocket 已建立；登录后的连接请在 Codex 内复查。",
                "Anonymous probe. Only HTTP 101 confirms a WebSocket upgrade. Check the signed-in connection in Codex.");
        foreach (var item in checks)
        {
            var label = item.Target switch
            {
                CodexWebSocketTarget.Responses => L.F("Codex 会话", "Codex Responses"),
                CodexWebSocketTarget.CloudTasks => L.F("桌面云端任务", "Desktop cloud tasks"),
                _ => L.F("远程控制", "Remote Control")
            };
            var status = item.Status is { } code ? $" · HTTP {code}" : "";
            results.Children.Add(SettingsControls.Heading(label, item.Outcome == CodexWebSocketOutcome.Upgraded ? "check" : "info",
                Describe(item.Outcome) + status));
        }
    });

    private async Task StartTunnelAsync()
    {
        if (CodexWebSocketTunnel.IsRunning)
        {
            feedback.Text = L.F("已有独立 TUN。请先在 sing-box 窗口按 Ctrl+C 停止。", "The independent tunnel is already running. Stop it with Ctrl+C in its console.");
            return;
        }
        if (enginePath is null)
        {
            var picker = new OpenFileDialog
            {
                Title = L.F("选择你信任的 sing-box.exe", "Choose a trusted sing-box.exe"),
                Filter = "sing-box (sing-box.exe)|sing-box.exe",
                CheckFileExists = true
            };
            if (picker.ShowDialog(this) != true) return;
            if (!CodexWebSocketTunnel.IsEngineFile(picker.FileName))
            {
                feedback.Text = L.F("请选择本机有效的 sing-box.exe。", "Choose a valid local sing-box.exe.");
                return;
            }
            enginePath = picker.FileName;
        }
        var executable = enginePath;
        await RunAsync(async token =>
        {
            var route = await CodexWebSocket.DesktopProxyAsync(proxy!, token);
            if (closed) return;
            if (route?.Address is not { } address)
            {
                feedback.Text = L.F("无法选出同一个代理。请在扫描设置中填写手动代理。", "No single route matches the endpoints. Enter a manual proxy in Scan settings.");
                return;
            }
            if (!DialogLayout.Confirm(this, L.F("启动独立 TUN？", "Start the independent tunnel?"),
                L.F("将以管理员权限启动 {0}，使用 {1}。它会接管 Windows 默认路由；只有匹配的流量走代理，其他流量直出。启动时网络可能短暂中断。",
                    "Run {0} as administrator with {1}. The tunnel changes the Windows default routes, proxies matched traffic, and sends other traffic directly. Network access may briefly drop.",
                    executable, address.GetLeftPart(UriPartial.Authority)), L.F("启动", "Start")))
            {
                if (!closed) feedback.Text = L.F("已取消，路由未改变。", "Cancelled. Routes were not changed.");
                return;
            }
            var checks = await check(route, token);
            if (closed) return;
            if (!checks.Any(item => item.Target == CodexWebSocketTarget.Responses && item.ReachedService))
            {
                feedback.Text = L.F("所选代理无法到达会话端点，没有启动 TUN。请先用「测试代理」排查。", "The selected proxy did not reach Responses. TUN was not started. Use Test proxy to diagnose it.");
                return;
            }
            var start = await CodexWebSocketTunnel.StartAsync(executable, route, token);
            if (closed) return;
            if (start == CodexTunnelStart.InvalidEngine) enginePath = null;
            var retained = start != CodexTunnelStart.Started || rememberEngine?.Invoke(executable) != false;
            feedback.Text = start switch
            {
                CodexTunnelStart.Started when !retained => L.F("已启动 sing-box，但未保存下次启动所需的配置。",
                    "sing-box started, but the configuration for next time could not be saved."),
                CodexTunnelStart.Started => L.F("已启动 sing-box。待网卡就绪后复查；停止请在它的窗口按 Ctrl+C。",
                    "sing-box started. Recheck once the adapter is up; press Ctrl+C in its console to stop."),
                CodexTunnelStart.AlreadyRunning => L.F("已有独立 TUN 正在运行。", "The independent tunnel is already running."),
                CodexTunnelStart.Cancelled => L.F("已取消管理员授权，未启动 TUN。", "Administrator approval was cancelled; the tunnel did not start."),
                CodexTunnelStart.InvalidEngine => L.F("sing-box 配置检查失败。请选择支持 TUN 的 1.13 或更新版本。", "sing-box rejected the configuration. Select a TUN-capable sing-box 1.13 or newer."),
                _ => L.F("sing-box 提前退出，TUN 未就绪。请检查管理员权限、适配器及其他 VPN。", "sing-box exited before TUN was ready. Check permissions, adapters, and other VPNs.")
            };
        });
    }

    private Task LaunchAsync() => RunAsync(async token =>
    {
        var route = await CodexWebSocket.DesktopProxyAsync(proxy!, token);
        if (closed) return;
        if (route is null)
        {
            feedback.Text = L.F("无法选出同一个代理。请指定手动代理，或使用 TUN。", "No single proxy fits these endpoints. Choose a manual proxy or use TUN.");
            return;
        }
        var executable = CliLocator.FindInstalledDesktop();
        if (executable is null)
        {
            feedback.Text = L.F("未找到 Microsoft Store 安装的 Codex。可用 TUN 连接其他安装。", "Microsoft Store Codex was not found. TUN works with other installations.");
            return;
        }
        var checks = await check(route, token);
        if (closed) return;
        if (!checks.Any(item => item.Target == CodexWebSocketTarget.Responses && item.ReachedService))
        {
            feedback.Text = L.F("会话端点未通过代理检查。请先用「测试代理」查看原因。", "The Responses endpoint could not be reached through the proxy. Use Test proxy to see why.");
            return;
        }
        if (DesktopIsRunning(executable))
        {
            feedback.Text = L.F("Codex 仍在运行。请从托盘完全退出后重试。", "Codex is still running. Quit it from the tray, then try again.");
            return;
        }
        try
        {
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(CodexWebSocket.DesktopStartInfo(executable, route, AccountSwitcher.CurrentHome));
            feedback.Text = L.F("已请求启动 Codex。请发送一条消息并试连远程设备；若仍失败，使用 TUN。",
                "Codex launch requested. Send a message and try connecting a remote device. If either fails, use TUN.");
        }
        catch (CodexException)
        {
            feedback.Text = L.F("Codex 的 .env 可能覆盖代理设置。请检查 .env，或使用 TUN。", "The Codex .env may override the proxy. Review it or use TUN.");
        }
    });

    private static bool DesktopIsRunning(string executable)
    {
        var peers = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
        try { return peers.Any(process => !process.HasExited); }
        finally { foreach (var process in peers) process.Dispose(); }
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        var token = lifetime.Token;
        feedback.Text = L.F("正在探测 WebSocket…", "Checking WebSocket endpoints…");
        results.Children.Clear();
        actions.IsEnabled = tunActions.IsEnabled = false;
        try { await work(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (TimeoutException)
        {
            if (!closed) feedback.Text = L.F("解析自动代理超时。请试用手动代理。", "Automatic proxy resolution timed out. Try a manual proxy.");
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException)
        {
            if (!closed) feedback.Text = L.F("无法完成操作。请确认代理客户端已启动、Codex 可以正常打开。", "Could not finish. Check that the proxy is running and Codex can open normally.");
        }
        finally { if (!closed) actions.IsEnabled = tunActions.IsEnabled = true; }
    }

    private static string Describe(CodexWebSocketOutcome outcome) => outcome switch
    {
        CodexWebSocketOutcome.Upgraded => L.F("WebSocket 已建立", "WebSocket upgraded"),
        CodexWebSocketOutcome.SignInRequired => L.F("已到达服务，需登录", "Service reached; sign-in required"),
        CodexWebSocketOutcome.RemoteHandshakeIncomplete => L.F("远程服务有响应，需在 Codex 中验证握手", "Remote endpoint responded; verify the handshake in Codex"),
        CodexWebSocketOutcome.NoProxy => L.F("自动设置没有为此地址选择代理", "Automatic settings selected no proxy for this address"),
        CodexWebSocketOutcome.Rejected => L.F("升级请求被拒绝或返回了普通 HTTP 响应", "Upgrade rejected or answered with ordinary HTTP"),
        CodexWebSocketOutcome.ProxyAuthentication => L.F("代理要求身份验证", "Proxy authentication required"),
        CodexWebSocketOutcome.ProxyTunnel => L.F("代理未能建立隧道", "Proxy could not establish a tunnel"),
        CodexWebSocketOutcome.Dns => L.F("无法解析地址", "Address could not be resolved"),
        CodexWebSocketOutcome.Refused => L.F("连接被拒绝", "Connection refused"),
        CodexWebSocketOutcome.Tls => L.F("TLS 校验失败", "TLS validation failed"),
        CodexWebSocketOutcome.Timeout => L.F("连接超时", "Connection timed out"),
        _ => L.F("连接失败", "Connection failed")
    };
}
