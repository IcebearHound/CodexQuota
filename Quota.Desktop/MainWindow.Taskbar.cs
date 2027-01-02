using System;
using Quota.Core;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Quota.Desktop;

public partial class MainWindow
{
    private TaskbarWidget? taskbarWidget;
    private TaskbarWindowHost? initialTaskbarHost;
    internal bool DetailedTaskbar => settings.DetailedTaskbar;
    internal bool TaskbarMetricsRequested => settings.ShowTokenRate || settings.ShowQuotaPace;
    internal bool TaskbarBudgetRequested => settings.ShowTaskbarBudget;
    internal string TaskbarPosition => settings.TaskbarPlacement;
    private readonly DispatcherTimer taskbarMonitor = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool taskbarMonitoring;
    private bool taskbarFailureShown;
    private DateTime? taskbarHiddenSince;
    private string? lastTaskbarState;
    private readonly bool useInstalledWeatherDefault;
    internal event Action? WindowsWidgetsChanged;
    internal bool PreviewWindowsWidgets { get; private set; }
    internal bool ChangingWindowsWidgets { get; private set; }
    internal (bool Visible, WindowsTaskbarSettings.ChangeResult Result)? LastWindowsWidgetsChange { get; private set; }
    internal void OpenTaskbarSettings() => ShowSettingsPage("小组件");
    internal void ShowWidgetAccounts() => taskbarWidget?.ShowAccounts();
    internal async Task ApplyFreshInstallWeatherDefaultAsync(string installRoot)
    {
        if (demo || settings.FirstInstallWeatherDefaultHandled || !WindowsTaskbarSettings.SupportsWidgetsSwitch
            || !File.Exists(Path.Combine(installRoot, WindowsTaskbarSettings.FreshInstallMarker))) return;
        // Consume once per profile, even if Windows cannot apply the change. Never retry on subsequent launches.
        settings.FirstInstallWeatherDefaultHandled = true;
        if (!SaveSettings() || WindowsTaskbarSettings.WidgetsBlockedByPolicy || WindowsTaskbarSettings.WidgetsVisible != true) return;
        await SetWindowsWidgetsVisibleAsync(false);
        if (LastWindowsWidgetsChange is { Result: not WindowsTaskbarSettings.ChangeResult.Applied })
            ShowNotice(L.F("未能自动关闭任务栏天气。可在「设置 → 小组件」中重试。",
                "Could not hide taskbar weather automatically. Retry in Settings → Widgets."), destination: NotificationDestination.Widgets);
    }

    internal async Task SetWindowsWidgetsVisibleAsync(bool visible)
    {
        if (demo)
        {
            PreviewWindowsWidgets = visible;
            WindowsWidgetsChanged?.Invoke();
            return;
        }
        if (ChangingWindowsWidgets) return;
        ChangingWindowsWidgets = true;
        WindowsWidgetsChanged?.Invoke();
        try { LastWindowsWidgetsChange = (visible, await WindowsTaskbarSettings.SetWidgetsVisibleAsync(visible)); }
        finally
        {
            ChangingWindowsWidgets = false;
            taskbarWidget?.RefreshPlacement();
            WindowsWidgetsChanged?.Invoke();
        }
    }

    internal void SetTaskbarLayout(bool statusBar)
    {
        settings.DetailedTaskbar = statusBar;
        SaveSettings();
        taskbarWidget?.QueueAlignment();
        if (guideWindow is { IsActive: false }) guideWindow.RefreshWidgetPlacement();
        QueueSettingsRender();
    }
    internal void SetTaskbarBudgetVisibility(bool visible)
    {
        settings.ShowTaskbarBudget = visible;
        SaveSettings();
        taskbarWidget?.QueueAlignment();
    }
    internal void ShowTaskbarIssues(AccountGroupViewModel group) => ShowIssues([group]);
    private void ApplyTaskbarWidget()
    {
        if (!taskbarMonitoring)
        {
            taskbarMonitor.Tick += (_, _) => { MaintainDesktopWindows(); UpdateTaskbarWidget(); };
            Closed += (_, _) => { taskbarMonitor.Stop(); taskbarWidget?.Close(); };
            taskbarMonitoring = true; taskbarMonitor.Start();
        }
        UpdateTaskbarWidget();
    }
    private void UpdateTaskbarWidget()
    {
        if (exiting) return;
        if (!settings.TaskbarWidgetEnabled && Application.Current is App app) app.EarlyStrip?.Dispose();
        if (!settings.TaskbarWidgetEnabled) { taskbarWidget?.Close(); taskbarHiddenSince = null; taskbarFailureShown = false; return; }
        if (taskbarWidget is { NativeWindowAlive: false } stale)
        {
            taskbarWidget = null;
            try { stale.Close(); } catch (InvalidOperationException) { }
        }
        if (taskbarWidget is null)
        {
            var created = new TaskbarWidget(this, visibleAccounts, demo ? store.Root : null, initialTaskbarHost ?? new());
            initialTaskbarHost = null;
            taskbarWidget = created;
            created.Closed += (_, _) => { if (ReferenceEquals(taskbarWidget, created)) taskbarWidget = null; };
            created.Show();
            if (demo && Array.IndexOf(Environment.GetCommandLineArgs(), "--taskbar-flyout") >= 0) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => created.ShowAccounts());
        }
        else taskbarWidget.Align();
        if (taskbarWidget is { } widget)
        {
            var state = JsonSerializer.Serialize(widget.DockState);
            if (state != lastTaskbarState)
            {
                try { File.WriteAllText(Path.Combine(store.Root, "taskbar-state.json"), state); lastTaskbarState = state; }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
            }
        }
        if (taskbarWidget?.DockError is { } error && !taskbarFailureShown)
        {
            taskbarFailureShown = true;
            ShowNotice(L.F("任务栏停靠失败，系统错误码 {0}。可在设置中关闭任务栏额度条。", "Taskbar docking failed with system error {0}. You can disable the taskbar strip in Settings.", error), destination: NotificationDestination.Widgets);
        }
        if (taskbarWidget is { DockVisible: true } or { DockSuppressed: true }) { taskbarHiddenSince = null; taskbarFailureShown = false; }
        else
        {
            taskbarHiddenSince ??= DateTime.UtcNow;
            if (!taskbarFailureShown && DateTime.UtcNow - taskbarHiddenSince > TimeSpan.FromSeconds(15) && taskbarWidget is { } unavailable)
            {
                taskbarFailureShown = true;
                ShowNotice(unavailable.UnavailableMessage, destination: NotificationDestination.Widgets);
            }
        }
    }
}
