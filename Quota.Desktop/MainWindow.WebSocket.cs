using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private const string TunPage = "代理与 TUN";
    private CodexTunProxy[] tunProxies = [];
    private CodexTunProxy? tunSelection, manualTunProxy;
    private string? tunFeedback;
    private bool tunDiscoveryStarted, tunBusy, tunReady, tunWasReady, tunHealthKnown, tunHealthReading, webSocketAutoStartAttempted;
    private DispatcherTimer? tunHealthTimer;
    internal Func<DateTime?>? ReadTunHealth { get; set; }
    private CancellationTokenSource? webSocketAutoStart;

    internal void ShowTunSettings() => ShowSettingsPage(TunPage);

    private void BuildTunSettings(Panel body)
    {
        StartTunHealthMonitor();
        var source = SettingsControls.Section(body, L.F("选择代理", "Choose a proxy"), "wifi",
            L.F("使用正在运行的代理软件；列出多个时请选一项。", "Choose a running proxy app. If several are available, select one."));
        var available = tunProxies.Append(settings.TunProxy).Append(manualTunProxy).OfType<CodexTunProxy>()
            .DistinctBy(item => item.Address).ToArray();
        if (tunSelection is null && available is [var one]) tunSelection = one;
        var list = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var choices = available.Select(item =>
        {
            var name = item.Name.Length == 0 ? L.F("Windows 系统代理", "Windows system proxy") : item.Name;
            var button = new RadioButton
            {
                Content = SettingsControls.Label(name + "  ·  " + item.Address, "link-2", 13),
                GroupName = "tun-proxies", Style = (Style)FindResource("SettingsNavigation"),
                Padding = new Thickness(9, 8, 9, 8), Margin = new Thickness(0, 0, 0, 3),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                IsEnabled = !tunBusy, IsChecked = item.Address == tunSelection?.Address
            };
            AutomationProperties.SetName(button, name + " · " + item.Address);
            list.Children.Add(button);
            return (Item: item, Button: button);
        }).ToArray();
        if (choices.Length > 4)
            source.Children.Add(new ScrollViewer { Content = new Border { Child = list }, MaxHeight = 176,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        else source.Children.Add(list);
        var tools = new WrapPanel();
        var discover = SettingsControls.Action(L.F("重新检测", "Scan again"), "refresh-cw", async () => await RefreshTunProxiesAsync());
        var manual = SettingsControls.Action(L.F("输入代理地址", "Enter proxy address"), "link-2", EnterManualTunProxy);
        discover.IsEnabled = manual.IsEnabled = !tunBusy;
        tools.Children.Add(discover); tools.Children.Add(manual);
        var chooseApplication = SettingsControls.Action(L.F("指定代理启动程序", "Choose proxy executable"), "folder-search", ChooseProxyExecutable);
        chooseApplication.IsEnabled = !demo && !tunBusy;
        chooseApplication.Visibility = tunSelection is { Executable: null } ? Visibility.Visible : Visibility.Collapsed;
        tools.Children.Add(chooseApplication); source.Children.Add(tools);

        var connection = SettingsControls.Section(body, L.F("独立 TUN", "Independent TUN"), "globe",
            tunReady ? L.F("要停止 TUN 或切换代理，请先在 sing-box 窗口按 Ctrl+C。",
                "To stop TUN or switch proxies, press Ctrl+C in the sing-box console first.")
            : L.F("必要时自动下载并校验 sing-box。Windows 会请求管理员授权。",
                "Automatically downloads and verifies sing-box when needed. Windows will ask for administrator approval."));
        var actions = new WrapPanel();
        var start = SettingsControls.Action(L.F("一键开启 TUN", "Start TUN"), "zap", async () => await StartTunFromSettingsAsync(), primary: true);
        start.IsEnabled = !tunBusy && tunSelection is not null;
        start.Visibility = !tunReady && (tunHealthKnown || ReadTunHealth is null) ? Visibility.Visible : Visibility.Collapsed;
        actions.Children.Add(start);
        var open = SettingsControls.Action(L.F("通过 TUN 打开 Codex", "Open Codex with TUN"), "play", async () => await OpenCodexThroughTunAsync(), primary: true);
        open.IsEnabled = !tunBusy;
        open.Visibility = tunReady ? Visibility.Visible : Visibility.Collapsed;
        actions.Children.Add(open);
        connection.Children.Add(actions);
        var readyHint = L.F("TUN 会改变 Windows 路由；要停止，在 sing-box 窗口按 Ctrl+C。",
            "TUN changes Windows routing. To stop it, press Ctrl+C in the sing-box console.");
        string ConnectionText()
        {
            if (tunFeedback is { } feedback) return feedback;
            if (tunReady) return demo ? L.F("演示：TUN 已就绪。", "Preview: TUN is ready.")
                : L.F("TUN 网卡与 sing-box 正在运行。若 Codex 在 TUN 就绪前已打开，将重启它以重新建立连接。",
                    "The TUN adapter and sing-box are running. Codex will restart if it was open before TUN became ready.");
            if (!tunHealthKnown && ReadTunHealth is not null) return L.F("正在检查 TUN 状态…", "Checking TUN status…");
            if (tunWasReady) return L.F("TUN 网卡或 sing-box 已停止。可重新开启 TUN。", "The TUN adapter or sing-box stopped. You can start TUN again.");
            if (available.Length == 0) return L.F("尚未找到代理。可以重新检测或输入地址。", "No proxy found. Scan again or enter an address.");
            return tunSelection is null ? L.F("先从列表选一个代理。", "Select a proxy from the list first.") : readyHint;
        }
        var state = DialogLayout.Text(ConnectionText(), 12, true);
        state.Margin = new Thickness(0);
        AutomationProperties.SetLiveSetting(state, AutomationLiveSetting.Polite);
        connection.Children.Add(state);
        foreach (var choice in choices)
        {
            choice.Button.Checked += (_, _) =>
            {
                tunSelection = choice.Item;
                tunFeedback = null;
                start.IsEnabled = !tunBusy;
                chooseApplication.Visibility = tunSelection.Executable is null ? Visibility.Visible : Visibility.Collapsed;
                state.Text = ConnectionText();
            };
        }

        var launch = new StackPanel();
        var toggle = SettingsControls.CreateToggle(L.F("Codex 默认通过 TUN 启动", "Launch Codex through TUN by default"), "play",
            settings.LaunchCodexWithTun, L.F("从 TUN 入口打开 Codex 时，先启动选定的代理软件，再等 TUN 就绪。",
                "The TUN launcher starts the chosen proxy app and waits for the tunnel before opening Codex."));
        toggle.IsEnabled = !tunBusy && (settings.TunProxy is not null || demo && tunReady || settings.LaunchCodexWithTun);
        toggle.Checked += (_, _) => ChangeDefaultTunLaunch(true);
        toggle.Unchecked += (_, _) => ChangeDefaultTunLaunch(false);
        launch.Children.Add(toggle);
        var hint = DialogLayout.Text(L.F("会在桌面和开始菜单创建 Codex (TUN)。商店版原生固定项请手动换成这个入口。",
            "Adds Codex (TUN) to your desktop and Start menu. Replace Store app pins with this shortcut yourself."), 12, true);
        hint.Margin = new Thickness(0, 6, 0, 0);
        launch.Children.Add(hint);
        if (settings.TunProxy is null && settings.WebSocketTunnelExecutable is not null)
        {
            SettingsControls.Divider(launch);
            SettingsControls.Toggle(launch, L.F("保留旧版 TUN 自动启动", "Keep legacy TUN auto-start"), "power",
                settings.WebSocketTunnelAutoStart, on =>
                {
                    var previous = settings.WebSocketTunnelAutoStart;
                    settings.WebSocketTunnelAutoStart = on;
                    if (!SaveSettings()) settings.WebSocketTunnelAutoStart = previous;
                    else if (!on) webSocketAutoStart?.Cancel();
                    QueueSettingsRender();
                }, L.F("新版代理配置保存后，不再使用旧的启动配置。", "Saving a new proxy replaces the legacy startup configuration."));
        }
        body.Children.Add(SettingsControls.Card(launch));
        if (!tunDiscoveryStarted && !tunBusy)
        {
            tunDiscoveryStarted = true;
            Dispatcher.BeginInvoke(async () => { if (settingsPage == TunPage && settingsWindow is not null) await RefreshTunProxiesAsync(); });
        }
    }

    private async Task RefreshTunProxiesAsync()
    {
        if (tunBusy) return;
        tunBusy = true; tunFeedback = L.F("正在检测代理软件…", "Finding proxy apps…"); QueueSettingsRender();
        try
        {
            tunProxies = demo
                ? [new("v2rayN", "http://127.0.0.1:10809", "v2rayN.exe"), new("Mihomo", "socks5://127.0.0.1:7891", "Mihomo.exe")]
                : await WindowsProxyDiscovery.DiscoverAsync(lifetime.Token);
            var previous = tunSelection ?? settings.TunProxy;
            tunSelection = tunProxies.FirstOrDefault(item => item.Address == previous?.Address)
                ?? (tunProxies.Length == 0 ? previous : tunProxies is [var one] ? one : null);
            tunFeedback = null;
        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception error) when (IsTunError(error))
        { tunFeedback = L.F("检测未完成。可手动输入代理地址。", "Could not finish detection. Enter a proxy address manually."); }
        finally
        {
            tunBusy = false;
            if (!exiting) { QueueSettingsRender(); _ = RefreshTunHealthAsync(); }
        }
    }

    private void EnterManualTunProxy()
    {
        var value = DialogLayout.AskName(AccountDialogOwner, L.F("输入免认证代理地址", "Enter an unauthenticated proxy address"),
            tunSelection?.Address ?? "", maxLength: 260);
        if (value is null) return;
        if (CodexProxy.Parse("manual", value)?.Address is not { } address)
            tunFeedback = L.F("地址无效。示例：http://127.0.0.1:7890", "Invalid address. Example: http://127.0.0.1:7890");
        else
        {
            tunSelection = manualTunProxy = tunProxies.FirstOrDefault(item => item.Route?.Address == address)
                ?? new(L.F("手动代理", "Manual proxy"), address.GetLeftPart(UriPartial.Authority));
            tunFeedback = null;
        }
        QueueSettingsRender();
    }

    private void ChooseProxyExecutable()
    {
        if (demo || tunBusy || tunSelection is not { } selection) return;
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.F("选择你使用的代理客户端", "Choose your proxy client"),
            Filter = L.F("应用程序", "Applications") + " (*.exe)|*.exe",
            CheckFileExists = true
        };
        if (picker.ShowDialog(AccountDialogOwner) != true) return;
        manualTunProxy = tunSelection = selection with
        {
            Name = Path.GetFileNameWithoutExtension(picker.FileName),
            Executable = picker.FileName
        };
        tunProxies = tunProxies.Where(item => item.Address != selection.Address).Append(tunSelection).ToArray();
        QueueSettingsRender();
    }

    private void StartTunHealthMonitor()
    {
        if (ReadTunHealth is null || tunHealthTimer is not null) return;
        tunHealthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        tunHealthTimer.Tick += async (_, _) => await RefreshTunHealthAsync();
        tunHealthTimer.Start();
        _ = RefreshTunHealthAsync();
    }

    private async Task RefreshTunHealthAsync()
    {
        if (exiting || tunBusy || tunHealthReading || ReadTunHealth is not { } probe) return;
        tunHealthReading = true;
        try
        {
            var ready = await Task.Run(probe) is not null;
            if (!exiting && !tunBusy) SetTunReady(ready);
        }
        catch (Exception error) when (IsTunError(error))
        { if (!exiting && !tunBusy) SetTunReady(false); }
        finally { tunHealthReading = false; }
    }

    private void SetTunReady(bool ready)
    {
        var changed = tunReady != ready;
        if (tunHealthKnown && !changed) return;
        tunHealthKnown = true;
        tunReady = ready;
        tunWasReady |= ready;
        if (changed) tunFeedback = null;
        if (settingsPage == TunPage) QueueSettingsRender();
    }

    private async Task StartTunFromSettingsAsync()
    {
        if (tunBusy || tunReady || tunSelection is not { } selection) return;
        tunBusy = true;
        tunFeedback = L.F("正在检查代理并准备 TUN…", "Checking the proxy and preparing TUN…");
        QueueSettingsRender();
        try
        {
            if (demo) { SetTunReady(true); return; }
            var status = await CodexTunLauncher.StartAsync(store.Root, selection, lifetime.Token);
            if (exiting) return;
            tunFeedback = TunMessage(status);
            if (status != CodexTunOutcome.Ready) return;
            var previous = settings.TunProxy;
            settings.TunProxy = selection;
            if (!SaveSettings()) settings.TunProxy = previous;
            SetTunReady(true);
        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception error) when (IsTunError(error))
        { tunFeedback = L.F("未能开启 TUN。请检查代理、管理员权限或其他 VPN。", "Could not start TUN. Check the proxy, administrator permissions, or other VPNs."); }
        finally { tunBusy = false; if (!exiting) QueueSettingsRender(); }
    }

    private async Task OpenCodexThroughTunAsync()
    {
        if (tunBusy || !tunReady || demo) return;
        if (UpdateWouldInterruptAccountChanges || appUpdateState.Phase == "installing")
        {
            tunFeedback = L.F("请等当前账号操作或更新完成后，再通过 TUN 打开 Codex。",
                "Finish the current account operation or update before opening Codex with TUN.");
            QueueSettingsRender();
            return;
        }
        switching = tunBusy = true;
        tunFeedback = L.F("正在通过 TUN 打开 Codex…", "Opening Codex with TUN…");
        QueueSettingsRender();
        try
        {
            var ready = await Task.Run(ReadTunHealth!);
            if (ready is not { } since) { SetTunReady(false); return; }
            var outcome = await CodexDesktopRestart.OpenForTunAsync(since, token => CaptureRestartSessionAsync(token), lifetime.Token);
            tunFeedback = CodexTunEntry.OpenFailure(outcome);
        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception error) when (IsTunError(error) || error is COMException)
        { tunFeedback = L.F("未能打开或重启 Codex。请稍后重试。", "Could not open or restart Codex. Try again."); }
        finally { switching = tunBusy = false; if (!exiting) QueueSettingsRender(); }
    }

    private void ChangeDefaultTunLaunch(bool on)
    {
        if (on == settings.LaunchCodexWithTun) return;
        try
        {
            if (demo) { settings.LaunchCodexWithTun = on; return; }
            var folders = CodexTunShortcuts.Folders();
            if (on)
            {
                if (CliLocator.FindInstalledDesktop() is not { } codex || CodexDesktopRestart.InstalledApplicationId() is not { } applicationId)
                {
                    tunFeedback = L.F("未找到商店版 Codex；不能创建其 TUN 入口。", "Microsoft Store Codex not found. Its TUN shortcut was not created.");
                    return;
                }
                if (!DialogLayout.Confirm(AccountDialogOwner, L.F("让 Codex 通过 TUN 启动？", "Launch Codex through TUN?"),
                    L.F("将备份并替换当前用户可编辑的 Codex 快捷方式；不会改写 Windows 管理的固定项。关闭此选项可还原。",
                        "Back up and replace editable Codex shortcuts for this user. Windows-managed pins are left alone. Turn this off to restore."),
                    L.F("启用", "Enable"))) return;
                var count = CodexTunShortcuts.Apply(store.Root, Environment.ProcessPath!, codex, applicationId, folders);
                if (count == 0)
                {
                    tunFeedback = L.F("未能创建 TUN 入口；请检查快捷方式目录。", "No TUN shortcut could be created. Check access to your shortcut folders.");
                    return;
                }
                tunFeedback = L.F("已更新 {0} 个可编辑快捷方式。", "{0} editable shortcuts were updated.", count);
            }
            else
            {
                webSocketAutoStart?.Cancel();
                var count = CodexTunShortcuts.Restore(store.Root, folders);
                tunFeedback = L.F("已还原或移除 {0} 个由 CodexQuota 管理的快捷方式。", "Restored or removed {0} CodexQuota-managed shortcuts.", count);
            }
            settings.LaunchCodexWithTun = on;
            if (!SaveSettings())
            {
                settings.LaunchCodexWithTun = !on;
                if (on) CodexTunShortcuts.Restore(store.Root, folders);
            }
        }
        catch (Exception error) when (IsTunError(error) || error is COMException or System.Text.Json.JsonException)
        { tunFeedback = L.F("无法更新快捷方式。请检查当前用户的目录权限。", "Could not update shortcuts. Check access to your shortcut folders."); }
        finally { if (!exiting) QueueSettingsRender(); }
    }

    private async Task TryAutoStartWebSocketAsync()
    {
        if (demo || exiting || webSocketAutoStartAttempted || !(settings.LaunchCodexWithTun && settings.TunProxy is not null ||
            settings.WebSocketTunnelAutoStart && settings.TunProxy is null && settings.WebSocketTunnelExecutable is not null)) return;
        webSocketAutoStartAttempted = true;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        webSocketAutoStart = attempt;
        try
        {
            if (settings.TunProxy is { } selection)
            {
                var status = await CodexTunLauncher.StartAsync(store.Root, selection, attempt.Token);
                if (!exiting && !attempt.IsCancellationRequested && status is not (CodexTunOutcome.Ready or CodexTunOutcome.Cancelled or CodexTunOutcome.Busy))
                    ShowNotice(TunMessage(status), destination: NotificationDestination.Proxy);
            }
            else
            {
                var result = await CodexWebSocketTunnel.AutoStartAsync(() => settings, attempt.Token);
                if (!exiting && !attempt.IsCancellationRequested && result is CodexTunnelStart.ProxyUnavailable or CodexTunnelStart.InvalidEngine or CodexTunnelStart.Failed)
                    ShowNotice(L.F("TUN 未启动。请在「代理与 TUN」重新配置。", "TUN did not start. Set it up again in Proxy & TUN."), destination: NotificationDestination.Proxy);
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
        catch (Exception error) when (IsTunError(error))
        {
            if (!exiting && !attempt.IsCancellationRequested)
                ShowNotice(L.F("TUN 未启动。可在「代理与 TUN」检查代理后重试。", "TUN did not start. Check the proxy in Proxy & TUN."), destination: NotificationDestination.Proxy);
        }
        finally { webSocketAutoStart = null; }
    }

    internal static bool IsTunError(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception or HttpRequestException
        or TimeoutException or InvalidOperationException;

    internal static string TunMessage(CodexTunOutcome status) => status switch
    {
        CodexTunOutcome.Ready => L.F("TUN 已就绪。Codex 的连接可通过已选代理。", "TUN is ready. Codex can use the selected proxy."),
        CodexTunOutcome.ProxyUnavailable => L.F("代理未通过连通性检查；未启动 TUN。", "The proxy failed its connection check. TUN was not started."),
        CodexTunOutcome.ProxyAppUnavailable => L.F("代理软件无法启动。请打开软件并重新检测。", "Could not start the proxy app. Open it and scan again."),
        CodexTunOutcome.InstallFailed => L.F("无法下载或校验 sing-box；未启动 TUN。", "Could not download or verify sing-box. TUN was not started."),
        CodexTunOutcome.Cancelled => L.F("已取消管理员授权。", "Administrator approval was cancelled."),
        CodexTunOutcome.Busy => L.F("另一项 TUN 启动正在进行，请稍后重试。", "Another TUN startup is in progress. Try again shortly."),
        CodexTunOutcome.DifferentTunnel => L.F("已运行的 TUN 使用其他配置。请先在其窗口按 Ctrl+C 停止。", "A TUN is running with other settings. Stop it with Ctrl+C in its console first."),
        _ => L.F("TUN 网卡未就绪。请检查管理员权限、其他 VPN 或 sing-box 窗口。", "The TUN adapter is not ready. Check administrator permissions, other VPNs, or the sing-box console.")
    };
}
