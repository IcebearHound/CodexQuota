using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private bool storageCleaning;
    private TextBlock? storageCleanupFeedback;
    private (StorageCleanupResult Files, int Notifications, int Browsers)? lastStorageCleanup;

    private void BuildStorageCleanup(Panel body)
    {
        var section = SettingsDetails(body, "cleanup", L.F("垃圾清理", "Clean up storage"), "trash-2",
            () => storageCleaning ? L.F("正在清理…", "Cleaning up…") : StorageCleanupMessage()
                ?? L.F("日志、缓存、更新包与历史通知", "Logs, caches, update packages and notification history"));
        section.Children.Add(DialogLayout.Text(
            L.F("清除 CodexQuota 的日志、更新包、临时下载、缓存和历史通知。保留登录、设置、用量统计和更新恢复备份。",
                "Remove CodexQuota logs, update packages, temporary downloads, caches and notification history. Sign-ins, settings, usage statistics and update recovery backups stay."), 12, true));
        var clean = SettingsControls.Action(L.F("一键清理", "Clean up now"), "trash-2", async () => await RunStorageCleanupAsync(), primary: true);
        clean.IsEnabled = !storageCleaning;
        section.Children.Add(clean);
        if (storageCleaning)
        {
            var progress = new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new Thickness(0, 4, 0, 6) };
            AutomationProperties.SetName(progress, L.F("清理进度", "Cleanup progress"));
            section.Children.Add(progress);
        }
        storageCleanupFeedback = null;
        var message = storageCleaning ? L.F("正在清理…", "Cleaning up…") : StorageCleanupMessage();
        if (message is not null)
        {
            var feedback = DialogLayout.Text(message, 12, true);
            AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
            section.Children.Add(feedback);
            storageCleanupFeedback = feedback;
        }
    }

    private string? StorageCleanupMessage()
    {
        if (lastStorageCleanup is not { } last) return null;
        var (files, alerts, browsers) = last;
        var summary = files.Files != 0 || alerts != 0
            ? L.F("已删除文件：{0} 个（{1}）\n已清空通知：{2} 条", "Files removed: {0} ({1})\nNotifications cleared: {2}",
                files.Files, FormatCleanupSize(files.Bytes), alerts)
            : files.Skipped == 0 && browsers == 0 ? L.F("没有可清理的文件或历史通知。", "No files or notification history to clean.") : null;
        if (browsers > 0)
            summary = Append(L.F("已清理 API 网页缓存：{0} 个档案", "API web caches cleared: {0}", browsers));
        if (files.Skipped > 0)
            summary = Append(L.F("有 {0} 处正在使用或无法清理，可稍后重试。", "{0} locations were busy or could not be cleaned. Try again later.", files.Skipped));
        return summary;

        string Append(string detail) => summary is null ? detail : summary + "\n" + detail;
    }

    private static string FormatCleanupSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.##} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.##} KB",
        _ => $"{bytes} B"
    };

    private async Task RunStorageCleanupAsync()
    {
        if (storageCleaning || exiting || !DialogLayout.Confirm(settingsWindow ?? AccountDialogOwner,
            L.F("一键清理", "Clean up storage?"),
            L.F("日志、缓存、应用下载的更新包和历史通知将永久删除。账号、登录、设置、用量统计和更新恢复备份会保留。不会扫描 Windows 的下载文件夹。",
                "Logs, caches, app-downloaded update files and notification history will be permanently removed. Sign-ins, settings, usage statistics and recovery backups are kept. Your Windows Downloads folder is not scanned."),
            L.F("确认清理", "Clean up"))) return;

        storageCleaning = true; RenderStorageFeedback();
        var skipUpdates = updateDownload is not null || appUpdateState.Phase == "installing";
        var result = new StorageCleanupResult();
        var browserCount = 0;
        try
        {
            var token = lifetime.Token;
            result = await Task.Run(() =>
            {
                var files = StorageCleanup.ProfileFiles(store.Root, token);
                if (demo) return files; // Never clean shared production storage from a demo profile.
                files += skipUpdates ? new(0, 0, 1) : CleanupStep(() => UpdateRunner.ClearStorage(token));
                return files + CleanupStep(() => ClearInstallerLogs(token));
            }, token);

            if (!demo)
            {
                var parent = new WindowInteropHelper(this).Handle;
                foreach (var account in accounts.Where(account => account.Record.IsApi).ToArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (apiLoginWindow is not null || account.IsRefreshing)
                    { result += new StorageCleanupResult(0, 0, 1); continue; }
                    if (!accounts.Contains(account)) continue;
                    try
                    {
                        if (await ApiBillingBrowser.ClearSavedDiskCacheAsync(store, account.Record.Id, parent, token)) browserCount++;
                    }
                    catch (Exception error) when (ApiBillingBrowser.IsExpectedFailure(error))
                    { result += new StorageCleanupResult(0, 0, 1); }
                }
            }
            token.ThrowIfCancellationRequested();
            var previousCount = Inbox.Entries.Count;
            var history = Inbox.Clear();
            result += history;
            if (history.Skipped == 0)
            {
                resetNotices.Clear(); attentionNotification?.Dismiss(); resetPopup?.Close();
            }
            if (Application.Current is App { QuotaNotifications: { } toasts } && !toasts.ClearHistory())
                result += new StorageCleanupResult(0, 0, 1);
            lastStorageCleanup = (result, previousCount - Inbox.Entries.Count, browserCount);
        }
        catch (OperationCanceledException) when (exiting) { }
        finally { storageCleaning = false; if (!exiting) RenderStorageFeedback(); }
    }

    private void RenderStorageFeedback()
    {
        if (settingsPage != "通用" || settingsWindow is not { } owner) return;
        QueueSettingsRender();
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (settingsPage == "通用" && ReferenceEquals(settingsWindow, owner))
                storageCleanupFeedback?.BringIntoView();
        });
    }

    private static StorageCleanupResult CleanupStep(Func<StorageCleanupResult> clean)
    {
        try { return clean(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return new(0, 0, 1); }
    }

    private static StorageCleanupResult ClearInstallerLogs(CancellationToken token)
    {
        // The same entry reservation as the Inno Setup frontend. Holding it also
        // prevents a new interactive installer from opening these files mid-cleanup.
        using var setup = new Mutex(false, @"Global\CodexQuota.Setup.8C81BC4F-02B9-4ABA-B753-43F5DAB69893.Entry", out var reserved);
        return reserved ? StorageCleanup.SetupLogs(Path.GetTempPath(), token) : new(0, 0, 1);
    }
}
