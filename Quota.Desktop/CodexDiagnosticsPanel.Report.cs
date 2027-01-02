using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Quota.Core;

namespace Quota.Desktop;

internal sealed partial class CodexDiagnosticsPanel
{
    private sealed record Issue(string Key, string Title, string Reason, string Icon, string? Evidence = null,
        bool Automatic = false, string? MissingFolder = null, CodexIpv6ProxyIssue? Ipv6 = null);

    private void Present(CodexScanReport scan, bool animate = false)
    {
        report = scan;
        results.Children.Clear();
        var issues = Issues(scan);
        RenderProfile(scan.Profile);
        foreach (var (check, row) in checklist)
        {
            if (check == CodexScanCheck.Profile) continue;
            var matching = issues.Where(item => Group(item) == check).OrderByDescending(item => item.Automatic).ToArray();
            row.Issues.Children.Clear();
            foreach (var item in matching) row.Issues.Children.Add(BuildIssue(item, scan));
            row.Issues.Visibility = matching.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            SetCheck(check, matching.Length > 0 ? CodexScanState.Attention : WasSkipped(scan, check) ? CodexScanState.Skipped : CodexScanState.Passed);
        }
        var detailBody = new StackPanel { Margin = new Thickness(0, 4, 0, 0), Visibility = scan.Offline ? Visibility.Visible : Visibility.Collapsed };
        var detailTitle = L.F("完整检查报告", "Full scan report");
        var details = ActionButton(detailTitle, "layers", () =>
        {
            detailBody.Visibility = detailBody.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (detailBody.Visibility == Visibility.Visible) detailBody.Children.OfType<FrameworkElement>().FirstOrDefault()?.BringIntoView();
        });
        results.Children.Add(details);
        RenderChecks(detailBody, scan);
        RenderAudit(detailBody, scan.Audit);
        results.Children.Add(detailBody);
        FooterNote(issues.Count == 0 ? L.F("未发现问题", "No issues found")
            : L.F("发现 {0} 项问题", "Issues found: {0}", issues.Count), issues.Count == 0 ? "DataTeal" : "Warning");
        RevealResults(animate);
        ProfileChecked?.Invoke(scan.Profile);
    }

    private static bool WasSkipped(CodexScanReport scan, CodexScanCheck check) => check switch
    {
        CodexScanCheck.System => false,
        CodexScanCheck.Network => scan.Offline,
        CodexScanCheck.Runtime => scan.Server?.Startup is null or CodexDiagnosticCode.NotChecked or CodexDiagnosticCode.DotEnvProxyConflict or CodexDiagnosticCode.InvalidProxy,
        CodexScanCheck.Account => scan.Server?.Account is null or CodexDiagnosticCode.NotChecked or CodexDiagnosticCode.ApiKey,
        _ => scan.Offline || scan.Local?.Selected is { Code: CodexDiagnosticCode.Ok } && scan.Server?.ProjectConfig == CodexDiagnosticCode.NotChecked ||
            scan.Local?.Selected is null && scan.Local?.Catalog is (CodexDiagnosticCode.CatalogMissing or CodexDiagnosticCode.CatalogUnsupported) &&
            scan.Server?.NativeProjects is null
    };

    private static int ResolvedCount(CodexScanReport before, CodexScanReport after)
        => Issues(before).Select(issue => issue.Key).Except(Issues(after).Select(issue => issue.Key), StringComparer.OrdinalIgnoreCase).Count();

    private static IReadOnlyList<CodexFolderCheck> ListedFolders(CodexScanReport scan)
        => scan.Server?.NativeProjects is { Count: > 0 } paths ? paths : scan.Local?.Projects ?? [];

