using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using Quota.Core;

namespace Quota.Desktop;

internal sealed class CodexHealthWindow : Window
{
    internal static string Caption => L.F("代理与工作空间", "Proxy & workspace");
    private readonly CancellationTokenSource lifetime;
    private readonly StackPanel results = new();
    private readonly TextBlock feedback = DialogLayout.Text("", 12, true);
    private readonly TextBlock proxyFeedback = DialogLayout.Text("", 12, true);
    private readonly StackPanel body = new() { Margin = new Thickness(16, 10, 16, 6) };
    private readonly ScrollViewer scroll;
    private readonly Label addressLabel;
    private readonly TextBox address;
    private readonly Button save, check, browse, clear, audit;
    private readonly Panel choices;
    private readonly TextBlock folderText;
    private readonly Func<string, string?, string?> saveProxy;
    private readonly Func<string, string?> saveExecutable;
    private readonly Func<string?> preferredCli;
    private readonly Func<CodexNetworkAudit> readAudit;
    private readonly bool demo;
    private string mode, savedMode;
    private string? savedAddress, folder;
    private bool busy, closed;

    internal CodexHealthWindow(Window owner, bool demo, string savedMode, string? savedAddress, Func<string?> preferredCli,
        Func<string, string?, string?> saveProxy, Func<string, string?> saveExecutable, CancellationToken token,
        Func<CodexNetworkAudit>? readAudit = null)
    {
        this.demo = demo; this.preferredCli = preferredCli; this.saveProxy = saveProxy; this.saveExecutable = saveExecutable;
        this.readAudit = readAudit ?? (() => CodexNetworkAudit.Read(ReadCodexHome()));
        this.savedMode = savedMode; this.savedAddress = savedAddress;
        mode = this.savedMode is "automatic" or "manual" or "direct" ? this.savedMode : "automatic";
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Closed += (_, _) => { closed = true; lifetime.Cancel(); lifetime.Dispose(); };
        DialogLayout.Configure(this, owner, Caption, 650);
        if (Owner is null) ShowInTaskbar = true;
        scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        DialogLayout.Frame(this, scroll, null, null, scrollContent: false);
        var proxy = SettingsControls.Section(body, L.F("Codex 连接方式", "Codex connection"), "globe",
            L.F("仅用于 CodexQuota 启动的 Codex 进程和本页检查；不更改 Windows、浏览器或已运行的 Codex。",
                "Applies to Codex processes started by CodexQuota and to these checks. Windows, your browser, and running Codex sessions are unchanged."));
        choices = SettingsControls.Choices(proxy, "codex-proxy-mode",
            [L.F("自动", "Automatic"), L.F("直连", "Direct"), L.F("手动代理", "Manual proxy")],
            ["automatic", "direct", "manual"], ["settings-2", "globe", "link-2"], mode, value =>
            {
                mode = value; UpdateDraft(clearResults: true);
            });
        address = new TextBox { Text = savedAddress ?? "", MaxLength = 260, Padding = new Thickness(7, 5, 7, 5), Margin = new Thickness(0, 0, 0, 8) };
        addressLabel = new Label { Content = SettingsControls.Label(L.F("代理地址", "Proxy address"), "link-2"), Target = address, Padding = new Thickness(0, 4, 0, 4) };
        addressLabel.SetResourceReference(Control.ForegroundProperty, "Text");
        AutomationProperties.SetLabeledBy(address, addressLabel);
        AutomationProperties.SetName(address, L.F("代理地址", "Proxy address"));
        proxy.Children.Add(addressLabel); proxy.Children.Add(address);
        var proxyActions = new WrapPanel();
        save = SettingsControls.Action(L.F("保存代理", "Save proxy"), "check", SaveProxy);
        proxyActions.Children.Add(save);
        audit = SettingsControls.Action(L.F("检查本机网络设置", "Inspect local network settings"), "activity", async () => await AuditAsync());
        proxyActions.Children.Add(audit);
        proxyActions.Children.Add(SettingsControls.Action(L.F("打开 Windows 代理设置", "Open Windows proxy settings"), "settings-2", OpenWindowsProxy));
        proxy.Children.Add(proxyActions);
        AutomationProperties.SetLiveSetting(proxyFeedback, AutomationLiveSetting.Polite);
        proxy.Children.Add(proxyFeedback);

        var local = SettingsControls.Section(body, L.F("检查 Codex 工作空间", "Check Codex workspaces"), "folder-search",
            L.F("检查官方服务、当前登录和已登记的本地项目。也可以选一个目录，检查 Codex 能否加载它的配置。",
                "Check official endpoints, the current sign-in, and registered local projects. Pick a folder to also test whether Codex can load its configuration."));
        folderText = DialogLayout.Text("", 12, true);
        local.Children.Add(folderText);
        var folderActions = new WrapPanel();
        browse = SettingsControls.Action(L.F("选择目录", "Choose folder"), "folder-search", BrowseFolder);
        clear = SettingsControls.Action(L.F("清除选择", "Clear selection"), "x", () => SelectFolder(null));
        folderActions.Children.Add(browse); folderActions.Children.Add(clear); local.Children.Add(folderActions);
        check = SettingsControls.Action(L.F("开始检查", "Run checks"), "activity", async () => await CheckAsync(rediscover: false), primary: true);
        local.Children.Add(check);
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        local.Children.Add(feedback);
        body.Children.Add(results);
        address.TextChanged += (_, _) => UpdateDraft(clearResults: true);
        UpdateDraft();
        SelectFolder(null);
    }

