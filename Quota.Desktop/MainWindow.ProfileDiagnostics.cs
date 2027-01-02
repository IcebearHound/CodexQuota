using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private readonly CodexProfileDiagnostics profileDiagnostics = new();
    private CodexProfileCheck profileStatus;
    private bool profileReading, profileReadAgain;
    private CodexProfileCheck? profileNotified;
    private DialogOpened? dialogOpened;
    private nint dialogHook;
    internal const string ProfileWarningKey = "codex/profile-error";
    internal const string HangWarningKey = "codex/hang";

    private void StartProfileMonitor()
    {
        // Pick up short-lived native dialogs even when the user starts Codex
        // outside the switcher. The normal background tick also covers a missed hook.
        const uint dialogStart = 0x0010, skipOwnProcess = 0x0002;
        dialogOpened = (_, _, window, _, _, _, _) =>
        {
            if (window != 0 && !exiting) Dispatcher.InvokeAsync(CheckProfile);
        };
        dialogHook = SetWinEventHook(dialogStart, dialogStart, 0, dialogOpened, 0, 0, skipOwnProcess);
        CheckProfile();
    }

    private void StopProfileMonitor()
    {
        if (dialogHook != 0) UnhookWinEvent(dialogHook);
        dialogHook = 0;
        dialogOpened = null;
    }

    private async void CheckProfile()
    {
        if (exiting || demo) return;
        if (profileReading) { profileReadAgain = true; return; }
        profileReading = true;
        try
        {
            do
            {
                profileReadAgain = false;
                var observed = await Task.Run(() => profileDiagnostics.Read(refresh: false));
                if (!exiting) ObserveProfile(observed);
            } while (profileReadAgain && !exiting);
        }
        finally { profileReading = false; }
    }

    internal void ObserveProfile(CodexProfileCheck observed)
    {
        if (exiting) return;
        profileStatus = observed;
        diagnosticsPanel?.UpdateProfile(observed);
        if (profileNotified != observed && attentionNotification?.NotificationKey is ProfileWarningKey or HangWarningKey)
            attentionNotification.Dismiss();
        if (observed is CodexProfileCheck.InUse or CodexProfileCheck.Ready) profileNotified = null;
        TryShowProfileWarning();
    }

    private void TryShowProfileWarning()
    {
        if (profileNotified == profileStatus || profileStatus is CodexProfileCheck.Unknown or CodexProfileCheck.InUse or CodexProfileCheck.Ready
            || !IsLoaded || exiting || switching || appUpdateState.Phase == "installing" || attentionNotification is { IsVisible: true }) return;
        profileNotified = profileStatus;
        var (title, detail) = profileStatus switch
        {
            CodexProfileCheck.Unresponsive => (L.F("Codex 窗口持续未响应", "Codex is not responding"),
                L.F("先等窗口恢复，避免反复启动。暂时不用重建资料。",
                    "Wait for the window to respond. Avoid launching another copy or rebuilding the profile.")),
            CodexProfileCheck.PreferencesUnreadable => (L.F("Codex 无法读取偏好设置", "Codex could not read preferences"),
                L.F("部分更改可能不会保存。请先正常退出，稍后重开并复查。",
                    "Changes may not be saved. Quit normally, then reopen and check again.")),
            CodexProfileCheck.InvalidPreferences => (L.F("Codex 偏好设置格式异常", "Invalid Codex preferences"),
                L.F("可在诊断中心查看备份和修复选项。", "Review backup and repair options in Diagnostics.")),
            _ => (L.F("Codex 个人资料异常", "Codex profile issue"),
                L.F("若反复出现，可在诊断中心备份并重建浏览器资料。",
                    "If this recurs, back up and rebuild the browser profile in Diagnostics."))
        };
        var entry = RecordAttention(title, detail, CodexStatusViewModel.WarningColor, NotificationCategory.Application,
            NotificationDestination.ProfileRepair);
        var hung = profileStatus == CodexProfileCheck.Unresponsive;
        PresentAttentionNotification(hung ? HangWarningKey : ProfileWarningKey, entry, hung ? "activity" : "shield-check",
            CodexStatusViewModel.WarningColor);
    }

    private delegate void DialogOpened(nint hook, uint kind, nint window, int element, int child, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint first, uint last, nint module,
        DialogOpened callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
}