    private static Issue? ProfileIssue(CodexProfileCheck profile) => profile switch
    {
        CodexProfileCheck.Unresponsive => new("profile", L.F("Codex 窗口持续未响应", "Codex is not responding"),
            L.F("多次检测到主窗口未响应。先等它恢复，不要重复启动。恢复后保存工作，按 Ctrl+Q 正常退出。卡顿本身不代表资料损坏。",
                "The window failed repeated checks. Wait for it to respond, save your work, then quit with Ctrl+Q. A freeze alone does not indicate profile damage."), "activity"),
        CodexProfileCheck.PreferencesUnreadable => new("profile", L.F("无法读取偏好设置", "Could not read preferences"),
            L.F("部分更改可能不会保存。若刚强制结束过 Codex，请先正常退出，稍后重新打开。仍报错时再考虑备份并重建。",
                "Changes may not be saved. After a forced exit, quit normally and reopen after a pause. Only consider rebuilding if the error persists."), "shield-check"),
        CodexProfileCheck.InvalidPreferences => new("profile", L.F("偏好设置格式异常", "Invalid preferences format"),
            L.F("偏好设置文件不完整或格式不正确。可先备份再重建，内置浏览器的网站可能需要重新登录。",
                "The preferences file is incomplete or invalid. Back up before rebuilding. Websites may require sign-in again."), "shield-check"),
        CodexProfileCheck.StartupError => new("profile", L.F("启动时出现个人资料错误", "Profile error at startup"),
            L.F("若反复出现，请保存工作，按 Ctrl+Q 完全退出 Codex，再备份并重建浏览器资料。",
                "If this recurs, save your work, quit Codex with Ctrl+Q, then back up and rebuild the browser profile."), "shield-check"),
        CodexProfileCheck.InvalidDatabase => new("profile", L.F("浏览器资料库结构异常", "Incomplete browser database"),
            L.F("浏览历史或网站数据的文件头异常。若启动也报错，可备份并重建浏览器资料。",
                "The history or web database header looks incomplete. If startup also fails, back up and rebuild the browser profile."), "shield-check"),
        _ => null
    };

