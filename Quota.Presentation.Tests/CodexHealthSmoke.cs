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
        typeof(MainWindow).GetMethod("ShowSettingsPage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, ["通用"]);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var preferences = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "Settings");
        Click(Button(preferences, "Proxy & workspace"));
        var demoWindow = Application.Current.Windows.OfType<CodexHealthWindow>().Single();
        Check(!Button(demoWindow, "Start scan").IsEnabled && !Button(demoWindow, "WebSocket proxy").IsEnabled, "Demo does not probe the network.");
        demoWindow.Close(); preferences.Close();

        var previewIndex = Array.IndexOf(args, "--preview-dir");
        var output = previewIndex >= 0 ? args[previewIndex + 1] : null;
        if (output is not null) Directory.CreateDirectory(output);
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
                    true, [new("HTTPS_PROXY", true, true, false, true)], NetworkFileState.Read, ["SSL_CERT_FILE"]));
            CodexHealthWindow Open() => new(main, false, () => settings, (expected, replacement) =>
            {
                Check(settings == expected, "A repair must not overwrite a different settings snapshot.");
                settings = replacement;
                var saved = store.LoadSettings();
                (saved.CodexProxyMode, saved.CodexProxyAddress, saved.CodexPath) = (settings.Mode, settings.Address, settings.Executable);
                store.SaveSettings(saved);
                writes++;
                return null;
            }, deadline.Token, workflow);

            var window = Open();
            window.Show();
            await Settle(window);
            var launchTool = CloseOpenedWebSocketTool();
            Click(Button(window, "WebSocket proxy"));
            await launchTool;
            await CheckWebSocketTool(window);
            Check(!Button(window, "Repair automatically").IsEnabled, "No repair is available before scanning.");
            await Capture(window, "health-ready-en");
            Click(Button(window, "Scan settings"));
            var input = Find<TextBox>(window, "Proxy address");
            input.Text = "http://user:password@127.0.0.1:7890";
            Check(!Button(window, "Save proxy").IsEnabled, "Credentials are not accepted in the proxy address.");
            Click(Button(window, "Local checks only"));
            await WaitFor(() => HasText(window, "auth.openai.com → 127.0.0.1") && HasText(window, "process differs from saved Windows settings"));
            Check(network == 0 && !Button(window, "Repair automatically").IsEnabled, "Local-only scan sends no probes and cannot apply changes.");
            input.Text = initial.Address;
            Click(Button(window, "Scan settings"));
            Click(Button(window, "Start scan"));
            await WaitFor(() => HasText(window, "HTTP 407") && HasText(window, "workspace or sign-in") && Button(window, "Repair automatically").IsEnabled);
            Check(Button(window, "Relink folder").IsEnabled && writes == 0, "Found issues include a workspace location action; scan made no changes.");
            await Capture(window, "health-issues-en");
            Click(Button(window, "Repair automatically"));
            await WaitFor(() => HasText(window, "candidate failed verification"));
            Check(settings == initial && writes == 0, "An intermittent replacement is not saved.");
            intermittent = false;
            Click(Button(window, "Repair automatically"));
            await WaitFor(() => HasText(window, "Repaired and verified") && Button(window, "Undo").IsEnabled);
            Check(settings.Mode == "automatic" && settings.Executable == fake && writes == 1, "One click persistently repaired both settings.");
            Check(!HasText(window, "HTTP 407") && !Button(window, "Repair automatically").IsEnabled
                && Button(window, "Relink folder").IsEnabled, "The new scan clears fixed issues and leaves the unresolved folder.");
            await Capture(window, "health-repaired-en");
            Click(Button(window, "Undo"));
            await WaitFor(() => HasText(window, "Restored the CodexQuota settings"));
            Check(settings == initial && writes == 2 && store.LoadSettings().CodexPath == initial.Executable, "Undo restores the prior settings.");
            window.Close();

            L.Apply("zh-CN"); ThemeService.ApplyAppearance("light", "ocean", "solid");
            var localized = Open(); localized.Show(); await Settle(localized);
            Click(Button(localized, "开始扫描"));
            await WaitFor(() => HasText(localized, "连接未通过检查") && Button(localized, "一键修复").IsEnabled);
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

        async Task CloseOpenedWebSocketTool()
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Application.Current.Windows.OfType<CodexWebSocketWindow>().Single().Close();
        }

        async Task CheckWebSocketTool(Window owner)
        {
            CodexProxy? checkedRoute = null;
            var tunUp = false;
            var tool = new CodexWebSocketWindow(owner, initial.Proxy, deadline.Token, async (route, token) =>
            {
                checkedRoute = route;
                await Task.Delay(90, token);
                return
                [
                    new(CodexWebSocketTarget.Responses, CodexWebSocketOutcome.SignInRequired, 401),
                    new(CodexWebSocketTarget.CloudTasks, CodexWebSocketOutcome.Upgraded, 101),
                    new(CodexWebSocketTarget.RemoteControl, CodexWebSocketOutcome.Timeout)
                ];
            }, () => tunUp);
            tool.Show(); await Settle(tool);
            Click(Button(tool, "Recheck with TUN on"));
            Check(checkedRoute is null && HasText(tool, "adapter is not up"), "No direct probe is sent when the tunnel adapter is down.");
            Click(Button(tool, "Test proxy"));
            Check(!Button(tool, "Start independent TUN").IsEnabled, "The tool keeps route actions stable during diagnosis.");
            await WaitFor(() => HasText(tool, "Connection timed out"));
            Check(checkedRoute == initial.Proxy && HasText(tool, "HTTP 401") && HasText(tool, "WebSocket upgraded"), "Distinguish reachability, upgrade, and failure.");
            await Capture(tool, "health-websocket-en");
            tunUp = true;
            Click(Button(tool, "Recheck with TUN on"));
            await WaitFor(() => HasText(tool, "codex-quota-proxy"));
            Check(checkedRoute?.Mode == CodexProxyMode.Direct, "TUN recheck disables the application proxy.");
            tool.Close();
            Console.WriteLine("PASS WebSocket UI: proxy probe, distinct results, and adapter-gated TUN recheck");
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
            var window = new CodexHealthWindow(main, false, () => current, (_, _) => throw new Exception("IPv6 refresh must not change proxy preferences."),
                deadline.Token, simulated);
            window.Show(); await Settle(window);
            Click(Button(window, "Start scan"));
            await WaitFor(() => HasText(window, "No local address for IPv6-only proxy") && Button(window, "Refresh IPv6 address").IsEnabled);
            Check(attempts == 0 && !Button(window, "Repair automatically").IsEnabled, "A DHCPv6 refresh needs explicit confirmation.");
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
    private static bool HasText(Window root, string text) => Descendants<TextBlock>(root).Any(block => block.Text.Contains(text, StringComparison.Ordinal));
    private static Button Button(Window root, string label) => Find<Button>(root, label);
    private static T Find<T>(Window root, string label) where T : DependencyObject
        => Descendants<T>(root).Single(control => AutomationProperties.GetName(control) == label);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T value) yield return value;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
