using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;
using static Quota.Core.CodexDiagnosticCode;

internal static class CodexHealthSmoke
{
    public static async Task Run(GuideWindow guide, MainWindow main, AccountStore store, string[] args)
    {
        guide.Dismiss();
        L.Apply("en");
        var show = typeof(MainWindow).GetMethod("ShowSettingsPage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        show.Invoke(main, ["通用"]);
        var preferences = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "Settings");
        await Settle(preferences);
        Check(!Descendants<CodexDiagnosticsPanel>(preferences).Any(), "Diagnostics is not mixed into General.");
        Find<RadioButton>(preferences, "Diagnostics").IsChecked = true;
        await Settle(preferences);
        var demoPage = Descendants<CodexDiagnosticsPanel>(preferences).Single();
        Check(!Button(demoPage, "Start scan").IsEnabled && HasText(preferences, "Scan results"), "The diagnostics checklist is embedded in its own tab.");
        preferences.Close();

        Window Mount(CodexDiagnosticsPanel panel)
        {
            typeof(MainWindow).GetField("diagnosticsPanel", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(main, panel);
            show.Invoke(main, [MainWindow.DiagnosticsPage]);
            return Application.Current.Windows.OfType<Window>().Single(window => window.Title == L.T("设置"));
        }

        var previewIndex = Array.IndexOf(args, "--preview-dir");
        var output = previewIndex >= 0 ? args[previewIndex + 1] : null;
        if (output is not null) Directory.CreateDirectory(output);
        Check(CodexDiagnosticsPanel.IsCodexPackage("OpenAI.Codex_26.1218.20922.0_x64__2p2nqsd0c76g0")
            && !CodexDiagnosticsPanel.IsCodexPackage("OpenAI.ChatGPT_1.0_x64__2p2nqsd0c76g0"), "ignore non-Codex hang events");
        L.Apply("zh-CN");
        main.ObserveProfile(CodexProfileCheck.Unresponsive);
        var toast = Application.Current.Windows.OfType<AttentionNotificationWindow>().Single(window => window.IsVisible);
        var notifications = main.Inbox.Entries.Count;
        await Settle(toast);
        Check(HasText(toast, "持续未响应") && Button(toast, "查看诊断").IsVisible, "a sustained hang should raise a diagnostic alert");
        if (output is not null) ProductScreenshotSmoke.Capture(toast, output, "hang-alert.png", toast);
        main.ObserveProfile(CodexProfileCheck.Unresponsive);
        Check(main.Inbox.Entries.Count == notifications, "repeated hang samples must not spam alerts");
        main.ObserveProfile(CodexProfileCheck.InUse);
        Check(!toast.IsVisible, "responsiveness recovery clears the hang alert");
        main.ObserveProfile(CodexProfileCheck.PreferencesUnreadable);
        await Settle(toast);
        Check(toast.IsVisible && HasText(toast, "无法读取偏好设置"), "the preference-specific alert is distinct");
        if (output is not null) ProductScreenshotSmoke.Capture(toast, output, "profile-alert.png", toast);
        Click(Button(toast, "查看修复选项"));
        var repairPage = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "设置");
        await Settle(repairPage);
        Check(main.Inbox.Entries[0].IsRead && HasText(repairPage, "无法读取偏好设置")
            && !Button(repairPage, "备份并重建").IsEnabled, "alert opens the diagnostic without initiating repair in demo mode");
        if (output is not null) ProductScreenshotSmoke.Capture(repairPage, output, "profile-diagnostic.png");
        repairPage.Close();
        main.ObserveProfile(CodexProfileCheck.InUse);
        L.Apply("en");
        var home = Directory.CreateDirectory(Path.Combine(store.Root, "diagnostic-home")).FullName;
        var missing = Path.Combine(home, "Moved project");
        var fake = Path.Combine(home, "verified-codex.exe");
        var previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(42));
        var initial = new CodexConnectionPreferences("manual", "http://127.0.0.1:7890", Path.Combine(home, "old-codex.exe"));
        var settings = initial;
        var network = 0;
        var automatic = 0;
        var writes = 0;
        var intermittent = true;
        var profile = CodexProfileCheck.PreferencesUnreadable;
        try
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", home);
            var workflow = new CodexHealthWorkflow(async (route, token) =>
                {
                    await Task.Delay(250, token);
                    Interlocked.Increment(ref network);
                    var isAuto = route.Mode == CodexProxyMode.Automatic;
                    var passes = isAuto && (Interlocked.Increment(ref automatic) % 2 != 0 || !intermittent);
                    return [new("auth.openai.com", passes ? Ok : ProxyAuthentication, passes ? 200 : 407),
                        new("chatgpt.com", passes ? Ok : ProxyAuthentication, passes ? 401 : 407)];
                },
                (cli, _, _, route, _) => Task.FromResult(new CodexServerCheck(cli, Ok, Ok,
                    route.Mode == CodexProxyMode.Automatic ? Ok : WorkspaceRouting, NotChecked)
                    { NativeProjects = [new(missing, PathMissing)] }),
                _ => fake, _ => null,
                _ => new(new(false, false, true, false), true, NetworkFileState.Read, null, [new("auth.openai.com", "127.0.0.1", 3)],
                    true, [new("HTTPS_PROXY", true, true, false, true)], NetworkFileState.Read, ["SSL_CERT_FILE"]), inspectProfile: () => profile);
            CodexDiagnosticsPanel Open() => new(false, () => settings, (expected, replacement) =>
            {
                Check(settings == expected, "A repair must not overwrite a different settings snapshot.");
                settings = replacement;
                var saved = store.LoadSettings();
                (saved.CodexProxyMode, saved.CodexProxyAddress, saved.CodexPath) = (settings.Mode, settings.Address, settings.Executable);
                store.SaveSettings(saved);
                writes++;
                return null;
            }, deadline.Token, workflow);