    private static IReadOnlyList<Issue> Issues(CodexScanReport scan)
    {
        var issues = new List<Issue>();
        if (ProfileIssue(scan.Profile) is { } profile) issues.Add(profile);
        var options = CodexHealthWorkflow.Options(scan);
        var route = scan.Preferences.Proxy;
        foreach (var ipv6 in scan.Ipv6Issues)
        {
            var reason = ipv6.Adapter is not null
                ? L.F("代理仅有 IPv6 地址，但对应网卡还没有可用地址。可尝试重新获取 DHCPv6 租约。",
                    "The proxy is IPv6-only, but the adapter has no usable IPv6 address. Try refreshing its DHCPv6 lease.")
                : L.F("代理仅有 IPv6 地址，本机没有可用地址，且无法确认要刷新的 DHCPv6 网卡。请检查路由器是否分配 IPv6，或改用支持 IPv4 的代理。",
                    "The proxy is IPv6-only and no usable IPv6 address was found. A DHCPv6 adapter could not be identified. Check IPv6 on the router or use an IPv4-capable proxy.");
            var evidence = ipv6.Adapter is { } adapter ? $"{ipv6.ProxyHost}  ·  {adapter.Name}" : ipv6.ProxyHost;
            issues.Add(new("ipv6:" + ipv6.ProxyHost, L.F("IPv6 代理缺少本机地址", "No local address for IPv6-only proxy"), reason, "globe", evidence, Ipv6: ipv6));
        }
        if (!scan.Offline && route is null)
            issues.Add(new("proxy", L.F("代理地址或模式无效", "Invalid proxy settings"), Describe(CodexDiagnosticCode.InvalidProxy), "globe",
                Automatic: options.HasFlag(CodexRepairOptions.Proxy)));
        var connectivity = scan.Network.Where(endpoint => endpoint.Code != CodexDiagnosticCode.Ok &&
            !scan.Ipv6Issues.Any(issue => issue.Endpoints.Contains(endpoint.Host))).ToArray();
        var proxyStartup = scan.Server?.Startup is CodexDiagnosticCode.DotEnvProxyConflict or CodexDiagnosticCode.InvalidProxy;
        if (connectivity.Length > 0 || proxyStartup && route is not null)
        {
            var reason = proxyStartup ? scan.Server!.Startup : connectivity[0].Code;
            var evidence = connectivity.Length == 0 ? null : string.Join("  ·  ", connectivity.Select(EndpointLabel));
            issues.Add(new("connection", L.F("连接未通过检查", "Network or proxy check failed"), Describe(reason), "globe", evidence,
                (options & (CodexRepairOptions.Proxy | CodexRepairOptions.Retry)) != 0));
        }
        if (scan.Server is { } server)
        {
            var executable = options.HasFlag(CodexRepairOptions.Executable);
            if (executable || IsFailure(server.Startup) && !proxyStartup)
                issues.Add(new("executable", executable ? L.F("Codex 程序路径需要更新", "Codex executable path needs attention")
                    : L.F("Codex 程序无法启动", "Codex could not start"),
                    executable ? L.F("重新查找并验证 Codex 程序，再更新 CodexQuota 的程序路径。",
                        "Find and verify a working Codex executable before updating the path in CodexQuota.") : Describe(server.Startup),
                    "activity", scan.Preferences.Executable ?? server.Executable, executable ||
                        options.HasFlag(CodexRepairOptions.Retry) && server.Startup is CodexDiagnosticCode.Timeout or CodexDiagnosticCode.Network
                            or CodexDiagnosticCode.ServiceUnavailable or CodexDiagnosticCode.ConnectionRefused or CodexDiagnosticCode.Dns));
            if (IsFailure(server.Config))
                issues.Add(new("config", L.F("Codex 配置无法加载", "Codex configuration did not load"), Describe(server.Config), "settings-2"));
            if (IsFailure(server.Account))
                issues.Add(new("account", L.F("ChatGPT 工作区或登录需要处理", "ChatGPT workspace or sign-in needs attention"),
                    Describe(server.Account), "user-round", Automatic: connectivity.Length == 0 &&
                        (options.HasFlag(CodexRepairOptions.Proxy) || options.HasFlag(CodexRepairOptions.Retry) &&
                            server.Account is CodexDiagnosticCode.Network or CodexDiagnosticCode.Timeout or CodexDiagnosticCode.ServiceUnavailable or
                                CodexDiagnosticCode.Dns or CodexDiagnosticCode.ConnectionRefused or CodexDiagnosticCode.WorkspaceRouting)));
            if (IsFailure(server.ProjectConfig))
                issues.Add(new("project-config", L.F("目录配置无法加载", "Folder configuration did not load"), Describe(server.ProjectConfig),
                    "folder-search", scan.Local?.Selected?.Path));
        }
        if (scan.Local is { } local)
        {
            if (IsFailure(local.Home))
                issues.Add(new("home", L.F("Codex 数据目录不可用", "Codex home folder unavailable"), Describe(local.Home), "folder-search", scan.Home));
            if (IsFailure(local.Catalog) && scan.Server?.NativeProjects is not { Count: > 0 })
                issues.Add(new("catalog", L.F("项目索引读取失败", "Could not read the project index"), Describe(local.Catalog), "layers",
                    Automatic: local.Catalog == CodexDiagnosticCode.CatalogBusy && options.HasFlag(CodexRepairOptions.Retry)));
            var folders = ListedFolders(scan).Where(path => IsFailure(path.Code)).ToList();
            if (local.Selected is { } selected && IsFailure(selected.Code) &&
                !folders.Any(item => string.Equals(item.Path, selected.Path, StringComparison.OrdinalIgnoreCase))) folders.Add(selected);
            foreach (var path in folders)
            {
                var missing = path.Code == CodexDiagnosticCode.PathMissing && ListedFolders(scan).Contains(path) &&
                    scan.Server is { Startup: CodexDiagnosticCode.Ok } && route is not null;
                var reason = missing ? L.F("原目录不存在。选择新位置，验证后重新关联现有项目。", "The original folder is missing. Choose its new location to verify and relink the project.") : Describe(path.Code);
                issues.Add(new("folder:" + path.Path, L.F("工作空间目录不可用", "Workspace folder unavailable"), reason,
                    "folder-search", path.Path, MissingFolder: missing ? path.Path : null));
            }
        }
        if (scan.Audit is { } audit)
        {
            if (scan.Offline && route?.Mode is (CodexProxyMode.Direct or CodexProxyMode.Manual) &&
                audit.DotEnvNames.Any(name => name.EndsWith("_PROXY", StringComparison.Ordinal)))
                issues.Add(new("dotenv", L.F("Codex 的 .env 可能覆盖代理模式", "Codex .env may override the proxy mode"),
                    Describe(CodexDiagnosticCode.DotEnvProxyConflict), "settings-2"));
            if (audit.HostsOverrides.Count > 0)
                issues.Add(new("hosts", L.F("hosts 覆写了 OpenAI 域名", "Hosts entries override OpenAI DNS"),
                    L.F("对照报告中的域名和行号核对这些映射；扫描不会编辑 hosts。", "Review the domains and line numbers in the full report before editing hosts."),
                    "folder-search", string.Join("  ·  ", audit.HostsOverrides.Select(item => item.Host).Distinct().Take(3))));
            if (audit.Environment.Any(item => item.ProcessDiffersFromSaved))
                issues.Add(new("env", L.F("环境变量与 Windows 保存值不同", "Process environment differs from Windows settings"),
                    L.F("刚修改过变量？请重新打开 CodexQuota 和 Codex。",
                        "If you changed the variables, restart CodexQuota and Codex."),
                    "settings-2", string.Join(", ", audit.Environment.Where(item => item.ProcessDiffersFromSaved).Select(item => item.Name))));
            if (audit.WindowsUserProxy is null || audit.WinHttpStaticProxy is null || audit.HostsState == NetworkFileState.Unavailable || !audit.EnvironmentRead)
                issues.Add(new("audit-partial", L.F("部分本机设置无法读取", "Some local settings could not be read"),
                    L.F("打开完整报告确认哪些项目没有读到。", "Open the full report to see which checks did not finish."), "monitor"));
        }
        else issues.Add(new("audit-timeout", L.F("本机网络设置读取超时", "Local network inspection timed out"),
            L.F("可单独运行本机检查重试。", "Retry using Local checks only."), "monitor"));
        return issues;
    }

