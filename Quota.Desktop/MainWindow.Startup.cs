using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private Task startupRegistration = Task.CompletedTask;

    private sealed record StartupRead(Task<string?> Cli, Task<UsageSnapshot> Quota);

    private StartupRead? BeginStartupRead()
    {
        // Keep the original launch order when a tunnel needs to start first.
        if (demo || settings.PendingCodexRestartAt is not null || !settings.TaskbarWidgetEnabled || Application.Current is not App { EarlyStrip: { Active: true } strip }
            || settings.LaunchCodexWithTun || settings.WebSocketTunnelAutoStart && settings.WebSocketTunnelExecutable is not null) return null;
        var preferred = settings.CodexPath;
        var cli = Task.Run(() => CliLocator.Find(preferred));
        async Task<UsageSnapshot> Read()
        {
            var path = await cli.ConfigureAwait(false);
            if (path is null) throw new OperationCanceledException(); // The batch reports the missing CLI.
            var snapshot = await service.RefreshAsync(path, new() { Id = "current" }, lifetime.Token).ConfigureAwait(false);
            strip.ShowQuota(snapshot);
            return snapshot;
        }
        return new(cli, Read());
    }

    private async Task StartServicesAsync(bool background, StartupRead? first)
    {
        var batch = first is null ? null : RefreshBatchAsync(false, false, first);
        startupRegistration = RefreshStartupRegistrationAsync();
        // Let WPF paint the cached panel and process Explorer's layout callback first.
        // ContentRendered alone isn't a startup signal: tray launches hide the main window.
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        if (exiting) return;
        if (!background && deferredStartupGuide && IsVisible)
        {
            ShowUserGuide();
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (exiting) return;
        }
        _ = InitializeAppUpdatesAsync();
        if (settings.TunProxy is not null) StartTunHealthMonitor();
        if (!background || settings.LaunchCodexWithTun) _ = TryAutoStartWebSocketAsync();
        if (!background && useInstalledWeatherDefault) _ = ApplyFreshInstallWeatherDefaultAsync(AppContext.BaseDirectory);
        if (demo) return;
        _ = RestoreImportedNamesAsync();
        _ = ReadPromotionalResetAsync();
        if (store.RecoveryNotice is { } notice) ShowNotice(notice);
        StartMonitoringQuotaConnection();
        _ = RefreshApiAccountsAsync();
        await (batch ?? RefreshQuotasAsync(unsyncedOnly: false));
    }

    private async Task RefreshStartupRegistrationAsync()
    {
        var args = Environment.GetCommandLineArgs();
        // Don't write Run while Explorer is enumerating it, or migrate a candidate that may roll back.
        if (demo || Array.Exists(args, arg => arg is "--data-dir" or "--background" or "--update-health")) return;
        try { await Task.Run(() => StartupRegistration.ForCurrentProcess().RefreshRegisteredPath()); }
        catch (Exception error) when (StartupRegistration.IsAccessFailure(error))
        {
            if (!exiting) ShowNotice(L.F("未能更新登录启动任务。可以在设置中重试。", "Could not update the sign-in task. Retry in Settings."));
        }
    }

    internal async void BuildStartupSetting(Panel parent)
    {
        var registration = StartupRegistration.ForCurrentProcess();
        var toggle = SettingsControls.CreateToggle("开机启动", "power", false);
        var description = L.F("登录 Windows 时直接启动到托盘，不打开主窗口。", "Start in the tray at Windows sign-in without opening the main window.");
        var hint = DialogLayout.Text(description, 12, true);
        hint.Margin = new Thickness(26, 0, 0, 0);
        parent.Children.Add(toggle); parent.Children.Add(hint);
        if (!startupRegistration.IsCompleted)
        {
            toggle.IsEnabled = false;
            await startupRegistration;
            if (exiting) return;
            toggle.IsEnabled = true;
        }
        void ReadState()
        {
            try { toggle.IsChecked = !demo && registration.IsEnabled; }
            catch (Exception error) when (StartupRegistration.IsAccessFailure(error))
            {
                toggle.IsEnabled = false;
                hint.Text = L.F("无法读取开机启动状态，请检查 Windows 任务计划程序。", "Could not read startup status. Check Windows Task Scheduler.");
                hint.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            }
        }
        ReadState();
        var restoring = false;
        void Change(bool enabled)
        {
            if (restoring) return;
            if (demo) { hint.Text = L.F("演示模式，开机启动设置仅供预览。", "Demo mode. Startup changes are previewed here."); return; }
            try
            {
                registration.SetEnabled(enabled);
                hint.Text = description;
                hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            }
            catch (Exception error) when (StartupRegistration.IsAccessFailure(error))
            {
                hint.Text = L.F("未能保存开机启动设置，请检查 Windows 任务计划程序后重试。", "Could not save startup settings. Check Windows Task Scheduler and retry.");
                hint.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            }
            restoring = true;
            ReadState();
            restoring = false;
        }
        toggle.Checked += (_, _) => Change(true);
        toggle.Unchecked += (_, _) => Change(false);
    }
}