            var window = Mount(Open());
            await Settle(window);
            Check(!CanRepair(window), "No repair is available before scanning.");
            await Capture(window, "health-ready-en");
            Click(Button(window, "Scan settings"));
            var input = Find<TextBox>(window, "Proxy address");
            input.Text = "http://user:password@127.0.0.1:7890";
            Check(!Button(window, "Save proxy").IsEnabled, "Credentials are not accepted in the proxy address.");
            Click(Button(window, "Local checks only"));
            await WaitFor(() => HasText(window, "auth.openai.com → 127.0.0.1") && HasText(window, "process differs from saved Windows settings"));
            Check(network == 0 && !CanRepair(window) && HasText(window, "Could not read preferences"),
                "Local-only scan checks preferences without network or automatic repair.");
            profile = CodexProfileCheck.InUse;
            input.Text = initial.Address;
            Click(Button(window, "Scan settings"));
            Click(Button(window, "Start scan"));
            await WaitFor(() => HasText(window, "Checking") && HasText(window, "Issues found"));
            await Capture(window, "health-scanning-en");
            await WaitFor(() => HasText(window, "requires authentication") && HasText(window, "workspace or sign-in") && Button(window, "Repair automatically").IsEnabled);
            Check(Button(window, "Relink folder").IsEnabled && writes == 0, "Found issues include a workspace location action; scan made no changes.");
            await Capture(window, "health-issues-en");
            Click(Button(window, "Repair automatically"));
            await WaitFor(() => HasText(window, "candidate failed verification"));
            Check(settings == initial && writes == 0, "An intermittent replacement is not saved.");
            intermittent = false;
            Click(Button(window, "Repair automatically"));
            await WaitFor(() => HasText(window, "Repaired and verified") && Button(window, "Undo").IsEnabled);
            Check(settings.Mode == "automatic" && settings.Executable == fake && writes == 1, "One click persistently repaired both settings.");
            Check(!HasText(window, "requires authentication") && !CanRepair(window)
                && Button(window, "Relink folder").IsEnabled, "The new scan clears fixed issues and leaves the unresolved folder.");
            await Capture(window, "health-repaired-en");
            Click(Button(window, "Undo"));
            await WaitFor(() => HasText(window, "Restored the CodexQuota settings"));
            Check(settings == initial && writes == 2 && store.LoadSettings().CodexPath == initial.Executable, "Undo restores the prior settings.");
            window.Close();

