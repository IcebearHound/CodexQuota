using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Quota.Core;

namespace Quota.Desktop;

internal static class ApiBillingBrowser
{
    private const string Origin = "https://platform.openai.com";
    private const string Billing = Origin + "/settings/organization/billing/";
    internal const string Overview = Billing + "overview";
    private const string Grants = Billing + "credit-grants";
    private const string General = Origin + "/settings/organization/general";

    // Read only rendered billing fields. No requests to undocumented endpoints, tokens or cookies.
    private const string ReadPage = """
        (() => {
            const main = document.querySelector('main');
            const path = location.pathname.replace(/\/$/, '');
            if (location.origin !== 'https://platform.openai.com' || !main ||
                !/^\/settings\/organization\/(general|billing\/(overview|credit-grants))$/.test(path)) return null;
            const clean = text => (text || '').replace(/\u00a0|\u202f/g, ' ').trim();
            const sidebar = main.querySelector('aside') || document.querySelector('#mobile-navigation');
            const organization = [...(sidebar || main).querySelectorAll('button[aria-haspopup]')]
                .flatMap(button => [...button.querySelectorAll('*')])
                .find(node => node.children.length === 0 && /^(Organization|组织)$/.test(clean(node.innerText)));
            const name = clean(organization?.previousElementSibling?.innerText) ||
                clean(organization?.parentElement?.innerText.split('\n').find(s => !/^(Organization|组织)$/.test(clean(s))));
            const redeem = main.querySelector('a[href^="https://chatgpt.com/redeem"][href*="api_organization_id="]');
            const idField = path.endsWith('/general') &&
                main.querySelector('input[readonly][aria-label="Organization ID"], input[readonly][aria-label="组织 ID"]');
            const tables = [...main.querySelectorAll('table')].map(table => [...table.rows].map(row => [...row.cells].map(cell => clean(cell.innerText))));
            const grants = tables.find(rows => rows[0]?.[0] === 'Received' && rows[0]?.[2] === 'Balance' ||
                rows[0]?.[0] === '领取日期' && rows[0]?.[2] === '余额');
            return {
                OrganizationId: redeem ? new URL(redeem.href).searchParams.get('api_organization_id') : idField?.value || null,
                OrganizationName: name || null,
                Text: path.endsWith('/overview') ? clean(main.innerText).slice(0, 16000) : null,
                GrantRows: grants || null
            };
        })()
        """;

    internal static async Task<CoreWebView2Environment> OpenProfileAsync(AccountStore store, string id, CancellationToken token = default)
    {
        var directory = await PrepareProfileAsync(() => store.CreateApiBrowserProfile(id), token);
        // Sign-in cleanup must wait for WebView2 to finish creating its files.
        return await OpenBrowserDataAsync(directory);
    }

    internal static async Task<string> PrepareProfileAsync(Func<string> prepareDirectory, CancellationToken token)
    {
        // Windows can walk the entire WebView2 cache when applying profile permissions.
        // Keep that work off the strip's dispatcher, but create WebView2 back on the STA.
        var directory = await Task.Run(prepareDirectory, token);
        token.ThrowIfCancellationRequested();
        return directory;
    }

    private static Task<CoreWebView2Environment> OpenBrowserDataAsync(string directory) =>
        CoreWebView2Environment.CreateAsync(userDataFolder: directory,
            options: new() { Language = "en-US", AllowSingleSignOnUsingOSPrimaryAccount = false });

    internal static async Task<CoreWebView2Controller> CreateControllerAsync(AccountStore store, string id, nint parent, CancellationToken token)
    {
        var directory = await PrepareProfileAsync(() => store.CreateApiBrowserProfile(id), token);
        var environment = await OpenBrowserDataAsync(directory).WaitAsync(token);
        token.ThrowIfCancellationRequested();
        var creating = environment.CreateCoreWebView2ControllerAsync(parent);
        try { return await creating.WaitAsync(token); }
        catch (OperationCanceledException)
        {
            // WebView2 creation itself cannot be cancelled. Close a late controller on the UI thread.
            _ = CloseWhenReadyAsync(creating);
            throw;
        }
    }

