using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class GuideSmoke
{
    public static int Run(string[] args)
    {
        var dataIndex = Array.IndexOf(args, "--data-dir");
        if (dataIndex < 0 || args.Length <= dataIndex + 1 || !args.Contains("--guide"))
            throw new ArgumentException("Guide smoke checks require --guide and an isolated --data-dir.");
        var demo = args.Contains("--demo");
        var fakeIndex = Array.IndexOf(args, "--fake-cli");
        if (!demo && (fakeIndex < 0 || args.Length <= fakeIndex + 1 || !File.Exists(args[fakeIndex + 1])))
            throw new ArgumentException("Connection cancellation checks require --fake-cli pointing to Quota.Tests.exe.");
        var dataDirectory = Path.GetFullPath(args[dataIndex + 1]);
        var fixtureMarker = Path.Combine(dataDirectory, ".guide-smoke-fixture");
        if (Directory.Exists(dataDirectory) && Directory.EnumerateFileSystemEntries(dataDirectory).Any() && !File.Exists(fixtureMarker))
            throw new ArgumentException("Choose a fresh data directory for guide smoke checks.");
        var store = new AccountStore(dataDirectory);
        var weeklyCycle = args.Contains("--weekly-cycle-smoke");
        if (weeklyCycle)
        {
            if (demo) throw new ArgumentException("The weekly quota check requires the fake CLI.");
            WeeklyCycleSmoke.Prepare(store);
        }
        var statisticsCollection = !demo && args.Contains("--statistics-smoke");
        var startupWidget = args.Contains("--startup-widget");
        if (args.Contains("--switching") || statisticsCollection || startupWidget)
        {
            if (demo) throw new ArgumentException("Switching checks require the fake CLI.");
            var currentHome = Path.Combine(dataDirectory, "current-home");
            Directory.CreateDirectory(currentHome);
            Environment.SetEnvironmentVariable("CODEX_HOME", currentHome);
            SwitchingSmoke.WriteAuthentication(currentHome, "old-current");
            File.WriteAllText(Path.Combine(currentHome, ".quota-test-scenario"), "switch-race");
            if (startupWidget)
            {
                File.Delete(Path.Combine(currentHome, ".quota-test-release"));
                File.Delete(Path.Combine(currentHome, ".quota-test-reading"));
                File.WriteAllText(Path.Combine(currentHome, ".quota-test-hold"), "");
                File.WriteAllText(Path.Combine(currentHome, ".quota-test-used-percent"), "27");
                store.SaveCache("current", new() { Buckets = [new() { Windows = [new() { UsedPercent = 64, DurationMinutes = 300 }] }] });
            }
            if (statisticsCollection)
            {
                File.WriteAllText(Path.Combine(currentHome, ".quota-test-used-percent"), "20");
                File.WriteAllText(Path.Combine(currentHome, ".quota-test-resets-at"), DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds().ToString());
                StatisticsSmoke.PrepareBackups(store, currentHome);
            }
        }
        var weatherWidgets = args.Contains("--weather-widgets-smoke");
        if (args.Contains("--reconnect-smoke") || weatherWidgets && !demo)
        {
            if (demo) throw new ArgumentException("Reconnect checks require the fake CLI.");
            var currentHome = Path.Combine(dataDirectory, "current-home");
            Directory.CreateDirectory(currentHome);
            Environment.SetEnvironmentVariable("CODEX_HOME", currentHome);
        }
        File.WriteAllText(fixtureMarker, "Quota.Presentation.Tests guide fixture");
        store.SaveSettings(new()
        {
            LayoutVersion = 4, TaskbarVersion = 1, GuideVersion = args.Contains("--installed-guide") ? 1 : 0,
            Language = args.Contains("--screenshots") || args.Contains("--account-hover") ? "zh-CN" : "en", Theme = "dark",
            DesktopWidgetEnabled = false, TaskbarWidgetEnabled = startupWidget,
            Material = args.Contains("--visibility-smoke") ? "glass" : "solid",
            AutoCheckUpdates = !startupWidget && !weeklyCycle && !weatherWidgets && !args.Contains("--update-prompt") && !args.Contains("--installed-guide") && !args.Contains("--reconnect-smoke") && !args.Contains("--switching") && !args.Contains("--settings-smoke") && !args.Contains("--compact-pin-smoke") && !args.Contains("--statistics-smoke"),
            NotifyLowQuota = false, NotifyExhausted = false, NotifyReset = false, NotifyCardExpiry = false,
            CodexPath = demo ? null : Path.GetFullPath(args[fakeIndex + 1])
        });
        var result = 1;
        // The switch suites launch many real fake-CLI processes and wait for quota windows.
        var budget = TimeSpan.FromSeconds(weeklyCycle || args.Contains("--switching") ? 180 : 60);
        var thread = new Thread(() =>
        {
            var app = new App(); app.InitializeComponent();
            var timeout = new DispatcherTimer { Interval = budget };
            timeout.Tick += (_, _) => { Console.Error.WriteLine("FAIL guide smoke timed out"); app.Shutdown(1); };
            app.Startup += (_, _) => app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () =>
            {
                try
                {
                    if (startupWidget)
                    {
                        await CheckStartupWidget(app, store, args.Contains("--background"));
                        result = 0;
                        return;
                    }
                    if (args.Contains("--visibility-smoke"))
                    {
                        await WindowVisibilitySmoke.Run((MainWindow)app.MainWindow, args);
                        result = 0;
                        return;
                    }
                    var guide = app.Windows.OfType<GuideWindow>().Single();
                    if (weeklyCycle) { guide.Dismiss(); await WeeklyCycleSmoke.Run((MainWindow)app.MainWindow, store, args); }
                    else if (args.Contains("--api-credits-smoke") && demo) await ApiCreditsSmoke.Run(guide, (MainWindow)app.MainWindow, store, args);
                    else if (args.Contains("--storage-cleanup-smoke") && demo) { guide.Dismiss(); await StorageCleanupSmoke.Run((MainWindow)app.MainWindow, store, args); }
                    else if (args.Contains("--api-cache-cleanup-smoke") && demo) await StorageCleanupSmoke.CheckApiCache((MainWindow)app.MainWindow, store);
                    else if (args.Contains("--reconnect-smoke")) { guide.Close(); await QuotaReconnectSmoke.Run((MainWindow)app.MainWindow, store); }
                    else if (args.Contains("--switching"))
                    {
                        await CheckAccountSwitchingPreference(guide, (MainWindow)app.MainWindow, store, args);
                        var preview = Array.IndexOf(args, "--preview-dir");
                        await SwitchingSmoke.Run((MainWindow)app.MainWindow, store, preview >= 0 ? args[preview + 1] : null);
                    }
                    else if (args.Contains("--external-host-recovery")) await ExternalHostSmoke.Run(app);
                    else if (args.Contains("--desktop-recovery")) await NativeWindowSmoke.CheckMainRecovery(app);
                    else if (demo && args.Contains("--heart-smoke")) { guide.Dismiss(); await AppearanceSmoke.CheckHeart((MainWindow)app.MainWindow, store, args); }
                    else if (args.Contains("--appearance-smoke")) await AppearanceSmoke.Run((MainWindow)app.MainWindow, args);
                    else if (args.Contains("--account-hover") && demo) { guide.Dismiss(); await AccountHoverSmoke.Run((MainWindow)app.MainWindow, args); }
                    else if (args.Contains("--taskbar-quota-smoke") && demo) { guide.Dismiss(); await TaskbarQuotaSmoke.Run((MainWindow)app.MainWindow, store, args); }
                    else if (weatherWidgets) await WeatherWidgetsSmoke.Run(guide, (MainWindow)app.MainWindow, store, args);
                    else if (demo && (args.Contains("--settings-smoke") || args.Contains("--compact-pin-smoke"))) await SettingsSmoke.Run(guide, (MainWindow)app.MainWindow, store, args);
                    else if (args.Contains("--codex-health-smoke") && demo) await CodexHealthSmoke.Run(guide, (MainWindow)app.MainWindow, store, args);
                    else if (args.Contains("--websocket-guide") && demo) await CheckWebSocketGuide(guide, store, args);
                    else if (args.Contains("--ui-polish") || args.Contains("--account-layout-smoke")) await UiPolishSmoke.Run((MainWindow)app.MainWindow, args);
                    else if (args.Contains("--taskbar-colors")) NativeWindowSmoke.CheckTaskbarPolling((MainWindow)app.MainWindow);
                    else if (args.Contains("--taskbar-recovery")) { guide.Dismiss(); await TaskbarLifecycleSmoke.CheckRecovery((MainWindow)app.MainWindow, args); }
                    else if (args.Contains("--taskbar-motion")) { guide.Dismiss(); await FlyoutMotionSmoke.Run((MainWindow)app.MainWindow, args); }
                    else if (args.Contains("--taskbar-performance")) await TaskbarPerformanceSmoke.Run((MainWindow)app.MainWindow);
                    else if (args.Contains("--attention-smoke")) await AttentionNotificationSmoke.Run((MainWindow)app.MainWindow, args);
                    else if (args.Contains("--frenzy-smoke") && demo) { guide.Dismiss(); await FrenzySmoke.Run((MainWindow)app.MainWindow, args); }
                    else if (args.Contains("--notification-center-smoke") && demo) { guide.Dismiss(); await NotificationCenterSmoke.Run((MainWindow)app.MainWindow, store, args); }
                    else if (args.Contains("--statistics-smoke") && demo) { guide.Dismiss(); await StatisticsSmoke.Run((MainWindow)app.MainWindow, store, args); }
                    else if (statisticsCollection) { guide.Dismiss(); await StatisticsSmoke.Collect((MainWindow)app.MainWindow, store); }
                    else if (args.Contains("--session-issues-smoke")) await InterruptedTaskSmoke.Run((MainWindow)app.MainWindow);
                    else if (args.Contains("--status-lamp-smoke") && demo)
                    {
                        guide.ShowPage(3); await Settle(guide); await CheckStates(guide);
                        guide.Close(); await StatusScopeSmoke.Run((MainWindow)app.MainWindow, args);
                    }
                    else if (args.Contains("--update-prompt")) await UpdatePromptSmoke.Run(guide, (MainWindow)app.MainWindow, store, args);
                    else if (args.Contains("--installed-guide")) await CheckInstalledGuide(guide, store);
                    else if (args.Contains("--monitoring-smoke") && demo) await CheckMonitoring(guide, (MainWindow)app.MainWindow, store, args);
                    else if (args.Contains("--screenshots") && demo) await ProductScreenshotSmoke.Run((MainWindow)app.MainWindow, args);
                    else if (demo) await CheckLayouts(guide, store, args);
                    else await CheckCancel(app, guide, store, args);
                    result = 0;
                }
                catch (Exception error) { Console.Error.WriteLine("FAIL guide smoke " + error); }
                finally { timeout.Stop(); app.Shutdown(result); }
            });
            timeout.Start(); app.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        if (!thread.Join(budget + TimeSpan.FromSeconds(10))) { Console.Error.WriteLine("FAIL guide UI thread did not finish"); return 1; }
        if (result == 0 && statisticsCollection) StatisticsSmoke.CheckSaved(store);
        return result;
    }

    private static async Task CheckStartupWidget(App app, AccountStore store, bool background)
    {
        var main = (MainWindow)app.MainWindow;
        var home = Path.Combine(store.Root, "current-home");
        var widget = app.Windows.OfType<TaskbarWidget>().Single();
        var wait = main.PrepareGuideConnectionAsync(default);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!widget.DockVisible || !File.Exists(Path.Combine(home, ".quota-test-reading")))
                await Task.Delay(30, deadline.Token);
            Check(main.IsVisible != background && app.Windows.OfType<GuideWindow>().Any() != background, "tray startup defers only the guide and dashboard");
            Check(!wait.IsCompleted && store.LoadSettings().GuideVersion == 0, "the strip is visible before onboarding or quota RPC completion");
            if (background) main.ShowFromTray();
            var guide = app.Windows.OfType<GuideWindow>().Single();
            var current = ((AccountGroupViewModel)main.FocusAccount.Content).Sources.Single();
            Check(guide.IsVisible && current.IsCached && current.FocusWindow?.Percent == "36%", "cached dashboard renders while the CLI is held");
            guide.Dismiss();
            Check(widget.DockVisible && app.Windows.OfType<TaskbarWidget>().Single() == widget, "dismissal keeps the same strip");
        }
        finally { File.WriteAllText(Path.Combine(home, ".quota-test-release"), ""); }
        await wait.WaitAsync(TimeSpan.FromSeconds(8));
        Check(widget.DataContext is AccountGroupViewModel { CurrentTaskbarWindow.Percent: "73%" }, "the live reading reaches the strip");
        main.SetGuideTaskbar(false, "auto");
        Check(!app.Windows.OfType<TaskbarWidget>().Any(), "the widget switch still disables the strip");
        Console.WriteLine("PASS first-run widget, held quota request, guide dismissal, live reading and disable");
    }

    private static async Task CheckAccountSwitchingPreference(GuideWindow guide, MainWindow main, AccountStore store, string[] args)
    {
        const string label = "Switch accounts when quota runs out";
        const string resumeLabel = "Resume tasks after automatic switching";
        const string groupsLabel = "Keep local project groups when switching";
        CheckBox Toggle(Window window, string name = label) => Descendants<CheckBox>(window).Single(box => AutomationProperties.GetName(box) == name);
        guide.ShowPage(1); await Settle(guide);
        Check(Toggle(guide).IsChecked == false && !store.LoadSettings().AutoSwitchOnExhaustion, "first-run guide defaults to manual switching");
        Check(!Toggle(guide, resumeLabel).IsEnabled && !Toggle(guide, resumeLabel).IsVisible && !store.LoadSettings().ResumeAfterAutoSwitch, "automatic task transfer requires a separate opt-in");
        Check(Toggle(guide, groupsLabel).IsChecked == true && store.LoadSettings().SyncSidebarProjectGroups, "sidebar groups are kept by default");
        Toggle(guide).IsChecked = true;
        Check(store.LoadSettings().AutoSwitchOnExhaustion, "the guide persists opt-in");
        ((Button)main.FindName("SettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var settings = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "Settings");
        Descendants<RadioButton>(settings).Single(tab => AutomationProperties.GetName(tab) == "Accounts").IsChecked = true;
        await Settle(settings);
        Descendants<Expander>(settings).Single(item => AutomationProperties.GetName(item) == "Account switching").IsExpanded = true;
        await Settle(settings);
        Check(Toggle(settings).IsVisible && Toggle(settings).IsChecked == true, "Settings → Accounts reflects the guide choice");
        Check(Toggle(settings, resumeLabel).IsEnabled && Toggle(settings, resumeLabel).IsChecked == false
            && AutomationProperties.GetHelpText(Toggle(settings, resumeLabel)).Contains("context"), "switching alone grants no permission to resume tasks");
        Toggle(settings, resumeLabel).IsChecked = true; await Settle(guide);
        Check(Toggle(guide, resumeLabel).IsChecked == true && store.LoadSettings().ResumeAfterAutoSwitch, "resumption preference persists and is shared with the guide");
        Toggle(settings, groupsLabel).IsChecked = false; await Settle(guide);
        Check(Toggle(guide, groupsLabel).IsChecked == false && !store.LoadSettings().SyncSidebarProjectGroups, "group sync can be disabled independently");
        Descendants<Expander>(settings).Single(item => AutomationProperties.GetName(item) == "Codex profile repair").IsExpanded = true;
        await Settle(settings);
        var rebuild = Descendants<Button>(settings).Single(button => AutomationProperties.GetName(button) == "Back up and rebuild");
        Check(rebuild.IsEnabled, "profile repair is available independently of group sync");
        var preview = Array.IndexOf(args, "--preview-dir");
        if (preview >= 0)
        {
            Toggle(settings, groupsLabel).BringIntoView(); await Settle(settings);
            Capture(settings, args[preview + 1], "settings-auto-switch-en.png");
            rebuild.BringIntoView(); await Settle(settings);
            Capture(settings, args[preview + 1], "profile-repair.png");
        }
        Toggle(settings, resumeLabel).IsChecked = false;
        Toggle(settings).IsChecked = false; await Settle(guide);
        Check(Toggle(guide).IsChecked == false && !store.LoadSettings().AutoSwitchOnExhaustion, "settings opt-out stays in sync with the guide");
        settings.Close();
        Descendants<Button>(guide).Single(button => Equals(button.Content, "中文")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle(guide);
        Check(Toggle(guide, "额度耗尽时自动切换账号").IsChecked == false, "localized guide retains opt-out");
        if (preview >= 0)
        {
            Toggle(guide, "换号时保留本地项目分组").BringIntoView(); await Settle(guide);
            Capture(guide, args[preview + 1], "guide-auto-switch-zh.png");
        }
        Descendants<Button>(guide).Single(button => Equals(button.Content, "English")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle(guide);
        Toggle(guide, groupsLabel).IsChecked = true;
        Check(store.LoadSettings().SyncSidebarProjectGroups, "group sync can be re-enabled from the guide");
        if (preview >= 0)
        {
            Toggle(guide, groupsLabel).BringIntoView(); await Settle(guide);
            Capture(guide, args[preview + 1], "guide-auto-switch-en.png");
        }
        Console.WriteLine("PASS failover is off by default and guide/Settings choices persist in both languages");
    }

    private static async Task CheckInstalledGuide(GuideWindow guide, AccountStore store)
    {
        Check(guide.IsVisible && store.LoadSettings().GuideVersion == 1, "--guide opens even when onboarding was already completed");
        var chapter = Descendants<RadioButton>(guide).Single(button => AutomationProperties.GetName(button) == "Start with Windows");
        chapter.IsChecked = true; await Settle(guide);
        Check(Descendants<CheckBox>(guide).Any(box => AutomationProperties.GetName(box) == "Start with Windows"), "the installer guide exposes the Windows startup setting");
        Descendants<Button>(guide).Single(button => Equals(button.Content, "Finish")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!guide.IsVisible && store.LoadSettings().GuideVersion == 1, "the last chapter finishes onboarding");
        Console.WriteLine("PASS installer launch opens the guide after previous onboarding, with a startup recommendation");
    }

    private static async Task CheckWebSocketGuide(GuideWindow guide, AccountStore store, string[] args)
    {
        var main = (MainWindow)Application.Current.MainWindow;
        main.SetGuideLanguage("zh-CN");
        var chapter = Descendants<RadioButton>(guide).Single(button => AutomationProperties.GetName(button) == "WebSocket 代理");
        chapter.IsChecked = true;
        await Settle(guide);
        var preview = Descendants<WebSocketReconnectPreview>(guide).Single();
        bool Shows(string state) => Descendants<TextBlock>(preview).Any(text => text.Text == state);
        var output = Array.IndexOf(args, "--preview-dir");
        Check(Shows("正在重连 1/5") && Descendants<AppIcon>(preview).Any(icon => icon.Kind == "wifi"),
            "The chapter plays the Codex reconnect preview with Wi-Fi icon.");
        if (output >= 0)
        {
            await Task.Delay(180);
            Capture(guide, args[output + 1], "guide-websocket-retry.png");
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        if (SystemParameters.ClientAreaAnimation)
        {
            while (!Shows("正在重连 2/5")) await Task.Delay(30, deadline.Token);
            while (!Shows("已回退到 HTTPS")) await Task.Delay(30, deadline.Token);
            while (!Shows("WebSocket 已连接")) await Task.Delay(30, deadline.Token);
            Descendants<Button>(preview).Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Shows("正在重连 1/5"), "Replay returns to the first retry.");
        }
        preview.ShowFrame(5);
        Check(Shows("正在重连 5/5"), "The final retry is still shown before fallback.");
        main.SetGuideLanguage("en");
        await Settle(guide);
        preview = Descendants<WebSocketReconnectPreview>(guide).Single();
        preview.ShowFrame(7);
        Check(Shows("WebSocket connected") && Shows("Connected through the proxy"), "The success state explains the fix in English.");
        if (output >= 0)
        {
            await Settle(guide);
            Capture(guide, args[output + 1], "guide-websocket-connected-en.png");
        }
        Descendants<Button>(guide).Single(button => AutomationProperties.GetName(button) == "Open Proxy & TUN settings")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var dialog = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "Settings");
        await Settle(dialog);
        RadioButton[] ProxyList() => Descendants<RadioButton>(dialog).Where(button => button.GroupName == "tun-proxies").ToArray();
        Button ByName(string caption) => Descendants<Button>(dialog).Single(button => AutomationProperties.GetName(button) == caption);
        var proxies = ProxyList();
        Check(proxies.Length == 2 && proxies.All(button => button.IsChecked != true) && !ByName("Start TUN").IsEnabled, "Multiple proxies require explicit selection.");
        proxies[1].IsChecked = true;
        Check(ByName("Start TUN").IsEnabled, "One-click TUN is ready after choosing a proxy.");
        ByName("Start TUN").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle(dialog);
        Check(Descendants<TextBlock>(dialog).Any(text => text.Text == "Preview: TUN is ready."), "The settings page reports the one-click result.");
        Check(!ByName("Start TUN").IsVisible && ByName("Open Codex with TUN").IsVisible, "A healthy TUN hides Start and shows Open Codex.");
        var toggle = Descendants<CheckBox>(dialog).Single(box => AutomationProperties.GetName(box) == "Launch Codex through TUN by default");
        Check(toggle.IsEnabled && toggle.IsChecked == false, "Shortcut changes require enabling the default option.");
        if (output >= 0) Capture(dialog, args[output + 1], "settings-tun-en.png");
        main.GuideSettings.WebSocketTunnelExecutable = Path.Combine(store.Root, "legacy", "sing-box.exe");
        Descendants<RadioButton>(dialog).Single(button => AutomationProperties.GetName(button) == "General").IsChecked = true;
        Descendants<RadioButton>(dialog).Single(button => AutomationProperties.GetName(button) == "Proxy & TUN").IsChecked = true;
        await Settle(dialog);
        var legacy = Descendants<CheckBox>(dialog).Single(box => AutomationProperties.GetName(box) == "Keep legacy TUN auto-start");
        Check(legacy.IsChecked == true, "Existing TUN setup retains its auto-start setting.");
        legacy.IsChecked = false;
        Check(!store.LoadSettings().WebSocketTunnelAutoStart, "Legacy auto-start can be disabled from the new settings tab.");
        var ready = DateTime.UtcNow;
        var live = 1;
        main.ReadTunHealth = () => Volatile.Read(ref live) == 1 ? ready : null;
        // Rebuild the current page so the demo can watch an injected live probe.
        Descendants<RadioButton>(dialog).Single(button => AutomationProperties.GetName(button) == "General").IsChecked = true;
        Descendants<RadioButton>(dialog).Single(button => AutomationProperties.GetName(button) == "Proxy & TUN").IsChecked = true;
        await Settle(dialog);
        Volatile.Write(ref live, 0);
        await WaitForTunAction("Start TUN");
        Check(!ByName("Open Codex with TUN").IsVisible, "Losing the tunnel hides Open Codex.");
        Volatile.Write(ref live, 1);
        await WaitForTunAction("Open Codex with TUN");
        Check(!ByName("Start TUN").IsVisible, "Recovering the tunnel hides Start again without a click.");
        CheckTunLinks(store.Root);
        Console.WriteLine("PASS WebSocket guide animation and independent TUN settings with proxy selection and guarded launch");

        async Task WaitForTunAction(string caption)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!ByName(caption).IsVisible) await Task.Delay(50, timeout.Token);
        }
    }

    private static void CheckTunLinks(string dataRoot)
    {
        var top = Directory.CreateDirectory(Path.Combine(dataRoot, "tun-links")).FullName;
        var desktop = Directory.CreateDirectory(Path.Combine(top, "Desktop")).FullName;
        var programs = Directory.CreateDirectory(Path.Combine(top, "Start")).FullName;
        var taskbar = Directory.CreateDirectory(Path.Combine(top, "Taskbar")).FullName;
        var app = Path.Combine(top, "CodexQuota.exe");
        var codex = Path.Combine(top, "ChatGPT.exe");
        File.WriteAllText(app, "test"); File.WriteAllText(codex, "test");
        var existing = Path.Combine(taskbar, "Codex.lnk");
        var custom = Path.Combine(programs, "Custom Codex.lnk");
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        try
        {
            void Create(string path, string arguments)
            {
                dynamic link = shell.CreateShortcut(path);
                try { link.TargetPath = codex; link.Arguments = arguments; link.Save(); }
                finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(link); }
            }
            Create(existing, "");
            Create(custom, "--some-custom-context");
            var original = File.ReadAllBytes(existing);
            var untouched = File.ReadAllBytes(custom);
            var folders = new[] { desktop, programs, taskbar };
            Check(CodexTunShortcuts.Apply(top, app, codex, "OpenAI.Codex_2p2nqsd0c76g0!App", folders) == 3, "Replace an editable taskbar shortcut and add two entry points.");
            dynamic updated = shell.CreateShortcut(existing);
            try
            {
                Check(string.Equals((string)updated.TargetPath, app, StringComparison.OrdinalIgnoreCase)
                    && (string)updated.Arguments == CodexTunShortcuts.Arguments(top), "Managed shortcuts invoke the TUN launcher.");
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(updated); }
            Check(File.ReadAllBytes(custom).SequenceEqual(untouched), "An unrelated launch context is not modified.");
            Check(CodexTunShortcuts.Restore(top, folders) == 3
                && File.ReadAllBytes(existing).SequenceEqual(original)
                && !File.Exists(Path.Combine(desktop, CodexTunShortcuts.LinkName)), "Disabling restores originals and removes generated links.");
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }

    private static async Task CheckMonitoring(GuideWindow guide, MainWindow main, AccountStore store, string[] args)
    {
        CheckBox Toggle(Window window, string name) => Descendants<CheckBox>(window).Single(box => AutomationProperties.GetName(box) == name);
        var header = (ContentControl)main.FindName("FullHeaderRates");
        guide.Width = 480;
        guide.ShowPage(0); await Settle(guide); await Settle(main);
        var token = Toggle(guide, "Local output rate (TPS)");
        var pace = Toggle(guide, "Quota consumption rate");
        Check(token.IsChecked == true && pace.IsChecked == true, "both metrics are on by default");
        CheckRates(header, main, (Button)main.FindName("SessionIssuesButton"), "TPS 12.5", "1.00/h");
        token.IsChecked = false; await Settle(main);
        Check(!RateBadge(header, "HeaderTps").IsVisible && RateBadge(header, "HeaderPace").IsVisible, "the guide can hide TPS independently");
        token.IsChecked = true; await Settle(main);
        var previewIndex = Array.IndexOf(args, "--preview-dir");
        var output = previewIndex >= 0 && previewIndex + 1 < args.Length ? args[previewIndex + 1] : null;
        if (output is not null)
        {
            await Task.Delay(280);
            Capture(guide, output, "guide-monitoring-en.png");
            Capture(main, output, "dashboard-monitoring-en.png");
            guide.ShowPage(GuideWindow.StartupChapter); await Settle(guide); await Task.Delay(280);
            Capture(guide, output, "guide-startup-en.png");
            guide.ShowPage(0); await Settle(guide);
            token = Toggle(guide, "Local output rate (TPS)");
            pace = Toggle(guide, "Quota consumption rate");
        }
        await CheckPaceStates(main, header, output);
        await CheckWidgetMonitoring(main, token, pace, output);

        ((Button)main.FindName("SettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var settings = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "Settings");
        Descendants<RadioButton>(settings).Single(choice => AutomationProperties.GetName(choice) == "Overview").IsChecked = true;
        await Settle(main);
        CheckRates(header, main, (Button)main.FindName("SessionIssuesButton"), "TPS 12.5", "1.00/h");
        var savedHeight = main.Height;
        main.Height = main.MinHeight;
        await Settle(main);
        var focus = (ContentControl)main.FindName("FocusAccount");
        var plan = Descendants<TextBlock>(focus).Single(block => block.Name == "FocusPlan");
        var card = Descendants<Border>(focus).Single(border => border.Name == "FocusCard");
        var ring = Descendants<QuotaRing>(focus).Single();
        var normal = (FrameworkElement)main.FindName("NormalPanel");
        Check(plan.Text == "Pro100" && plan.IsVisible && Bounds(plan, main).Bottom <= Bounds(ring, main).Top
            && Bounds(card, main).Bottom <= Bounds(normal, main).Bottom,
            "Pro100 is above the ring and the entire card fits at minimum window height");
        if (output is not null) Capture(main, output, "pro100-short-overview.png");
        main.Height = savedHeight;
        main.Width = main.MinWidth;
        await Settle(main);
        CheckRates(header, main, (Button)main.FindName("SessionIssuesButton"), "TPS 12.5", "1.00/h");
        Check(Bounds(header, main).Right <= Bounds((Button)main.FindName("SettingsButton"), main).Left,
            "rates do not collide with window actions at minimum width");
        main.Width = 560;
        Descendants<RadioButton>(settings).Single(tab => AutomationProperties.GetName(tab) == "Quota monitoring").IsChecked = true;
        await Settle(settings);
        Check(Toggle(settings, "Local output rate (TPS)").IsChecked == true, "settings reflect the guide's saved TPS choice");
        Toggle(settings, "Quota consumption rate").IsChecked = false; await Settle(main);
        Check(RateBadge(header, "HeaderTps").IsVisible && !RateBadge(header, "HeaderPace").IsVisible && !store.LoadSettings().ShowQuotaPace,
            "settings disable and persist only quota pace");
        Check(Toggle(guide, "Quota consumption rate").IsChecked == false, "the open guide reflects changes from settings");
        settings.Close();
        Descendants<Button>(guide).Single(button => Equals(button.Content, "中文")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle(guide); await Settle(main);
        Check(Toggle(guide, "本机输出速率（TPS）").IsChecked == true && Toggle(guide, "额度消耗速率").IsChecked == false, "language switching preserves both choices");
        if (output is not null)
        {
            Toggle(guide, "额度消耗速率").IsChecked = true; await Settle(main);
            Capture(main, output, "dashboard-monitoring.png");
            guide.ShowPage(GuideWindow.StartupChapter); await Settle(guide); await Task.Delay(280);
            Capture(guide, output, "guide-startup.png"); guide.ShowPage(0); await Settle(guide);
        }
        Toggle(guide, "本机输出速率（TPS）").IsChecked = false; await Settle(main);
        Check(!RateBadge(header, "HeaderTps").IsVisible && !store.LoadSettings().ShowTokenRate, "TPS can be switched off again");
        Console.WriteLine("PASS default rates beside the heartbeat, independent preferences, and startup guide previews");
    }

    private static async Task CheckPaceStates(MainWindow main, ContentControl header, string? output)
    {
        var group = (AccountGroupViewModel)((ContentControl)main.FindName("FocusAccount")).Content;
        var current = group.Sources.Single(source => source.Record.IsCurrent);
        var sample = new AccountViewModel(new() { Id = "current", Name = "Slow usage" });
        var now = DateTimeOffset.UtcNow;
        UsageSnapshot Reading(DateTimeOffset time, double used) => new()
        {
            AccountId = "slow", FetchedAt = time,
            Buckets = [new() { Windows = [new() { UsedPercent = used, ResetsAt = now.AddHours(2).ToUnixTimeSeconds() }] }]
        };
        sample.SetSnapshot(Reading(now.AddHours(-1), 24));
        sample.SetSnapshot(Reading(now, 24.004));
        var metric = main.HeaderMetrics.QuotaPace;
        var width = main.Width;
        var heartbeat = (Button)main.FindName("SessionIssuesButton");
        try
        {
            metric.Update(true, sample);
            await Settle(main);
            CheckRates(header, main, heartbeat, "TPS 12.5", "0.10/d");
            if (output is not null) Capture(main, output, "dashboard-monitoring-daily.png");

            sample.ClearSnapshot();
            sample.SetSnapshot(Reading(now.AddHours(-1), 24));
            sample.SetSnapshot(Reading(now.AddMinutes(-5), 25));
            sample.SetSnapshot(Reading(now, 25));
            metric.Update(true, sample);
            await Settle(main);
            CheckRates(header, main, heartbeat, "TPS 12.5", "1.00/h");

            sample.ClearSnapshot();
            sample.SetSnapshot(Reading(now.AddHours(-1), 25));
            sample.SetSnapshot(Reading(now, 25));
            main.Width = main.MinWidth;
            metric.Update(true, sample);
            await Settle(main);
            CheckRates(header, main, heartbeat, "TPS 12.5", "No change");
            Check(metric.Hint.Contains("Last hour: no change observed."), "the tooltip distinguishes a flat reading from zero consumption");
            Check(Bounds(header, main).Right <= Bounds((Button)main.FindName("SettingsButton"), main).Left, "the no-change label fits at minimum width");
            if (output is not null) Capture(main, output, "dashboard-monitoring-no-change.png");
        }
        finally { main.Width = width; metric.Update(true, current); }
    }

    private static Border RateBadge(ContentControl header, string name) => (Border)header.Template.FindName(name, header);

    private static void CheckRates(ContentControl header, Window window, FrameworkElement heartbeat, string tps, string pace)
    {
        var tpsBadge = RateBadge(header, "HeaderTps");
        var paceBadge = RateBadge(header, "HeaderPace");
        Check(tpsBadge.IsVisible && paceBadge.IsVisible && ((TextBlock)tpsBadge.Child).Text == tps && ((TextBlock)paceBadge.Child).Text == pace,
            "display one local TPS and one active-account consumption rate");
        var tpsBounds = Bounds(tpsBadge, window);
        var paceBounds = Bounds(paceBadge, window);
        Check(tpsBounds.Left >= Bounds(heartbeat, window).Right && paceBounds.Left >= tpsBounds.Right
            && Math.Abs(tpsBounds.Top - paceBounds.Top) <= 1, "both rates sit to the right of the heartbeat on the same header row");
        CheckInside(paceBadge, window, "active-account rate fits in the window");
    }

    private static async Task CheckWidgetMonitoring(MainWindow main, CheckBox token, CheckBox pace, string? output)
    {
        var groups = (ObservableCollection<AccountGroupViewModel>)typeof(MainWindow).GetField("visibleAccounts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
        var activity = typeof(MainWindow).GetField("activity", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var original = (CodexActivitySnapshot)activity.GetValue(main)!;
        var update = typeof(MainWindow).GetMethod("UpdateCodexStatus", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var compactLayout = typeof(MainWindow).GetMethod("SetSimplifiedLayout", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var compactMode = typeof(MainWindow).GetMethod("SetSimplifiedMode", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var flyoutLayout = typeof(TaskbarFlyout).GetMethod("SetAccountLayout", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var widget = new TaskbarWidget(main, groups, null);
        var flyout = new TaskbarFlyout(widget, main, groups);
        try
        {
            compactMode.Invoke(main, [true]);
            flyout.Show();
            var compactHeader = (ContentControl)main.FindName("CompactHeaderRates");
            void CheckNoFlyoutRates() => Check(!Descendants<TextBlock>(flyout).Any(block => block.IsVisible &&
                (block.Text.StartsWith("TPS ", StringComparison.Ordinal) || block.Text.EndsWith("/h", StringComparison.Ordinal))),
                "the taskbar flyout leaves both rates off even with monitoring enabled");
            foreach (var item in new[] { (Layout: "ring", Bar: false), (Layout: "bar", Bar: true) })
            {
                compactLayout.Invoke(main, [item.Layout]);
                flyoutLayout.Invoke(flyout, [item.Bar]);
                await Settle(main); await Settle(flyout);
                CheckRates(compactHeader, main, (StatusLamp)main.FindName("SimplifiedRuntimeLamp"), "TPS 12.5", "1.00/h");
                CheckNoFlyoutRates();
                foreach (var scroll in new[] { (ScrollViewer)main.FindName("SimplifiedPanel"), (ScrollViewer)flyout.FindName("AccountsScroll") })
                    Check(!Descendants<TextBlock>(scroll).Any(block => block.IsVisible && (block.Text.StartsWith("Down ") || block.Text.EndsWith("/h", StringComparison.Ordinal))),
                        "account cards do not repeat rates");
                if (output is not null)
                {
                    Capture(main, output, "compact-monitoring-" + item.Layout + ".png");
                    Capture(flyout, output, "taskbar-monitoring-" + item.Layout + ".png");
                }
            }
            activity.SetValue(main, original with { OutputTokensPerSecond = 24 });
            update.Invoke(main, null);
            await Settle(main); await Settle(flyout);
            Check(((TextBlock)RateBadge(compactHeader, "HeaderTps").Child).Text == "TPS 24", "the compact widget follows live TPS updates");
            CheckNoFlyoutRates();
            activity.SetValue(main, original); update.Invoke(main, null);
            await CheckPinnedRates(main, widget, token, pace, output);
        }
        finally
        {
            flyout.Close(); widget.Close();
            compactMode.Invoke(main, [false]); compactLayout.Invoke(main, ["ring"]);
            activity.SetValue(main, original); update.Invoke(main, null);
            token.IsChecked = true; pace.IsChecked = true;
            await Settle(main);
        }
    }

    private static async Task CheckPinnedRates(MainWindow main, TaskbarWidget widget, CheckBox token, CheckBox pace, string? output)
    {
        var preferences = (WidgetSettings)typeof(MainWindow).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
        var (originalLayout, originalPlacement) = (preferences.DetailedTaskbar, preferences.TaskbarPlacement);
        widget.Show();
        try
        {
            var tps = (TextBlock)widget.FindName("StripTps");
            var rate = (TextBlock)widget.FindName("StripPace");
            var sidecar = (Border)widget.FindName("StripMetrics");
            preferences.TaskbarPlacement = "left";
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            do
            {
                widget.Align();
                if (widget.DockVisible) break;
                await Task.Delay(100);
            }
            while (DateTimeOffset.UtcNow < deadline);
            Check(widget.DockVisible, "taskbar widget docks for the rates smoke check");
            foreach (var (layout, detailed) in new[] { ("ring", false), ("bar", true) })
            {
                preferences.DetailedTaskbar = detailed;
                widget.Align(); await Settle(widget);
                Check(sidecar.IsVisible && tps.IsVisible && tps.Text == "TPS 12.5" && rate.IsVisible && rate.Text == "1.00/h", $"docked {layout} shows both rates");
                CheckInside(tps, widget, "docked TPS fits the taskbar window");
                CheckInside(rate, widget, "docked quota pace fits the taskbar window");
                if (output is not null) Capture(widget, output, "pinned-rate-" + layout + ".png");
            }
            token.IsChecked = false; await Settle(widget);
            Check(!tps.IsVisible && rate.IsVisible, "pinned TPS can be hidden independently");
            pace.IsChecked = false; widget.Align(); await Settle(widget);
            Check(widget.DockVisible && !sidecar.IsVisible, "both switches off restore the original docked widget");
            Console.WriteLine("PASS pinned taskbar TPS and active-account pace in both native layouts");
        }
        finally
        {
            (preferences.DetailedTaskbar, preferences.TaskbarPlacement) = (originalLayout, originalPlacement);
        }
    }

    internal static void Capture(Window window, string folder, string filename)
    {
        Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, filename)); png.Save(stream);
    }

    private static async Task CheckLayouts(GuideWindow guide, AccountStore store, string[] args)
    {
        var main = (MainWindow)Application.Current.MainWindow;
        foreach (var language in new[] { "zh-CN", "en" })
        foreach (var size in new[] { new Size(820, 560), new Size(480, 560), new Size(360, 560), new Size(600, 360), new Size(300, 560) })
        {
            main.SetGuideLanguage(language);
            var width = size.Width;
            guide.Width = width; guide.Height = size.Height;
            for (var page = 0; page <= GuideWindow.StartupChapter; page++)
            {
                guide.ShowPage(page); await Settle(guide);
                var surface = (Border)guide.Content;
                Check(surface.CornerRadius == new CornerRadius(8) && surface.Clip is RectangleGeometry { RadiusX: 8, RadiusY: 8 } clip && Math.Abs(clip.Rect.Width - surface.ActualWidth) < 1, "guide corners and content clip stay consistent on every page and size");
                var navigation = Descendants<RadioButton>(guide).Where(button => button.GroupName == "guide-chapters").ToArray();
                Check(navigation.Length == GuideWindow.StartupChapter + 1 && navigation.All(button => AutomationProperties.GetName(button).Length > 0) &&
                    navigation[page].IsChecked == true && navigation.Count(button => button.IsChecked == true) == 1, "one active chapter and an accessible name for every chapter");
                var close = Descendants<Button>(guide).Single(button => Equals(button.ToolTip, L.T("关闭")));
                Check(AutomationProperties.GetName(close) == L.T("关闭") && close.Padding == new Thickness(0), "guide close icon has a localized accessible name and centered content");
                var rail = width >= 680 && size.Height >= 400;
                Check(rail ? VisualTreeHelper.GetParent(navigation[0]) is StackPanel
                    : VisualTreeHelper.GetParent(navigation[0]) is UniformGrid compact && compact.Columns == navigation.Length
                      && navigation.All(button => Equals(button.ToolTip, AutomationProperties.GetName(button))), "wide rail or a single compact row with chapter tooltips");
                foreach (var button in navigation) CheckInside(button, guide, "chapter bounds");
                var next = Descendants<Button>(guide).Single(button => Equals(button.Content, page == GuideWindow.StartupChapter ? L.F("完成", "Finish") : L.F("下一步", "Next")));
                var skip = Descendants<Button>(guide).Single(button => Equals(button.Content, L.F("稍后设置", "Set up later")));
                Check(Equals(Descendants<TextBlock>(next).Single().Foreground, guide.FindResource("ToggleThumb")), "primary label uses contrasting ink in its template");
                CheckInside(next, guide, "next button bounds"); CheckInside(skip, guide, "skip button bounds");
                Check(!Bounds(next, guide).IntersectsWith(Bounds(skip, guide)), "footer buttons overlap");
                var scroll = Descendants<ScrollViewer>(guide).Single(viewer => viewer.Content is StackPanel);
                Check(scroll.ViewportHeight > 100 && scroll.ExtentWidth <= scroll.ViewportWidth + 1, "content remains accessible");
                if (page == 0)
                {
                    var ring = Descendants<QuotaRing>(guide).Single(); var bar = Descendants<ProgressBar>(guide).First();
                    Check(Bounds(bar, guide).Left >= Bounds(ring, guide).Right && Bounds(bar, guide).Right <= width, "short and weekly sample fit beside the dial");
                }
                if (page == 3) Check(Bounds(scroll, guide).Contains(Bounds(Descendants<StatusLamp>(guide).Single(), guide)), "status preview visible above the fold");
            }
            Console.WriteLine($"PASS all {language} guide chapters at {width} × {size.Height} DIP");
        }
        guide.Width = 360;
        guide.ShowPage(0); await Settle(guide);
        var ringSample = Descendants<QuotaRing>(guide).Single();
        var previewUsed = Descendants<CheckBox>(guide).Single(box => AutomationProperties.GetName(box) == "Preview used quota");
        var savedBasis = main.GuideSettings.ShowUsed;
        previewUsed.IsChecked = !savedBasis; await Settle(guide);
        var values = Descendants<ProgressBar>(guide).Select(bar => bar.Value).ToArray();
        Check(ringSample == Descendants<QuotaRing>(guide).Single() && values.SequenceEqual(savedBasis ? new[] { 72d, 88d } : new[] { 28d, 12d })
            && main.GuideSettings.ShowUsed == savedBasis, "quota preview updates in place without changing the saved preference");
        Descendants<Button>(guide).Single(button => Equals(button.Content, "Next")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle(guide);
        Check(Descendants<Button>(guide).Any(button => AutomationProperties.GetName(button) == "Sign in with Codex"), "Next opens the accounts chapter");
        Descendants<Button>(guide).Single(button => Equals(button.Content, "Back")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle(guide);
        Check(Descendants<QuotaRing>(guide).Count() == 1, "Back returns to the quota chapter");
        var metrics = Descendants<CheckBox>(guide).Single(box => AutomationProperties.GetName(box) == "Local output rate (TPS)");
        metrics.IsChecked = false;
        Check(!store.LoadSettings().ShowTokenRate, "metrics toggle writes the shared preference");
        metrics.IsChecked = true;
        guide.ShowPage(2); await Settle(guide);
        var apiToggle = Descendants<CheckBox>(guide).Single(box => AutomationProperties.GetName(box) == "Monitor API promotional credits");
        var connectApi = Descendants<Button>(guide).Single(button => AutomationProperties.GetName(button) == "Connect API account");
        Check(apiToggle.IsChecked == false && !connectApi.IsEnabled && !connectApi.IsVisible, "API connection stays hidden until opt-in");
        apiToggle.IsChecked = true; await Settle(guide);
        Check(connectApi.IsVisible && connectApi.IsEnabled && store.LoadSettings().MonitorApiCredits, "API connection enables in place and persists");
        apiToggle.IsChecked = false;
        Check(!connectApi.IsVisible && !connectApi.IsEnabled && !store.LoadSettings().MonitorApiCredits, "opting out disables the API connection again");
        guide.ShowPage(3); await Settle(guide);
        var demo = Descendants<StatusPreviewPanel>(guide).Single();
        Check(!demo.Playback.IsEnabled, "guide status examples don't advance until playback is enabled");
        await CheckStates(guide);
        guide.ShowPage(GuideWindow.StartupChapter); await Settle(guide);
        var startup = Descendants<CheckBox>(guide).Single(box => AutomationProperties.GetName(box) == "Start with Windows");
        Check(startup.IsChecked == false, "guide recommends without enabling startup");
        startup.IsChecked = true; await Settle(guide);
        Check(Descendants<TextBlock>(guide).Any(text => text.Text.Contains("Startup changes are previewed here.")),
            "the startup page uses the existing settings control");
        guide.ShowPage(1); await Settle(guide);
        var import = Descendants<Button>(guide).Single(button => AutomationProperties.GetName(button) == "Import from CC Switch");
        import.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Settle(guide);
        Check(Descendants<TextBlock>(guide).Any(text => text.Text.Contains("demo mode")), "demo connection feedback");
        Descendants<Button>(guide).Single(button => Equals(button.Content, "中文")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Settle(guide);
        Check(Descendants<TextBlock>(guide).Any(text => text.Text.Contains("演示模式")), "connection feedback switches language");
        Check(Descendants<RadioButton>(guide).Any(button => AutomationProperties.GetName(button) == "连接账号"), "navigation switches language");
        Console.WriteLine("PASS guide connection feedback and navigation language");
        if (!args.Contains("--guide-only"))
        {
            await SimplifiedModeSmoke.Run(main, args);
            await NativeWindowSmoke.Run(main, args);
        }
        await CheckLampLifetime();
        guide.ShowPage(3); await Settle(guide);
        Descendants<CheckBox>(guide).Single(box => AutomationProperties.GetName(box) == "自动轮播演示").IsChecked = true;
        var preview = Descendants<StatusPreviewPanel>(guide).Single();
        var playback = (DispatcherTimer)typeof(StatusPreviewPanel).GetField("Playback", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(preview)!;
        guide.WindowState = WindowState.Minimized; await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(!playback.IsEnabled, "minimized guide pauses automatic playback");
        guide.WindowState = WindowState.Normal; await Settle(guide);
        Check(playback.IsEnabled == SystemParameters.ClientAreaAnimation, "restored guide resumes allowed playback");
        Console.WriteLine("PASS minimized guide pauses and restores automatic playback");
        var outputIndex = Array.IndexOf(args, "--preview-dir");
        if (outputIndex >= 0 && args.Length > outputIndex + 1)
        {
            Directory.CreateDirectory(args[outputIndex + 1]);
            guide.ShowPage(3); await Settle(guide); await Task.Delay(300);
            Descendants<RadioButton>(guide).First(choice => choice.GroupName == "guide-status").IsChecked = true;
            await Settle(guide);
            Capture(guide, args[outputIndex + 1], "guide-narrow.png");
        }
        var activeLamp = Descendants<StatusLamp>(guide).Single();
        guide.Close(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(!activeLamp.HasAnimatedProperties, "closed guide stops lamp animation");
        Console.WriteLine("PASS guide closes without a running lamp animation");
    }

    private static async Task CheckStates(GuideWindow guide)
    {
        var expected = new[] { CodexSignal.Working, CodexSignal.Completed, CodexSignal.NeedsInput, CodexSignal.Low, CodexSignal.Exhausted, CodexSignal.Error, CodexSignal.Error, CodexSignal.Paused, CodexSignal.Offline };
        var buttons = Descendants<RadioButton>(guide).Where(button => button.GroupName == "guide-status").ToArray();
        Check(buttons.Length == expected.Length, "all status examples available");
        for (var i = 0; i < buttons.Length; i++)
        {
            buttons[i].RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
            buttons[i].IsChecked = true; await Settle(guide);
            var lamp = Descendants<StatusLamp>(guide).Single();
            Check(lamp.Status?.Signal == expected[i], "guide state matches runtime signal");
            Check(ToolTipService.GetIsEnabled(lamp) && lamp.ToolTip is ToolTip { Content: TextBlock tipText } && tipText.Text == lamp.Status!.Tooltip, "every status example exposes its current hover description");
            if (i == 5) Check(lamp.Status!.Tooltip.Contains("Current account quota read error") && !lamp.Status.Tooltip.Contains("encountered an error"), "quota error preview shows only the account error");
            if (i == 6) Check(lamp.Status!.Tooltip.Contains("Codex chat encountered an error") && !lamp.Status.Tooltip.Contains("quota"), "chat error preview shows only the session error");
            Check(Descendants<TextBlock>(guide).Any(text => text.Text.EndsWith(" · breathing")) == lamp.Status!.Breathing, "guide pattern describes the actual lamp animation");
            Check(Descendants<CheckBox>(guide).Single(box => AutomationProperties.GetName(box) == "Play states automatically").IsChecked == false, "manual selection pauses playback");
            Check(Descendants<TextBlock>(guide).Any(text => text.Text.Contains("Sample prompt")) == (i == 2), "input prompt visibility");
        }
    }

    private static async Task CheckCancel(App app, GuideWindow guide, AccountStore store, string[] args)
    {
        var main = (MainWindow)app.MainWindow;
        var startupField = typeof(MainWindow).GetField("startupRefresh", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var original = (Task?)startupField.GetValue(main);
        if (original is not null) await original;
        if (!args.Contains("--guide-only"))
        {
            NativeWindowSmoke.CheckNotificationRecovery(main, store);
            AccountFlowSmoke.CheckReloginCommit(main, store);
            await AccountFlowSmoke.CheckLoginDialogs(main);
            var preview = Array.IndexOf(args, "--preview-dir");
            AccountFlowSmoke.CheckPrivateLoginDialog(main, preview >= 0 ? args[preview + 1] : null);
            await AccountFlowSmoke.CheckImportNotices(main, store);
            AccountFlowSmoke.CheckRemovalDuringRefresh(main, store);
        }
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        startupField.SetValue(main, pending.Task);
        try
        {
            guide.ShowPage(1); await Settle(guide);
            var connect = typeof(GuideWindow).GetMethod("ConnectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var operation = (Task)connect.Invoke(guide, [false])!;
            await Settle(guide);
            Check(!Descendants<Button>(guide).Single(button => Equals(button.Content, "Next")).IsEnabled, "navigation waits for connection readiness");
            Check(Descendants<Button>(guide).Single(button => Equals(button.Content, "Set up later")).IsEnabled, "pending connection can be dismissed");
            guide.Dismiss(); await operation.WaitAsync(TimeSpan.FromSeconds(2));
            Check(!guide.IsVisible && !app.Windows.OfType<GuideWindow>().Any(), "dismissed guide stays closed");
            Check(!app.Windows.OfType<LoginDialog>().Any(), "dismissed preparation does not open login");
            Check(!pending.Task.IsCompleted, "dismissal preserves independent quota sync");
            Check(store.LoadSettings().GuideVersion == 1, "guide dismissal persists");
            Console.WriteLine("PASS pending startup sync can be dismissed without starting login");
        }
        finally { pending.TrySetResult(); startupField.SetValue(main, original); }
    }

    private static async Task CheckLampLifetime()
    {
        var status = new CodexStatusViewModel(); status.Update(new(CodexActivityKind.Working));
        var lamp = new StatusLamp { Status = status };
        var panel = new StackPanel(); panel.Children.Add(lamp);
        var host = new Window { Width = 80, Height = 80, Content = panel, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
        try
        {
            host.Show(); await Settle(host);
            Check(lamp.HasAnimatedProperties == SystemParameters.ClientAreaAnimation, "visible lamps respect system animation preference");
            panel.Children.Clear(); await Settle(host);
            Check(!lamp.HasAnimatedProperties, "detached lamps stop their animation clock");
            panel.Children.Add(lamp); await Settle(host);
            Check(lamp.HasAnimatedProperties == SystemParameters.ClientAreaAnimation, "reattached lamps restore their animation");
            var language = L.Language;
            L.Apply("en"); status.Update(new(CodexActivityKind.Working));
            Check(lamp.ToolTip is ToolTip { Content: TextBlock text } && text.Text == status.Message && AutomationProperties.GetName(lamp) == status.Message, "unchanged signals refresh localized tooltips");
            L.Apply(language); status.Update(new(CodexActivityKind.Working));
            host.Close(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!lamp.HasAnimatedProperties, "closed hosts stop lamp animation");
            Console.WriteLine("PASS lamp animation follows load unload and system preferences");
        }
        finally { host.Close(); }
    }

    private static async Task Settle(Window window)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout();
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
    private static Rect Bounds(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    private static void CheckInside(FrameworkElement element, Window window, string message)
    {
        var bounds = Bounds(element, window);
        Check(bounds.Left >= -1 && bounds.Top >= -1 && bounds.Right <= window.ActualWidth + 1 && bounds.Bottom <= window.ActualHeight + 1, message);
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