            L.Apply("zh-CN"); ThemeService.ApplyAppearance("light", "ocean", "solid");
            profile = CodexProfileCheck.Unresponsive;
            var localized = Mount(Open()); await Settle(localized);
            Click(Button(localized, "开始扫描"));
            await WaitFor(() => HasText(localized, "连接未通过检查") && Button(localized, "一键修复").IsEnabled);
            Check(HasText(localized, "持续未响应"), "full scan also shows sustained hang evidence");
            await Capture(localized, "health-issues-zh");
            localized.Close();
            await CheckIpv6();
            Console.WriteLine("PASS diagnostics UI: offline audit, scan, issue list, failed verification, one-click repair and undo");
        }
        finally { Environment.SetEnvironmentVariable("CODEX_HOME", previousHome); }

        async Task WaitFor(Func<bool> test)
        {
            while (!test()) await Task.Delay(25, deadline.Token);
        }
        async Task Capture(Window window, string file)
        {
            if (output is null) return;
            await Task.Delay(220, deadline.Token); await Settle(window);
            ProductScreenshotSmoke.Capture(window, output, file + ".png");
        }

        async Task CheckIpv6()
        {
            L.Apply("en");
            var current = new CodexConnectionPreferences("manual", "http://[2001:db8::20]:8080", null);
            var issue = new CodexIpv6ProxyIssue("2001:db8::20", ["chatgpt.com"], new("fixture-id", "Wi-Fi 2"));
            var renewed = false;
            var attempts = 0;
            var simulated = new CodexHealthWorkflow(
                (_, _) => Task.FromResult(new[] { new CodexNetworkCheck("chatgpt.com", renewed ? Ok : Network) }),
                (cli, _, _, _, _) => Task.FromResult(new CodexServerCheck(cli, Ok, Ok, renewed ? Ok : CodexDiagnosticCode.Timeout, NotChecked)),
                _ => fake, _ => null, _ => new(new(false, false, false, false), false, NetworkFileState.Read, null, [], true, [], NetworkFileState.Missing, []),
                (_, _, _) => Task.FromResult(renewed ? [] : new[] { issue }),
                adapter =>
                {
                    Check(adapter == issue.Adapter, "Only the matched adapter may be refreshed.");
                    renewed = true; attempts++;
                    return Task.FromResult(new Ipv6RefreshResult(Ipv6RefreshOutcome.Completed, true, ["IPv6 Address . . . : 2001:db8::42"]));
                });
            var window = Mount(new CodexDiagnosticsPanel(false, () => current, (_, _) => throw new Exception("IPv6 refresh must not change proxy preferences."),
                deadline.Token, simulated));
            await Settle(window);
            Click(Button(window, "Start scan"));
            await WaitFor(() => HasText(window, "No local address for IPv6-only proxy") && Button(window, "Refresh IPv6 address").IsEnabled);
            Check(attempts == 0 && !CanRepair(window), "A DHCPv6 refresh needs explicit confirmation.");
            await Capture(window, "health-ipv6-found");
            var canceled = RespondToRefresh(confirm: false);
            Click(Button(window, "Refresh IPv6 address"));
            await canceled;
            Check(attempts == 0, "Cancel leaves the adapter untouched.");
            var approved = RespondToRefresh(confirm: true);
            Click(Button(window, "Refresh IPv6 address"));
            await approved;
            await WaitFor(() => HasText(window, "affected proxy connections passed the rescan"));
            Check(attempts == 1 && !HasText(window, "No local address for IPv6-only proxy"), "A successful rescan removes the IPv6 issue.");
            var output = Descendants<Expander>(window).Single(item => Equals(item.Header, "View IPv6 output from ipconfig"));
            output.IsExpanded = true;
            await Settle(window);
            Check(HasText(window, "2001:db8::42"), "Filtered ipconfig output is available after a refresh.");
            await Capture(window, "health-ipv6-rechecked");
            window.Close();
            Console.WriteLine("PASS IPv6 issue requires confirmation, scopes renewal to one adapter, and verifies address output and connectivity");
        }

        async Task RespondToRefresh(bool confirm)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var dialog = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "Refresh the DHCPv6 lease?");
            Check(HasText(dialog, "Wi-Fi 2"), "Confirmation names the adapter that will briefly lose connectivity.");
            var action = Descendants<Button>(dialog).Single(button => confirm ? button.IsDefault : button.IsCancel);
            Click(action);
        }
    }

    private static async Task Settle(Window window) { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout(); }
    private static bool HasText(DependencyObject root, string text) => Descendants<TextBlock>(root).Any(block => block.Text.Contains(text, StringComparison.Ordinal));
    private static Button Button(DependencyObject root, string label) => Find<Button>(root, label);
    private static T Find<T>(DependencyObject root, string label) where T : DependencyObject
        => Descendants<T>(root).Single(control => AutomationProperties.GetName(control) == label);
    private static bool CanRepair(DependencyObject root) => Descendants<Button>(root).Any(button => AutomationProperties.GetName(button) == "Repair automatically" && button.IsEnabled);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T value) yield return value;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
