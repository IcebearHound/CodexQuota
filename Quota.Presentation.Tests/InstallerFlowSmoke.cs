using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class InstallerFlowSmoke
{
    public static int Run(string engine)
    {
        var fixture = Path.GetFullPath(Environment.GetEnvironmentVariable("QUOTA_SETUP_TEST_ROOT") ?? throw new ArgumentException("Set an isolated setup fixture path."));
        var output = Path.GetFullPath(Environment.GetEnvironmentVariable("QUOTA_SETUP_TEST_PREVIEW") ?? throw new ArgumentException("Set a screenshot output folder."));
        if (Directory.Exists(fixture)) throw new IOException("Choose a fresh installer fixture directory.");
        Directory.CreateDirectory(fixture);
        Directory.CreateDirectory(output);
        if (Environment.GetEnvironmentVariable("QUOTA_SETUP_TEST_ID") is { Length: > 0 } setupId)
            CheckSetupReservations(engine, fixture, setupId);
        var result = 1;
        var thread = new Thread(() =>
        {
            var app = new App(); app.InitializeComponent();
            app.Startup += (_, _) => app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () =>
            {
                try
                {
                    var window = app.MainWindow;
                    Check(window is InstallerWindow && app.Windows.Count == 1, "installer starts without initializing the normal app or profile");
                    var wizard = (InstallerWindow)window;
                    T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
                    void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var theme = typeof(App).Assembly.GetType("Quota.Desktop.ThemeService", true)!.GetMethod("ApplyAppearance")!;
                    if (L.IsEnglish) Click("LanguageButton");
                    theme.Invoke(null, ["dark", "monochrome", "solid"]);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var parent = Find<TextBox>("ParentBox"); var path = Find<TextBlock>("DestinationText");
                    Check(parent.Text == InstallLocation.DefaultParent && path.Text == @"D:\Program Files\CodexQuota", "setup displays the requested default and final path");
                    ProductScreenshotSmoke.Capture(window, output, "setup-destination-dark.png");
                    theme.Invoke(null, ["light", "monochrome", "solid"]);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    ProductScreenshotSmoke.Capture(window, output, "setup-destination-light.png");
                    parent.Text = "relative";
                    Check(!Find<Button>("ContinueButton").IsEnabled, "relative locations cannot be installed");

                    var occupied = Path.Combine(fixture, "非空 目录");
                    var owned = Path.Combine(occupied, InstallLocation.FolderName);
                    Directory.CreateDirectory(owned);
                    var untouched = Path.Combine(owned, "user-file.txt"); File.WriteAllText(untouched, "keep");
                    parent.Text = occupied;
                    Check(path.Text == owned, "the preview appends one CodexQuota folder");
                    Click("ContinueButton");
                    await WaitFor(() => Find<TextBlock>("Feedback").IsVisible && Find<TextBlock>("Feedback").Text.Contains("非空"));
                    Check(File.ReadAllText(untouched) == "keep", "blocked install preserves existing files");
                    Check(Equals(Find<Button>("ContinueButton").Content, "安装"), "unrelated failures do not offer elevation");

                    var protectedParent = Directory.CreateDirectory(Path.Combine(fixture, "无写入权限"));
                    using var identity = WindowsIdentity.GetCurrent();
                    var acl = protectedParent.GetAccessControl();
                    var denyCreation = new FileSystemAccessRule(identity.User!, FileSystemRights.CreateDirectories | FileSystemRights.CreateFiles, AccessControlType.Deny);
                    acl.AddAccessRule(denyCreation);
                    protectedParent.SetAccessControl(acl);
                    try
                    {
                        var protectedDestination = Path.Combine(protectedParent.FullName, InstallLocation.FolderName);
                        var elevationRequests = 0;
                        wizard.StartBackend = start =>
                        {
                            if (start.Verb != "runas") return Process.Start(start);
                            elevationRequests++;
                            Check(start.UseShellExecute && start.FileName == engine && start.ArgumentList.Contains("/ALLUSERS")
                                && start.ArgumentList.Contains("/CQINTERACTIVE=yes") && start.ArgumentList.Contains("/DIR=" + protectedDestination)
                                && !start.ArgumentList.Any(value => value.StartsWith("/CQRESULT=", StringComparison.Ordinal)),
                                "the wizard requests UAC for the same destination without elevating itself or passing a writable result path");
                            throw new System.ComponentModel.Win32Exception(1223);
                        };
                        parent.Text = protectedParent.FullName;
                        Click("ContinueButton");
                        await WaitFor(() => Find<TextBlock>("Feedback").IsVisible && Find<TextBlock>("Feedback").Text.Contains("已取消管理员授权"),
                            () => Find<TextBlock>("Feedback").Text);
                        Check(elevationRequests == 1 && Equals(Find<Button>("ContinueButton").Content, "以管理员身份重试"),
                            "an access denial requests elevation on the first click; canceling leaves Setup open to retry");
                        Check(!Directory.Exists(protectedDestination), "the failed preflight leaves no partial installation");
                        ProductScreenshotSmoke.Capture(window, output, "setup-permission-light.png");
                    }
                    finally
                    {
                        wizard.StartBackend = Process.Start;
                        acl.RemoveAccessRuleSpecific(denyCreation);
                        protectedParent.SetAccessControl(acl);
                    }

                    var chosen = Path.Combine(fixture, "自定义 安装路径", InstallLocation.FolderName);
                    parent.Text = chosen;
                    Check(path.Text == chosen, "an existing CodexQuota suffix is not duplicated");
                    Check(Equals(Find<Button>("ContinueButton").Content, "安装"), "changing the destination resets the elevation action");
                    Click("ContinueButton");
                    await WaitFor(() => Find<Border>("ReadyCard").IsVisible, () => Find<TextBlock>("Feedback").Text);
                    Check(File.Exists(Path.Combine(chosen, "install-files.json")) && File.Exists(Path.Combine(chosen, "CodexQuota.exe")), "custom UI installed the selected path via the silent backend");
                    Check(Find<CheckBox>("OpenGuide").IsChecked == true, "finish defaults to opening the guide");
                    ProductScreenshotSmoke.Capture(window, output, "setup-finish-light.png");
                    if (Environment.GetEnvironmentVariable("QUOTA_SETUP_TEST_PREVIOUS") is { Length: > 0 } previous)
                        await CheckUpgrade(window, engine, chosen, fixture, output, previous);
                    Find<CheckBox>("OpenGuide").IsChecked = false;
                    Click("ContinueButton");
                    Check(!window.IsVisible, "finishing closes the installer");
                    result = 0;
                    Console.WriteLine("PASS automatic administrator request on permission failure, canceled UAC, safe path change, and real unelevated install");
                }
                catch (Exception error) { Console.Error.WriteLine(error); }
                finally { if (!app.Dispatcher.HasShutdownStarted) app.Shutdown(result); }
            });
            app.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        return thread.Join(TimeSpan.FromSeconds(100)) ? result : 1;
    }

    private static void CheckSetupReservations(string engine, string fixture, string setupId)
    {
        var occupied = Directory.CreateDirectory(Path.Combine(fixture, "reservation-target")).FullName;
        var sentinel = Path.Combine(occupied, "keep.txt");
        File.WriteAllText(sentinel, "keep");
        foreach (var (role, backend) in new[] { ("Entry", false), ("Install", true) })
        {
            using var activeSetup = new Mutex(false, $@"Global\CodexQuota.Setup.{setupId}.{role}", out var created);
            Check(created, "the setup reservation fixture must be isolated");
            var log = Path.Combine(fixture, role + ".log");
            var start = new ProcessStartInfo(engine) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "/VERYSILENT", "/NORESTART", "/SUPPRESSMSGBOXES", "/LANG=en", $"/DIR={occupied}", $"/LOG={log}" })
                start.ArgumentList.Add(arg);
            if (backend) start.ArgumentList.Add("/CQINTERACTIVE=yes");
            using var second = Process.Start(start) ?? throw new InvalidOperationException("Could not start the second setup.");
            Check(second.WaitForExit(15000) && second.ExitCode != 0, "the second setup exits without installing");
            Check(File.ReadAllText(log).Contains("installer is already active", StringComparison.Ordinal)
                && File.ReadAllText(sentinel) == "keep", $"a second {role} instance reports the active installer before touching files");
        }
        Console.WriteLine("PASS real setup rejects competing entry and write reservations");
    }

    private static async Task CheckUpgrade(Window owner, string engine, string installed, string fixture, string output, string previous)
    {
        var executable = Path.Combine(installed, "CodexQuota.exe");
        var current = typeof(MainWindow).Assembly.GetName().Version!;
        var old = FileVersionInfo.GetVersionInfo(previous);
        var oldVersion = new Version(old.FileMajorPart, old.FileMinorPart, old.FileBuildPart, old.FilePrivatePart);
        Check(oldVersion < current, "use an older CodexQuota release as the upgrade fixture");
        // Leave the package's registry version untouched: detection must use the program actually installed.
        File.Copy(previous, executable, overwrite: true);
        var unknown = Path.Combine(installed, "user-file.txt"); File.WriteAllText(unknown, "keep this file");
        var profile = new AccountStore(Path.Combine(fixture, "profile"));
        Directory.CreateDirectory(profile.Root);
        profile.SaveSettings(new() { CloseToTray = true, GuideVersion = 1, LayoutVersion = 4, TaskbarVersion = 1,
            TaskbarWidgetEnabled = false, AutoCheckUpdates = false, LowQuotaThreshold = 12.5 });
        var sentinel = Path.Combine(profile.Root, "account-sentinel.txt"); File.WriteAllText(sentinel, "keep account data");
        var nonce = Guid.NewGuid().ToString("N");
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, UpdateRunner.EventName(nonce, "Stop"));
        using var healthy = new EventWaitHandle(false, EventResetMode.ManualReset, UpdateRunner.EventName(nonce, "Health"));
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var arg in new[] { "--demo", "--background", "--data-dir", profile.Root, "--update-health", nonce }) start.ArgumentList.Add(arg);
        using var oldApp = Process.Start(start) ?? throw new InvalidOperationException("Could not start the old fixture.");
        try
        {
            Check(await Task.Run(() => healthy.WaitOne(TimeSpan.FromSeconds(20))), "the old executable reached its rendered UI");
            oldApp.Refresh();
            Check(!oldApp.HasExited && oldApp.MainWindowHandle == 0, "keep the previous copy running in the tray");

            var upgrade = new InstallerWindow(engine, installed) { Owner = owner };
            upgrade.Show();
            T Find<T>(Window window, string name) where T : FrameworkElement => (T)window.FindName(name);
            void Click(Window window, string name) => Find<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var versions = Find<TextBlock>(upgrade, "VersionText").Text;
            Check(Find<TextBox>(upgrade, "ParentBox").IsReadOnly && Find<TextBlock>(upgrade, "DestinationText").Text == installed,
                "an existing installation retains its path");
            Check(Equals(Find<Button>(upgrade, "ContinueButton").Content, "升级") && versions.Contains(oldVersion.ToString(3)) && versions.Contains(current.ToString(3)),
                "the installer shows the running version and package version with an Upgrade action");
            Check(!oldApp.HasExited, "opening the installer does not close the running copy before confirmation");
            ProductScreenshotSmoke.Capture(upgrade, output, "setup-upgrade-light.png");
            Click(upgrade, "ContinueButton");
            await WaitFor(() => Find<Border>(upgrade, "ReadyCard").IsVisible, () => Find<TextBlock>(upgrade, "Feedback").Text);
            Check(oldApp.HasExited && FileVersionInfo.GetVersionInfo(executable).ProductVersion == current.ToString(3),
                "the old tray process closes automatically and the version changes on disk");
            Check(File.ReadAllText(unknown) == "keep this file" && File.ReadAllText(sentinel) == "keep account data"
                && profile.LoadSettings().LowQuotaThreshold == 12.5, "upgrading retains user files, accounts and settings");
            Check(Equals(Find<CheckBox>(upgrade, "OpenGuide").Content, "启动 Codex Quota"), "launch after upgrading does not reopen onboarding");
            Find<CheckBox>(upgrade, "OpenGuide").IsChecked = false;
            Click(upgrade, "ContinueButton");

            var reinstall = new InstallerWindow(engine, installed) { Owner = owner };
            reinstall.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(Equals(Find<Button>(reinstall, "ContinueButton").Content, "覆盖安装"), "the same version offers to reinstall");
            var readme = Path.Combine(installed, "README.md"); File.WriteAllText(readme, "stale managed file");
            Click(reinstall, "ContinueButton");
            await WaitFor(() => Find<Border>(reinstall, "ReadyCard").IsVisible, () => Find<TextBlock>(reinstall, "Feedback").Text);
            Check(File.ReadAllText(readme) != "stale managed file" && File.ReadAllText(unknown) == "keep this file",
                "same-version reinstall refreshes managed files without removing unrelated files");
            Find<CheckBox>(reinstall, "OpenGuide").IsChecked = false;
            Click(reinstall, "ContinueButton");
            Console.WriteLine("PASS detecting the executable version, closing a tray-only previous version, in-place upgrade, and same-version overwrite");
        }
        finally
        {
            if (!oldApp.HasExited)
            {
                stop.Set();
                await oldApp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    private static async Task WaitFor(Func<bool> predicate, Func<string>? details = null)
    {
        for (var i = 0; i < 200; i++)
        {
            if (predicate()) return;
            await Task.Delay(100);
        }
        throw new InvalidOperationException("Installer did not reach the expected state. " + details?.Invoke());
    }

    private static void Check(bool success, string message) { if (!success) throw new InvalidOperationException(message); }

}
