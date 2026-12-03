using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Quota.Core;

namespace Quota.Desktop;

internal sealed partial class CodexHealthWindow : Window
{
    internal static string Caption => L.F("代理与工作空间", "Proxy & workspace");
    private readonly CodexHealthWorkflow workflow;
    private readonly Func<CodexConnectionPreferences> readPreferences;
    private readonly Func<CodexConnectionPreferences, CodexConnectionPreferences, string?> savePreferences;
    private readonly Action<Window, CodexProxy?>? openWebSocket;
    private readonly CancellationTokenSource lifetime;
    private readonly ScrollViewer scroll;
    private readonly StackPanel results = new();
    private readonly Border[] steps = new Border[3];
    private readonly TextBlock scanStatus = Copy("", 12, true);
    private readonly TextBlock footerStatus = Copy("", 12, true);
    private readonly TextBlock proxyFeedback = Copy("", 12, true);
    private readonly TextBlock folderText = Copy("", 12, true);
    private readonly Border advanced;
    private readonly ProgressBar progress = new() { Maximum = 4, Height = 4, Visibility = Visibility.Collapsed };
    private readonly Button scan, offline, webSocketTool, repair, undo, save, browse, clear;
    private readonly TextBox address;
    private readonly Label addressLabel;
    private readonly Panel choices;
    private readonly bool demo;
    private CodexScanReport? report;
    private (CodexConnectionPreferences Before, CodexConnectionPreferences After)? undoRecord;
    private string mode;
    private string? folder;
    private bool busy, closed, loadingDraft;

    internal CodexHealthWindow(Window owner, bool demo, Func<CodexConnectionPreferences> readPreferences,
        Func<CodexConnectionPreferences, CodexConnectionPreferences, string?> savePreferences, CancellationToken token,
        CodexHealthWorkflow? workflow = null, Action<Window, CodexProxy?>? openWebSocket = null)
    {
        this.demo = demo; this.readPreferences = readPreferences; this.savePreferences = savePreferences;
        this.workflow = workflow ?? new();
        this.openWebSocket = openWebSocket;
        var saved = readPreferences();
        mode = saved.Mode;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Closed += (_, _) => { closed = true; lifetime.Cancel(); lifetime.Dispose(); };
        DialogLayout.Configure(this, owner, Caption, 730);
        if (Owner is null) ShowInTaskbar = true;
        var body = new StackPanel { Margin = new Thickness(19, 15, 19, 8) };
        scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        body.Children.Add(BuildHero(out scan, out offline, out webSocketTool));
        advanced = BuildOptions(saved, out choices, out addressLabel, out address, out save, out browse, out clear);
        body.Children.Add(advanced);
        body.Children.Add(results);
        DialogLayout.Frame(this, scroll, null, BuildFooter(out repair, out undo), scrollContent: false);
        MaxHeight = Math.Min(760, Math.Max(1, SystemParameters.WorkArea.Height - 32));
        address.TextChanged += (_, _) => DraftChanged();
        SetFolderText();
        InvalidateReport();
        RefreshControls();
    }

