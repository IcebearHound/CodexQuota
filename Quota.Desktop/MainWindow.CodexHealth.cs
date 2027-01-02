using System;
using System.IO;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    internal const string DiagnosticsPage = "诊断中心";
    private CodexDiagnosticsPanel? diagnosticsPanel;
    private void ShowCodexHealth() => ShowSettingsPage(DiagnosticsPage);
    private CodexDiagnosticsPanel GetDiagnosticsPanel()
    {
        if (diagnosticsPanel is not null) return diagnosticsPanel;
        diagnosticsPanel = new(demo, ConnectionPreferences, SaveConnectionPreferences, lifetime.Token,
            new CodexHealthWorkflow(profileDiagnostics), ProfileActions);
        diagnosticsPanel.UpdateProfile(profileStatus);
        diagnosticsPanel.ProfileChecked += ObserveProfile;
        return diagnosticsPanel;
    }

    private void ShowProfileDiagnostics()
    {
        ShowCodexHealth();
        settingsScroll?.ScrollToTop();
        if (!demo) CheckProfile();
    }

    private CodexConnectionPreferences ConnectionPreferences() => new(settings.CodexProxyMode, settings.CodexProxyAddress, settings.CodexPath);

    private string? SaveConnectionPreferences(CodexConnectionPreferences expected, CodexConnectionPreferences desired)
    {
        if (switching || loggingIn || appUpdateState.Phase == "installing")
            return L.F("请等当前登录、切换或安装结束后再保存。", "Finish the current sign-in, switch, or installation before saving.");
        if (ConnectionPreferences() != expected)
            return L.F("连接设置已在别处修改。请重新扫描后再修复。", "Connection settings changed elsewhere. Scan again before repairing.");
        void Set(CodexConnectionPreferences value) => (settings.CodexProxyMode, settings.CodexProxyAddress, settings.CodexPath)
            = (value.Mode, value.Address, value.Executable);
        Set(desired);
        try { store.SaveSettings(settings); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Set(expected);
            return L.F("未能保存。请检查 CodexQuota 数据目录的写入权限。", "Could not save. Check write access to the CodexQuota data folder.");
        }
        if (settings.TunProxy is null && desired.Proxy != expected.Proxy) webSocketAutoStart?.Cancel();
        connectionRetryPending = true;
        QueueSettingsRender();
        return null;
    }
}