    private Border BuildIssue(Issue issue, CodexScanReport? scan)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new());
        row.Children.Add(IconTile(issue.Icon, issue.Automatic ? "DataBlue" : "Warning"));
        var texts = new StackPanel { Margin = new Thickness(11, 0, 0, 0) };
        var titles = new WrapPanel();
        var title = Copy(issue.Title, 14, bold: true); title.Margin = new Thickness(0, 0, 9, 4);
        titles.Children.Add(title);
        var pill = new Border { Child = Copy(issue.Automatic ? L.F("可尝试修复", "Repair available")
                : (issue.Key == "profile" && lastProfile != CodexProfileCheck.Unresponsive) || issue.Ipv6?.Adapter is not null ? L.F("需确认", "Confirm first")
                : issue.MissingFolder is not null ? L.F("选择新位置", "Choose location") : L.F("需查看", "Review"),
                12, color: issue.Automatic ? "DataBlue" : "Warning", bold: true), Padding = new Thickness(7, 3, 7, 3),
            CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 4) };
        pill.SetResourceReference(Border.BackgroundProperty, "SelectedFill"); titles.Children.Add(pill);
        texts.Children.Add(titles); texts.Children.Add(Copy(issue.Reason, 14, true));
        if (issue.Evidence is { Length: > 0 } detail) row.ToolTip = detail;
        if (scan is not null && issue.MissingFolder is { } missing)
        {
            var button = ActionButton(L.F("重新关联目录", "Relink folder"), "folder-search", async () => await RelinkAsync(scan, missing));
            button.Margin = new Thickness(0, 8, 0, 0); texts.Children.Add(button);
        }
        if (scan is not null && issue.Ipv6 is { Adapter: not null } ipv6)
        {
            var button = ActionButton(L.F("刷新 IPv6 地址", "Refresh IPv6 address"), "refresh-cw", async () => await RefreshIpv6Async(scan, ipv6));
            button.Margin = new Thickness(0, 8, 0, 0); texts.Children.Add(button);
        }
        Grid.SetColumn(texts, 1); row.Children.Add(texts);
        var card = new Border { Child = row, CornerRadius = new CornerRadius(9), Padding = new Thickness(11, 10, 11, 10),
            BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 6) };
        card.SetResourceReference(Border.BackgroundProperty, "SidebarFill");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        return card;
    }

    private async Task RelinkAsync(CodexScanReport scan, string oldFolder)
    {
        if (busy || demo || scan.Server?.Executable is not { } cli || scan.Preferences.Proxy is not { } route) return;
        var chosen = PickFolder(L.F("选择工作空间的新位置", "Choose the workspace's new location"));
        if (chosen is null || !DialogLayout.Confirm(Window.GetWindow(this), L.F("重新关联这个工作空间？", "Relink this workspace?"),
            L.F("原目录：{0}\n新目录：{1}\n只修改匹配的项目目录，不移动文件或改写聊天。请保存任务并先退出 Codex 桌面端。",
                "Old folder: {0}\nNew folder: {1}\nOnly the matched project folder changes. Save your work and quit Codex Desktop first.", oldFolder, chosen),
            L.F("验证并关联", "Verify and relink"))) return;
        await WorkAsync(L.F("正在验证并重新关联目录…", "Verifying and relinking the folder…"), async token =>
        {
            var result = await Task.Run(() => CodexProjectRepair.RelinkAsync(cli, scan.Home, route, oldFolder, chosen, token), token);
            if (closed) return;
            if (result == CodexProjectRepairResult.Repaired)
            {
                folder = chosen; SetFolderText();
                Present(await workflow.ScanAsync(scan.Preferences, scan.Home, folder, false, null, token), animate: true);
                FooterNote(L.F("已复查新目录。重新打开 Codex 查看；旧聊天的工作目录未改动。",
                    "The new folder was verified. Reopen Codex to see it; existing chats keep their working directories."), "DataTeal");
                return;
            }
            footerStatus.Text = result switch
            {
                CodexProjectRepairResult.DesktopRunning => L.F("请保存任务并退出 Codex 桌面端，再重新关联。", "Save your work and quit Codex Desktop before relinking."),
                CodexProjectRepairResult.FolderChanged => L.F("目录状态已变化。重新扫描并核对新位置。", "The folder state changed. Scan again and check the new location."),
                CodexProjectRepairResult.Conflict => L.F("发现重复路径或多目录项目。请在 Codex 内调整该项目。", "Duplicate paths or a multi-root project were found. Edit the project in Codex."),
                CodexProjectRepairResult.ConfigFailed => L.F("新目录的 Codex 配置未通过验证，未修改项目。", "The new folder configuration did not pass verification. The project was not changed."),
                CodexProjectRepairResult.Unsupported or CodexProjectRepairResult.NoMatch => L.F("此版本没有可匹配的项目。请在 Codex 中手动添加新目录。",
                    "This Codex version did not expose a matching project. Add the new folder in Codex."),
                _ => L.F("未能确认项目是否已更新。重新扫描或在 Codex 核对，不会自动重试写入。",
                    "The project update could not be confirmed. Scan again or check in Codex; no write will be retried automatically.")
            };
        });
    }

    private static bool IsFailure(CodexDiagnosticCode code) => code is not (CodexDiagnosticCode.Ok or CodexDiagnosticCode.NotChecked
        or CodexDiagnosticCode.CatalogMissing or CodexDiagnosticCode.CatalogUnsupported or CodexDiagnosticCode.ApiKey or CodexDiagnosticCode.PathRemote);
    private static string EndpointLabel(CodexNetworkCheck endpoint) => endpoint.Status is { } status ? $"{endpoint.Host} · HTTP {status}" : endpoint.Host;

    private void RenderChecks(Panel details, CodexScanReport scan)
    {
        if (scan.Offline) return;
        var connections = SettingsControls.Section(details, L.F("网络与代理", "Network & proxy"), "globe");
        if (scan.Preferences.Proxy is null) AddCheck(connections, L.F("代理设置", "Proxy settings"), CodexDiagnosticCode.InvalidProxy);
        foreach (var endpoint in scan.Network) AddCheck(connections, EndpointLabel(endpoint), endpoint.Code);
        if (scan.Server is { } server)
        {
            var codex = SettingsControls.Section(details, L.F("Codex 程序与账号", "Codex executable & account"), "activity");
            AddCheck(codex, L.F("App Server 启动", "App server startup"), server.Startup, server.Executable);
            AddCheck(codex, L.F("Codex 配置", "Codex configuration"), server.Config);
            AddCheck(codex, L.F("ChatGPT 工作区及额度", "ChatGPT workspace & quota"), server.Account);
        }
        if (scan.Local is not { } local) return;
        var workspaces = SettingsControls.Section(details, L.F("本地工作空间", "Local workspaces"), "folder-search");
        AddCheck(workspaces, "CODEX_HOME", local.Home, scan.Home);
        AddCheck(workspaces, L.F("桌面项目索引", "Desktop project index"), local.Catalog);
        if (local.Selected is { } selected)
        {
            AddCheck(workspaces, L.F("所选目录", "Selected folder"), selected.Code, selected.Path);
            AddCheck(workspaces, L.F("所选目录的 Codex 配置", "Selected folder's Codex configuration"), scan.Server?.ProjectConfig ?? CodexDiagnosticCode.NotChecked);
            if (scan.Server?.ProjectConfig == CodexDiagnosticCode.Ok)
                workspaces.Children.Add(ActionButton(L.F("复制已验证的目录", "Copy verified folder"), "folder-search", () =>
                {
                    try { Clipboard.SetText(selected.Path); FooterNote(L.F("目录已复制，可在 Codex 中添加。", "Folder copied. Paste it when adding a project in Codex.")); }
                    catch (System.Runtime.InteropServices.COMException) { FooterNote(L.F("剪贴板忙，请重试。", "Clipboard is busy. Try again."), "Warning"); }
                }));
        }
        var folders = ListedFolders(scan);
        if (folders.Count > 0)
        {
            var healthy = folders.Count(path => path.Code == CodexDiagnosticCode.Ok);
            var label = scan.Server?.NativeProjects is { Count: > 0 }
                ? L.F("App Server 报告 {0} 个目录；{1} 个可访问。", "App server reported {0} folders; {1} are accessible.", folders.Count, healthy)
                : L.F("桌面索引报告 {0} 个目录；{1} 个可访问。", "Desktop index reported {0} folders; {1} are accessible.", folders.Count, healthy);
            workspaces.Children.Add(Copy(label, 12, true));
            foreach (var path in folders.Where(path => path.Code != CodexDiagnosticCode.Ok)) AddCheck(workspaces, path.Path, path.Code);
        }
        if (scan.Server?.MoreNativeProjects == true || local.MoreProjects)
            workspaces.Children.Add(Copy(L.F("只检查了首批项目。也可以选择要检查的目录。", "Only the first group of projects was checked. You can also select a folder."), 12, true));
    }

    private static void RenderAudit(Panel details, CodexNetworkAudit? snapshot)
    {
        var panel = SettingsControls.Section(details, L.F("本机网络设置", "Local network settings"), "monitor",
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
