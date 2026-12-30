using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Quota.Core;

namespace Quota.Desktop;

internal static class CodexTunEntry
{
    internal static async Task LaunchAsync(App app, string dataRoot)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        using var lifetime = new CancellationTokenSource();
        var progress = DialogLayout.Create(null, L.F("通过 TUN 启动 Codex", "Launch Codex with TUN"), 435);
        var body = new StackPanel { Margin = new Thickness(20) };
        body.Children.Add(DialogLayout.Text(L.F("正在准备连接", "Preparing the connection"), 19));
        body.Children.Add(DialogLayout.Text(L.F("等 TUN 就绪后再打开 Codex；若它之前已在运行，将重启以重新建立连接。",
            "Codex opens when TUN is ready. If it was already running, it restarts to reconnect."), 13, true));
        body.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4 });
        DialogLayout.Frame(progress, body);
        progress.Closed += (_, _) => lifetime.Cancel();
        progress.Show();
        string? error = null;
        try
        {
            var store = new AccountStore(dataRoot);
            var settings = store.LoadSettings();
            L.Apply(settings.Language);
            if (CodexDesktopRestart.InstalledApplicationId() is null)
                error = L.F("未找到商店版 Codex。", "Microsoft Store Codex was not found.");
            else if (settings.TunProxy is not { } selection)
                error = L.F("还未配置代理。请先打开「设置 → 代理与 TUN」。", "Set up a proxy in Settings → Proxy & TUN first.");
            else
            {
                var status = await CodexTunLauncher.StartAsync(store.Root, selection, lifetime.Token);
                lifetime.Token.ThrowIfCancellationRequested();
                if (status != CodexTunOutcome.Ready) error = MainWindow.TunMessage(status);
                else if (CodexTunLauncher.ReadySinceUtc(store.Root) is { } ready)
                    error = OpenFailure(await CodexDesktopRestart.OpenForTunAsync(ready, null, lifetime.Token));
                else error = MainWindow.TunMessage(CodexTunOutcome.TunnelNotReady);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception failure) when (MainWindow.IsTunError(failure) || failure is System.Runtime.InteropServices.COMException)
        { error = L.F("未能通过 TUN 启动。请在「代理与 TUN」检查配置。", "Could not launch with TUN. Check the setup in Proxy & TUN."); }
        finally
        {
            if (progress.IsVisible)
            {
                if (error is not null) DialogLayout.Alert(progress, progress.Title, error);
                progress.Close();
            }
            app.Shutdown(error is null ? 0 : 1);
        }
    }

    internal static string? OpenFailure(CodexRestartOutcome outcome) => outcome switch
    {
        CodexRestartOutcome.ProfileBusy => L.F("Codex 个人资料仍被占用。请完全退出 Codex，再通过 TUN 打开。",
            "The Codex profile is still in use. Quit Codex completely, then open it with TUN again."),
        CodexRestartOutcome.StartupDialog => MainWindow.CodexStartupDialogMessage,
        CodexRestartOutcome.WindowNotShown => MainWindow.CodexWindowNotShownMessage,
        CodexRestartOutcome.Unavailable => L.F("未找到可用的商店版 Codex 启动入口。", "The Microsoft Store Codex launch entry was not found."),
        CodexRestartOutcome.StillRunning => L.F("未能退出 Codex。请退出 Codex 后，再通过 TUN 打开。",
            "Codex did not close. Quit Codex, then open it with TUN again."),
        CodexRestartOutcome.SessionUnavailable => L.F("Codex 已通过 TUN 重启。请手动打开原会话。",
            "Codex restarted with TUN. Reopen your previous chat manually."),
        _ => null
    };
}
