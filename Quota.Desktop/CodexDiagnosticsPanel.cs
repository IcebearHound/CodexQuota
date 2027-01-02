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
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Quota.Core;

namespace Quota.Desktop;

internal sealed partial class CodexDiagnosticsPanel : UserControl, IDisposable
{
    private readonly CodexHealthWorkflow workflow;
    private readonly Func<CodexConnectionPreferences> readPreferences;
    private readonly Func<CodexConnectionPreferences, CodexConnectionPreferences, string?> savePreferences;
    private readonly CancellationTokenSource lifetime;
    private readonly StackPanel results = new();
    private readonly TextBlock footerStatus = Copy("", 14, true);
    private readonly TextBlock proxyFeedback = Copy("", 14, true);
    private readonly TextBlock folderText = Copy("", 14, true);
    private readonly Border advanced;
    private readonly ProgressBar progress = new() { Maximum = 4, Height = 4, Visibility = Visibility.Collapsed };
    private readonly Button scan, offline, repair, undo, save, browse, clear;
    private readonly TextBox address;
    private readonly Label addressLabel;
    private readonly Panel choices;
    private readonly bool demo;
    private readonly Func<WrapPanel>? profileActions;
    private readonly ContentControl profileTools = new() { Margin = new Thickness(46, 2, 0, 0) };
    private CodexProfileCheck? lastProfile;
    internal event Action<CodexProfileCheck>? ProfileChecked;
    private CodexScanReport? report;
    private (CodexConnectionPreferences Before, CodexConnectionPreferences After)? undoRecord;
    private string mode;
    private string? folder;
    private bool busy, closed, loadingDraft;

    internal CodexDiagnosticsPanel(bool demo, Func<CodexConnectionPreferences> readPreferences,
        Func<CodexConnectionPreferences, CodexConnectionPreferences, string?> savePreferences, CancellationToken token,
        CodexHealthWorkflow? workflow = null, Func<WrapPanel>? profileActions = null)
    {
        this.demo = demo; this.readPreferences = readPreferences; this.savePreferences = savePreferences;
        this.workflow = workflow ?? new();
        this.profileActions = profileActions;
        RefreshProfileActions();
        var saved = readPreferences();
        mode = saved.Mode;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var body = new StackPanel { Margin = new Thickness(0, 2, 10, 16), MaxWidth = 740 };
        body.Children.Add(BuildHero(out scan, out offline, out repair, out undo));
        body.Children.Add(BuildChecklist());
        if (!demo && profileActions is not null) Loaded += (_, _) => RefreshHangHistory();
        advanced = BuildOptions(saved, out choices, out addressLabel, out address, out save, out browse, out clear);
        body.Children.Add(advanced);
        body.Children.Add(results);
        Content = body;
        address.TextChanged += (_, _) => DraftChanged();
        SetFolderText();
        InvalidateReport();
        RefreshControls();
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private Border BuildHero(out Button start, out Button local, out Button fix, out Button revert)
    {
        var stack = new StackPanel();
        var top = new Grid();
        top.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new());
        top.Children.Add(IconTile("shield-check", "DataTeal", 54, 28));
        var text = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var title = Copy(L.T(MainWindow.DiagnosticsPage), 26, bold: true);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        text.Children.Add(title); text.Children.Add(footerStatus);
        AutomationProperties.SetLiveSetting(footerStatus, AutomationLiveSetting.Polite);
        Grid.SetColumn(text, 1); top.Children.Add(text); stack.Children.Add(top);
        var actions = new WrapPanel { Margin = new Thickness(0, 15, 0, 0) };
        start = ActionButton(L.F("开始扫描", "Start scan"), "activity", async () => await ScanAsync(offlineOnly: false), primary: true);
        fix = ActionButton(L.F("一键修复", "Repair automatically"), "zap", async () => await RepairAsync(), primary: true);
        revert = ActionButton(L.F("撤销", "Undo"), "rotate-cw", async () => await UndoAsync());
        local = ActionButton(L.F("仅检查本机", "Local checks only"), "monitor", async () => await ScanAsync(offlineOnly: true));
        actions.Children.Add(start); actions.Children.Add(fix); actions.Children.Add(revert); actions.Children.Add(local);
        actions.Children.Add(ActionButton(L.F("扫描设置", "Scan settings"), "settings-2", ToggleOptions));
        stack.Children.Add(actions);
        progress.Margin = new Thickness(0, 7, 0, 0);
        stack.Children.Add(progress);
        var card = SettingsControls.Card(stack, 20);
        card.CornerRadius = new CornerRadius(15);
        return card;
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
        browse.IsEnabled = offline.IsEnabled = scan.IsEnabled = ready;
        clear.Visibility = folder is null ? Visibility.Collapsed : Visibility.Visible;
        clear.IsEnabled = ready;
        save.IsEnabled = ready && valid && DraftEdited;
        undo.Visibility = undoRecord is null ? Visibility.Collapsed : Visibility.Visible;
        undo.IsEnabled = ready;
        repair.IsEnabled = ready && CanRepairCurrentReport();
        repair.Visibility = repair.IsEnabled || busy && report is not null ? Visibility.Visible : Visibility.Collapsed;
        scan.Style = (Style)FindResource(repair.Visibility == Visibility.Visible ? "DiagnosticsSecondary" : "GuidePrimaryButton");
        AutomationProperties.SetName(scan, report is null ? L.F("开始扫描", "Start scan") : L.F("重新扫描", "Scan again"));
        scan.Content = SettingsControls.Label(AutomationProperties.GetName(scan), "activity", 14);
        results.IsEnabled = profileTools.IsEnabled = !busy;
        foreach (var row in checklist.Values) row.Issues.IsEnabled = !busy;
        var hint = !valid ? L.F("代理地址应为 HTTP、HTTPS 或 SOCKS5，例如 http://127.0.0.1:7890。不填写账号密码。",
            "Enter an HTTP, HTTPS, or SOCKS5 address, e.g. http://127.0.0.1:7890. Leave out credentials.")
            : DraftEdited ? L.F("当前是草稿代理。保存后才用于额度监控和一键修复。", "This is a draft proxy. Save it before using it for monitoring or automatic repair.")
            : "";
        ProxyNote(hint);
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
        ResetChecklist();
        if (lastProfile is { } profile) RenderProfile(profile);
        results.Children.Clear();
        progress.Visibility = Visibility.Collapsed;
        FooterNote(demo ? L.F("演示模式", "Demo mode") : L.F("尚未扫描", "Ready to scan"));
    }