    private CodexProxy? Draft => CodexProxy.Parse(mode, address.Text);
    private string? DraftAddress => Draft?.Address?.GetLeftPart(UriPartial.Authority);
    private bool HasEdits => (mode, DraftAddress) != (savedMode, savedAddress);

    private void UpdateDraft(bool clearResults = false)
    {
        var valid = Draft is not null;
        address.Visibility = addressLabel.Visibility = mode == "manual" ? Visibility.Visible : Visibility.Collapsed;
        address.SetResourceReference(Control.BorderBrushProperty, valid ? "BorderBrush" : "Error");
        choices.IsEnabled = address.IsEnabled = !busy;
        save.IsEnabled = !busy && !demo && valid && HasEdits;
        check.IsEnabled = !busy && !demo && valid;
        audit.IsEnabled = !busy && !demo;
        browse.IsEnabled = !busy && !demo;
        clear.Visibility = folder is null ? Visibility.Collapsed : Visibility.Visible;
        clear.IsEnabled = !busy;
        if (clearResults) results.Children.Clear();
        if (busy) return;
        feedback.Text = demo ? L.F("演示模式不会访问网络或本地 Codex。", "Demo mode does not access the network or local Codex.") : "";
        proxyFeedback.Text = !valid ? L.F("请输入 HTTP、HTTPS 或 SOCKS5 代理地址，例如 http://127.0.0.1:7890。不要填写路径或账号密码。",
                "Use an HTTP, HTTPS, or SOCKS5 address, e.g. http://127.0.0.1:7890. Do not include a path or credentials.")
            : HasEdits ? L.F("检查使用上方未保存的代理；保存后才应用到额度监控。", "Checks use the draft proxy above. Save it to apply it to quota monitoring.")
            : "";
        proxyFeedback.Visibility = proxyFeedback.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveProxy()
    {
        if (busy || demo || Draft is null || !HasEdits) return;
        var canonical = DraftAddress;
        if (saveProxy(mode, canonical) is { } issue) { ShowProxyFeedback(issue); return; }
        (savedMode, savedAddress) = (mode, canonical);
        UpdateDraft();
        ShowProxyFeedback(L.F("代理已保存。未同步的 Codex 账号会自动重试。", "Proxy saved. Unsynced Codex accounts will retry automatically."));
    }

    private void OpenWindowsProxy()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:network-proxy") { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception) { ShowProxyFeedback(L.F("请在 Windows 设置中打开「网络和 Internet → 代理」。", "Open Network & internet → Proxy in Windows Settings.")); }
    }

