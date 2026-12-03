using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Quota.Core;

namespace Quota.Desktop;

internal sealed class AppUpdateState : Observable
{
    internal string Phase = "idle";
    internal string Version = "";
    private double percent;
    public double Percent { get => percent; set { percent = value; Raise(); } }
    public bool Busy => Phase is "checking" or "downloading" or "installing";
    public bool CanCheck => !Busy;
    public bool CanInstall => Phase == "available";
    public bool CanCancel => Phase == "downloading";
    public bool NeedsAdministrator => Phase == "permission-required";
    public bool CanManageReminders => CanCheck && !NeedsAdministrator;
    public bool CanOpenRelease => NeedsAdministrator || Phase is "rate-limited" or "check-error" or "error";
    internal static string RecoveryPermissionMessage => L.F(
        "当前权限无法恢复安装文件。请让管理员检查安装目录的权限，再按更新记录里的 RECOVERY.txt 恢复。",
        "The current account cannot restore the installed files. Ask an administrator to check permissions on the installation folder, then follow RECOVERY.txt in the update history.");
    public string PromptMessage => CanInstall
        ? L.F("下载并校验后，应用会短暂重启；账号和设置将保留。", "After download and verification, the app will restart. Accounts and settings are kept.")
        : Message;
    public string Message => Phase switch
    {
        "checking" => L.F("正在检查 GitHub 正式版…", "Checking stable GitHub releases…"),
        "available" => L.F("发现新版本 {0}。确认后后台下载，短暂重启完成更新。", "Version {0} is available. Download in the background, then restart briefly to update.", Version),
        "downloading" => L.F("正在下载并校验更新包…", "Downloading and verifying the update…"),
        "installing" => L.F("正在交接更新，应用即将重启…", "Handing off the update. The app will restart…"),
        "current" => L.F("当前已是最新正式版。", "You are running the latest stable release."),
        "rate-limited" => L.F("GitHub 暂时限制更新检查。可以打开下载页，或稍后再试。", "GitHub is rate limiting update checks. Open the download page or try again later."),
        "check-error" => L.F("无法检查更新。请稍后重试，或打开 GitHub 下载页。", "Could not check for updates. Try again later or open the GitHub download page."),
        "error" => L.F("更新未完成，请查看更新记录后重试；校验失败不会关闭原程序。", "Update incomplete. Check update history before retrying; failed verification does not close the app."),
        "permission-required" => L.F(
            "当前权限无法读写安装文件。请在 GitHub 下载 Windows 安装程序，按提示以管理员身份重试。便携版也可解压到可写目录。",
            "Your current permissions don’t allow access to the installed files. Download the Windows installer from GitHub and choose Retry as administrator when prompted. For the portable version, you can extract the ZIP into a writable folder instead."),
        "recovery-permission-required" => RecoveryPermissionMessage,
        "failed" => L.F("更新未能完成，当前版本仍可使用；请查看更新记录。", "The update did not complete. The current version remains usable; check update history."),
        "rolled-back" => L.F("已恢复上一版本。详情请查看更新记录。", "The previous version was restored. See update history for details."),
        "recovery-needed" => L.F("更新未完成，请打开更新记录，按恢复说明处理。", "Update incomplete. Open update history and follow the recovery instructions."),
        "success" => L.F("更新完成，应用已重新加载。", "Update complete. The application has reloaded."),
        _ => L.F("仅检查正式版；下载和重启前会征求确认。", "Stable releases only. Downloading and restarting require confirmation.")
    };
    internal void Set(string phase, string? version = null)
    {
        Phase = phase; if (version is not null) Version = version;
        foreach (var name in new[] { nameof(Message), nameof(PromptMessage), nameof(Busy), nameof(CanCheck), nameof(CanInstall), nameof(CanCancel), nameof(NeedsAdministrator), nameof(CanManageReminders), nameof(CanOpenRelease) }) Raise(name);
    }
    internal static string OutcomePhase(UpdateResult result) => !result.PermissionDenied ? result.Status
        : result.Status == "recovery-needed" ? "recovery-permission-required" : "permission-required";
}

