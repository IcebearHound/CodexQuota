using System;
using System.Windows;
using System.Windows.Controls;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private void BuildProfileRecovery(Panel body)
    {
        var section = SettingsDetails(body, "profile", L.F("Codex 个人资料修复", "Codex profile repair"), "shield-check",
            () => L.F("启动时反复报错？备份、重建或还原个人资料。", "Back up, rebuild or restore a profile after repeated startup errors."));
        section.Children.Add(DialogLayout.Text(
            L.F("仅在启动时反复提示个人资料错误时使用。先按 Ctrl+Q 退出 Codex。重建后，内置浏览器中的网站可能需要重新登录。",
                "For recurring profile errors at startup. Quit Codex with Ctrl+Q first. Websites in the built-in browser may require signing in again."), 12, true));
        section.Children.Add(ProfileActions());
    }

    private WrapPanel ProfileActions()
    {
        var buttons = new WrapPanel { IsEnabled = !demo };
        buttons.Children.Add(SettingsControls.Action(L.F("备份并重建", "Back up and rebuild"), "refresh-cw", () => RecoverProfile(null)));
        if (!demo && CodexProfileRecovery.LastBackup is { } backup)
            buttons.Children.Add(SettingsControls.Action(L.F("还原上次备份", "Restore last backup"), "rotate-cw", () => RecoverProfile(backup)));
        return buttons;
    }

    private async void RecoverProfile(DateTime? backup)
    {
        if (demo || exiting) return;
        var title = L.F("Codex 个人资料修复", "Codex profile repair");
        if (UpdateWouldInterruptAccountChanges || syncingCcSwitch || frenzy is not null || appUpdateState.Phase == "installing")
        {
            DialogLayout.Alert(AccountDialogOwner, title, L.F("请先结束狂暴模式，等待账号操作或更新完成。",
                "Stop Frenzy and wait for account operations or updates to finish first."));
            return;
        }
        switching = true;
        try
        {
            var description = backup is { } time
                ? L.F("将当前浏览器资料另存后，还原 {0:yyyy-MM-dd HH:mm:ss} 的备份，并打开 Codex。",
                    "Save the current browser profile separately, restore the backup from {0:yyyy-MM-dd HH:mm:ss}, and open Codex.", time)
                : L.F("将商店版和旧版的浏览器资料改名备份，再打开 Codex 重建资料。内置浏览器的网站可能需要重新登录。",
                    "Move the Store and legacy browser profiles to a backup, then open Codex to rebuild them. You may need to sign in to websites again.");
            description += L.F("\n\n请先保存工作，按 Ctrl+Q 完全退出 Codex，再确认。不会改动 .codex 中的账号认证和会话。",
                "\n\nSave your work and quit Codex with Ctrl+Q before confirming. Sign-in and chat files in .codex stay unchanged.");
            if (!DialogLayout.Confirm(AccountDialogOwner, title, description,
                    backup is null ? L.F("备份并重建", "Back up and rebuild") : L.F("还原", "Restore"))) return;
            ShowNotice(L.F("正在处理浏览器资料并检查 Codex 启动…", "Updating the browser profile and checking Codex startup…"),
                includeInHistory: false, destination: NotificationDestination.ProfileRepair);
            var result = await CodexProfileRecovery.RunAsync(backup);
            if (exiting) return;
            QueueSettingsRender();
            diagnosticsPanel?.RefreshProfileActions();
            CheckProfile();
            var done = backup is null ? L.F("原资料已备份。", "Original profile backed up. ") : L.F("备份已还原。", "Backup restored. ");
            var message = result switch
            {
                ProfileRecoveryResult.Verified => done + L.F("Codex 主窗口已打开，启动检查通过。", "Codex opened and passed its startup check."),
                ProfileRecoveryResult.DesktopRunning => L.F("请按 Ctrl+Q 完全退出 Codex 后重试。", "Quit Codex with Ctrl+Q and try again."),
                ProfileRecoveryResult.Busy => L.F("个人资料仍被占用或无法访问。请稍后重试。", "The profile is still in use or inaccessible. Try again later."),
                ProfileRecoveryResult.Unavailable => L.F("未找到商店版 Codex 的启动入口。", "The Store Codex launch entry is missing."),
                ProfileRecoveryResult.NoProfile => L.F("未找到可备份的浏览器资料。", "No browser profile was found to back up."),
                ProfileRecoveryResult.NoBackup => L.F("备份已变化或不完整，未还原。", "The backup changed or is incomplete. Nothing was restored."),
                ProfileRecoveryResult.Interrupted => L.F("操作未完成。请保留 Codex.QuotaBackups 目录及其中的文件。", "Recovery interrupted. Keep the Codex.QuotaBackups folders and their contents."),
                ProfileRecoveryResult.StartupDialog => done + L.F("仍检测到启动弹窗。请处理弹窗并保留截图。", "A startup dialog appeared. Check it and keep a screenshot."),
                ProfileRecoveryResult.Unverified => done + L.F("未通过启动检查。请从开始菜单检查 Codex。", "Startup could not be verified. Open Codex from Start to check."),
                _ => L.F("操作失败。请确认 Codex 已退出、资料目录可写且未使用链接。", "Check that Codex is closed and the profile folders are writable and not linked.")
            };
            ShowNotice(message, destination: NotificationDestination.ProfileRepair);
            if (result != ProfileRecoveryResult.Verified) DialogLayout.Alert(AccountDialogOwner, title, message);
        }
        finally { switching = false; }
    }
}