    private void ToggleOptions()
    {
        if (busy) return;
        advanced.Visibility = advanced.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (advanced.Visibility == Visibility.Visible) advanced.BringIntoView();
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
        return picker.ShowDialog(Window.GetWindow(this)) == true ? picker.FolderName : null;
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
        offlineOnly ? L.F("正在检查本机…", "Checking this device…") : L.F("正在扫描…", "Scanning…"),
        async token =>
        {
            if (profileActions is not null) RefreshHangHistory();
            var asked = DraftEdited ? Draft : readPreferences();
            var selected = folder;
            progress.Maximum = offlineOnly ? 2 : checklist.Count;
            progress.Value = 0;
            progress.Visibility = Visibility.Visible;
            advanced.Visibility = Visibility.Collapsed;
            InvalidateBeforeScan();
            var updates = new Progress<CodexScanUpdate>(update =>
            {
                if (closed || !busy || report is not null) return;
                SetCheck(update.Check, update.State);
                progress.Value = checklist.Count(pair => (!offlineOnly || pair.Key is CodexScanCheck.System or CodexScanCheck.Profile)
                    && pair.Value.State is CodexScanState.Passed or CodexScanState.Attention or CodexScanState.Skipped);
            });
            if (offlineOnly) foreach (var check in checklist.Keys.Where(check => check is not (CodexScanCheck.System or CodexScanCheck.Profile))) SetCheck(check, CodexScanState.Skipped);
            var next = await workflow.ScanAsync(asked, ReadHome(), selected, offlineOnly, updates, token);
            if (!closed) Present(next, animate: true);
        });

    private void InvalidateBeforeScan()
    {
        report = null;
        ResetChecklist();
        results.Children.Clear();
    }

    private Task RepairAsync()
    {
        if (report is not { } scanned || !CanRepairCurrentReport()) return Task.CompletedTask;
        return WorkAsync(L.F("正在验证修复方案…", "Verifying repairs…"), async token =>
        {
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
        if (busy || demo || closed) return;
        var token = lifetime.Token;
        busy = true;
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
                RefreshControls();
            }
        }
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

    private Button ActionButton(string title, string icon, Action action, bool primary = false)
    {
        var button = SettingsControls.Action(title, icon, action);
        button.Content = SettingsControls.Label(title, icon, 14);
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
            if (animate && SystemParameters.ClientAreaAnimation)
                foreach (var row in checklist.Values.Where(row => row.Issues.Visibility == Visibility.Visible))
                    row.Issues.BeginAnimation(OpacityProperty, new DoubleAnimation(.4, 1, TimeSpan.FromMilliseconds(170))
                    { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        });
    }
}