public partial class MainWindow
{
    private readonly AppUpdateState appUpdateState = new();
    private AppUpdate? availableUpdate;
    private AppUpdate? pendingUpdatePrompt;
    private bool pendingRateLimitPrompt;
    private Window? updatePrompt;
    private CancellationTokenSource? automaticUpdateCheck;
    private CancellationTokenSource? updateDownload;
    private HttpClient? updateCheckHttp;
    private AppUpdateClient? updateCheckClient;
    private static Version CurrentVersion
    {
        get { var v = Assembly.GetExecutingAssembly().GetName().Version!; return new(v.Major, v.Minor, Math.Max(0, v.Build)); }
    }
    private async Task InitializeAppUpdatesAsync()
    {
        if (demo) return;
        ReadUpdateOutcome();
        try
        {
            // A healthy candidate renders before the external helper commits success.
            await Task.Delay(TimeSpan.FromSeconds(3), lifetime.Token);
            if (appUpdateState.Phase == "idle") ReadUpdateOutcome();
            if (RecoveryJob() is { } job)
            {
                var cancellation = lifetime.Token;
                _ = Task.Run(() => UpdateRunner.CleanAfterRestart(job, CurrentVersion.ToString(), cancellation));
            }
            await CheckAppUpdateAsync(automatic: true);
        }
        catch (OperationCanceledException) { }
    }
    private void ReadUpdateOutcome()
    {
        if (RecoveryJob() is { } job && File.Exists(Path.Combine(job, "result.json")))
        {
            try
            {
                var result = UpdateInstaller.Read<UpdateResult>(Path.Combine(job, "result.json"));
                appUpdateState.Set(AppUpdateState.OutcomePhase(result), result.Version);
                if (result.Status != "success") ShowNotice(appUpdateState.Message);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { appUpdateState.Set("recovery-needed"); }
        }
    }
    private void BuildUpdateSettings(Panel parent)
    {
        var section = SettingsControls.Section(parent, L.F("版本与更新", "Version and updates"), "refresh-cw",
            L.F("当前版本 {0} · Windows x64", "Current version {0} · Windows x64", CurrentVersion));
        SettingsControls.Toggle(section, L.F("自动检查更新", "Check for updates automatically"), "refresh-cw", settings.AutoCheckUpdates,
            SetAutoCheckUpdates, L.F("每天首次打开时在后台检查。", "Checks in the background the first time you open Codex Quota each day."));
        appUpdateState.Set(appUpdateState.Phase);
        var status = DialogLayout.Text(appUpdateState.Message, 12, true);
        status.SetBinding(TextBlock.TextProperty, new Binding(nameof(AppUpdateState.Message)) { Source = appUpdateState }); section.Children.Add(status);
        var progress = new ProgressBar { Maximum = 100, Height = 4, Margin = new Thickness(0, 4, 0, 12) };
        AutomationProperties.SetName(progress, L.F("下载进度", "Download progress"));
        progress.SetBinding(ProgressBar.ValueProperty, new Binding(nameof(AppUpdateState.Percent)) { Source = appUpdateState });
        progress.SetBinding(VisibilityProperty, new Binding(nameof(AppUpdateState.CanCancel)) { Source = appUpdateState, Converter = new BoolVisibility() }); section.Children.Add(progress);
        var actions = new WrapPanel();
        var check = SettingsControls.Action(L.F("检查更新", "Check for updates"), "refresh-cw", async () => await CheckAppUpdateAsync());
        check.SetBinding(IsEnabledProperty, new Binding(nameof(AppUpdateState.CanCheck)) { Source = appUpdateState }); actions.Children.Add(check);
        var install = SettingsControls.Action(L.F("下载并更新", "Download and update"), "rotate-cw", async () => await InstallAppUpdateAsync());
        install.SetBinding(VisibilityProperty, new Binding(nameof(AppUpdateState.CanInstall)) { Source = appUpdateState, Converter = new BoolVisibility() }); actions.Children.Add(install);
        var cancel = SettingsControls.Action(L.F("取消下载", "Cancel download"), "x", () => updateDownload?.Cancel());
        cancel.SetBinding(VisibilityProperty, new Binding(nameof(AppUpdateState.CanCancel)) { Source = appUpdateState, Converter = new BoolVisibility() }); actions.Children.Add(cancel);
        var releases = SettingsControls.Action(L.F("打开 GitHub 下载页", "Open GitHub downloads"), "download", OpenUpdateDownloads);
        releases.SetBinding(VisibilityProperty, new Binding(nameof(AppUpdateState.CanOpenRelease)) { Source = appUpdateState, Converter = new BoolVisibility() }); actions.Children.Add(releases);
        section.Children.Add(actions);
        if (RecoveryJob() is { } job) section.Children.Add(SettingsControls.Action(L.F("更新记录与恢复", "Update history and recovery"), "folder-search",
            () => Process.Start(new ProcessStartInfo(job) { UseShellExecute = true })));
        AutomationProperties.SetName(section, L.F("版本与更新", "Version and updates"));
    }
    private void SetAutoCheckUpdates(bool enabled)
    {
        settings.AutoCheckUpdates = enabled;
        if (!enabled)
        {
            automaticUpdateCheck?.Cancel();
            pendingUpdatePrompt = null;
            pendingRateLimitPrompt = false;
            if (!appUpdateState.Busy) updatePrompt?.Close();
        }
        SaveSettings();
    }
    private static HttpClient CreateUpdateHttp() => new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) };
    private void OpenUpdateDownloads()
    {
        try { Process.Start(new ProcessStartInfo(AppUpdateClient.LatestReleaseUri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            DialogLayout.Alert(AccountDialogOwner, L.F("无法打开浏览器", "Could not open the browser"), AppUpdateClient.LatestReleaseUri.AbsoluteUri);
        }
    }
    private Task CheckAppUpdateAsync(bool automatic = false)
    {
        // Reopening from the tray can keep the window active without raising Activated again.
        if (automatic) TryShowUpdatePrompt();
        if (!demo)
        {
            var client = updateCheckClient ??= new(updateCheckHttp = CreateUpdateHttp());
            return CheckForAppUpdateAsync(automatic, token => Task.Run(() => client.CheckAsync(CurrentVersion, token), token), () => client.WasApiRateLimited);
        }
        if (!automatic && !appUpdateState.Busy) appUpdateState.Set("current");
        return Task.CompletedTask;
    }
    private async Task CheckForAppUpdateAsync(bool automatic, Func<CancellationToken, Task<AppUpdate?>> fetch, Func<bool>? wasRateLimited = null)
    {
        var now = DateTimeOffset.UtcNow;
        if (exiting || appUpdateState.Busy || (automatic && !AppUpdatePolicy.IsDailyCheckDue(settings, now, TimeZoneInfo.Local))) return;
        var previousPhase = appUpdateState.Phase;
        updatePrompt?.Close();
        pendingUpdatePrompt = null;
        pendingRateLimitPrompt = false;
        appUpdateState.Set("checking");
        settings.LastUpdateCheckUtc = now;
        if (automatic)
        {
            // An unattended check must not interrupt the dashboard for a settings write failure.
            try { store.SaveSettings(settings); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        else SaveSettings();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        if (automatic) automaticUpdateCheck = timeout;
        AppUpdate? update;
        try
        {
            update = await fetch(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            if (exiting) return;
            if ((!automatic || settings.AutoCheckUpdates) && (error is UpdateRateLimitedException || wasRateLimited?.Invoke() == true))
            {
                availableUpdate = null;
                appUpdateState.Set("rate-limited");
                QueueRateLimitPrompt();
            }
            else appUpdateState.Set(automatic ? previousPhase : "check-error");
            return;
        }
        finally { if (automatic) automaticUpdateCheck = null; }
        availableUpdate = update;
        if (automatic && previousPhase == "permission-required" && update?.Version.ToString() == appUpdateState.Version)
        {
            appUpdateState.Set(previousPhase);
            return;
        }
        appUpdateState.Set(update is null ? "current" : "available", update?.Version.ToString());
        if (automatic && update is not null)
        {
            if (!settings.AutoCheckUpdates || settings.SkippedUpdateVersion == update.Version.ToString()) return;
            pendingUpdatePrompt = update;
            TryShowUpdatePrompt();
        }
        else if (wasRateLimited?.Invoke() == true) QueueRateLimitPrompt();
    }
    private void QueueRateLimitPrompt()
    {
        pendingRateLimitPrompt = true;
        TryShowUpdatePrompt();
    }
    private void TryShowUpdatePrompt()
    {
        if (exiting || appUpdateState.Busy || updatePrompt is not null) return;
        var rateLimited = pendingRateLimitPrompt;
        var update = pendingUpdatePrompt;
        if (!rateLimited && (!settings.AutoCheckUpdates || !appUpdateState.CanInstall || update is null)) return;
        var owner = settingsWindow is { IsActive: true } preferences ? preferences : this;
        if (!owner.IsVisible || !owner.IsActive || !owner.IsEnabled || owner.WindowState == WindowState.Minimized) return;
        pendingRateLimitPrompt = false;
        pendingUpdatePrompt = null;
        var prompt = rateLimited
            ? UpdatePromptWindow.RateLimited(owner, appUpdateState.Phase, availableUpdate?.Version, OpenUpdateDownloads)
            : new UpdatePromptWindow(owner, CurrentVersion, update!, appUpdateState,
                async () => await InstallAppUpdateAsync(confirmed: true),
                () => { settings.SkippedUpdateVersion = update!.Version.ToString(); SaveSettings(); },
                () => { SetAutoCheckUpdates(false); QueueSettingsRender(); },
                () => updateDownload?.Cancel(), OpenUpdateDownloads);
        updatePrompt = prompt;
        void OwnerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (owner.IsVisible || appUpdateState.Busy) return;
            if (rateLimited) pendingRateLimitPrompt = true; else pendingUpdatePrompt = update;
            prompt.Close();
        }
        owner.IsVisibleChanged += OwnerVisibilityChanged;
        prompt.Closed += (_, _) => { owner.IsVisibleChanged -= OwnerVisibilityChanged; updatePrompt = null; };
        prompt.Show();
        if (rateLimited)
            Inbox.Record(L.F("版本检查受限", "Update check rate limited"), appUpdateState.Message,
                NotificationCategory.Application, NotificationTone.Warning, NotificationDestination.Updates);
        else if (update is not null)
            Inbox.Record(L.F("发现新版本 {0}", "New version {0} available", update.Version),
                L.F("打开版本设置查看或安装。", "Open update settings to view or install it."),
                NotificationCategory.Application, NotificationTone.Neutral, NotificationDestination.Updates, occurrence: "update/" + update.Version);
    }
    private async Task InstallAppUpdateAsync(bool confirmed = false)
    {
        if (demo || exiting || availableUpdate is not { } update || appUpdateState.Busy) return;
        var owner = confirmed ? updatePrompt ?? AccountDialogOwner : AccountDialogOwner;
        var executable = Environment.ProcessPath!;
        var root = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        try
        {
            if (!Path.GetFileName(executable).Equals("CodexQuota.exe", StringComparison.OrdinalIgnoreCase) || !UpdateInstaller.HasInstallationManifest(root))
            {
                DialogLayout.Alert(owner, L.F("原地更新不可用", "In-place update unavailable"),
                    L.F("请使用 2.3 或之后版本的完整便携版目录。源码运行或旧版 Windows 小组件包不支持原地更新。", "Use the complete portable folder from version 2.3 or later. Source builds and old Windows Widgets packages do not support in-place updates.")); return;
            }
        }
        catch (UpdateInstallAccessException)
        {
            appUpdateState.Set("permission-required", update.Version.ToString());
            return;
        }
        catch (IOException)
        {
            appUpdateState.Set("error");
            return;
        }
        if (UpdateWouldInterruptAccountChanges)
        {
            ShowUpdateAccountConflict(owner); return;
        }
        if (!confirmed && !DialogLayout.Confirm(owner, L.F("更新到 {0}", "Update to {0}", update.Version),
            L.F("后台下载并校验后，应用会短暂退出、原地替换并重新打开。账号与设置保留，启动失败自动恢复上一版。", "After downloading and verification, the app will briefly quit, replace its files and reopen. Accounts and settings are retained; startup failure rolls back to the previous version."),
            L.F("下载并重启", "Download and restart"), L.F("取消", "Cancel"))) return;
        var job = Path.Combine(UpdateRunner.JobsRoot, Guid.NewGuid().ToString("N"));
        updateDownload = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        try
        {
            Directory.CreateDirectory(job);
            using var stagingLock = new FileStream(Path.Combine(job, UpdateCleanup.StagingLock), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            appUpdateState.Percent = 0; appUpdateState.Set("downloading");
            settings.LastUpdateJob = job; SaveSettings(); QueueSettingsRender();
            using var http = CreateUpdateHttp();
            var progress = new Progress<double>(value => appUpdateState.Percent = value);
            var cancellation = updateDownload.Token;
            await Task.Run(() => new AppUpdateClient(http).DownloadAsync(update, Path.Combine(job, "download.zip"), progress, cancellation));
            await Task.Run(() => UpdatePackage.ExtractAsync(Path.Combine(job, "download.zip"), Path.Combine(job, "stage"), update.Version, updateDownload.Token));
            var product = FileVersionInfo.GetVersionInfo(Path.Combine(job, "stage", "CodexQuota.exe")).ProductVersion?.Split('+')[0];
            if (product != update.Version.ToString()) throw new InvalidDataException("The application version differs from release metadata.");
            if (!TryBeginUpdateHandoff(cancellation))
            {
                appUpdateState.Set("available");
                ShowUpdateAccountConflict(owner);
                return;
            }
            IsEnabled = false; if (settingsWindow is { } preferences) preferences.IsEnabled = false;
            if (taskbarWidget is { } strip) strip.IsEnabled = false;
            if (guideWindow is { } guide) guide.IsEnabled = false;
            var restart = new System.Collections.Generic.List<string>();
            if (!IsVisible) restart.Add("--background");
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--data-dir") >= 0) { restart.Add("--data-dir"); restart.Add(store.Root); }
            using var parent = Process.GetCurrentProcess();
            var plan = new UpdatePlan(root, job, update.Version.ToString(), parent.Id, parent.StartTime.ToUniversalTime().Ticks, Guid.NewGuid().ToString("N"), restart.ToArray());
            await Task.Run(() => { File.Copy(executable, Path.Combine(job, "Updater.exe")); UpdateInstaller.Write(Path.Combine(job, "plan.json"), plan); _ = UpdateInstaller.Validate(plan); });
            File.WriteAllText(Path.Combine(job, "RECOVERY.txt"), "Exit CodexQuota before recovery. / 恢复前请退出 CodexQuota。\r\n& \"" + Path.Combine(job, "Updater.exe") + "\" --recover-update \"" + Path.Combine(job, "plan.json") + "\"\r\n"
                + "If Windows denies access to the installed files, ask an administrator to check the installation folder permissions before you retry.\r\n"
                + "如果 Windows 拒绝访问安装文件，请先让管理员检查安装目录的权限，再重试。\r\n");
            settings.LastUpdateJob = job; SaveSettings();
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, UpdateRunner.EventName(plan.Nonce, "Ready"));
            var start = new ProcessStartInfo(Path.Combine(job, "Updater.exe")) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--apply-update"); start.ArgumentList.Add(Path.Combine(job, "plan.json"));
            using var helper = Process.Start(start) ?? throw new IOException("The updater did not start.");
            var readiness = Task.Run(() => ready.WaitOne(TimeSpan.FromSeconds(20)));
            await Task.WhenAny(readiness, helper.WaitForExitAsync());
            if (!ready.WaitOne(0) || helper.HasExited)
            {
                if (helper.HasExited && ReadPermissionFailure(job, plan.Version) is { } result)
                {
                    appUpdateState.Set(AppUpdateState.OutcomePhase(result), result.Version);
                    return;
                }
                throw new IOException("The updater could not prepare the installation.");
            }
            Exit();
        }
        catch (OperationCanceledException) { if (!exiting) appUpdateState.Set("available"); }
        catch (UpdateInstallAccessException error)
        {
            appUpdateState.Set("permission-required", update.Version.ToString());
            try { UpdateInstaller.Write(Path.Combine(job, "result.json"), new UpdateResult("failed", update.Version.ToString(), error.Message, PermissionDenied: true)); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            appUpdateState.Set("error");
            try { UpdateInstaller.Write(Path.Combine(job, "download-error.json"), new UpdateResult("failed", update.Version.ToString(), error.GetType().Name + ": " + error.Message)); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
        finally
        {
            updateDownload?.Dispose(); updateDownload = null;
            if (!exiting) { IsEnabled = true; if (settingsWindow is { } preferences) preferences.IsEnabled = true; if (taskbarWidget is { } strip) strip.IsEnabled = true; if (guideWindow is { } guide) guide.IsEnabled = true; }
        }
    }
    private static UpdateResult? ReadPermissionFailure(string job, string version)
    {
        try
        {
            var result = UpdateInstaller.Read<UpdateResult>(Path.Combine(job, "result.json"));
            return result.PermissionDenied && result.Version == version ? result : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }
    private bool UpdateWouldInterruptAccountChanges => loggingIn || switching || apiLoginWindow is not null || frenzyPausingWork;

    internal bool TryBeginUpdateHandoff(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (UpdateWouldInterruptAccountChanges) return false;
        // Read-only quota refreshes do not prevent handoff. Installing blocks new reads;
        // the app lifetime cancels any outstanding refresh on orderly shutdown.
        appUpdateState.Set("installing");
        return true;
    }

    private static void ShowUpdateAccountConflict(Window owner) => DialogLayout.Alert(owner, L.F("暂时无法重启", "Can’t restart yet"),
        L.F("请先结束账号连接、换号或正在由狂暴模式接管的续跑，再重试更新。后台额度刷新不会阻止更新。",
            "Finish signing in or switching accounts, or stop the continuation managed by Frenzy, then retry. Background quota checks do not block the update."));
    private string? RecoveryJob()
    {
        try
        {
            if (settings.LastUpdateJob is { } job)
            {
                var path = Path.GetFullPath(job);
                if (Path.GetDirectoryName(path)?.Equals(Path.GetFullPath(UpdateRunner.JobsRoot), StringComparison.OrdinalIgnoreCase) == true
                    && Guid.TryParseExact(Path.GetFileName(path), "N", out _) && Directory.Exists(path)) return path;
            }
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { }
        // Another profile may have updated the same installation and pruned our
        // saved job. The recovery option should still find the retained backup.
        return UpdateCleanup.LatestRecovery(UpdateRunner.JobsRoot, AppContext.BaseDirectory);
    }
}
