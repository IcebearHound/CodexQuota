using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Quota.Core;
using Quota.Desktop;

internal static class ApiCreditsSmoke
{
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task Run(GuideWindow guide, MainWindow main, AccountStore store, string[] args)
    {
        await CheckEmbeddedBilling(main, store);
        var previewIndex = Array.IndexOf(args, "--preview-dir");
        var preview = previewIndex >= 0 ? args[previewIndex + 1] : null;
        guide.ShowPage(2); await Settle(guide);
        var toggle = Descendants<CheckBox>(guide).Single(box => AutomationProperties.GetName(box) == "Monitor API promotional credits");
        Check(toggle.IsChecked == false && !store.LoadSettings().MonitorApiCredits, "API checks are off by default");
        Check(!Descendants<Button>(guide).Single(button => AutomationProperties.GetName(button) == "Connect API account").IsEnabled,
            "Connect requires monitoring opt-in");
        Capture(guide, preview, "api-guide-off.png");
        toggle.IsChecked = true;
        await Settle(guide);
        Check(store.LoadSettings().MonitorApiCredits, "Guide stores explicit opt-in");
        Check(Descendants<Button>(guide).Single(button => AutomationProperties.GetName(button) == "Connect API account").IsEnabled,
            "The optional guide chapter exposes connection after opting in");
        Capture(guide, preview, "api-guide-on.png");
        guide.Dismiss();
        var groups = (ObservableCollection<AccountGroupViewModel>)typeof(MainWindow).GetField("visibleAccounts", Instance)!.GetValue(main)!;
        var api = groups.Single(group => group.IsApi);
        var codex = groups.Single(group => group.Name == api.Name && !group.IsApi);
        Check(codex.CanSwitch && !api.CanSwitch && !api.IsCurrent && api.DisplayName.StartsWith("API · "), "An identically named API row never merges with or becomes a Codex account");
        Check(api.FocusWindow is { Percent: "$59.00", HasProgress: true } &&
            api.FocusWindow.ResetText.Contains(api.FocusWindow.CompactResetText), "API shows USD and the day of expiry");
        api.ShowUsed = true;
        Check(api.FocusWindow!.Percent == "$41.00", "Used amounts follow the quota display setting"); api.ShowUsed = false;
        var apiSource = api.Sources.Single();
        var reading = new ApiCreditReading(59, 59, DateOnly.FromDateTime(DateTime.Today.AddDays(8)), 59);
        apiSource.SetSnapshot(reading.ToSnapshot(apiSource.Record.ApiOrganizationId!));
        await CheckCycleAllowanceEditor(main, apiSource);
        Check(api.FocusWindow is { Value: 59, Percent: "$59.00", RingCaption: "Remaining · 59%" }, "The Pro100 scale is 59% even when only $59 was issued");
        Check(api.FocusWindow!.ApiCycleTooltip == "Full-cycle allowance: US$100", "The tooltip identifies the denominator");
        api.ShowUsed = true;
        Check(api.FocusWindow is { Value: 0, Percent: "$0.00" }, "A prorated first grant is not spending");
        api.ShowUsed = false;
        apiSource.SetSnapshot((reading with { GrantedUsd = null }).ToSnapshot(apiSource.Record.ApiOrganizationId!));
        Check(api.FocusWindow is { Value: 59, Percent: "$59.00", HasAlertMeasure: false }, "A fresh balance uses the saved scale when grant details are not available");
        await Settle(main);
        ((ScrollViewer)main.FindName("CompactPanel")!).ScrollToBottom();
        await Settle(main);
        Capture(main, preview, "api-main.png");
        Check(Descendants<QuotaRing>(main).Any(ring => Equals(ring.DataContext, api) && ring.Value == 59), "The rendered API ring uses 59, not 0 or a full ring");

        var settings = main.GuideSettings;
        var full = (ItemsControl)main.FindName("AccountList")!;
        var simplified = (ItemsControl)main.FindName("SimplifiedAccounts")!;
        var strip = new TaskbarWidget(main, groups, null);
        var flyout = new TaskbarFlyout(strip, main, groups);
        var flyoutCards = (ItemsControl)flyout.FindName("AccountCards")!;
        var apiPanel = (Border)strip.FindName("StripApi")!;
        var oldPlacement = settings.TaskbarPlacement;
        void Apply() { typeof(MainWindow).GetMethod("ApplyAccountVisibility", Instance)!.Invoke(main, null); strip.RefreshApiVisibility(); flyout.RefreshApiVisibility(); strip.Align(); }
        try
        {
            settings.TaskbarPlacement = "right";
            strip.Show();
            for (var i = 0; i < 30 && !apiPanel.IsVisible; i++) { await Task.Delay(100); strip.Align(); }
            Check(strip.DockVisible, "The independent display is tested on a native taskbar");
            await Settle(strip);
            var primary = strip.DataContext as AccountGroupViewModel;
            Check(primary is { IsCurrent: true, IsApi: false } && apiPanel.IsVisible && ReferenceEquals(apiPanel.DataContext, api),
                $"API is visible by default alongside the active Codex account (current: {primary?.IsCurrent}; panel: {apiPanel.Visibility}/{apiPanel.IsVisible}; API selected: {ReferenceEquals(apiPanel.DataContext, api)}; dock: {System.Text.Json.JsonSerializer.Serialize(strip.DockState)})");
            Check(((TextBlock)strip.FindName("StripApiAmount")).Text == "$59" &&
                ((TextBlock)strip.FindName("StripApiExpiry")).Text == "Expires " + api.FocusWindow!.CompactResetText,
                "The taskbar API slot shows the amount and expiry");
            Capture(strip, preview, "api-taskbar.png");
            var updateStatus = typeof(MainWindow).GetMethod("UpdateCodexStatus", Instance)!;
            flyout.Show();
            var positive = apiSource.Snapshot!;
            apiSource.SetSnapshot(new ApiCreditReading(-2.35m, null, null, null).ToSnapshot(apiSource.Record.ApiOrganizationId!));
            api.ShowUsed = true;
            updateStatus.Invoke(main, null);
            await Settle(strip); await Settle(flyout); await Settle(main);
            Check(api.FocusWindow is { Value: 0, Percent: "-$2.35", ApiRemainingText: "-US$2.35", HasAlertMeasure: true }
                && !apiSource.HasError && main.CodexStatus.Signal != CodexSignal.Error,
                "A real deficit stays signed in used mode, measures zero remaining, and is not a sync error");
            Check(((TextBlock)strip.FindName("StripApiAmount")).Text == "-$2.35"
                && HasDeficit(main) && HasDeficit(flyout), "Main, taskbar and flyout show the signed USD amount");
            Capture(flyout, preview, "api-balance-negative.png");
            api.ShowUsed = false;
            apiSource.SetSnapshot(positive);
            apiSource.SetError("API billing timeout fixture", timedOut: true);
            updateStatus.Invoke(main, null);
            await Settle(strip); await Settle(flyout); await Settle(main);
            Check(main.CodexStatus.Signal == CodexSignal.Error && main.CodexStatus.Color == "#F04438"
                && main.CodexStatus.Tooltip.Contains("API billing sync failed") && main.CodexStatus.Tooltip.Contains(apiSource.Name),
                "An API timeout turns the shared lamp red and identifies the failed organization");
            Check(ReferenceEquals(apiSource.Snapshot, positive) && api.FocusWindow?.Percent == "$59.00"
                && api.Status.StartsWith("Cached ") && api.StatusColor == ThemeService.DangerColor
                && api.MetricTooltip.Contains(apiSource.UpdatedTooltip), "A timeout keeps the last verified balance and its original timestamp");
            Check(((TextBlock)strip.FindName("StripApiAmount")).Text == "$59" && ((TextBlock)strip.FindName("StripApiExpiry")).Text == api.Status
                && ShowsCache(main) && ShowsCache(flyout), "All views identify the retained API balance as cached");
            ((ScrollViewer)flyout.FindName("AccountsScroll")).ScrollToBottom();
            await Settle(flyout);
            Capture(flyout, preview, "api-sync-timeout.png");
            Capture(main, preview, "api-main-timeout.png");
            Capture(strip, preview, "api-taskbar-timeout.png");
            typeof(MainWindow).GetMethod("SetSimplifiedMode", Instance)!.Invoke(main, [true]);
            await Settle(main);
            Check(ShowsCache(main), "Simplified mode marks the last balance as cached");
            Capture(main, preview, "api-simple-timeout.png");
            typeof(MainWindow).GetMethod("SetSimplifiedMode", Instance)!.Invoke(main, [false]);
            apiSource.IsRefreshing = true;
            updateStatus.Invoke(main, null);
            Check(api.FocusWindow?.Percent == "$59.00" && api.Status.StartsWith("Cached ") && main.CodexStatus.Signal == CodexSignal.Error,
                "Retry keeps the old reading marked as cached until a new one arrives");
            apiSource.IsRefreshing = false;
            apiSource.SetError("Reconnect API sign-in");
            await Settle(strip); await Settle(flyout); await Settle(main);
            Check(api.FocusWindow is null && !apiSource.HasTransientApiError && !api.MetricTooltip.Contains("$59") &&
                ((TextBlock)strip.FindName("StripApiAmount")).Text == "—" && ((TextBlock)strip.FindName("StripApiExpiry")).Text == "—"
                && ShowsUnknown(main) && ShowsUnknown(flyout), "An explicit sign-in error hides readings on all panels");
            Capture(flyout, preview, "api-sync-failed.png");
            apiSource.IsRefreshing = true;
            apiSource.SetSnapshot((reading with { GrantedUsd = null }).ToSnapshot(apiSource.Record.ApiOrganizationId!));
            apiSource.IsRefreshing = false;
            updateStatus.Invoke(main, null);
            await Settle(strip);
            Check(main.CodexStatus.Signal != CodexSignal.Error && !api.Status.StartsWith("Cached") && ((TextBlock)strip.FindName("StripApiAmount")).Text == "$59"
                && ((TextBlock)strip.FindName("StripApiExpiry")).Text.StartsWith("Expires "),
                "Successful billing restores the balance and clears the API error lamp");
            strip.SelectDisplayedApiAccount(api);
            Check(ReferenceEquals(strip.DataContext, primary) && ReferenceEquals(apiPanel.DataContext, api) &&
                flyoutCards.Items.Contains(api) && full.Items.Contains(api) && simplified.Items.Contains(api),
                "Selecting an API account in the panel never replaces the primary quota");
            var otherSource = new AccountViewModel(new() { Name = "Other API", ApiOrganizationId = "org-other-demo" });
            otherSource.SetSnapshot(new ApiCreditReading(24, 100, DateOnly.FromDateTime(DateTime.Today.AddDays(2)), 24).ToSnapshot("org-other-demo"));
            using (var other = new AccountGroupViewModel(AccountGroupViewModel.KeyFor(otherSource), [otherSource]))
            {
                groups.Add(other);
                try
                {
                    apiPanel.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = Mouse.MouseWheelEvent });
                    Check(ReferenceEquals(apiPanel.DataContext, other) && ReferenceEquals(strip.DataContext, primary) &&
                          ((TextBlock)strip.FindName("StripApiAmount")).Text == "$24", "Scrolling over the API slot changes only the API organization");
                    flyout.Show(); await Settle(flyout);
                    var selectApi = Descendants<Button>(flyout).Single(button => button.Name == "ShowApiOnTaskbar" && ReferenceEquals(button.Tag, api));
                    selectApi.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(ReferenceEquals(strip.DataContext, primary) && ReferenceEquals(apiPanel.DataContext, api),
                        "Selecting an API card updates its own slot and never replaces the logged-in quota");
                }
                finally { groups.Remove(other); }
            }
            settings.DetailedTaskbar = true; Apply(); await Settle(strip);
            Check(apiPanel.IsVisible && ((Grid)strip.FindName("FullPanel")).IsVisible, "Both quotas are visible in taskbar bar mode");
            Capture(strip, preview, "api-taskbar-bar.png");
            settings.DetailedTaskbar = false; Apply();
            settings.ShowApiInMain = false; Apply();
            Check(!full.Items.Contains(api) && simplified.Items.Contains(api) && flyoutCards.Items.Contains(api), "Full panel toggle is independent");
            settings.ShowApiInSimplified = false; Apply();
            Check(!simplified.Items.Contains(api) && flyoutCards.Items.Contains(api), "Simplified toggle is independent");
            settings.ShowApiInTaskbar = false; Apply();
            Check(!apiPanel.IsVisible && strip.DataContext is AccountGroupViewModel { IsApi: false } && flyoutCards.Items.Contains(api), "Taskbar strip toggle is independent");
            settings.ShowApiInFlyout = false; Apply();
            Check(!flyoutCards.Items.Contains(api) && groups.Contains(api), "Flyout toggle hides only the card, not its monitoring");
            (settings.ShowApiInMain, settings.ShowApiInSimplified, settings.ShowApiInTaskbar, settings.ShowApiInFlyout) = (true, true, true, true);
            Apply();
            typeof(MainWindow).GetMethod("SetApiMonitoring", Instance)!.Invoke(main, [false]);
            Check(groups.All(group => !group.IsApi) && !store.LoadSettings().MonitorApiCredits, "Disabling monitoring removes API entries from all surfaces");
            typeof(MainWindow).GetMethod("SetApiMonitoring", Instance)!.Invoke(main, [true]);
            Check(groups.Count(group => group.IsApi) == 1, "Re-enabling restores just one row per organization");
        }
        finally { settings.TaskbarPlacement = oldPlacement; flyout.Close(); strip.Close(); }
        await CheckRetries(main, apiSource);
        Console.WriteLine("PASS API opt-in, side-by-side native taskbar, independent selection, cached USD on timeout, expiry and all four visibility controls");

        bool ShowsCache(Window window) => Descendants<TextBlock>(window).Any(block => block.IsVisible && ReferenceEquals(block.DataContext, api) && block.Text == api.Status)
            && Descendants<TextBlock>(window).Any(block => block.IsVisible && ReferenceEquals(block.DataContext, api) && block.Text.StartsWith("$59"));
        bool ShowsUnknown(Window window) => Descendants<TextBlock>(window).Any(block => block.IsVisible && ReferenceEquals(block.DataContext, api) && block.Text == "—")
            && !Descendants<TextBlock>(window).Any(block => block.IsVisible && ReferenceEquals(block.DataContext, api) && block.Text.StartsWith("$59"));
        bool HasDeficit(Window window) => Descendants<TextBlock>(window).Any(block => block.IsVisible && ReferenceEquals(block.DataContext, api) && block.Text == "-$2.35");
    }

    private static async Task CheckRetries(MainWindow main, AccountViewModel healthy)
    {
        FieldInfo Field(string name) => typeof(MainWindow).GetField(name, Instance)!;
        var accounts = (ObservableCollection<AccountViewModel>)Field("accounts").GetValue(main)!;
        var slow = new AccountViewModel(new() { ApiOrganizationId = "org-slow" });
        var signedOut = new AccountViewModel(new() { ApiOrganizationId = "org-logged-out" });
        accounts.Add(slow); accounts.Add(signedOut);
        var factory = Field("createBillingController");
        var original = factory.GetValue(main);
        var calls = new List<string>();
        var scheduled = Field("nextApiRefresh").GetValue(main);
        Task Refresh(AccountViewModel account) => (Task)typeof(MainWindow).GetMethod("RefreshApiAccountAsync", Instance)!.Invoke(main, [account, false])!;
        Task Retry(DateTimeOffset through) => (Task)typeof(MainWindow).GetMethod("RefreshApiAccountsAsync", Instance)!.Invoke(main, [through])!;
        try
        {
            factory.SetValue(main, (Func<AccountStore, string, nint, CancellationToken, Task<CoreWebView2Controller>>)((_, id, _, _) =>
            {
                calls.Add(id);
                throw id == signedOut.Record.Id ? new ApiBillingException("sign in") : new OperationCanceledException();
            }));
            Field("demo").SetValue(main, false);
            await Refresh(slow);
            await Refresh(signedOut);
            Check(!slow.IsRefreshing && slow.ApiRetryAt > DateTimeOffset.UtcNow && signedOut.ApiRetryAt is null,
                "A background timeout releases its controller slot and schedules recovery, unlike a sign-in failure");
            calls.Clear();
            await Retry(DateTimeOffset.UtcNow);
            Check(calls.Count == 0, "Do not poll early");
            await Retry(DateTimeOffset.UtcNow.AddMinutes(2));
            await Retry(DateTimeOffset.MaxValue);
            Check(calls.SequenceEqual([slow.Record.Id]) && slow.ApiRetryAt is null && !healthy.HasError
                && Equals(scheduled, Field("nextApiRefresh").GetValue(main)), "One extra retry only for the failed organization, without moving regular polling");
            await Refresh(slow);
            slow.SetSnapshot(new ApiCreditReading(12, 20, null, null).ToSnapshot("org-slow"));
            calls.Clear();
            await Retry(DateTimeOffset.MaxValue);
            Check(calls.Count == 0 && !slow.HasError && slow.ApiRetryAt is null, "A successful manual read retires its pending retry");
        }
        finally
        {
            Field("demo").SetValue(main, true);
            factory.SetValue(main, original);
            accounts.Remove(slow); accounts.Remove(signedOut);
        }
        Console.WriteLine("PASS per-organization API retry, cooldown, sign-in exclusion and recovery");
    }

    private static async Task CheckCycleAllowanceEditor(MainWindow main, AccountViewModel apiSource)
    {
        var interaction = Dispatcher.CurrentDispatcher.InvokeAsync(() =>
        {
            var editor = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "Full-cycle API allowance");
            var field = Descendants<TextBox>(editor).Single();
            var save = Descendants<Button>(editor).Single(button => Equals(button.Content, "Save"));
            field.Text = "0";
            Check(!save.IsEnabled, "Zero is rejected as a divisor");
            Descendants<Button>(editor).Single(button => Equals(button.Content, "Pro100")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(field.Text == "100" && save.IsEnabled, "The Pro100 preset selects $100");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }, DispatcherPriority.ApplicationIdle);
        typeof(MainWindow).GetMethod("EditApiCycleAllowance", Instance)!.Invoke(main, [apiSource]);
        await interaction;
    }

    private static async Task CheckEmbeddedBilling(MainWindow main, AccountStore store)
    {
        const string org = "org-billing-fixture";
        // Real WebView2 navigation with local in-memory billing documents, no login or external requests.
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var controller = await ApiBillingBrowser.CreateControllerAsync(store, Guid.NewGuid().ToString("N"), new WindowInteropHelper(main).EnsureHandle(), startup.Token);
        var environment = controller.CoreWebView2.Environment;
        controller.IsVisible = false;
        controller.Bounds = new System.Drawing.Rectangle(0, 0, 1000, 760);
        var heldResponses = new List<CoreWebView2Deferral>();
        try
        {
            var browser = controller.CoreWebView2;
            ApiBillingBrowser.Configure(browser);
            browser.AddWebResourceRequestedFilter("https://platform.openai.com/*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            var sidebar = """<aside><button aria-haspopup="menu"><span>P</span><div><span>Personal</span><span>Organization</span></div></button></aside>""";
            const string balance = "<h3>Free trial</h3><div>API credit balance</div><div>$59.00</div><div>Next expiration: $59.00 on Dec 4, 2026.View credit grants</div>";
            var deficit = false;
            var signedIn = true;
            var delayed = false;
            var holdOverviewResource = false;
            var holdGrants = false;
            string? challengePath = null;
            var markChallenge = true;
            var challengedImage = false;
            var overviewReady = false;
            ulong? overviewNavigation = null;
            var loginPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.NavigationStarting += (_, args) =>
            {
                if (args.Uri == ApiBillingBrowser.Overview) overviewNavigation = args.NavigationId;
            };
            browser.DOMContentLoaded += (_, args) =>
            {
                if (args.NavigationId == overviewNavigation) overviewReady = true;
            };
            browser.WebResourceRequested += (_, eventArgs) =>
            {
                var path = new Uri(eventArgs.Request.Uri).AbsolutePath;
                if (path == challengePath || path == "/unrelated-image.png")
                {
                    var interstitial = new MemoryStream("<!doctype html><title>Verification fixture</title>"u8.ToArray());
                    eventArgs.Response = environment.CreateWebResourceResponse(interstitial, 403, "Forbidden",
                        "Content-Type: text/html\r\nCache-Control: no-store" + (markChallenge ? "\r\ncf-mitigated: challenge" : ""));
                    return;
                }
                if (path == "/held-script.js" || holdGrants && path == "/settings/organization/billing/credit-grants")
                {
                    eventArgs.Response = environment.CreateWebResourceResponse(null, 503, "Busy", "");
                    heldResponses.Add(eventArgs.GetDeferral());
                    return;
                }
                if (!signedIn && path == "/settings/organization/billing/overview")
                {
                    eventArgs.Response = environment.CreateWebResourceResponse(null, 302, "Found", "Location: https://platform.openai.com/login");
                    return;
                }
                if (path == "/login") loginPage.TrySetResult();
                string body = path switch
                {
                    "/settings/organization/billing/overview" when deficit =>
                        $"""<h3>Free trial</h3><div>API credit balance</div><div>−US$2.35</div><h3>Wallet balance</h3><div>$500.00</div><a href="https://chatgpt.com/redeem?api_organization_id={org}">Redeem gift card</a>""",
                    "/settings/organization/billing/overview" when delayed =>
                        $"""<div id="trial"></div><a href="https://chatgpt.com/redeem?api_organization_id={org}">Redeem gift card</a><template id="ready">{balance}</template><script>setTimeout(() => document.querySelector('#trial').append(document.querySelector('#ready').content), 1600)</script>""",
                    "/settings/organization/billing/overview" when holdOverviewResource =>
                        $"""{balance}<a href="https://chatgpt.com/redeem?api_organization_id={org}">Redeem gift card</a><script defer src="/held-script.js"></script>""",
                    "/settings/organization/billing/overview" => challengedImage ? balance + """<img src="/unrelated-image.png">""" : balance,
                    "/settings/organization/general" => $"""<input aria-label="Organization ID" readonly value="{org}">""",
                    "/settings/organization/billing/credit-grants" => "<table><tr><td>Received</td><td>State</td><td>Balance</td><td>Expires</td></tr><tr><td>Nov 25, 2026</td><td>Available</td><td>US$59.00 / US$100.00</td><td>Dec 04, 2026</td></tr></table>",
                    _ => ""
                };
                var html = new MemoryStream(Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><main>{(holdOverviewResource ? "" : sidebar)}{body}</main>"));
                eventArgs.Response = environment.CreateWebResourceResponse(html, 200, "OK", "Content-Type: text/html; charset=utf-8");
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var (page, data) = await ApiBillingBrowser.ReadOverviewAsync(browser, org, timeout.Token);
            Check(page.OrganizationId == org && data is { RemainingUsd: 59, ExpiringUsd: 59 }, "The General page can resolve an organization without a wallet link");
            var enriched = await ApiBillingBrowser.ReadGrantDetailsAsync(browser, page, data!, timeout.Token);
            Check(enriched is { RemainingUsd: 59, GrantedUsd: 100, ExpiringUsd: 59 }, "Grant details reconcile with the verified balance");
            deficit = true;
            var (deficitPage, deficitReading) = await ApiBillingBrowser.ReadOverviewAsync(browser, org, timeout.Token);
            Check(deficitPage.OrganizationId == org && deficitReading is { RemainingUsd: -2.35m, RemainingPercent: 0 }
                && await ApiBillingBrowser.ReadGrantDetailsAsync(browser, deficitPage, deficitReading, timeout.Token) == deficitReading,
                "The billing DOM accepts and retains the separate negative credit balance, not the wallet");
            deficit = false;
            try { await ApiBillingBrowser.ReadOverviewAsync(browser, "org-wrong-fixture", timeout.Token); throw new InvalidOperationException("A different organization's balance must be rejected"); }
            catch (ApiBillingException error) { Check(!ApiBillingBrowser.IsTransientFailure(error), "A wrong organization is not a temporary failure"); }

            holdOverviewResource = true;
            overviewReady = false;
            using (var overviewDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
            {
                var (early, amount) = await ApiBillingBrowser.ReadOverviewAsync(browser, org, overviewDeadline.Token);
                Check(early.OrganizationId == org && early.OrganizationName is null && amount is { RemainingUsd: 59 }
                    && heldResponses.Count == 1 && !overviewReady,
                    "A verified organization ID is enough to read the balance while a deferred script blocks DOMContentLoaded and the sidebar");
                Check(await ApiBillingBrowser.ReadGrantDetailsAsync(browser, early, amount!, overviewDeadline.Token) == amount,
                    "Without a sidebar name, don't enrich from an unconfirmed grant table");
                overviewDeadline.Cancel();
            }
            holdOverviewResource = false;
            holdGrants = true;
            using (var detailsDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                var fallback = await ApiBillingBrowser.ReadGrantDetailsAsync(browser, page, data!, detailsDeadline.Token);
                Check(fallback == data && heldResponses.Count == 2 && !detailsDeadline.IsCancellationRequested,
                    "The optional grant request times out independently and keeps the verified balance and overview expiry");
            }
            holdGrants = false;

            challengePath = "/settings/organization/billing/overview";
            markChallenge = false;
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            {
                try
                {
                    await ApiBillingBrowser.ReadOverviewAsync(browser, org, deadline.Token);
                    throw new InvalidOperationException("An ordinary 403 cannot supply a balance");
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                catch (ApiBillingException error) { Check(!error.Message.Contains("Cloudflare"), "A bare 403 is not a verification prompt"); }
            }
            markChallenge = true;
            using (var challengeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
            {
                try
                {
                    await ApiBillingBrowser.ReadOverviewAsync(browser, org, challengeDeadline.Token);
                    throw new InvalidOperationException("A challenge document must not produce a balance");
                }
                catch (ApiBillingException error)
                {
                    Check(!error.Transient && error.Message.Contains("Cloudflare") && error.Message.Contains("Reconnect API sign-in"),
                        $"The challenged document must direct the user to reconnect, got '{error.Message}'");
                }
            }

            var manualPrompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
            {
                var connecting = ApiBillingBrowser.WaitForConnectionAsync(browser, org, _ => false, message =>
                {
                    if (message.Contains("Cloudflare") && message.Contains("this window")) manualPrompt.TrySetResult();
                }, recovery.Token);
                await manualPrompt.Task.WaitAsync(recovery.Token);
                Check(!connecting.IsCompleted, "The interactive window stays on the verification page");
                challengePath = null;
                challengedImage = true;
                browser.Reload(); // Simulate the normal document returned after the user verifies.
                var (verified, balanceAfterVerification) = await connecting;
                Check(verified.OrganizationId == org && balanceAfterVerification?.RemainingUsd == 59,
                    "Completing verification resumes the same organization’s billing read");
            }

            signedIn = false;
            var signInRedirectBlocked = false;
            void BlockNonReadPages(object? sender, CoreWebView2NavigationStartingEventArgs args)
            {
                if (!ApiBillingBrowser.IsReadPage(args.Uri)) args.Cancel = true;
                if (args.Uri == "https://platform.openai.com/login") signInRedirectBlocked = args.Cancel;
            }
            browser.NavigationStarting += BlockNonReadPages;
            using (var redirectDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                try
                {
                    await ApiBillingBrowser.ReadOverviewAsync(browser, org, redirectDeadline.Token);
                    throw new InvalidOperationException("A background sign-in redirect must not be reported as a successful read");
                }
                catch (ApiBillingException error)
                {
                    Check(!error.Transient && error.Message.Contains("requires sign-in") && signInRedirectBlocked && browser.Source != "https://platform.openai.com/login",
                        $"A blocked sign-in redirect must report reconnect without displaying login; got '{error.Message}'");
                }
            }
            browser.NavigationStarting -= BlockNonReadPages;
            loginPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var loginTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            delayed = true;
            var autoConnect = ApiBillingBrowser.WaitForConnectionAsync(browser, org, _ => false, _ => { }, loginTimeout.Token);
            await loginPage.Task.WaitAsync(loginTimeout.Token);
            Check(!autoConnect.IsCompleted, "Being on the login page does not complete the connection");
            signedIn = true;
            browser.Navigate("https://platform.openai.com/overview"); // Simulated successful return from the login provider.
            var (connected, hydrated) = await autoConnect;
            Check(connected.OrganizationId == org && hydrated is { RemainingUsd: 59, ExpiringUsd: 59 } &&
                hydrated.NextExpiry == new DateOnly(2026, 12, 4), "Login returns automatically and waits for the delayed balance instead of reading the wallet shell");
        }
        finally
        {
            foreach (var response in heldResponses) response.Dispose();
            controller.Close();
        }
        Console.WriteLine("PASS WebView2 billing: Cloudflare challenge vs ordinary 403, interactive recovery, slow assets, optional grants, sign-in and organization checks");
    }

    private static async Task Settle(Window window)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        await Task.Delay(250);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Capture(Window window, string? folder, string name)
    {
        if (folder is null) return;
        Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name)); png.Save(file);
    }
}