    private void ShowProxyFeedback(string text)
    {
        proxyFeedback.Text = text;
        proxyFeedback.Visibility = Visibility.Visible;
    }

    private void BrowseFolder()
    {
        var picker = new OpenFolderDialog { Title = L.F("选择要检查的工作空间", "Choose a workspace to check") };
        if (picker.ShowDialog(this) == true) SelectFolder(picker.FolderName);
    }

    internal void SelectFolder(string? path)
    {
        folder = path;
        folderText.Text = path ?? L.F("未选择目录 · 检查已登记的本地项目", "No folder selected · check registered local projects");
        UpdateDraft(clearResults: true);
    }

    private async Task CheckAsync(bool rediscover)
    {
        if (busy || demo || Draft is not { } route) return;
        var token = lifetime.Token;
        var preferred = preferredCli();
        busy = true; UpdateDraft(clearResults: true);
        feedback.Text = L.F("正在检查网络和本地 Codex…", "Checking the network and local Codex…");
        try
        {
            var selectedFolder = folder;
            var network = Task.Run(() => CodexHealth.CheckNetworkAsync(route, token), token);
            var auditTask = ReadAuditAsync(token);
            var localAndServer = Task.Run(async () =>
            {
                var home = ReadCodexHome() ?? "";
                var local = await CodexHealth.CheckLocalAsync(home, selectedFolder, token);
                var cli = CliLocator.Find(rediscover ? null : preferred);
                var server = local.Home == CodexDiagnosticCode.Ok && cli is not null
                    ? await CodexHealth.CheckServerAsync(cli, home, local.Selected is { Code: CodexDiagnosticCode.Ok } selected ? selected.Path : null, route, token)
                    : new(cli, cli is null ? CodexDiagnosticCode.CliMissing : CodexDiagnosticCode.NotChecked,
                        CodexDiagnosticCode.NotChecked, CodexDiagnosticCode.NotChecked, CodexDiagnosticCode.NotChecked);
                return (local, server);
            }, token);
            await Task.WhenAll(network, localAndServer, auditTask);
            if (closed || token.IsCancellationRequested) return;
            var (local, server) = await localAndServer;
            RenderResults(await network, local, server, preferred);
            RenderAudit(await auditTask);
            ShowResults();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            busy = false;
            if (!closed) UpdateDraft();
        }
    }