    private static async Task CloseWhenReadyAsync(Task<CoreWebView2Controller> creating)
    {
        try { (await creating).Close(); }
        catch (Exception error) when (error is OperationCanceledException || IsExpectedFailure(error)) { }
    }

    internal static async Task<bool> ClearSavedDiskCacheAsync(AccountStore store, string id, nint parent, CancellationToken token)
    {
        var directory = Path.Combine(store.ProfilePath(id), "api-browser");
        UpdateInstaller.EnsurePhysical(directory);
        if (!Directory.Exists(directory)) return false;
        var environment = await OpenBrowserDataAsync(directory);
        token.ThrowIfCancellationRequested();
        var controller = await environment.CreateCoreWebView2ControllerAsync(parent);
        try
        {
            controller.IsVisible = false;
            await controller.CoreWebView2.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache).WaitAsync(token);
        }
        finally { controller.Close(); }
        return true;
    }

    internal static void Configure(CoreWebView2 browser)
    {
        browser.Settings.IsPasswordAutosaveEnabled = false;
        browser.Settings.IsGeneralAutofillEnabled = false;
        browser.Settings.IsWebMessageEnabled = false;
        browser.Settings.AreHostObjectsAllowed = false;
        browser.Settings.AreDevToolsEnabled = false;
        browser.DownloadStarting += (_, args) => args.Cancel = true;
        browser.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
    }

    internal static async Task<(ApiBillingPage Page, ApiCreditReading? Reading)> ReadOverviewAsync(CoreWebView2 browser,
        string? expectedOrg, CancellationToken cancellationToken)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // A managed check can clear by itself. A normal document disarms this short
        // deadline; ordinary slow billing pages keep their full refresh budget.
        using var verification = new VerificationWatch(browser, pending =>
            read.CancelAfter(pending ? TimeSpan.FromSeconds(6) : Timeout.InfiniteTimeSpan));
        try { return await ReadOrganizationAsync(browser, expectedOrg, read.Token, navigate: true); }
        catch (Exception error) when (verification.Pending && !cancellationToken.IsCancellationRequested &&
            error is ApiBillingException or OperationCanceledException)
        {
            throw new ApiBillingException(L.F("Cloudflare 要求验证。请在此 API 账号的「⋯ → 重新连接 API 登录」窗口完成验证。",
                "Cloudflare verification required. Open this API account’s ⋯ → Reconnect API sign-in to complete it."));
        }
    }

    private static async Task<(ApiBillingPage Page, ApiCreditReading? Reading)> ReadOrganizationAsync(CoreWebView2 browser,
        string? expectedOrg, CancellationToken cancellationToken, bool navigate, Func<string, bool>? alreadyConnected = null)
    {
        if (navigate) await NavigateAsync(browser, Overview, cancellationToken);
        // The organization switcher and wallet may appear before the trial balance finishes
        // loading. Only a parsed amount wins immediately; an incomplete page is not a zero balance.
        var overview = await WaitForPageAsync(browser, Overview, page =>
            (page.OrganizationName is not null || expectedOrg is not null && ApiCredits.IsOrganizationId(page.OrganizationId))
            && ApiCredits.HasTrialBalance(page.Text), cancellationToken, 44);
        if (overview is null && IsPage(browser.Source, Overview))
        {
            overview = await PeekAsync(browser, Overview, cancellationToken);
            if (overview?.Text?.Contains("Billing history", StringComparison.OrdinalIgnoreCase) != true &&
                overview?.Text?.Contains("账单历史", StringComparison.Ordinal) != true)
                throw new ApiBillingException(L.F("API 账单尚未加载完整，请稍后刷新。", "API billing has not loaded yet. Try refreshing shortly."), transient: true);
        }
        if (overview is { OrganizationName: not null } identifiedByName && !ApiCredits.IsOrganizationId(overview.OrganizationId))
        {
            await NavigateAsync(browser, General, cancellationToken);
            var general = await WaitForPageAsync(browser, General, page => page.OrganizationName is not null
                && ApiCredits.IsOrganizationId(page.OrganizationId), cancellationToken, 20);
            if (general is null && IsPage(browser.Source, General))
                throw new ApiBillingException(L.F("API 组织信息加载超时，请稍后刷新。", "API organization details timed out. Try refreshing shortly."), transient: true);
            if (general?.OrganizationName != identifiedByName.OrganizationName) overview = null;
            else overview = identifiedByName with { OrganizationId = general.OrganizationId };
        }
        if (overview is null || !ApiCredits.IsOrganizationId(overview.OrganizationId))
            throw new ApiBillingException(L.F("请登录 OpenAI Platform，并以组织所有者身份打开账单概览。", "Sign in to OpenAI Platform and open Billing overview as an organization owner."));
        if (expectedOrg is not null && overview.OrganizationId != expectedOrg)
            throw new ApiBillingException(L.F("当前组织与此 API 账号不符，请重新登录并选择原组织。", "The selected organization does not match this API account. Reconnect and select the original organization."));
        if (alreadyConnected?.Invoke(overview.OrganizationId!) == true)
            throw new ApiBillingException(L.F("这个 API 组织已连接。可在网页左侧切换到另一个组织。", "This API organization is already connected. To add another, switch organizations in the page sidebar."));
        return (overview, ApiCredits.Read(overview));
    }

    internal static async Task<ApiCreditReading> ReadGrantDetailsAsync(CoreWebView2 browser, ApiBillingPage overview,
        ApiCreditReading reading, CancellationToken cancellationToken)
    {
        if (reading.RemainingUsd < 0 || overview.OrganizationName is null) return reading;
        // The overview is authoritative for USD. The grant table is only used to enrich
        // the reading with a denominator or expiry details that can be reconciled.
        using var details = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        details.CancelAfter(TimeSpan.FromSeconds(9));
        try
        {
            await NavigateAsync(browser, Grants, details.Token);
            var grants = await WaitForPageAsync(browser, Grants, page => page.GrantRows is not null && page.OrganizationName is not null,
                details.Token, 12);
            return grants is not null ? ApiCredits.Read(overview, grants) ?? reading : reading;
        }
        catch (Exception error) when (IsExpectedFailure(error)) { return reading; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return reading; }
    }

    internal static async Task<(ApiBillingPage Page, ApiCreditReading? Reading)> WaitForConnectionAsync(CoreWebView2 browser,
        string? expectedOrg, Func<string, bool> alreadyConnected, Action<string> status, CancellationToken cancel)
    {
        var revision = 0;
        var reading = false;
        var redirectedFromLanding = false;
        (int Revision, string Org)? tried = null;
        using var verification = new VerificationWatch(browser, pending =>
        {
            if (pending) status(L.F("请在此窗口完成 Cloudflare 验证，随后会自动读取账单。",
                "Complete Cloudflare verification in this window. Billing will be read automatically."));
            else status(L.F("验证页已关闭，正在等待账单页面…", "Waiting for billing after verification…"));
        });
        void Navigated(object? sender, CoreWebView2NavigationCompletedEventArgs args) { if (!reading) revision++; }
        browser.NavigationCompleted += Navigated;
        try
        {
            browser.Navigate(Overview);
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                // The usual sign-in return is Billing overview itself. Some providers return
                // to the Platform home instead. Follow that trusted landing once, not a login page.
                if (!verification.Pending && !redirectedFromLanding && IsPlatformLanding(browser.Source))
                {
                    redirectedFromLanding = true;
                    browser.Navigate(Overview);
                }
                var preview = verification.Pending ? null : await PeekAsync(browser, Overview, cancel);
                if (preview?.OrganizationName is { Length: > 0 } name)
                {
                    var key = (revision, preview.OrganizationId ?? name);
                    if (key != tried)
                    {
                        tried = key;
                        reading = true;
                        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                        attempt.CancelAfter(TimeSpan.FromSeconds(42));
                        status(L.F("登录已识别，正在读取 API 赠送额度…", "Signed in. Reading the API promotional balance…"));
                        try
                        {
                            var (page, balance) = await ReadOrganizationAsync(browser, expectedOrg, attempt.Token, navigate: false, alreadyConnected);
                            return (page, balance is null ? null : await ReadGrantDetailsAsync(browser, page, balance, cancel));
                        }
                        catch (Exception error) when (!cancel.IsCancellationRequested && verification.Pending &&
                            error is ApiBillingException or OperationCanceledException)
                        {
                            // General can also be challenged while resolving the organization.
                            // Leave the document in place, with no deadline on the user's input.
                            while (verification.Pending) await Task.Delay(500, cancel);
                            tried = null;
                        }
                        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                        {
                            status(L.F("读取超时。可刷新账单页面，或切换组织后自动重试。", "The read timed out. Reload billing or switch organizations to retry."));
                        }
                        catch (ApiBillingException error) when (!cancel.IsCancellationRequested) { status(error.Message); }
                        finally
                        {
                            // If resolving the identity visited General, return to Billing without
                            // creating another attempt for the same organization.
                            if (!cancel.IsCancellationRequested && IsPage(browser.Source, General))
                            {
                                using var back = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                                back.CancelAfter(TimeSpan.FromSeconds(10));
                                try { await NavigateAsync(browser, Overview, back.Token); }
                                catch (Exception error) when (!cancel.IsCancellationRequested && error is (ApiBillingException or OperationCanceledException)) { }
                            }
                            reading = false;
                        }
                    }
                }
                await Task.Delay(500, cancel);
            }
        }
        finally { browser.NavigationCompleted -= Navigated; }
    }

    private static bool IsPlatformLanding(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url.GetLeftPart(UriPartial.Authority) == Origin &&
        url.AbsolutePath.TrimEnd('/') is "" or "/overview" or "/playground";

    private static bool IsPage(string? uri, string expected) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsDefaultPort &&
        string.Equals(parsed.GetLeftPart(UriPartial.Path).TrimEnd('/'), expected, StringComparison.Ordinal);

    internal static bool IsBillingPage(string? uri) => IsPage(uri, Overview) || IsPage(uri, Grants);
    internal static bool IsReadPage(string? uri) => IsBillingPage(uri) || IsPage(uri, General);

    private static bool IsSignInPage(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort &&
        (url.Host == "auth.openai.com" || url.Host == "platform.openai.com" && url.AbsolutePath.TrimEnd('/') is "/login" or "/auth/login");

    // Inspect only document responses and the official challenge marker. A 403, a
    // Cloudflare-served image, or a Turnstile frame is not evidence of a blocked bill.
    private sealed class VerificationWatch : IDisposable
    {
        private readonly CoreWebView2 browser;
        private readonly Action<bool> changed;
        private Uri? document;
        internal bool Pending { get; private set; }

        internal VerificationWatch(CoreWebView2 browser, Action<bool> changed)
        {
            this.browser = browser;
            this.changed = changed;
            browser.NavigationStarting += Navigating;
            browser.WebResourceResponseReceived += ResponseReceived;
        }

        private void Navigating(object? sender, CoreWebView2NavigationStartingEventArgs args) =>
            Uri.TryCreate(args.Uri, UriKind.Absolute, out document);

        private void ResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
        {
            if (document is null) return;
            var request = args.Request;
            var uri = request.Uri;
            if (!Uri.TryCreate(uri, UriKind.Absolute, out var responseUri) || document != responseUri) return;
            // WebView2 does not always expose Sec-Fetch-Dest. Match the outstanding
            // top-level navigation, then ignore all other responses for that document.
            var headers = request.Headers;
            if (headers.Contains("Sec-Fetch-Dest") && headers.GetHeader("Sec-Fetch-Dest") != "document") return;
            document = null;
            var pending = (IsPage(uri, Overview) || IsPage(uri, General) || IsSignInPage(uri) || IsPlatformLanding(uri)) &&
                args.Response.Headers.Contains("cf-mitigated") && string.Equals(args.Response.Headers.GetHeader("cf-mitigated"),
                    "challenge", StringComparison.OrdinalIgnoreCase);
            if (Pending == pending) return;
            Pending = pending;
            changed(pending);
        }

        public void Dispose()
        {
            browser.NavigationStarting -= Navigating;
            browser.WebResourceResponseReceived -= ResponseReceived;
        }
    }

    private static ApiBillingException SignInRequired() => new(L.F("OpenAI Platform 要求登录。请从 API 账号菜单重新连接。",
        "OpenAI Platform requires sign-in. Reconnect from the API account menu."));

    private static ApiBillingException PageLoadFailed() => new(L.F("账单页面未能加载，请检查网络后刷新。",
        "The billing page could not load. Check your connection and refresh."), transient: true);

    private static async Task NavigateAsync(CoreWebView2 browser, string url, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigationId = null;
        void Started(object? sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (navigationId is null && IsPage(args.Uri, url)) navigationId = args.NavigationId;
            if (navigationId != args.NavigationId) return;
            if (IsSignInPage(args.Uri)) ready.TrySetException(SignInRequired());
            else if (args.Cancel) ready.TrySetException(PageLoadFailed());
        }
        void Loading(object? sender, CoreWebView2ContentLoadingEventArgs args)
        {
            // A pending script can block DOMContentLoaded even after billing is visible.
            // Begin polling the new document; only verified rendered fields complete the read.
            if (navigationId == args.NavigationId && !args.IsErrorPage && IsPage(browser.Source, url)) ready.TrySetResult();
        }
        void Finished(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (navigationId != args.NavigationId || ready.Task.IsCompleted) return;
            if (args.HttpStatusCode == 401 || IsSignInPage(browser.Source)) ready.TrySetException(SignInRequired());
            else if (!args.IsSuccess || !IsPage(browser.Source, url)) ready.TrySetException(PageLoadFailed());
            else ready.TrySetResult();
        }
        browser.NavigationStarting += Started;
        browser.ContentLoading += Loading;
        browser.NavigationCompleted += Finished;
        try
        {
            browser.Navigate(url);
            await ready.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            browser.NavigationStarting -= Started;
            browser.ContentLoading -= Loading;
            browser.NavigationCompleted -= Finished;
        }
    }

    private static async Task<ApiBillingPage?> WaitForPageAsync(CoreWebView2 browser, string url,
        Func<ApiBillingPage, bool> ready, CancellationToken cancellationToken, int attempts)
    {
        for (var i = 0; i < attempts; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsPage(browser.Source, url)) return null;
            if (await PeekAsync(browser, url, cancellationToken) is { } page && ready(page)) return page;
            await Task.Delay(500, cancellationToken);
        }
        return null;
    }

    private static async Task<ApiBillingPage?> PeekAsync(CoreWebView2 browser, string url, CancellationToken token)
    {
        if (!IsPage(browser.Source, url)) return null;
        var json = await browser.ExecuteScriptAsync(ReadPage).WaitAsync(token);
        return IsPage(browser.Source, url) && json.Length < 100_000 ? JsonSerializer.Deserialize<ApiBillingPage>(json) : null;
    }

    internal static bool IsExpectedFailure(Exception exception) => exception is IOException or UnauthorizedAccessException
        or COMException or WebView2RuntimeNotFoundException or InvalidOperationException or JsonException;

    internal static bool IsTransientFailure(Exception error) => error switch
    {
        ApiBillingException billing => billing.Transient,
        COMException or IOException => true,
        _ => false
    };

    internal static string ErrorMessage(Exception exception) => exception switch
    {
        ApiBillingException => exception.Message,
        WebView2RuntimeNotFoundException => L.F("请安装 Microsoft Edge WebView2 运行时后重试。", "Install Microsoft Edge WebView2 Runtime, then try again."),
        _ => L.F("未能读取 API 账单，请检查网络或重新连接。", "Could not read API billing. Check your connection or reconnect.")
    };
}

internal sealed class ApiBillingException(string message, bool transient = false) : IOException(message)
{
    internal bool Transient { get; } = transient;
}
