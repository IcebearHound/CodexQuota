using System;
using System.IO;

namespace Quota.Desktop;

public partial class MainWindow
{
    private CodexHealthWindow? codexHealthWindow;

    private void ShowCodexHealth()
    {
        if (codexHealthWindow is { } open) { open.Activate(); return; }
        var window = new CodexHealthWindow(AccountDialogOwner, demo, settings.CodexProxyMode,
            settings.CodexProxyAddress, () => settings.CodexPath, SaveProxy, SaveExecutable, lifetime.Token) { Topmost = Topmost };
        codexHealthWindow = window;
        window.Closed += (_, _) => codexHealthWindow = null;
        window.Show();
    }

    private string? SaveProxy(string mode, string? address)
    {
        var previous = (settings.CodexProxyMode, settings.CodexProxyAddress);
        return ChangeConnectionSettings(
            () => (settings.CodexProxyMode, settings.CodexProxyAddress) = (mode, address),
            () => (settings.CodexProxyMode, settings.CodexProxyAddress) = previous);
    }

    private string? SaveExecutable(string path)
    {
        var previous = settings.CodexPath;
        return ChangeConnectionSettings(() => settings.CodexPath = path, () => settings.CodexPath = previous);
    }

    private string? ChangeConnectionSettings(Action apply, Action restore)
    {
        if (switching || loggingIn || appUpdateState.Phase == "installing")
            return L.F("请等当前登录、切换或安装结束后再保存。", "Finish the current sign-in, switch, or installation before saving.");
        apply();
        try { store.SaveSettings(settings); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            restore();
            return L.F("未能保存。请检查 CodexQuota 数据目录的写入权限。", "Could not save. Check write access to the CodexQuota data folder.");
        }
        connectionRetryPending = true;
        QueueSettingsRender();
        return null;
    }
}