    private static string? ReadCodexHome()
    {
        try { return AccountSwitcher.CurrentHome; }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or System.IO.IOException) { return null; }
    }

    private async Task<CodexNetworkAudit?> ReadAuditAsync(CancellationToken token)
    {
        try { return await Task.Run(readAudit, token).WaitAsync(TimeSpan.FromSeconds(8), token); }
        catch (TimeoutException) { return null; }
    }

    private async Task AuditAsync()
    {
        if (busy || demo) return;
        var token = lifetime.Token;
        busy = true; UpdateDraft(clearResults: true);
        feedback.Text = L.F("正在读取本机网络设置…", "Reading local network settings…");
        try
        {
            var snapshot = await ReadAuditAsync(token);
            if (closed || token.IsCancellationRequested) return;
            RenderAudit(snapshot);
            ShowResults();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            busy = false;
            if (!closed) UpdateDraft();
        }
    }

    private void ShowResults()
    {
        UpdateLayout();
        scroll.ScrollToVerticalOffset(results.TranslatePoint(new Point(), body).Y - 10);
    }

    private void RenderAudit(CodexNetworkAudit? snapshot)
    {
        var panel = SettingsControls.Section(results, L.F("本机网络设置", "Local network settings"), "monitor",
            L.F("只读取当前设置，不上传内容，也无法据此判断是谁改的。", "Reads current settings without uploading them. It cannot identify who changed them."));
        if (snapshot is null) { AddCheck(panel, L.F("读取本机设置", "Read local settings"), CodexDiagnosticCode.Timeout); return; }
        string On(bool value) => value ? L.F("开", "On") : L.F("关", "Off");
        string Set(bool value) => value ? L.F("已配置", "Configured") : L.F("未配置", "Not configured");
        var user = snapshot.WindowsUserProxy is { } proxy
            ? L.F("手动代理：{0} · PAC 脚本：{1} · 自动检测：{2} · 例外列表：{3}",
                "Manual proxy: {0} · PAC: {1} · Auto-detect: {2} · Bypass list: {3}",
                Set(proxy.ManualServer), Set(proxy.PacScript), On(proxy.AutomaticDetection), Set(proxy.BypassList))
            : L.F("无法读取当前用户的 Windows 代理设置。", "Could not read the current user's Windows proxy settings.");
        var winHttp = snapshot.WinHttpStaticProxy is { } value
            ? L.F("WinHTTP 静态代理：{0}", "WinHTTP static proxy: {0}", Set(value))
            : L.F("无法读取 WinHTTP 静态代理。", "Could not read the WinHTTP static proxy.");
        panel.Children.Add(SettingsControls.Heading(L.F("Windows 系统代理", "Windows system proxy"), "globe", user + Environment.NewLine + winHttp, 12));

        var hosts = snapshot.HostsState switch
        {
            NetworkFileState.Missing => L.F("未找到 hosts 文件。", "No hosts file found."),
            NetworkFileState.Unavailable => L.F("hosts 无法读取；不能排除覆写。", "Hosts could not be read; overrides cannot be ruled out."),
            _ when snapshot.HostsOverrides.Count == 0 => L.F("未发现指向 OpenAI / ChatGPT 的静态映射。", "No static mappings for OpenAI or ChatGPT."),
            _ => L.F("可能覆盖 DNS 的静态映射：{0} 条。请先核对用途。", "Static mappings that can override DNS: {0}. Check that each mapping is expected.", snapshot.HostsOverrides.Count)
        };
        if (snapshot.HostsModified is { } modified)
            hosts += Environment.NewLine + L.F("文件最后写入：{0:g}", "File last written: {0:g}", modified.ToLocalTime());
        if (snapshot.HostsOverrides.Count > 0)
            hosts += Environment.NewLine + string.Join(Environment.NewLine, snapshot.HostsOverrides.Take(12)
                .Select(item => L.F("第 {0} 行：{1} → {2}", "Line {0}: {1} → {2}", item.Line, item.Host, item.Address)));
        if (snapshot.HostsOverrides.Count > 12) hosts += Environment.NewLine + L.F("仅显示前 12 条。", "Showing the first 12.");
        panel.Children.Add(SettingsControls.Heading("hosts", snapshot.HostsOverrides.Count > 0 ? "info" : "folder-search", hosts, 12));

        var vars = snapshot.Environment.Select(variable =>
        {
            var scopes = string.Join(" / ", new[]
            {
                variable.Process ? L.F("进程", "Process") : null, variable.User ? L.F("用户", "User") : null,
                variable.Machine ? L.F("系统", "Machine") : null
            }.OfType<string>());
            var mismatch = variable.ProcessDiffersFromSaved ? L.F(" · 进程与 Windows 保存值不同", " · process differs from saved Windows settings") : "";
            return $"{variable.Name}  ·  {scopes}{mismatch}";
        });
        var env = snapshot.Environment.Count == 0 ? L.F("未发现相关变量。", "No matching variables found.")
            : string.Join(Environment.NewLine, vars);
        if (!snapshot.EnvironmentRead) env += Environment.NewLine + L.F("部分作用域无法读取。", "Some scopes could not be read.");
        env += Environment.NewLine + L.F("只显示变量名称。如修改过 Windows 环境变量，请完全退出并重新启动 CodexQuota 与 Codex。",
            "Only variable names are shown. If you changed Windows environment variables, fully quit and reopen CodexQuota and Codex.");
        panel.Children.Add(SettingsControls.Heading(L.F("网络环境变量", "Network environment variables"), "settings-2", env, 12));

        var dotenv = snapshot.DotEnvState switch
        {
            NetworkFileState.Unavailable => L.F("无法读取 .env，或无法确定 CODEX_HOME。", "Could not read .env or resolve CODEX_HOME."),
            NetworkFileState.Missing => L.F("未找到 .env 文件。", "No .env file found."),
            _ when snapshot.DotEnvNames.Count == 0 => L.F("未发现相关声明。", "No matching assignments found."),
            _ => string.Join(", ", snapshot.DotEnvNames)
        };
        panel.Children.Add(SettingsControls.Heading("CODEX_HOME/.env", "folder-search", dotenv, 12));
    }

    private void RenderResults(CodexNetworkCheck[] network, CodexLocalCheck local, CodexServerCheck server, string? preferred)
    {
        var links = SettingsControls.Section(results, L.F("网络与代理", "Network & proxy"), "globe");
        foreach (var endpoint in network)
        {
            var code = endpoint.Status is { } status ? $"{endpoint.Host}  ·  HTTP {status}" : endpoint.Host;
            AddCheck(links, code, endpoint.Code);
        }
        var codex = SettingsControls.Section(results, L.F("Codex 程序与账号", "Codex executable & account"), "activity");
        AddCheck(codex, L.F("App Server 启动", "App server startup"), server.Startup, server.Executable);
        if (preferred is not null)
        {
            if (server.Executable is { } path && !string.Equals(preferred, path, StringComparison.OrdinalIgnoreCase)
                && server.Startup == CodexDiagnosticCode.Ok)
            {
                var repairStatus = DialogLayout.Text("", 12, true); repairStatus.Visibility = Visibility.Collapsed;
                var repair = SettingsControls.Action(L.F("使用已验证的 Codex 程序", "Use verified Codex executable"), "check", () =>
                {
                    repairStatus.Text = saveExecutable(path) ?? L.F("已保存通过启动检查的程序。", "Saved the executable that passed the startup check.");
                    repairStatus.Visibility = Visibility.Visible;
                });
                codex.Children.Add(repair); codex.Children.Add(repairStatus);
            }
            else if (server.Startup is CodexDiagnosticCode.CliMissing or CodexDiagnosticCode.Unclassified or CodexDiagnosticCode.Timeout)
                codex.Children.Add(SettingsControls.Action(L.F("重新查找程序并检查", "Rediscover and check Codex"), "refresh-cw", async () => await CheckAsync(rediscover: true)));
        }
        AddCheck(codex, L.F("Codex 配置", "Codex configuration"), server.Config);
        AddCheck(codex, L.F("ChatGPT 工作区及额度", "ChatGPT workspace & quota"), server.Account);

        var workspaces = SettingsControls.Section(results, L.F("本地工作空间", "Local workspaces"), "folder-search");
        AddCheck(workspaces, "CODEX_HOME", local.Home);
        AddCheck(workspaces, L.F("桌面项目索引", "Desktop project index"), local.Catalog);
        if (local.Selected is { } selected)
        {
            AddCheck(workspaces, L.F("所选目录", "Selected folder"), selected.Code, selected.Path);
            AddCheck(workspaces, L.F("所选目录的 Codex 配置", "Selected folder's Codex configuration"), server.ProjectConfig);
            if (server.ProjectConfig == CodexDiagnosticCode.Ok)
            {
                var copyStatus = DialogLayout.Text("", 12, true); copyStatus.Visibility = Visibility.Collapsed;
                workspaces.Children.Add(SettingsControls.Action(L.F("复制可用目录以重新添加", "Copy verified folder to re-add"), "folder-search", () =>
                {
                    try
                    {
                        Clipboard.SetText(selected.Path);
                        copyStatus.Text = L.F("路径已复制。请在 Codex 中添加本地项目时粘贴此路径。", "Path copied. Paste it when adding a local project in Codex.");
                    }
                    catch (System.Runtime.InteropServices.COMException) { copyStatus.Text = L.F("剪贴板忙，请重试。", "Clipboard is busy. Try again."); }
                    copyStatus.Visibility = Visibility.Visible;
                }));
                workspaces.Children.Add(copyStatus);
            }
        }
        var healthy = local.Projects.Count(project => project.Code == CodexDiagnosticCode.Ok);
        if (local.Projects.Count > 0)
            workspaces.Children.Add(DialogLayout.Text(L.F("已检查 {0} 个登记目录，{1} 个可访问。", "Checked {0} registered folders; {1} are accessible.", local.Projects.Count, healthy), 12, true));
        foreach (var project in local.Projects.Where(project => project.Code != CodexDiagnosticCode.Ok))
            AddCheck(workspaces, project.Path, project.Code);
        if (local.MoreProjects)
            workspaces.Children.Add(DialogLayout.Text(L.F("仅检查首批目录。可选择单个目录继续检查。", "Only the first group of folders was checked. Select an individual folder to check it."), 12, true));
    }

    private static void AddCheck(Panel panel, string label, CodexDiagnosticCode code, string? path = null)
    {
        var icon = code switch
        {
            CodexDiagnosticCode.Ok => "check",
            CodexDiagnosticCode.NotChecked or CodexDiagnosticCode.CatalogMissing or CodexDiagnosticCode.ApiKey => "info",
            _ => "x"
        };
        var description = Describe(code);
        if (path is not null) description = path + Environment.NewLine + description;
        panel.Children.Add(SettingsControls.Heading(label, icon, description, 12));
    }

    private static string Describe(CodexDiagnosticCode code) => code switch
    {
        CodexDiagnosticCode.Ok => L.F("通过", "Passed"),
        CodexDiagnosticCode.NotChecked => L.F("未检查 · 请先完成相关上游检查。", "Not checked · resolve the preceding check first."),
        CodexDiagnosticCode.Dns => L.F("DNS 解析失败。检查 DNS、VPN 或代理设置。", "DNS lookup failed. Check DNS, VPN, or proxy settings."),
        CodexDiagnosticCode.ProxyDns => L.F("无法解析代理主机。核对代理地址。", "Could not resolve the proxy host. Check its address."),
        CodexDiagnosticCode.InvalidProxy => L.F("代理配置无效。更正地址或改用已知可用的连接方式后重试。", "Invalid proxy configuration. Correct the address or test a known working route."),
        CodexDiagnosticCode.DotEnvProxyConflict => L.F("CODEX_HOME/.env 无法确认，或其中的代理变量可能覆盖所选路线。请核对文件，或使用自动模式。",
            "A proxy assignment in CODEX_HOME/.env may override this route, or the file could not be checked. Review it or use Automatic."),
        CodexDiagnosticCode.ProxyAuthentication => L.F("代理要求身份验证。请使用已配置认证的系统代理，或联系网络管理员。", "The proxy requires authentication. Use your configured system proxy or contact your network administrator."),
        CodexDiagnosticCode.ProxyTunnel => L.F("代理无法建立隧道。检查协议、端口和代理放行规则。", "The proxy could not establish a tunnel. Check its protocol, port, and access rules."),
        CodexDiagnosticCode.ConnectionRefused => L.F("连接被拒绝。如果使用本地代理，请确认它已启动并监听正确端口。", "Connection refused. If using a local proxy, confirm it is running on the configured port."),
        CodexDiagnosticCode.Network => L.F("网络连接失败。检查网络、VPN 和防火墙后重试。", "Connection failed. Check the network, VPN, and firewall, then retry."),
        CodexDiagnosticCode.Tls => L.F("TLS 或证书校验失败。检查系统日期或企业证书；请勿关闭证书验证。", "TLS or certificate validation failed. Check the system clock or enterprise CA; keep certificate validation on."),
        CodexDiagnosticCode.Timeout => L.F("检查超时。确认网络、代理或磁盘已就绪后重试。", "Timed out. Check the network, proxy, or drive, then retry."),
        CodexDiagnosticCode.Blocked => L.F("访问被拒绝。检查代理策略、服务访问权限，或在浏览器中完成验证。", "Access denied. Check proxy policy and service access, or complete browser verification."),
        CodexDiagnosticCode.RateLimited => L.F("服务限制了请求频率。请稍后重试。", "Too many requests. Try again later."),
        CodexDiagnosticCode.ServiceUnavailable => L.F("服务或网关暂不可用。请稍后重试。", "Service or gateway unavailable. Try again later."),
        CodexDiagnosticCode.UnexpectedHttp => L.F("收到意外的 HTTP 响应。检查登录门户或代理规则。", "Unexpected HTTP response. Check for a captive portal or proxy rule."),
        CodexDiagnosticCode.CliMissing => L.F("未找到 Codex。在设置 → 通用中选择已安装的 codex.exe。", "Codex not found. Select the installed codex.exe in Settings → General."),
        CodexDiagnosticCode.Unsupported => L.F("当前版本不支持此检查。请更新 Codex。", "This check is unavailable on this version. Update Codex."),
        CodexDiagnosticCode.ConfigInvalid => L.F("配置无法加载。检查 CODEX_HOME 或项目下 .codex 中的 config.toml。", "Could not load configuration. Check config.toml in CODEX_HOME or the project's .codex folder."),
        CodexDiagnosticCode.SignedOut => L.F("未登录或登录已失效。请在 Codex 中重新登录并选择工作区。", "Sign in again and choose the workspace in Codex."),
        CodexDiagnosticCode.ApiKey => L.F("当前使用 API Key，不适用 ChatGPT 工作区与订阅额度检查。", "Using an API key; ChatGPT workspace and subscription checks do not apply."),
        CodexDiagnosticCode.WorkspaceRouting => L.F("无法加载所选 ChatGPT 工作区。请确认账号有访问权限，重新选择工作区后复查。", "Could not load the selected ChatGPT workspace. Check account access, reselect the workspace, and retry."),
        CodexDiagnosticCode.AccountMismatch => L.F("工作区与额度身份不一致。请等账号切换完成再重试。", "Workspace and quota identities differ. Wait for the switch to finish, then retry."),
        CodexDiagnosticCode.PathInvalid => L.F("路径无效。请重新选择一个绝对路径。", "Invalid path. Choose an absolute folder path."),
        CodexDiagnosticCode.PathMissing => L.F("目录不存在。连接原磁盘，或选择目录的新位置并在 Codex 中重新添加。", "Folder missing. Reconnect the original drive, or verify the new location and re-add it in Codex."),
        CodexDiagnosticCode.PathNotDirectory => L.F("此路径指向文件。请选择包含项目的目录。", "This path points to a file. Select the project folder instead."),
        CodexDiagnosticCode.PathDenied => L.F("无读取权限。请让目录所有者或管理员授予当前用户访问权限。", "Read access denied. Ask the owner or administrator to grant your Windows account access."),
        CodexDiagnosticCode.PathUnavailable => L.F("文件或目录暂不可读。确认磁盘已连接、同步文件已下载，再重试。", "File or folder unavailable. Reconnect the drive or download synced files, then retry."),
        CodexDiagnosticCode.PathRemote => L.F("这是网络路径。本工具只检查本地目录，请从该工作空间所在的主机检查。",
            "This is a network path. These checks only inspect local folders; check it on the workspace host."),
        CodexDiagnosticCode.CatalogMissing => L.F("没有可读的项目登记。可直接选择目录检查。", "No registered projects found. Select a folder to check it directly."),
        CodexDiagnosticCode.CatalogUnsupported => L.F("当前项目索引格式不受支持。可选择目录单独检查。", "Project index format not supported. Check a folder directly instead."),
        CodexDiagnosticCode.CatalogBusy => L.F("项目索引正在使用。稍后重试，或在保存任务并退出 Codex 后检查。", "Project index is busy. Retry later or save your work and quit Codex before checking again."),
        CodexDiagnosticCode.CatalogInvalid => L.F("项目索引或登记数据无法读取。请保留原文件，并在 Codex 中重新添加需要的项目。", "The project index or registration data could not be read. Keep the original files and re-add the needed projects in Codex."),
        _ => L.F("Codex 未完成此检查。请重试；若持续失败，请检查 Codex 版本及本地配置。", "Codex could not complete this check. Retry, then check the installed version and local configuration if it persists.")
    };
}
