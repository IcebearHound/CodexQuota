using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Quota.Core;

namespace Quota.Desktop;

internal sealed class UpdatePromptWindow : Window
{
    internal static Window RateLimited(Window owner, string phase, Version? latest, Action openDownloads)
    {
        var window = DialogLayout.Create(owner, L.F("GitHub 更新检查限流", "GitHub update checks are rate limited"), 440);
        window.ShowActivated = false;
        window.Topmost = owner.Topmost;
        var content = new StackPanel { Margin = new Thickness(22, 15, 22, 4) };
        var message = latest is not null
            ? L.F("最新正式版为 {0}。可前往 GitHub 下载 Windows x64 安装包，手动升级。", "Version {0} is available. Open GitHub to download the Windows x64 installer and update manually.", latest)
            : phase == "current"
                ? L.F("备用渠道已确认当前是最新正式版。可前往 GitHub 查看发布说明。", "The fallback feed confirmed you're up to date. You can view the release on GitHub.")
                : L.F("前往 GitHub 查看最新正式版。如有新版，请下载安装包。", "Visit GitHub to check the latest stable release and download the installer if a newer version is available.");
        content.Children.Add(DialogLayout.Text(message, 13));
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(22, 8, 22, 17) };
        var later = new Button { Content = L.F("稍后", "Later"), Margin = new Thickness(0, 0, 8, 0) };
        later.Click += (_, _) => window.Close(); actions.Children.Add(later);
        var open = new Button { Content = L.F("前往 GitHub", "Open GitHub"), FontWeight = FontWeights.SemiBold };
        open.SetResourceReference(Control.ForegroundProperty, "Accent");
        open.SetResourceReference(Control.BorderBrushProperty, "Accent");
        open.Click += (_, _) => { window.Close(); openDownloads(); }; actions.Children.Add(open);
        DialogLayout.Frame(window, content, null, actions);
        return window;
    }

    internal UpdatePromptWindow(Window owner, Version current, AppUpdate update, AppUpdateState state,
        Func<Task> install, Func<Task> elevate, Action skip, Action neverRemind, Action cancel, Action openDownloads)
    {
        DialogLayout.Configure(this, owner, L.F("发现新版本", "Update available"), 476);
        ShowActivated = false;
        Topmost = Owner?.Topmost == true;
        var content = new StackPanel { Margin = new Thickness(22, 17, 22, 2) };

        var version = DialogLayout.Text($"Codex Quota {update.Version}", 24);
        version.FontWeight = FontWeights.SemiBold;
        version.Margin = new Thickness(0, 0, 0, 5);
        content.Children.Add(version);
        var metadata = L.F("当前版本 {0}  ·  下载 {1:N1} MB", "Installed: {0}  ·  Download: {1:N1} MB",
            current, update.Size / (1024d * 1024));
        if (update.PublishedAt is { } published)
        {
            var culture = CultureInfo.GetCultureInfo(L.Language);
            metadata += "  ·  " + published.ToLocalTime().ToString("d", culture);
        }
        content.Children.Add(DialogLayout.Text(metadata, 12, true));

        var notes = new StackPanel();
        var label = DialogLayout.Text(L.F("更新摘要", "What’s new"), 13);
        label.FontWeight = FontWeights.SemiBold;
        notes.Children.Add(label);
        var summary = Summarize(update.ReleaseNotes);
        var description = DialogLayout.Text("", 13);
        description.Text = summary.Length > 0 ? summary : L.F("暂无更新摘要。", "No update summary available.");
        description.LineHeight = 20;
        description.Margin = new Thickness(0);
        notes.Children.Add(description);
        var noteCard = new Border { Child = notes, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(13, 11, 13, 12), Margin = new Thickness(0, 5, 0, 6) };
        noteCard.SetResourceReference(Border.BackgroundProperty, "Surface");
        noteCard.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        content.Children.Add(noteCard);

        var details = new Button { Content = L.F("在 GitHub 查看完整发布说明 ↗", "Full release notes on GitHub ↗"),
            HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 5, 6, 5), Margin = new Thickness(-6, 0, 0, 10) };
        details.SetResourceReference(StyleProperty, "QuietButton");
        details.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(update.ReleaseUri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Win32Exception)
            {
                DialogLayout.Alert(this, L.F("无法打开浏览器", "Couldn’t open the browser"), update.ReleaseUri.AbsoluteUri);
            }
        };
        content.Children.Add(details);

        Binding Bind(string property) => new(property) { Source = state };
        void VisibleWhen(FrameworkElement element, string property)
            => element.SetBinding(VisibilityProperty, new Binding(property) { Source = state, Converter = new BoolVisibility() });

        var footer = new StackPanel { Margin = new Thickness(22, 8, 22, 17) };
        var status = DialogLayout.Text("", 12, true);
        status.SetBinding(TextBlock.TextProperty, Bind(nameof(AppUpdateState.PromptMessage)));
        footer.Children.Add(status);
        var progress = new ProgressBar { Maximum = 100, Margin = new Thickness(0, 0, 0, 9) };
        System.Windows.Automation.AutomationProperties.SetName(progress, L.F("下载进度", "Download progress"));
        progress.SetBinding(ProgressBar.ValueProperty, Bind(nameof(AppUpdateState.Percent)));
        VisibleWhen(progress, nameof(AppUpdateState.CanCancel));
        footer.Children.Add(progress);

        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
        var neverButton = new Button { Content = L.F("永不提醒", "Never remind me"), Margin = new Thickness(0, 0, 8, 0) };
        neverButton.SetResourceReference(StyleProperty, "QuietButton");
        neverButton.Click += (_, _) => { if (ConfirmNeverRemind()) neverRemind(); };
        VisibleWhen(neverButton, nameof(AppUpdateState.CanManageReminders));
        actions.Children.Add(neverButton);
        var skipButton = new Button { Content = L.F("跳过本次更新", "Skip this update"), Margin = new Thickness(0, 0, 8, 0) };
        skipButton.Click += (_, _) => { skip(); Close(); };
        VisibleWhen(skipButton, nameof(AppUpdateState.CanManageReminders));
        actions.Children.Add(skipButton);
        var updateButton = new Button { Content = L.F("下载并更新", "Download and update"), FontWeight = FontWeights.SemiBold };
        updateButton.SetResourceReference(Control.BackgroundProperty, "SelectedFill");
        updateButton.SetResourceReference(Control.ForegroundProperty, "Accent");
        updateButton.SetResourceReference(Control.BorderBrushProperty, "Accent");
        updateButton.Click += async (_, _) => await install();
        VisibleWhen(updateButton, nameof(AppUpdateState.CanInstall));
        actions.Children.Add(updateButton);
        var downloadInstaller = new Button { Content = L.F("打开 GitHub 下载页", "Open GitHub downloads"), Margin = new Thickness(0, 0, 8, 0) };
        downloadInstaller.Click += (_, _) => openDownloads();
        VisibleWhen(downloadInstaller, nameof(AppUpdateState.NeedsAdministrator));
        actions.Children.Add(downloadInstaller);
        var retry = new Button { Content = L.F("以管理员身份重试", "Retry as administrator"), FontWeight = FontWeights.SemiBold };
        retry.SetResourceReference(Control.ForegroundProperty, "Accent");
        retry.SetResourceReference(Control.BorderBrushProperty, "Accent");
        retry.Click += async (_, _) => await elevate();
        VisibleWhen(retry, nameof(AppUpdateState.NeedsAdministrator));
        actions.Children.Add(retry);
        var cancelButton = new Button { Content = L.F("取消下载", "Cancel download") };
        cancelButton.Click += (_, _) => cancel();
        VisibleWhen(cancelButton, nameof(AppUpdateState.CanCancel));
        actions.Children.Add(cancelButton);
        footer.Children.Add(actions);
        DialogLayout.Frame(this, content, null, footer);
    }

    private bool ConfirmNeverRemind()
    {
        var dialog = DialogLayout.Create(this, L.F("关闭更新提醒？", "Turn off update reminders?"), 420);
        dialog.Owner = this;
        dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        dialog.Topmost = Topmost;
        var content = new StackPanel { Margin = new Thickness(22, 16, 22, 6) };
        var warning = DialogLayout.Text(L.F("不建议关闭更新提醒", "Not recommended"), 20);
        warning.FontWeight = FontWeights.Bold;
        warning.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        content.Children.Add(warning);
        content.Children.Add(DialogLayout.Text(L.F(
            "关闭后，你可能错过功能修复和针对严重安全漏洞的更新。你仍可在「设置 → 通用 → 版本与更新」手动检查或重新开启提醒。",
            "You could miss bug fixes and critical security updates. You can still check manually or turn reminders back on in Settings → General → Version and updates.")));

        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(22, 0, 22, 17) };
        var disable = new Button { Content = L.F("确认关闭", "Turn off reminders"), Margin = new Thickness(0, 0, 8, 0) };
        disable.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(disable);
        var keep = new Button { Content = L.F("保留提醒", "Keep reminders"), IsDefault = true, IsCancel = true, FontWeight = FontWeights.SemiBold };
        keep.SetResourceReference(Control.BackgroundProperty, "SelectedFill");
        keep.SetResourceReference(Control.BorderBrushProperty, "Accent");
        keep.Click += (_, _) => dialog.DialogResult = false;
        actions.Children.Add(keep);
        DialogLayout.Frame(dialog, content, null, actions);
        dialog.Loaded += (_, _) => keep.Focus();
        return dialog.ShowDialog() == true;
    }

    private static string Summarize(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        const int limit = 460;
        // Only a bounded plain-text excerpt is rendered; release markup and embedded URLs are never loaded.
        using var reader = new StringReader(markdown[..Math.Min(markdown.Length, 8192)]);
        var lines = new List<string>();
        var remaining = limit;
        var fenced = false;
        while (reader.ReadLine() is { } value)
        {
            var line = value.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            { fenced = !fenced; continue; }
            if (fenced || line.Length == 0 || line[0] is '#' or '<' || line is "---" or "***") continue;
            line = Regex.Replace(line, @"!\[[^\]]*\]\([^)]*\)", "");
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]*\)", "$1");
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                line = "• " + line[2..];
            line = line.Replace("`", "").Replace("**", "").Replace("__", "").Trim();
            if (line.Length == 0) continue;
            if (lines.Count == 5) { lines.Add("…"); break; }
            if (line.Length > remaining)
            {
                var end = remaining > 0 && char.IsHighSurrogate(line[remaining - 1]) ? remaining - 1 : remaining;
                lines.Add(line[..end].TrimEnd() + "…");
                break;
            }
            lines.Add(line);
            remaining -= line.Length;
        }
        return string.Join(Environment.NewLine, lines);
    }
}
