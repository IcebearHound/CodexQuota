using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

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
        Check(!Button(demoWindow, "Run checks").IsEnabled, "Settings open the diagnostics, which do not probe in demo mode.");
        demoWindow.Close();
        preferences.Close();

        var fixtureIndex = Array.IndexOf(args, "--fake-cli");
        var fake = args[fixtureIndex + 1];
        var previewIndex = Array.IndexOf(args, "--preview-dir");
        var output = previewIndex >= 0 ? args[previewIndex + 1] : null;
        if (output is not null) Directory.CreateDirectory(output);
        var home = Directory.CreateDirectory(Path.Combine(store.Root, "diagnostic-home")).FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(home, "Moved project")).FullName;
        var previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        var previousCli = Environment.GetEnvironmentVariable("CODEX_CLI_PATH");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        try
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", home);
            Environment.SetEnvironmentVariable("CODEX_CLI_PATH", fake);
            File.WriteAllText(Path.Combine(home, ".quota-test-scenario"), "workspace-routing-error");
            var missingCli = Path.Combine(home, "missing.exe");
            var preferencesModel = store.LoadSettings();
            preferencesModel.CodexPath = missingCli;
            var window = new CodexHealthWindow(main, false, "automatic", null, () => preferencesModel.CodexPath,
                (mode, address) => { preferencesModel.CodexProxyMode = mode; preferencesModel.CodexProxyAddress = address; store.SaveSettings(preferencesModel); return null; },
                path => { preferencesModel.CodexPath = path; store.SaveSettings(preferencesModel); return null; }, deadline.Token,
                () => new(new(false, false, true, false), false, NetworkFileState.Read, null, [new("auth.openai.com", "127.0.0.1", 3)],
                    true, [new("HTTPS_PROXY", true, true, false, true)], NetworkFileState.Read, ["SSL_CERT_FILE"]));
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Find<RadioButton>(window, "Manual proxy").IsChecked = true;
            var input = Find<TextBox>(window, "Proxy address");
            input.Text = "http://user:password@127.0.0.1:7890";
            Check(!Button(window, "Save proxy").IsEnabled && !Button(window, "Run checks").IsEnabled, "Credential-bearing proxy addresses cannot be used or saved.");
            Check(Button(window, "Inspect local network settings").IsEnabled, "Invalid input does not prevent a read-only network audit.");
            Click(Button(window, "Inspect local network settings"));
            await WaitFor(() => HasText(window, "Network environment variables") && HasText(window, "auth.openai.com → 127.0.0.1")
                && HasText(window, "process differs from saved Windows settings") && HasText(window, "SSL_CERT_FILE"), deadline.Token);
            Check(!proxy.Pending(), "The offline audit does not send any network probes.");
            if (output is not null) ProductScreenshotSmoke.Capture(window, output, "codex-health-system-audit.png");

            input.Text = $"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}";
            window.SelectFolder(workspace);
            Descendants<ScrollViewer>(window).First().ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (output is not null) ProductScreenshotSmoke.Capture(window, output, "codex-health-setup.png");
            var server = Task.WhenAll(RejectAsync(proxy, deadline.Token), RejectAsync(proxy, deadline.Token));
            Click(Button(window, "Run checks"));
            await server;
            await WaitFor(() => HasText(window, "requires authentication") && HasText(window, "Could not load the selected ChatGPT workspace")
                && HasText(window, "Selected folder's Codex configuration") && HasText(window, "Windows system proxy"), deadline.Token);
            Check(store.LoadSettings().ReadCodexProxy() == CodexProxy.Automatic, "Testing a draft does not save it.");
            if (output is not null) ProductScreenshotSmoke.Capture(window, output, "codex-health-results.png");
            Click(Button(window, "Use verified Codex executable"));
            Check(store.LoadSettings().CodexPath == fake, "The verified executable replaces the stale selection.");
            Click(Button(window, "Save proxy"));
            Check(store.LoadSettings().ReadCodexProxy()?.Mode == CodexProxyMode.Manual, "Saving persists the route only on explicit action.");
            Check(Button(window, "Copy verified folder to re-add").IsEnabled, "A readable project is available to re-add without rewriting the index.");
            window.Close();
            Console.WriteLine("PASS proxy editor, read-only audit, proxy 407, workspace routing error, selected folder config, and verified executable repair");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", previousHome);
            Environment.SetEnvironmentVariable("CODEX_CLI_PATH", previousCli);
        }
    }

    private static async Task RejectAsync(TcpListener listener, CancellationToken token)
    {
        using var socket = await listener.AcceptTcpClientAsync(token);
        using var stream = socket.GetStream();
        using var reader = new StreamReader(stream, leaveOpen: true);
        while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
        await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
    }

    private static async Task WaitFor(Func<bool> test, CancellationToken token)
    {
        while (!test()) await Task.Delay(25, token);
    }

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