    private Border BuildHero(out Button start, out Button local, out Button webSocket)
    {
        var stack = new StackPanel();
        var top = new Grid();
        top.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new());
        top.Children.Add(IconTile("activity", "DataBlue", 52, 26));
        var text = new StackPanel { Margin = new Thickness(14, 0, 0, 12) };
        text.Children.Add(Copy(L.F("CODEX 诊断中心", "CODEX DIAGNOSTICS"), 10, color: "DataBlue", bold: true));
        var title = Copy(L.F("连接与工作空间", "Connection & workspace"), 25, bold: true);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        text.Children.Add(title);
        Grid.SetColumn(text, 1); top.Children.Add(text); stack.Children.Add(top);
        stack.Children.Add(Copy(L.F("检查网络、代理和工作空间，再修复能安全处理的问题。",
            "Scan the network, proxy, and workspaces, then repair the issues CodexQuota can safely fix."), 13, true));
        var stages = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(0, 12, 0, 10) };
        stages.Children.Add(steps[0] = Stage("01", L.F("扫描", "Scan")));
        stages.Children.Add(steps[1] = Stage("02", L.F("定位问题", "Review")));
        stages.Children.Add(steps[2] = Stage("03", L.F("验证修复", "Repair")));
        stack.Children.Add(stages);
        var actions = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        start = ActionButton(L.F("开始扫描", "Start scan"), "activity", async () => await ScanAsync(offlineOnly: false), primary: true);
        local = ActionButton(L.F("仅检查本机", "Local checks only"), "monitor", async () => await ScanAsync(offlineOnly: true));
        actions.Children.Add(start); actions.Children.Add(local);
        webSocket = ActionButton(L.F("WebSocket 代理", "WebSocket proxy"), "link-2", OpenWebSocketTool);
        actions.Children.Add(webSocket);
        actions.Children.Add(ActionButton(L.F("扫描设置", "Scan settings"), "settings-2", ToggleOptions));
        stack.Children.Add(actions);
        stack.Children.Add(scanStatus);
        AutomationProperties.SetLiveSetting(scanStatus, AutomationLiveSetting.Polite);
        progress.Margin = new Thickness(0, 7, 0, 0);
        stack.Children.Add(progress);
        var card = SettingsControls.Card(stack, 20);
        card.CornerRadius = new CornerRadius(15);
        return card;
    }

    private void OpenWebSocketTool()
    {
        if (busy || demo) return;
        if (openWebSocket is { } open) open(this, Draft.Proxy);
        else new CodexWebSocketWindow(this, Draft.Proxy, lifetime.Token).ShowDialog();
    }

    private Border BuildOptions(CodexConnectionPreferences saved, out Panel modes, out Label label, out TextBox input,
        out Button apply, out Button pick, out Button reset)
    {
        var content = new StackPanel();
        content.Children.Add(SettingsControls.Heading(L.F("扫描设置", "Scan settings"), "settings-2",
            L.F("代理只影响 CodexQuota 启动的 Codex 进程。未保存的有效代理可用于试扫。",
                "The proxy applies to Codex processes started by CodexQuota. A valid draft can be used for a test scan.")));
        modes = SettingsControls.Choices(content, "codex-proxy-mode",
            [L.F("自动", "Automatic"), L.F("直连", "Direct"), L.F("手动代理", "Manual proxy")],
            ["automatic", "direct", "manual"], ["settings-2", "globe", "link-2"], mode, value => { mode = value; DraftChanged(); });
        input = new TextBox { Text = string.IsNullOrEmpty(saved.Proxy?.Address?.AbsoluteUri) ? "" : saved.Address,
            MaxLength = 260, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 8) };
        label = new Label { Content = SettingsControls.Label(L.F("代理地址", "Proxy address"), "link-2"), Target = input, Padding = new Thickness(0, 3, 0, 5) };
        label.SetResourceReference(Control.ForegroundProperty, "Text");
        AutomationProperties.SetLabeledBy(input, label);
        AutomationProperties.SetName(input, L.F("代理地址", "Proxy address"));
        content.Children.Add(label); content.Children.Add(input);
        var actions = new WrapPanel();
        apply = ActionButton(L.F("保存代理", "Save proxy"), "check", SaveDraft);
        actions.Children.Add(apply);
        actions.Children.Add(ActionButton(L.F("打开 Windows 代理设置", "Open Windows proxy settings"), "settings-2", OpenWindowsProxy));
        content.Children.Add(actions);
        AutomationProperties.SetLiveSetting(proxyFeedback, AutomationLiveSetting.Polite);
        content.Children.Add(proxyFeedback);
        SettingsControls.Divider(content);
        content.Children.Add(SettingsControls.Heading(L.F("额外检查一个目录", "Check an additional folder"), "folder-search"));
        folderText.Margin = new Thickness(26, 0, 0, 6); content.Children.Add(folderText);
        var folders = new WrapPanel();
        pick = ActionButton(L.F("选择目录", "Choose folder"), "folder-search", () =>
        {
            if (PickFolder(L.F("选择要检查的工作空间", "Choose a workspace to check")) is { } path) SelectFolder(path);
        });
        reset = ActionButton(L.F("清除选择", "Clear selection"), "x", () => SelectFolder(null));
        folders.Children.Add(pick); folders.Children.Add(reset); content.Children.Add(folders);
        var card = SettingsControls.Card(content); card.Visibility = Visibility.Collapsed;
        return card;
    }

    private Border BuildFooter(out Button fix, out Button revert)
    {
        var grid = new DockPanel { LastChildFill = true, Margin = new Thickness(19, 10, 19, 8) };
        var actions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        fix = ActionButton(L.F("一键修复", "Repair automatically"), "zap", async () => await RepairAsync(), primary: true);
        revert = ActionButton(L.F("撤销", "Undo"), "rotate-cw", async () => await UndoAsync());
        actions.Children.Add(revert); actions.Children.Add(fix);
        DockPanel.SetDock(actions, Dock.Right); grid.Children.Add(actions);
        footerStatus.Margin = new Thickness(0, 0, 12, 5);
        footerStatus.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(footerStatus, AutomationLiveSetting.Polite);
        grid.Children.Add(footerStatus);
        var footer = new Border { Child = grid, BorderThickness = new Thickness(0, 1, 0, 0) };
        footer.SetResourceReference(Border.BackgroundProperty, "Surface");
        footer.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        return footer;
    }

    private CodexConnectionPreferences Draft => readPreferences() with { Mode = mode, Address = mode == "manual" ? address.Text.Trim() : null };
    private bool DraftEdited => Draft.Mode != readPreferences().Mode || Draft.Proxy != readPreferences().Proxy;

    private void RefreshControls()
    {
        bool ready = !busy && !demo;
        var manual = mode == "manual";
        var valid = Draft.Proxy is not null;
        address.Visibility = addressLabel.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        address.SetResourceReference(Control.BorderBrushProperty, valid || address.Text.Length == 0 ? "BorderBrush" : "Error");
        choices.IsEnabled = address.IsEnabled = !busy;
        browse.IsEnabled = offline.IsEnabled = scan.IsEnabled = webSocketTool.IsEnabled = ready;
        clear.Visibility = folder is null ? Visibility.Collapsed : Visibility.Visible;
        clear.IsEnabled = ready;
        save.IsEnabled = ready && valid && DraftEdited;
        undo.Visibility = undoRecord is null ? Visibility.Collapsed : Visibility.Visible;
        undo.IsEnabled = ready;
        repair.IsEnabled = ready && CanRepairCurrentReport();
        results.IsEnabled = !busy;
        var hint = !valid ? L.F("代理地址应为 HTTP、HTTPS 或 SOCKS5，例如 http://127.0.0.1:7890。不填写账号密码。",
            "Enter an HTTP, HTTPS, or SOCKS5 address, e.g. http://127.0.0.1:7890. Leave out credentials.")
            : DraftEdited ? L.F("当前是草稿代理。保存后才用于额度监控和一键修复。", "This is a draft proxy. Save it before using it for monitoring or automatic repair.")
            : "";
        ProxyNote(hint);
        if (report is null && !busy)
            scanStatus.Text = demo ? L.F("演示模式不会连接网络或启动 Codex。", "Demo mode does not contact the network or start Codex.") : "";
        scanStatus.Visibility = scanStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool CanRepairCurrentReport() => report is { } scanned && !DraftEdited && readPreferences() == scanned.Preferences
        && CodexHealthWorkflow.Options(scanned) != CodexRepairOptions.None;

    private void DraftChanged()
    {
        if (loadingDraft) return;
        InvalidateReport();
        RefreshControls();
    }

    private void InvalidateReport()
    {
        report = null;
        ActiveStep(0);
        results.Children.Clear();
        progress.Visibility = Visibility.Collapsed;
        scanStatus.Text = "";
        FooterNote(L.F("扫描不会修改设置。", "Scanning does not change settings."));
    }

    private void ToggleOptions()
    {
        if (busy) return;
        advanced.Visibility = advanced.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (advanced.Visibility == Visibility.Visible) advanced.BringIntoView();
    }

    internal void OpenScanSettings()
    {
        if (busy) return;
        if (advanced.Visibility != Visibility.Visible) ToggleOptions();
        else advanced.BringIntoView();
    }

    private void SaveDraft()
    {
        if (busy || demo || Draft.Proxy is not { } proxy || !DraftEdited) return;
        var old = readPreferences();
        var desired = Draft with { Address = proxy.Address?.GetLeftPart(UriPartial.Authority) };
        if (savePreferences(old, desired) is { } error) { ProxyNote(error); return; }
        undoRecord = null;
        LoadDraft(desired);
        InvalidateReport(); RefreshControls();
        ProxyNote(L.F("代理已保存，未同步的账号将重试。", "Proxy saved. Unsynced accounts will retry."));
    }

    private void LoadDraft(CodexConnectionPreferences preferences)
    {
        loadingDraft = true;
        mode = preferences.Mode;
        address.Text = preferences.Proxy?.Address?.GetLeftPart(UriPartial.Authority) ?? "";
        var tabs = choices.Children.OfType<RadioButton>().ToArray();
        for (var i = 0; i < tabs.Length; i++)
            tabs[i].IsChecked = mode == (i == 0 ? "automatic" : i == 1 ? "direct" : "manual");
        loadingDraft = false;
    }

    private void ProxyNote(string text)
    {
        proxyFeedback.Text = text;
        proxyFeedback.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenWindowsProxy()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:network-proxy") { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception) { ProxyNote(L.F("请在 Windows 设置中打开「网络和 Internet → 代理」。", "Open Network & internet → Proxy in Windows Settings.")); }
    }

    private string? PickFolder(string title)
    {
        var picker = new OpenFolderDialog { Title = title };
        return picker.ShowDialog(this) == true ? picker.FolderName : null;
    }

    internal void SelectFolder(string? path)
    {
        folder = path;
        SetFolderText();
        DraftChanged();
    }

    private void SetFolderText() => folderText.Text = folder ?? L.F("未选择 · 扫描已登记的本地项目", "Optional · registered local projects are scanned automatically");

    private static string ReadHome()
    {
        try { return AccountSwitcher.CurrentHome; }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return ""; }
    }

    private Task ScanAsync(bool offlineOnly) => WorkAsync(
        offlineOnly ? L.F("正在读取本机网络设置…", "Reading local network settings…") : L.F("正在扫描…", "Scanning…"),
        async token =>
        {
            var asked = DraftEdited ? Draft : readPreferences();
            var selected = folder;
            var total = offlineOnly ? 1 : 4;
            progress.Maximum = total;
            progress.Value = 0;
            progress.Visibility = Visibility.Visible;
            advanced.Visibility = Visibility.Collapsed;
            InvalidateBeforeScan();
            var steps = new Progress<int>(completed =>
            {
                if (closed || !busy) return;
                progress.Value = Math.Max(completed, progress.Value);
                scanStatus.Text = L.F("扫描进度：{0} / {1}", "Scan progress: {0} / {1}", progress.Value, total);
            });
            var next = await workflow.ScanAsync(asked, ReadHome(), selected, offlineOnly, steps, token);
            if (!closed) Present(next, animate: true);
        });

    private void InvalidateBeforeScan()
    {
        report = null;
        ActiveStep(0);
        results.Children.Clear();
        scroll.ScrollToTop();
    }

    private Task RepairAsync()
    {
        if (report is not { } scanned || !CanRepairCurrentReport()) return Task.CompletedTask;
        return WorkAsync(L.F("正在验证修复方案…", "Verifying repairs…"), async token =>
        {
            ActiveStep(2);
            // Leave the previous results visible until there is verified evidence to replace them.
            var review = await Task.Run(() => workflow.ReviewRepairsAsync(scanned, token), token);
            if (closed) return;
            if (review.Recommended == scanned.Preferences)
            {
                Present(review.Report, animate: review.CheckedAgain);
                var resolved = ResolvedCount(scanned, review.Report);
                FooterNote(resolved > 0
                    ? L.F("重试后恢复 {0} 项；未更改设置。", "Retry recovered {0}; settings were unchanged.", resolved)
                    : L.F("未找到通过验证的修复；保留原设置。", "No repair passed verification. Settings were unchanged."),
                    resolved > 0 ? "DataTeal" : "Warning");
                return;
            }
            footerStatus.Text = L.F("正在复查候选设置，尚未保存…", "Rechecking the candidate settings before saving…");
            var verified = await workflow.ScanAsync(review.Recommended, scanned.Home, scanned.Local?.Selected?.Path, false, null, token);
            if (closed) return;
            if (!CodexHealthWorkflow.VerifiesChange(scanned, verified))
            {
                Present(scanned);
                FooterNote(L.F("候选设置复查未通过，未修改原设置。", "The candidate failed verification. The original settings were not changed."), "Warning");
                return;
            }
            if (savePreferences(scanned.Preferences, review.Recommended) is { } error) { footerStatus.Text = error; return; }
            undoRecord = (scanned.Preferences, review.Recommended);
            LoadDraft(review.Recommended);
            Present(verified, animate: true);
            ActiveStep(2);
            FooterNote(L.F("已修复并复查 {0} 项。", "Repaired and verified: {0}.", ResolvedCount(scanned, verified)), "DataTeal");
        });
    }

    private Task UndoAsync()
    {
        if (undoRecord is not { } change) return Task.CompletedTask;
        return WorkAsync(L.F("正在恢复设置…", "Restoring settings…"), async token =>
        {
            if (savePreferences(change.After, change.Before) is { } error) { footerStatus.Text = error; return; }
            undoRecord = null; LoadDraft(change.Before);
            var refreshed = await workflow.ScanAsync(change.Before, ReadHome(), folder, false, null, token);
            if (closed) return;
            Present(refreshed);
            footerStatus.Text = L.F("已恢复修复前的 CodexQuota 设置。", "Restored the CodexQuota settings from before repair.");
        });
    }

    private async Task WorkAsync(string description, Func<CancellationToken, Task> work)
    {
        if (busy || demo) return;
        var token = lifetime.Token;
        busy = true;
        scanStatus.Text = description;
        FooterNote(description);
        RefreshControls();
        try { await work(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            if (!closed) footerStatus.Text = L.F("操作未完成。确认目录和设置可访问后重试。", "Could not finish. Check access to the folder and settings, then try again.");
        }
        finally
        {
            busy = false;
            if (!closed)
            {
                progress.Visibility = Visibility.Collapsed;
                scanStatus.Text = report is null ? "" : ScanCompleteText(report);
                RefreshControls();
            }
        }
    }

    private void ActiveStep(int active)
    {
        for (var i = 0; i < steps.Length; i++)
            steps[i].SetResourceReference(Border.BackgroundProperty, i == active ? "SelectedFill" : "SidebarFill");
    }

    private void FooterNote(string value, string color = "Muted")
    {
        footerStatus.Text = value;
        footerStatus.SetResourceReference(TextBlock.ForegroundProperty, color);
    }

    private static TextBlock Copy(string value, int size, bool muted = false, string? color = null, bool bold = false)
    {
        var block = DialogLayout.Text(value, size, muted);
        block.Margin = new Thickness(0);
        if (color is not null) block.SetResourceReference(TextBlock.ForegroundProperty, color);
        if (bold) block.FontWeight = FontWeights.SemiBold;
        return block;
    }

    private static Border IconTile(string icon, string color, double side = 32, double glyphSize = 17)
    {
        var glyph = new AppIcon { Kind = icon, Width = glyphSize, Height = glyphSize };
        glyph.SetResourceReference(AppIcon.ForegroundProperty, color);
        var tile = new Border { Width = side, Height = side, Child = glyph, CornerRadius = new CornerRadius(side / 4), VerticalAlignment = VerticalAlignment.Top };
        tile.SetResourceReference(Border.BackgroundProperty, "SelectedFill");
        return tile;
    }

    private static Border Stage(string number, string title)
    {
        var text = new WrapPanel();
        var index = Copy(number, 11, color: "DataBlue", bold: true); index.Margin = new Thickness(0, 0, 7, 0);
        text.Children.Add(index); text.Children.Add(Copy(title, 12, bold: true));
        var stage = new Border { Child = text, CornerRadius = new CornerRadius(8), Padding = new Thickness(9, 6, 7, 6), Margin = new Thickness(0, 0, 5, 0) };
        stage.SetResourceReference(Border.BackgroundProperty, "SidebarFill");
        return stage;
    }

    private Button ActionButton(string title, string icon, Action action, bool primary = false)
    {
        var button = SettingsControls.Action(title, icon, action);
        button.Padding = new Thickness(12, 8, 12, 8);
        if (primary)
        {
            button.Style = (Style)FindResource("GuidePrimaryButton");
            button.ContentTemplate = null; // The guide's default template expects plain text.
        }
        return button;
    }

    private void RevealResults(bool animate)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (closed || report is null) return;
            if (results.Children.Count > 0 && results.Children[0] is FrameworkElement heading)
            {
                UpdateLayout();
                heading.BringIntoView(new Rect(0, 0, heading.ActualWidth, Math.Min(heading.ActualHeight, 85)));
            }
            if (animate && SystemParameters.ClientAreaAnimation)
                results.BeginAnimation(OpacityProperty, new DoubleAnimation(.25, 1, TimeSpan.FromMilliseconds(170))
                { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        });
    }
}
