using System.Diagnostics;
using System.Text.Json;

namespace Quota.Core;

public sealed class CodexService(AccountStore store, Func<string, string?, CodexClient>? factory = null, Action<Uri>? openBrowser = null,
    Func<CodexProxy?>? proxy = null)
{
    private CodexProxy? Proxy() => proxy is null ? null : proxy() ?? throw new CodexException("Codex 代理设置无效，请在连接检查中修正。");
    private CodexClient CreateClient(string cli, string? profile) => factory is null ? new CodexClient(cli, profile, proxy: Proxy()) : factory(cli, profile);
    public async Task<UsageSnapshot> RefreshAsync(string cli, AccountRecord account, CancellationToken ct)
    {
        if (account.IsApi) throw new CodexException("API 额度账号通过 OpenAI Platform 账单刷新。");
        var profile = account.IsCurrent ? null : store.ProfilePath(account.Id);
        if (profile is not null && !File.Exists(Path.Combine(profile, "config.toml"))) throw new CodexException("此账号的本地登录目录已丢失，请重新登录。");
        // Snapshot the caller's proxy settings before starting the CLI off the UI thread.
        var route = factory is null ? Proxy() : null;
        return await Task.Run(async () =>
        {
            await using var client = factory is null ? new CodexClient(cli, profile, proxy: route) : factory(cli, profile);
            return await client.ReadUsageAsync(ct);
        }, ct).ConfigureAwait(false);
    }
    public Task<QuotaPrimerOutcome> StartWeeklyCycleAsync(string cli, AccountRecord account,
        WeeklyQuotaRecovery.Recovery recovery, Func<bool> canStart, CancellationToken ct)
        => StartQuotaPromptAsync(cli, account, usage => WeeklyQuotaRecovery.StillUnused(recovery, usage), canStart, ct);

    public Task<QuotaPrimerOutcome> StartIdleWeekAsync(string cli, AccountRecord current, QuotaRecovery.IdleWeek week,
        Func<bool> canStart, CancellationToken ct)
        => StartQuotaPromptAsync(cli, current, week.CanStart, canStart, ct);

    public Task<QuotaPrimerOutcome> StartQuotaRecoveryAsync(string cli, AccountRecord account, QuotaRecovery.Attempt attempt,
        Func<bool> weeklyEnabled, Func<bool> scheduledEnabled, CancellationToken ct)
        => StartQuotaPromptAsync(cli, account, usage => attempt.CanSend(usage, weeklyEnabled(), scheduledEnabled()),
            () => attempt.IncludesWeekly && weeklyEnabled() || attempt.IncludesScheduled && scheduledEnabled(), ct);

    private async Task<QuotaPrimerOutcome> StartQuotaPromptAsync(string cli, AccountRecord account,
        Func<UsageSnapshot, bool> canSend, Func<bool> canStart, CancellationToken ct)
    {
        if (account.IsApi || !canStart()) return QuotaPrimerOutcome.Skipped;
        var profile = account.IsCurrent ? null : store.ProfilePath(account.Id);
        if (profile is not null && !File.Exists(Path.Combine(profile, "config.toml"))) return QuotaPrimerOutcome.Failed;
        var directory = Directory.CreateDirectory(Path.Combine(store.Root, "quota-cycle")).FullName;
        await using var client = factory is null ? new CodexClient(cli, profile,
            ["app-server", "-c", "features.hooks=false", "-c", "features.shell_tool=false", "-c", "features.plugins=false",
                "-c", "features.apps=false", "-c", "web_search=\"disabled\""], chatGptOnly: true, proxy: Proxy()) : factory(cli, profile);
        return await CodexQuotaPrimer.RunAsync(client, canSend, directory, canStart, ct);
    }
    public async Task<string?> LoginAsync(string cli, string profileId, Action<string> progress, CancellationToken ct,
        Action<Uri>? launchBrowser = null)
        => (await LoginCoreAsync(cli, profileId, progress, ct, launchBrowser)).Str("email");

    public async Task LoginAccountAsync(string cli, AccountRecord pending, Action<string> progress, CancellationToken ct,
        Action<Uri>? launchBrowser = null)
    {
        var data = await LoginCoreAsync(cli, pending.Id, progress, ct, launchBrowser);
        (pending.Name, pending.Email) = CodexIdentity.LoginDetails(data, store.ProfilePath(pending.Id));
    }

    private async Task<JsonElement> LoginCoreAsync(string cli, string profileId, Action<string> progress, CancellationToken ct,
        Action<Uri>? launchBrowser)
    {
        var path = store.ProfilePath(profileId);
        await using var client = CreateClient(cli, path);
        await client.InitializeAsync(ct);
        var completed = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Notification += (method, data) => { if (method == "account/login/completed" && data.ValueKind == JsonValueKind.Object) completed.TrySetResult(data); };
        var start = await client.RequestAsync("account/login/start", new { type = "chatgpt" }, ct);
        var loginId = start.Str("loginId");
        try
        {
            var authUrl = start.Str("authUrl");
            if (authUrl is null || !Uri.TryCreate(authUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !(uri.Host == "auth.openai.com" || uri.Host == "chatgpt.com")) throw new CodexException("Codex 未返回有效的官方登录地址，请更新 Codex。 ");
            ct.ThrowIfCancellationRequested();
            try
            {
                if ((launchBrowser ?? openBrowser) is { } launch) launch(uri);
                else Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            }
            catch (System.ComponentModel.Win32Exception) { throw new CodexException("无法打开默认浏览器，请检查 Windows 默认浏览器设置。"); }
            progress("请在浏览器中完成登录，窗口会自动继续。");
            JsonElement result;
            using var loginDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            loginDeadline.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                var login = completed.Task.WaitAsync(loginDeadline.Token);
                if (await Task.WhenAny(login, client.Completion) == client.Completion && !completed.Task.IsCompleted) throw new CodexException("登录连接已结束，请重试。");
                result = await login;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new CodexException("登录等待已超时，请重新尝试。"); }
            finally { loginDeadline.Cancel(); }
            if (result.Bool("success") != true) throw new CodexException("登录未完成。请重新登录并确认授权。");
            if (loginId is not null && result.Str("loginId") != loginId) throw new CodexException("登录会话不匹配，请重新尝试。");
            var account = await client.RequestAsync("account/read", new { refreshToken = false }, ct);
            if (account.ValueKind != JsonValueKind.Object || !account.TryGetProperty("account", out var data) || data.Str("type") != "chatgpt") throw new CodexException("未能验证登录账号，请重试。");
            return data;
        }
        catch
        {
            if (loginId is not null) { try { await client.RequestAsync("account/login/cancel", new { loginId }, CancellationToken.None, TimeSpan.FromSeconds(2)); } catch (Exception e) when (e is CodexException or OperationCanceledException or ObjectDisposedException) { } }
            throw;
        }
    }
}
