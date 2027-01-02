using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private GuideWindow? guideWindow;
    internal WidgetSettings GuideSettings => settings;
    internal bool GuideDemo => demo;

    private void ShowUserGuide()
    {
        deferredStartupGuide = false;
        if (guideWindow is { } existing) { existing.ShowPage(0); WindowPlacementGuard.ShowInFront(existing); return; }
        var guide = new GuideWindow(this);
        guideWindow = guide;
        guide.Closed += (_, _) =>
        {
            guideWindow = null;
            if (exiting || !guide.WasDismissed) return;
            settings.GuideVersion = 1; settings.CcSwitchPromptShown = true;
            SaveSettings();
        };
        WindowPlacementGuard.ShowInFront(guide);
    }
    internal void SetGuideTaskbar(bool enabled, string position, bool inGuide = false)
    {
        settings.TaskbarWidgetEnabled = enabled; settings.TaskbarPlacement = position;
        ApplySettings(); SaveSettings();
        taskbarWidget?.RefreshPlacement();
        if (inGuide && settingsPage == "小组件") QueueSettingsRender();
        if (!inGuide) guideWindow?.RefreshWidgetPlacement();
    }
    internal async Task PrepareGuideConnectionAsync(CancellationToken cancellationToken)
    {
        if (startupRefresh is not null) await startupRefresh.WaitAsync(cancellationToken);
    }
    internal async Task<AccountConnectionResult> ConnectFromGuideAsync(bool import)
    {
        if (import) { settings.CcSwitchPromptShown = true; SaveSettings(); return await SyncCcSwitchAsync(); }
        return await AddAccountAsync();
    }
    internal void SetGuideLanguage(string language)
    {
        settings.Language = language; L.Apply(language);
        foreach (var account in accounts)
        {
            if (account.Record.IsCurrent && settings.CurrentAccountName is null) account.Rename(L.T("当前 Codex 账号"));
            account.RefreshDerived();
        }
        RebuildAccountGroups(); ApplySettings(); SaveSettings();
    }
}
