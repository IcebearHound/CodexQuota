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
        body.Children.Add(DialogLayout.Text(L.F("先启动代理软件，等 TUN 就绪后再打开 Codex。", "Starting the proxy app and waiting for TUN before opening Codex."), 13, true));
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
                else if (!CodexDesktopRestart.OpenInstalledDesktop()) error = L.F("无法打开商店版 Codex。", "Could not open Microsoft Store Codex.");
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception failure) when (MainWindow.IsTunError(failure))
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
}
