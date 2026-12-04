using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using Microsoft.Win32;
using Quota.Core;

namespace Quota.Desktop;

internal partial class InstallerWindow : Window
{
    private enum Stage { Location, Installing, Ready }
    private enum InstallAction { Install, Upgrade, Overwrite, Repair, Newer }
    private static readonly Version SetupVersion = typeof(InstallerWindow).Assembly.GetName().Version!;
    private readonly string engine;
    private readonly string? registeredLocation;
    private Version? installedVersion;
    private InstallAction action;
    private Stage stage;
    private bool needsElevation;
    private string? destination, failure, log;
    internal Func<ProcessStartInfo, Process?> StartBackend { get; set; } = Process.Start;

    internal InstallerWindow(string engine, string? registeredLocation)
    {
        this.engine = engine;
        this.registeredLocation = registeredLocation;
        RefreshInstalledVersion();
        InitializeComponent();
        MaxWidth = Math.Max(1, SystemParameters.WorkArea.Width - 24);
        MaxHeight = Math.Max(1, SystemParameters.WorkArea.Height - 24);
        MinWidth = Math.Min(MinWidth, MaxWidth); MinHeight = Math.Min(MinHeight, MaxHeight);
        ParentBox.Text = registeredLocation ?? InstallLocation.DefaultParent;
        ParentBox.IsReadOnly = registeredLocation is not null;
        BrowseButton.IsEnabled = registeredLocation is null;
        Loaded += (_, _) => WindowPlacementGuard.EnsureVisible(this);
        Closing += (_, args) => args.Cancel = stage == Stage.Installing;
        PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) { args.Handled = true; Close(); } };
        Render();
    }

    private void Render()
    {
        Title = L.F("安装 Codex Quota", "Install Codex Quota");
        LanguageButton.Content = L.IsEnglish ? "中文" : "English";
        CloseButton.ToolTip = L.T("关闭");
        SidebarLabel.Text = L.F("安装向导", "SETUP");
        BuildLabel.Text = $"Windows x64  ·  {DisplayVersion(SetupVersion)}";
        LocationStep.Text = L.F("01    安装位置", "01    Destination");
        CopyStep.Text = L.F("02    安装文件", "02    Installation");
        ReadyStep.Text = L.F("03    开始使用", "03    Get started");
        foreach (var (step, index) in new[] { (LocationStep, Stage.Location), (CopyStep, Stage.Installing), (ReadyStep, Stage.Ready) })
        {
            step.FontWeight = stage == index ? FontWeights.SemiBold : FontWeights.Normal;
            step.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, stage == index ? "Text" : "Muted");
        }
        (Heading.Text, Description.Text) = stage switch
        {
            Stage.Installing => action == InstallAction.Install
                ? (L.F("正在安装 Codex Quota", "Installing Codex Quota"), L.F("正在写入程序文件和开始菜单快捷方式，请稍候。", "Copying program files and creating a Start menu shortcut."))
                : (L.F("正在更新程序文件", "Updating program files"), L.F("若 Codex Quota 正在运行，安装程序会先关闭它，再替换程序文件。", "If Codex Quota is running, Setup closes it before replacing the program files.")),
            Stage.Ready => action == InstallAction.Install
                ? (L.F("安装完成", "Ready to go"), L.F("打开使用导览，连接账号并按需设置开机启动。", "Open the guide to connect your accounts and choose whether to start with Windows."))
                : (action == InstallAction.Upgrade ? L.F("升级完成", "Upgrade complete") : L.F("安装完成", "Installation complete"),
                    L.F("程序文件已更新，可以用原有账号和设置继续使用。", "The program files are up to date. Keep using your existing accounts and preferences.")),
            _ => action switch
            {
                InstallAction.Install => (L.F("选择安装位置", "Choose where to install"), L.F("选择上级目录。安装程序会自动创建 CodexQuota 子文件夹。", "Choose a parent folder. Setup adds a CodexQuota subfolder automatically.")),
                InstallAction.Newer => (L.F("已安装较新版本", "A newer version is installed"), L.F("此安装包不会降级。请使用相同或更新版本的安装包。", "Setup won’t downgrade your installation. Use an installer for the same or a newer version.")),
                _ => ($"{ActionLabel()} Codex Quota", L.F("使用现有安装位置。确认后会先退出正在运行的 Codex Quota，再替换程序文件。", "Setup uses the existing location and closes Codex Quota if it’s running before replacing program files."))
            }
        };
        PathCard.Visibility = stage == Stage.Location ? Visibility.Visible : Visibility.Collapsed;
        ProgressCard.Visibility = stage == Stage.Installing ? Visibility.Visible : Visibility.Collapsed;
        ReadyCard.Visibility = stage == Stage.Ready ? Visibility.Visible : Visibility.Collapsed;
        InstallProgress.IsIndeterminate = stage == Stage.Installing;
        ParentLabel.Text = L.F("上级目录", "Parent folder");
        ParentLabel.Visibility = ParentPicker.Visibility = registeredLocation is null ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(ParentBox, ParentLabel.Text);
        BrowseButton.Content = L.F("浏览…", "Browse…");
        DestinationLabel.Text = registeredLocation is null ? L.F("最终安装位置", "Install location") : L.F("已有安装位置", "Existing installation");
        DestinationLabel.Margin = new Thickness(0, registeredLocation is null ? 15 : 0, 0, 3);
        VersionText.Visibility = registeredLocation is null ? Visibility.Collapsed : Visibility.Visible;
        VersionText.Text = L.F("当前：{0}　安装包：{1}", "Installed: {0}   ·   Installer: {1}",
            installedVersion is null ? L.F("无法读取", "Unavailable") : DisplayVersion(installedVersion), DisplayVersion(SetupVersion));
        InstallingPath.Text = destination;
        InstalledLocation.Text = destination;
        OpenGuide.Content = action == InstallAction.Install
            ? L.F("启动 Codex Quota 并打开使用导览", "Launch Codex Quota and open the guide")
            : L.F("启动 Codex Quota", "Launch Codex Quota");
        LogButton.Content = L.F("查看安装日志", "View setup log");
        CancelButton.Content = L.F("取消", "Cancel");
        CancelButton.Visibility = stage == Stage.Ready ? Visibility.Collapsed : Visibility.Visible;
        CloseButton.IsEnabled = CancelButton.IsEnabled = stage != Stage.Installing;
        ContinueButton.Content = stage switch
        {
            Stage.Ready => L.F("完成", "Finish"),
            Stage.Installing => L.F("正在安装…", "Installing…"),
            _ => needsElevation ? L.F("以管理员身份重试", "Retry as administrator") : ActionLabel()
        };
        FooterNote.Text = L.F("账号和设置单独保存，不会被覆盖。", "Accounts and preferences are kept separately.");
        UpdateDestination();
    }

    private string ActionLabel() => action switch
    {
        InstallAction.Upgrade => L.F("升级", "Upgrade"),
        InstallAction.Overwrite => L.F("覆盖安装", "Reinstall"),
        InstallAction.Repair => L.F("修复安装", "Repair"),
        InstallAction.Newer => L.F("保留当前版本", "Keep installed version"),
        _ => L.F("安装", "Install")
    };

    private void RefreshInstalledVersion()
    {
        if (registeredLocation is null) return;
        installedVersion = ReadVersion(registeredLocation);
        action = installedVersion is null ? InstallAction.Repair : installedVersion.CompareTo(SetupVersion) switch
        {
            < 0 => InstallAction.Upgrade,
            > 0 => InstallAction.Newer,
            _ => InstallAction.Overwrite
        };
    }

    private static Version? ReadVersion(string location)
    {
        var executable = Path.Combine(location, "CodexQuota.exe");
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executable);
            return string.IsNullOrWhiteSpace(info.FileVersion) ? null
                : new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string DisplayVersion(Version value) => value.ToString(value.Revision > 0 ? 4 : 3);

    private void UpdateDestination()
    {
        if (stage == Stage.Location)
        {
            destination = registeredLocation ?? InstallLocation.Resolve(ParentBox.Text);
            DestinationText.Text = destination ?? "—";
        }
        var missingDrive = destination is not null && !Directory.Exists(Path.GetPathRoot(destination));
        ContinueButton.IsEnabled = stage == Stage.Ready || stage == Stage.Location && action != InstallAction.Newer && destination is not null && !missingDrive;
        var message = failure is not null ? FailureText(failure) : stage != Stage.Location ? null : destination is null
            ? L.F("请输入完整的安装路径。", "Enter an absolute installation path.")
            : missingDrive ? L.F("此盘符或共享位置不可用，请选择其他目录。", "This drive or share is unavailable. Choose a different folder.") : null;
        Feedback.Text = message ?? "";
        Feedback.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        LogButton.Visibility = failure is not null && File.Exists(log) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ParentChanged(object sender, System.Windows.Controls.TextChangedEventArgs args)
    {
        if (!IsInitialized) return;
        failure = null; log = null; needsElevation = false; Render();
    }

    private void Browse(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFolderDialog { Title = L.F("选择程序安装的上级目录", "Choose the parent installation folder") };
        if (Directory.Exists(ParentBox.Text)) picker.InitialDirectory = ParentBox.Text;
        if (picker.ShowDialog(this) == true) ParentBox.Text = picker.FolderName;
    }

    private async void ContinueClick(object sender, RoutedEventArgs args)
    {
        if (!ContinueButton.IsEnabled || destination is not { } path) return;
        if (stage == Stage.Ready)
        {
            if (OpenGuide.IsChecked != true) { Close(); return; }
            try
            {
                var launch = new ProcessStartInfo(Path.Combine(path, "CodexQuota.exe")) { UseShellExecute = false, WorkingDirectory = path };
                if (action == InstallAction.Install) launch.ArgumentList.Add("--guide");
                Process.Start(launch)?.Dispose();
                Close();
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            { failure = "launch"; UpdateDestination(); }
            return;
        }
        var shownVersion = installedVersion;
        RefreshInstalledVersion();
        if (installedVersion != shownVersion)
        {
            needsElevation = false; failure = "version-changed"; log = null; Render(); return;
        }
        failure = null; log = null;
        stage = Stage.Installing; Render();
        try
        {
            failure = await RunBackendAsync(path, needsElevation);
            if (failure == "permission" && !needsElevation)
            {
                needsElevation = true;
                failure = await RunBackendAsync(path, elevated: true);
            }
            if (failure is null)
            {
                stage = Stage.Ready;
                try { new StartupRegistration(Path.Combine(path, "CodexQuota.exe")).RefreshRegisteredPath(installedCopyOnly: true); }
                catch (Exception error) when (StartupRegistration.IsAccessFailure(error)) { }
                log = null;
            }
            else if (failure == "newer") RefreshInstalledVersion();
        }
        catch (Win32Exception error) when (needsElevation && error.NativeErrorCode == 1223)
        { failure = "uac-canceled"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        { failure = "failed"; }
        finally { if (stage == Stage.Installing) stage = Stage.Location; Render(); }
    }

    private async Task<string?> RunBackendAsync(string path, bool elevated)
    {
        var start = new ProcessStartInfo(engine) { UseShellExecute = elevated, CreateNoWindow = !elevated };
        foreach (var arg in new[] { "/VERYSILENT", "/NORESTART", L.IsEnglish ? "/LANG=en" : "/LANG=zh", $"/DIR={path}", "/CQINTERACTIVE=yes" })
            start.ArgumentList.Add(arg);
        DirectoryInfo? job = null;
        string? outcome = null;
        if (elevated)
        {
            start.Verb = "runas";
            start.ArgumentList.Add("/ALLUSERS");
            // Do not give a privileged process output paths writable by the caller.
            start.ArgumentList.Add("/LOG");
        }
        else
        {
            job = Directory.CreateTempSubdirectory("CodexQuotaSetup-");
            log = Path.Combine(job.FullName, "setup.log");
            outcome = Path.Combine(job.FullName, "result.txt");
            start.ArgumentList.Add("/SUPPRESSMSGBOXES");
            start.ArgumentList.Add($"/LOG={log}");
            start.ArgumentList.Add($"/CQRESULT={outcome}");
        }
        using var process = StartBackend(start) ?? throw new InvalidOperationException();
        await process.WaitForExitAsync();
        var result = process.ExitCode == 0 && ReadVersion(path) == SetupVersion ? null
            : outcome is not null && File.Exists(outcome) ? (await File.ReadAllTextAsync(outcome)).Trim() : "failed";
        if (job is not null && result is null or "permission")
        {
            try { File.Delete(log!); File.Delete(outcome!); job.Delete(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            log = null; // The permission probe is not the elevated worker's log.
        }
        return result;
    }

    private string FailureText(string error) => error switch
    {
        "running" => L.F("无法自动退出 Codex Quota。请从托盘菜单退出后重试。", "Setup couldn’t close Codex Quota automatically. Quit it from the tray, then try again."),
        "occupied" => L.F("目标目录非空。请选择新目录或空目录。", "The destination is not empty. Choose a new or empty folder."),
        "location" => L.F("已有安装位于其他目录。请关闭并重新打开安装程序。", "An installation already exists elsewhere. Close and reopen Setup."),
        "newer" => L.F("已安装更新版本，不会覆盖。", "A newer version is installed. Setup did not replace it."),
        "version-changed" => L.F("本机版本刚刚发生变化，请核对后继续。", "The installed version just changed. Review it before continuing."),
        "permission" => registeredLocation is null
            ? L.F("当前权限无法写入此目录。请以管理员身份重试，或选择可写目录。", "This folder is not writable with your current permissions. Retry as administrator or choose a writable folder.")
            : L.F("更新此安装需要管理员权限。", "Administrator rights are needed to update this installation."),
        "uac-canceled" => L.F("已取消管理员授权，安装未继续。", "Administrator approval was canceled. Setup did not continue."),
        "launch" => L.F("程序已安装，但无法自动打开。请从开始菜单启动 Codex Quota。", "Installed successfully, but could not open the app. Launch Codex Quota from Start."),
        _ => L.F("安装未完成。请检查目标目录的写入权限、剩余磁盘空间，或查看日志。", "Installation did not finish. Check write access and free space, or review the setup log.")
    };

    private void OpenLog(object sender, RoutedEventArgs args)
    {
        if (!File.Exists(log)) return;
        try { Process.Start(new ProcessStartInfo(log!) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { Feedback.Text += "\n" + log; }
    }

    private void SwitchLanguage(object sender, RoutedEventArgs args) { L.Apply(L.IsEnglish ? "zh-CN" : "en"); Render(); }
    private void CancelClick(object sender, RoutedEventArgs args) => Close();
    private void DragHeader(object sender, MouseButtonEventArgs args) { if (!args.Handled && args.LeftButton == MouseButtonState.Pressed) DragMove(); }
}
