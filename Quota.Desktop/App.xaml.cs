using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;
public partial class App : System.Windows.Application
{
    public App() { WindowSurface.Register(); SmoothScroll.Register(); }
    private Mutex? instance;
    private EventWaitHandle? wake;
    private RegisteredWaitHandle? wakeRegistration;
    private EventWaitHandle? refresh;
    private RegisteredWaitHandle? refreshRegistration;
    private NotificationWake? notificationWake;
    private RegisteredWaitHandle? notificationWakeRegistration;
    private DispatcherTimer? desktopRecovery;
    private bool shuttingDown;
    private bool showAfterDesktopRecovery;
    private Guid? pendingNotification;
    private EventWaitHandle? updateStop;
    private RegisteredWaitHandle? updateStopRegistration;
    internal QuotaToast? QuotaNotifications { get; private set; }
    private void WakeWindow()
    {
        if (shuttingDown || Dispatcher.HasShutdownStarted) return;
        if (desktopRecovery is not null) { showAfterDesktopRecovery = true; return; }
        if (MainWindow is MainWindow { IsLoaded: true } window) window.ShowFromTray();
    }
    private void ReceiveNotification()
    {
        if (shuttingDown || Dispatcher.HasShutdownStarted) return;
        if (notificationWake?.Take() is not { } id) return;
        pendingNotification = id;
        ShowPendingNotifications();
    }
    private void ShowPendingNotifications()
    {
        if (pendingNotification is not { } id || shuttingDown || desktopRecovery is not null
            || MainWindow is not MainWindow { IsLoaded: true, IsExiting: false } window) return;
        pendingNotification = null;
        window.OpenNotification(id);
    }
    internal void RecoverDesktopWindow(MainWindow previous, bool demo, bool show)
    {
        if (shuttingDown || Dispatcher.HasShutdownStarted || desktopRecovery is not null) return;
        var recovery = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        desktopRecovery = recovery;
        recovery.Tick += (_, _) =>
        {
            recovery.Stop(); desktopRecovery = null;
            if (shuttingDown || Dispatcher.HasShutdownStarted || MainWindow is MainWindow current && current != previous && current.IsLoaded) return;
            var showReplacement = show || showAfterDesktopRecovery; showAfterDesktopRecovery = false;
            var replacement = new MainWindow(demo, background: !showReplacement); MainWindow = replacement;
            ShowMainWindow(replacement, !showReplacement);
        };
        recovery.Start();
    }
    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args is ["--codex-tun", "--data-dir", var tunProfile])
        {
            base.OnStartup(e);
            ThemeService.ApplyAppearance("system", "monochrome", "solid");
            await CodexTunEntry.LaunchAsync(this, tunProfile);
            return;
        }
        if (e.Args is ["--setup-ui", var engine, var existing])
        {
            // The bundle is already loaded; child processes should use the caller's normal cache.
            const string bundleMarker = "CODEXQUOTA_SETUP_ORIGINAL_BUNDLE_DIR";
            if (Environment.GetEnvironmentVariable(bundleMarker) is { Length: > 0 } previous && previous[0] == '=')
            {
                Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", previous.Length == 1 ? null : previous[1..]);
                Environment.SetEnvironmentVariable(bundleMarker, null);
            }
            base.OnStartup(e);
            L.Apply(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "zh-CN" : "en");
            ThemeService.ApplyAppearance("system", "monochrome", "solid");
            var installer = new InstallerWindow(engine, string.IsNullOrWhiteSpace(existing) ? null : existing);
            MainWindow = installer;
            installer.Closed += (_, _) => Shutdown();
            installer.Show();
            return;
        }
        if (e.Args.Length == 2 && e.Args[0] is "--apply-update" or "--recover-update")
        {
            var result = await System.Threading.Tasks.Task.Run(() => UpdateRunner.RunAsync(e.Args[1], e.Args[0] == "--recover-update"));
            if (result == UpdateRunner.RecoveryPermissionDenied)
            {
                L.Apply(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "zh-CN" : "en");
                MessageBox.Show(AppUpdateState.RecoveryPermissionMessage, "Codex Quota", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            Shutdown(result); return;
        }
        if (e.Args is ["--unregister-startup"] or ["--refresh-installed-startup"])
        {
            var exitCode = 0;
            try
            {
                var startup = StartupRegistration.ForCurrentProcess();
                if (e.Args[0] == "--unregister-startup") startup.RemoveForCurrentExecutable();
                else startup.RefreshRegisteredPath(installedCopyOnly: true);
            }
            catch (Exception error) when (StartupRegistration.IsAccessFailure(error)) { exitCode = 1; }
            if (e.Args[0] == "--unregister-startup")
            {
                try { QuotaToast.UnregisterInstalledCopy(); }
                catch (Exception error) when (StartupRegistration.IsAccessFailure(error)) { exitCode = 1; }
            }
            Shutdown(exitCode);
            return;
        }
        var args = e.Args;
        var notificationActivation = args.Length > 0 && args[0] == QuotaToast.OpenArgument;
        string? notificationUri = null;
        if (notificationActivation)
        {
            if (!QuotaToast.TryReadArguments(args, out var profile, out notificationUri)) { Shutdown(); return; }
            args = profile is null ? [] : ["--data-dir", profile];
        }
        var healthIndex = Array.IndexOf(args, "--update-health");
        var healthNonce = healthIndex >= 0 && args.Length > healthIndex + 1 && Guid.TryParseExact(args[healthIndex + 1], "N", out _) ? args[healthIndex + 1] : null;
        if (UpdateMaintenance.BlocksStartup(AppContext.BaseDirectory, healthNonce)) { Shutdown(); return; }
        base.OnStartup(e);
        CodexAppIdentity.Apply();
        var demo = Array.IndexOf(args, "--demo") >= 0;
        var background = notificationActivation || Array.IndexOf(args, "--background") >= 0;
        var instanceName = demo ? "Local\\CodexQuotaWidget.Demo.v2" : "Local\\CodexQuotaWidget.v2";
        var profileSuffix = "";
        var dataIndex = Array.IndexOf(args, "--data-dir");
        var dataDirectory = demo ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CodexQuotaDemo") : AccountStore.DefaultDirectory;
        if (dataIndex >= 0 && args.Length > dataIndex + 1)
        {
            dataDirectory = System.IO.Path.GetFullPath(args[dataIndex + 1]);
            var directory = dataDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar).ToUpperInvariant();
            profileSuffix = "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(directory)))[..16];
            instanceName += profileSuffix;
        }
        if (notificationActivation)
        {
            if (!QuotaToast.TryReadId(notificationUri, profileSuffix, out var id)) { Shutdown(); return; }
            pendingNotification = id;
        }
        notificationWake = new(instanceName + ".Notifications");
        instance = new Mutex(true, instanceName, out var created);
        wake = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + ".Wake");
        refresh = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + ".Refresh");
        if (!created)
        {
            if (pendingNotification is { } id) notificationWake.Send(id);
            else if (background) refresh.Set();
            else wake.Set();
            Shutdown();
            return;
        }
        if (!demo) QuotaNotifications = new(dataDirectory, profileSuffix);
        wakeRegistration = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => Dispatcher.BeginInvoke(WakeWindow), null, Timeout.Infinite, false);
        notificationWakeRegistration = ThreadPool.RegisterWaitForSingleObject(notificationWake.Signal, (_, _) => Dispatcher.BeginInvoke(ReceiveNotification), null, Timeout.Infinite, false);
        refreshRegistration = ThreadPool.RegisterWaitForSingleObject(refresh, (_, _) => Dispatcher.BeginInvoke(async () => { if (MainWindow is MainWindow { IsLoaded: true } window) await window.RefreshFromWidgetAsync(); }), null, Timeout.Infinite, false);
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            try { System.IO.Directory.CreateDirectory(dataDirectory); System.IO.File.WriteAllText(System.IO.Path.Combine(dataDirectory, "last-error.txt"), DateTimeOffset.Now.ToString("O") + "\n" + args.Exception.GetType().FullName + "\n" + args.Exception.StackTrace); } catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
            DialogLayout.Alert(MainWindow, "Codex Quota", L.T("应用遇到意外错误，需要重新启动。错误类型已保存在本机 last-error.txt。")); Shutdown(1);
        };
        try
        {
            MainWindow = new MainWindow(demo, background);
            if (healthNonce is not null) WatchUpdateHealth(MainWindow, healthNonce);
            ShowMainWindow(MainWindow, background);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { DialogLayout.Alert(null, "Codex Quota", L.T("无法读取本地数据目录，请检查当前用户的文件访问权限。")); Shutdown(1); }
    }
    private void WatchUpdateHealth(Window window, string nonce)
    {
        try
        {
            updateStop = EventWaitHandle.OpenExisting(UpdateRunner.EventName(nonce, "Stop"));
            updateStopRegistration = ThreadPool.RegisterWaitForSingleObject(updateStop, (_, _) => Dispatcher.BeginInvoke(() => Shutdown()), null, Timeout.Infinite, true);
            window.Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (!window.IsLoaded || shuttingDown) return;
                try { using var health = EventWaitHandle.OpenExisting(UpdateRunner.EventName(nonce, "Health")); health.Set(); }
                catch (WaitHandleCannotBeOpenedException) { }
            });
        }
        catch (WaitHandleCannotBeOpenedException) { }
    }
    private void ShowMainWindow(Window window, bool background)
    {
        if (background)
        {
            // WPF still needs one Loaded pass for native placement and widget initialization.
            var showActivated = window.ShowActivated;
            window.ShowActivated = false;
            RoutedEventHandler? hideOnce = null;
            hideOnce = (_, _) =>
            {
                window.Loaded -= hideOnce;
                window.Hide();
                window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => window.ShowActivated = showActivated);
            };
            window.Loaded += hideOnce;
        }
        RoutedEventHandler? showNotificationsOnce = null;
        showNotificationsOnce = (_, _) =>
        {
            window.Loaded -= showNotificationsOnce;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ShowPendingNotifications);
        };
        window.Loaded += showNotificationsOnce;
        window.Show();
    }
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e) { base.OnSessionEnding(e); shuttingDown = !e.Cancel; if (shuttingDown) desktopRecovery?.Stop(); }
    protected override void OnExit(ExitEventArgs e) { shuttingDown = true; updateStopRegistration?.Unregister(null); updateStop?.Dispose(); desktopRecovery?.Stop(); refreshRegistration?.Unregister(null); refresh?.Dispose(); wakeRegistration?.Unregister(null); wake?.Dispose(); notificationWakeRegistration?.Unregister(null); notificationWake?.Dispose(); instance?.Dispose(); base.OnExit(e); }
}
