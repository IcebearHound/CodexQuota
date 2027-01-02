using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;
public partial class MainWindow : Window
{
    private readonly AccountStore store;
    private readonly CodexService service;
    private readonly WidgetSettings settings;
    private readonly ObservableCollection<AccountViewModel> accounts = [];
    private readonly ObservableCollection<AccountGroupViewModel> visibleAccounts = [];
    private readonly ListCollectionView mainAccounts;
    private readonly ListCollectionView simplifiedAccounts;
    private readonly HashSet<AccountViewModel> observedSources = [];
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim concurrency = new(3);
    private readonly Dictionary<AccountViewModel, Task> accountRefreshes = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly TrayIcon tray;
    private readonly bool demo;
    private bool deferredStartupGuide;
    private Task? startupRefresh;
    private bool refreshing, syncingCcSwitch, exiting, loggingIn, noticeIsCli;
    public RefreshStatusViewModel RefreshStatus { get; } = new();
    internal Binding BudgetBinding => new(nameof(ContentControl.Content)) { Source = BudgetSummary, Mode = BindingMode.OneWay };
    private bool nativeWindowLost, visibleBeforeNativeLoss;
    private bool closedHandled;
    internal bool IsExiting => exiting;
    private readonly DesktopWindowHost desktopHost = new();
    private DateTimeOffset nextRefresh = DateTimeOffset.MinValue;
    public MainWindow(bool demo, bool background = false)
    {
        this.demo = demo;
        var arguments = Environment.GetCommandLineArgs();
        var dataIndex = Array.IndexOf(arguments, "--data-dir");
        useInstalledWeatherDefault = !demo && dataIndex < 0 && Array.IndexOf(arguments, "--update-health") < 0;
        var root = dataIndex >= 0 && arguments.Length > dataIndex + 1 ? arguments[dataIndex + 1] : demo ? Path.Combine(Path.GetTempPath(), "CodexQuotaDemo") : AccountStore.DefaultDirectory;
        store = new(root); settings = store.LoadSettings(); service = new(store, proxy: settings.ReadCodexProxy);
        var first = BeginStartupRead();
        // Populate dynamic resources before XAML attaches hundreds of resource consumers.
        L.Apply(settings.Language);
        ThemeService.ApplyAppearance(settings.Theme, ActivePalette, settings.Material);
        InitializeComponent();
        MainTitleButton.ContextMenu = new HeartMenu(this);
        CompactTitleButton.ContextMenu = new HeartMenu(this);
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            source?.AddHook(NativeWindowMessage);
            if (source is not null) source.Disposed += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (settings is not { DesktopOnly: true } || exiting || WindowPlacementGuard.IsAlive(this)) return;
                nativeWindowLost = true; visibleBeforeNativeLoss = Visibility == Visibility.Visible;
                MainClosed(this, EventArgs.Empty);
            });
        };
        if (!demo) ReadTunHealth = () => CodexTunLauncher.ReadySinceUtc(store.Root);
        queueFrenzy = (cli, id, chats, cutoff, canStart, token) => CodexContinuation.QueueAsync(cli, id, chats, cutoff, canStart, token,
            settings.ReadCodexProxy() ?? throw new CodexException("Codex 代理设置无效，请在连接检查中修正。"));
        usageRollouts = new(cache: store);
        usageStatistics = demo ? DemoStatistics(DateTime.Now) : UsageStatistics.Load(store, DateTimeOffset.UtcNow);
        accountQuotaHistory = demo ? new() : AccountQuotaHistory.Load(store, DateTimeOffset.UtcNow);
        if (!demo) Inbox.Load(new AccountStore(root));
        mainAccounts = new(visibleAccounts) { Filter = item => item is AccountGroupViewModel group && (!group.IsApi || settings.ShowApiInMain) };
        simplifiedAccounts = new(visibleAccounts) { Filter = item => item is AccountGroupViewModel group && (!group.IsApi || settings.ShowApiInSimplified) };
        Width = FullPanelWidth; Height = settings.Height;
        SizeChanged += (_, args) => { if (args.WidthChanged) FitAccountGrid(); };
        if (settings.Left is { } l && settings.Top is { } t) { WindowStartupLocation = WindowStartupLocation.Manual; Left = l; Top = t; }
        accounts.Add(new(new() { Id = "current", Name = settings.CurrentAccountName ?? L.T("当前 Codex 账号"), CustomName = settings.CurrentAccountName is not null })
            { AwaitingRestart = !demo && settings.PendingCodexRestartAt is not null });
        if (!demo) foreach (var record in store.LoadAccounts()) accounts.Add(new(record));
        foreach (var account in accounts)
            if (store.LoadCache(account.Record.Id) is { } cached && (!account.Record.IsApi || cached.AccountId == account.Record.ApiOrganizationId))
                account.SetSnapshot(cached, fromCache: true);
        accounts.CollectionChanged += (_, _) => RebuildAccountGroups();
        ResetStatus.PropertyChanged += (_, _) => UpdateBudget();
        RebuildAccountGroups();
        AccountList.ItemsSource = mainAccounts;
        SimplifiedAccounts.ItemsSource = simplifiedAccounts;
        ApplySimplifiedLayout();
        ApplyPanelTopmost();
        tray = new TrayIcon(ShowFromTray, ShowTrayMenu);
        if (settings.TaskbarWidgetEnabled)
        {
            initialTaskbarHost = new();
            initialTaskbarHost.BeginInitialLayout();
        }
        PreviewKeyDown += OnKeyDown;
        MouseMove += (_, args) => { if (settings.DesktopOnly && desktopHost.IsDragging && args.LeftButton == MouseButtonState.Pressed) { desktopHost.MoveDrag(this); SnapSimplifiedPanel(); } };
        MouseLeftButtonUp += (_, _) => { if (desktopHost.IsDragging) { desktopHost.EndDrag(this); SnapSimplifiedPanel(); SavePlacement(); } };
        Activated += (_, _) => TryShowUpdatePrompt();
        deferredStartupGuide = Array.IndexOf(arguments, "--guide") >= 0 || (!demo && settings.GuideVersion < 1);
        Loaded += async (_, _) =>
        {
            if (startupRefresh is not null) return;
            WindowPlacementGuard.EnsureVisible(this); ApplySettings();
            if (demo) LoadDemo();
            startupRefresh = StartServicesAsync(background, first);
            await startupRefresh;
        };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemThemeChanged;
        timer.Tick += async (_, _) =>
        {
            foreach (var a in accounts) a.UpdateClock();
            UpdateSummary(); CheckNotifications();
            if (demo) return;
            SaveStatistics();
            _ = ReadPromotionalResetAsync();
            var now = DateTimeOffset.UtcNow;
            if (settings.MonitorApiCredits && now >= nextApiRefresh) _ = RefreshApiAccountsAsync();
            else if (accounts.Any(account => account.ApiRetryAt <= now)) _ = RefreshApiAccountsAsync(retryThrough: now);
            if (DateTimeOffset.UtcNow >= nextRefresh) await RefreshQuotasAsync(unsyncedOnly: false);
            else if (frenzy is not null && !frenzyAllLanded) await RefreshQuotasAsync(unsyncedOnly: false, frenzyOnly: true);
            else if (!switching && !refreshing && settings.PendingCodexRestartAt is { } since && hasNewDesktopWindow(since))
                await RefreshQuotasAsync(unsyncedOnly: false);
        };
        timer.Start();
        inlineTimer.Tick += (_, _) => FinishNotice();
        Inbox.Cleared += () => FinishNotice(archive: false);
        Closing += OnClosing;
        Closed += MainClosed;
    }
    private nint NativeWindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0214 && SnapSizingPanel((int)wParam, lParam)) { handled = true; return 1; }
        if (message == 0x0216 && SnapMovingPanel(lParam)) { handled = true; return 1; }
        if (message == 0x0232 && settings.SimplifiedMode) { SnapSimplifiedPanel(); SavePlacement(); }
        if (message == 0x0002 && settings.DesktopOnly && !exiting)
        {
            nativeWindowLost = true; visibleBeforeNativeLoss = Visibility == Visibility.Visible;
        }
        return 0;
    }
    private void MainClosed(object? sender, EventArgs args)
    {
        if (closedHandled) return;
        closedHandled = true;
        var recover = nativeWindowLost && !exiting;
        exiting = true;
        FinishNotice();
        StopProfileMonitor();
        SaveStatistics(closing: true);
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemThemeChanged;
        trayMenu?.SetCurrentValue(System.Windows.Controls.ContextMenu.IsOpenProperty, false); trayMenuAnchor?.Close();
        apiLoginWindow?.Close(); apiPollingScope?.Cancel(); apiPollingScope?.Dispose();
        updatePrompt?.Close(); frenzyDialog?.Close(); resetPopup?.Close(); settingsWindow?.Close(); notificationCenter?.Close(); sessionIssuesWindow?.Close(); guideWindow?.Close(); attentionNotification?.Close();
        foreach (var group in visibleAccounts) group.Dispose();
        foreach (var source in observedSources) source.PropertyChanged -= AccountSourceChanged;
        lifetime.Cancel(); resetHttp?.Dispose(); updateCheckHttp?.Dispose(); StopMonitoringQuotaConnection(); activityTimer.Stop(); tunHealthTimer?.Stop(); taskbarMonitor.Stop(); taskbarWidget?.Close(); tray.Dispose(); timer.Stop();
        if (recover && System.Windows.Application.Current is App app) app.RecoverDesktopWindow(this, demo, visibleBeforeNativeLoss);
        else System.Windows.Application.Current.Shutdown();
    }
    private void ApplySettings()
    {
        WindowViewModel.AlertThreshold = settings.LowQuotaThreshold;
        ThemeService.ApplyAppearance(settings.Theme, ActivePalette, settings.Material);
        foreach (var a in accounts) { a.Privacy = settings.Privacy; a.Compact = settings.Compact; }
        statisticsDashboard?.RefreshAccountPage();
        foreach (var group in visibleAccounts) group.ShowUsed = settings.ShowUsed;
        CompactPanel.Visibility = settings.Compact ? Visibility.Visible : Visibility.Collapsed;
        NormalPanel.Visibility = settings.Compact ? Visibility.Collapsed : Visibility.Visible;
        if (IsLoaded) ApplyDesktopWindowMode();
        ApplyPanelTopmost();
        UpdateSummary();
        UpdateFrenzyPresentation();
        ApplySimplifiedLayout();
        if (IsLoaded) { ApplyTaskbarWidget(); ApplyActivityMonitor(); }

    }
    private bool SaveSettings()
    {
        try { store.SaveSettings(settings); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { ShowNotice(L.T("设置未能保存，请检查本地文件权限。")); return false; }
    }
    private void ResizeFocusCard(object sender, SizeChangedEventArgs args)
        => FocusAccount.Height = Math.Min(NormalPanel.ActualHeight, Math.Max(216, OtherAccountList.ActualHeight));
    private readonly DispatcherTimer inlineTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private NotificationEntry? inlineNotice;
    private void ShowNotice(string message, bool cli = false, bool includeInHistory = true, NotificationDestination destination = NotificationDestination.None)
    {
        var text = L.T(message);
        if (cli) destination = NotificationDestination.CodexProgram;
        if (exiting || inlineNotice?.Destination == destination && Notice.Text == text) return;
        FinishNotice();
        inlineNotice = new NotificationEntry(includeInHistory ? Guid.NewGuid() : Guid.Empty, DateTimeOffset.UtcNow,
            L.F("应用提示", "App notice"), text, NotificationCategory.Application, NotificationTone.Neutral, destination, IsRead: true);
        noticeIsCli = cli; Notice.Text = text; NoticeBorder.Visibility = Visibility.Visible;
        inlineTimer.Start();
    }
    private NotificationEntry? FinishNotice(bool archive = true)
    {
        inlineTimer.Stop();
        NoticeBorder.Visibility = Visibility.Collapsed;
        noticeIsCli = false;
        if (inlineNotice is not { } pending) return null;
        inlineNotice = null;
        var entry = pending with { Detail = Notice.Text };
        if (archive && entry.Id != Guid.Empty) Inbox.ArchiveInline(entry);
        return entry;
    }
    private void OpenInlineNotice(object sender, RoutedEventArgs e)
    { if (FinishNotice() is { } entry) OpenNotification(entry); }
    private void DismissNotice(object sender, RoutedEventArgs e) => FinishNotice();
    private string? GetCli() => ReportCli(CliLocator.Find(settings.CodexPath));
    private string? ReportCli(string? path)
    {
        if (path is null) ShowNotice(L.T("未找到 Codex。请打开设置，选择已安装的 codex.exe。"), true);
        else if (noticeIsCli) FinishNotice();
        return path;
    }
    private Task RefreshAllAsync() => Task.WhenAll(RefreshApiAccountsAsync(), RefreshQuotasAsync(unsyncedOnly: false));
    private Task RefreshQuotasAsync(bool unsyncedOnly, bool frenzyOnly = false)
        => RefreshBatchAsync(unsyncedOnly, frenzyOnly, null);

    private async Task RefreshBatchAsync(bool unsyncedOnly, bool frenzyOnly, StartupRead? first)
    {
        if (demo || refreshing || switching || exiting || appUpdateState.Phase == "installing") return;
        if (!unsyncedOnly && !frenzyOnly) nextRefresh = DateTimeOffset.UtcNow.AddMinutes(settings.RefreshMinutes);
        var targets = accounts.Where(account => !account.Record.IsApi && !account.IsRefreshing
            && (!frenzyOnly || account.Record.IsCurrent || frenzyProfiles.ContainsKey(account.Record.Id) || frenzy?.Contains(account.Snapshot?.AccountId) == true)
            && (!unsyncedOnly || account.HasError || account.IsCached || account.Snapshot is null)).ToArray();
        if (targets.Length == 0) return;
        var watch = frenzy;
        var preferred = settings.CodexPath;
        string? cli;
        refreshing = true; UpdateRefreshStatus();
        try
        {
            cli = await (first?.Cli ?? Task.Run(() => CliLocator.Find(preferred)));
            if (exiting || switching || appUpdateState.Phase == "installing" || settings.CodexPath != preferred) return;
            targets = targets.Where(account => accounts.Contains(account) && !account.IsRefreshing).ToArray();
            ReportCli(cli);
            if (cli is null)
            {
                foreach (var account in targets.Where(account => !account.AwaitingRestart)) account.SetError("未找到 Codex，请在设置中选择 codex.exe。");
                return;
            }
            await Task.WhenAll(targets.Select(account => RefreshAccountTrackedAsync(cli, account, account.Record.IsCurrent ? first?.Quota : null)));
        }
        finally
        {
            refreshing = false;
            if (!exiting) { UpdateSummary(); CheckNotifications(); }
        }
        if (ReferenceEquals(watch, frenzy)) await TryAutomaticSwitchAsync(cli);
    }
    internal Task RefreshFromWidgetAsync() => RefreshAllAsync();
    internal Task RefreshFromPanelAsync() => RefreshStatus.IsBusy ? Task.CompletedTask : RefreshAllAsync();
    private async Task RefreshAccountAsync(string cli, AccountViewModel account)
    {
        if (switching || appUpdateState.Phase == "installing") return;
        var watch = frenzy;
        await RefreshAccountTrackedAsync(cli, account);
        if (!refreshing && ReferenceEquals(watch, frenzy)) await TryAutomaticSwitchAsync(cli);
    }
    private async Task RefreshAccountTrackedAsync(string cli, AccountViewModel account, Task<UsageSnapshot>? started = null)
    {
        if (lifetime.IsCancellationRequested) return;
        if (account.Record.IsCurrent && settings.PendingCodexRestartAt is { } since)
        {
            if (switching || !hasNewDesktopWindow(since)) return;
            SetPendingRestart(account, null);
        }
        if (accountRefreshes.TryGetValue(account, out var pending) && !pending.IsCompleted) { await pending; return; }
        var operation = RefreshAccountCoreAsync(cli, account, started);
        accountRefreshes[account] = operation;
        try { await operation; }
        finally
        {
            if (accountRefreshes.TryGetValue(account, out var tracked) && ReferenceEquals(operation, tracked)) accountRefreshes.Remove(account);
        }
    }
    private async Task RefreshAccountCoreAsync(string cli, AccountViewModel account, Task<UsageSnapshot>? started)
    {
        if (account.IsRefreshing || lifetime.IsCancellationRequested) return;
        account.IsRefreshing = true; UpdateSummary();
        try
        {
            await concurrency.WaitAsync(lifetime.Token);
            UsageSnapshot snapshot;
            try { snapshot = await (started ?? service.RefreshAsync(cli, account.Record, lifetime.Token)); }
            finally { concurrency.Release(); }
            if (lifetime.IsCancellationRequested || !accounts.Contains(account)) return;
            var attempt = quotaRecovery.Observe(snapshot, settings.AutoStartWeeklyCycle, settings.AutoRefreshScheduledReset, CanRunQuotaPrompt(account));
            PublishQuotaSnapshot(account, snapshot);
            if (attempt is not null) _ = SendQuotaRecoveryPromptAsync(cli, account, attempt);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is CodexException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            if (accounts.Contains(account)) account.SetError(e is CodexException ? e.Message : "读取未完成，请重试或重新登录。",
                timedOut: e is CodexException { IsTimeout: true });
        }
        finally { account.IsRefreshing = false; if (!exiting) { UpdateSummary(); CheckNotifications(); } }
    }
    private void PublishQuotaSnapshot(AccountViewModel account, UsageSnapshot snapshot, bool fromCache = false)
    {
        if (account.Record.IsCurrent && automaticSwitchNotice is { } notice
            && (notice.AccountId != snapshot.AccountId || !fromCache && notice.Reason == SwitchReason.Exhaustion
                && !QuotaFailover.IsExhausted(snapshot, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(settings.RefreshMinutes + 1))))
            ClearAutomaticSwitchNotice();
        if (!demo && !fromCache && !account.Record.IsApi) RecordAccountQuota(account, snapshot);
        if (!demo && !fromCache && account.Record.IsCurrent && !account.IsCached && !account.HasError)
            usageStatistics.ObserveQuota(account.Snapshot, snapshot);
        account.SetSnapshot(snapshot, fromCache, weeklyTimerPending: !fromCache && !account.Record.IsApi
            && quotaRecovery.WaitingWeek(snapshot) is not null);
        if (!fromCache) ObserveFrenzyQuota(account, snapshot);
        try { if (!storageCleaning) store.SaveCache(account.Record.Id, snapshot); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ShowNotice(L.T("额度已更新，但本地缓存未能保存。")); }
        // A connected copy of the previous login can still update the running desktop's quota.
        if (account.Managed && !fromCache && settings.PendingCodexRestartAt is not null && snapshot.AccountId is { Length: > 0 } id
            && accounts.FirstOrDefault(source => source.Record.IsCurrent) is { Snapshot: { } previous } local
            && previous.AccountId == id && previous.FetchedAt < snapshot.FetchedAt)
            PublishQuotaSnapshot(local, snapshot, fromCache: true);
    }
    private void UpdateSummary()
    {
        UpdateRefreshStatus();
        UpdateCodexStatus();
        UpdateActiveQuotaPace();
        var shown = mainAccounts.OfType<AccountGroupViewModel>().ToArray();
        UpdateBudget();
        var busy = shown.Count(account => account.IsRefreshing);
        var low = shown.Count(account => account.HasLowQuota);
        var errors = shown.Sum(group => group.Sources.Count(source => source.HasError));
        Summary.Text = L.F("{0} 个账号", shown.Length == 1 ? "{0} account" : "{0} accounts", shown.Length);
        SummaryWarning.Visibility = errors > 0 || low > 0 ? Visibility.Visible : Visibility.Collapsed;
        var status = Summary.Text + (busy > 0 ? L.F(" · {0} 个同步中", " · {0} updating", busy)
                : errors > 0 ? L.F(" · {0} 个来源需处理", errors == 1 ? " · {0} source issue" : " · {0} source issues", errors)
                : low > 0 ? L.F(" · {0} 个额度偏低", " · {0} low", low) : L.F(" · 已同步", " · up to date"));
        var issues = string.Join(Environment.NewLine, shown.SelectMany(group => group.Sources.Where(source => source.HasError).Select(source => group.DisplayName + " · " + AccountGroupViewModel.SourceName(source) + " · " + source.ActionHint)));
        SummaryButton.ToolTip = issues.Length == 0 ? status : status + Environment.NewLine + issues + Environment.NewLine + L.T("查看处理详情");
    }
    private void RebuildAccountGroups()
    {
        foreach (var source in observedSources.Where(source => !accounts.Contains(source)).ToArray())
        {
            source.PropertyChanged -= AccountSourceChanged;
            observedSources.Remove(source);
        }
        foreach (var source in accounts)
            if (observedSources.Add(source)) source.PropertyChanged += AccountSourceChanged;
        foreach (var group in visibleAccounts) group.Dispose();
        visibleAccounts.Clear();
        foreach (var group in AccountGroupViewModel.Build(accounts.Where(account => !account.Record.IsApi || settings.MonitorApiCredits), ResetStatus))
        { group.ShowUsed = settings.ShowUsed; visibleAccounts.Add(group); }
        ApplyAccountVisibility();
        UpdateSummary();
    }
    private void ApplyAccountVisibility()
    {
        mainAccounts.Refresh(); simplifiedAccounts.Refresh();
        var current = mainAccounts.OfType<AccountGroupViewModel>().FirstOrDefault(group => group.Sources.Any(source => source.Record.IsCurrent))
            ?? mainAccounts.OfType<AccountGroupViewModel>().FirstOrDefault(group => !group.IsApi);
        FocusAccount.Content = current;
        OtherAccountList.ItemsSource = mainAccounts.OfType<AccountGroupViewModel>().Where(group => group != current).ToArray();
        Grid.SetColumnSpan(FocusAccount, OtherAccountList.HasItems ? 1 : 3);
        OtherAccountsScroll.Visibility = OtherAccountList.HasItems ? Visibility.Visible : Visibility.Hidden;
        taskbarWidget?.RefreshApiVisibility();
        if (settings.SimplifiedMode) ApplySimplifiedLayout();
        else FitAccountGrid();
    }
    private void AccountSourceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AccountViewModel.IsRefreshing)) UpdateRefreshStatus();
        if (args.PropertyName != nameof(AccountViewModel.Identity) || sender is not AccountViewModel source || source.Record.IsApi) return;
        var group = visibleAccounts.FirstOrDefault(group => group.Sources.Contains(source));
        if (group?.Key != AccountGroupViewModel.KeyFor(source)) RebuildAccountGroups();
    }
    private void UpdateRefreshStatus() => RefreshStatus.Update(refreshing || syncingCcSwitch || apiBatchRunning || accounts.Any(account => account.IsRefreshing));
    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshFromPanelAsync();
    private void PanelDrag(object sender, MouseButtonEventArgs args)
    {
        if (args.Handled) return;
        var element = args.OriginalSource as System.Windows.DependencyObject;
        while (element is not null && element != this)
        {
            if (element is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.ScrollBar or StatusLamp or TextBox or AccountName) return;
            element = element is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        if (args.LeftButton != MouseButtonState.Pressed) return;
        if (settings.DesktopOnly) { desktopHost.BeginDrag(this); args.Handled = true; return; }
        try { DragMove(); SnapSimplifiedPanel(); SavePlacement(); args.Handled = true; } catch (InvalidOperationException) { }
    }
    private void TitleDrag(object sender, MouseButtonEventArgs e) => PanelDrag(sender, e);
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
    private void MinimizeWindow(object sender, RoutedEventArgs e) => Hide();
    internal void ShowFromTray()
    {
        WindowPlacementGuard.ShowInFront(this);
        if (deferredStartupGuide) ShowUserGuide();
        _ = TryAutoStartWebSocketAsync();
        if (useInstalledWeatherDefault) _ = ApplyFreshInstallWeatherDefaultAsync(AppContext.BaseDirectory);
        _ = CheckAppUpdateAsync(automatic: true);
    }
    private void DisplaySettingsChanged(object? sender, EventArgs args)
    {
        if (!exiting && !Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() =>
        {
            if (exiting) return;
            if (WindowPlacementGuard.EnsureVisible(this)) SavePlacement();
            if (settingsWindow is { } preferences) WindowPlacementGuard.EnsureVisible(preferences);
        });
    }
    private void SystemThemeChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs args)
    {
        if (settings.Theme == "system" && !exiting) Dispatcher.BeginInvoke(() => { ApplySettings(); QueueSettingsRender(); });
    }
    private void Exit() { exiting = true; Close(); System.Windows.Application.Current.Shutdown(); }
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        SavePlacement();
        if (!exiting && settings.CloseToTray) { e.Cancel = true; Hide(); return; }
        exiting = true; lifetime.Cancel();
    }
    private void SavePlacement()
    {
        if (!IsLoaded || !WindowPlacementGuard.TryGetBounds(this, out _)) return;
        var position = desktopHost.GetPosition(this);
        if (!settings.SimplifiedMode) { settings.Width = ActualWidth; settings.Height = ActualHeight; }
        settings.Left = position.X; settings.Top = position.Y;
        SaveSettings();
    }
    private async void AddClick(object sender, RoutedEventArgs e) => await AddAccountAsync();
    private async Task<AccountConnectionResult> AddAccountAsync()
    {
        if (demo) { ShowNotice(L.T("当前为演示模式；正常启动后可连接真实账号。")); return new(AccountConnectionOutcome.Demo); }
        if (loggingIn || switching || appUpdateState.Phase == "installing")
        {
            var result = new AccountConnectionResult(AccountConnectionOutcome.Busy);
            ShowNotice(result.Description); return result;
        }
        var cli = GetCli(); if (cli is null) return new(AccountConnectionOutcome.CliMissing);
        var record = new AccountRecord(); var committed = false;
        try
        {
            loggingIn = true; store.CreateProfile(record.Id);
            var dialog = new LoginDialog(AccountDialogOwner, null, lifetime.Token,
                (progress, ct, launch) => service.LoginAccountAsync(cli, record, progress, ct, launch), EdgePrivateBrowser.Find());
            if (dialog.ShowDialog() != true) return new(AccountConnectionOutcome.Canceled);
            // Persist before exposing a new account to the UI.
            store.SaveAccounts(accounts.Select(a => a.Record).Append(record));
            committed = true; var account = new AccountViewModel(record); accounts.Add(account); ApplySettings(); await RefreshAccountAsync(cli, account);
            return new(AccountConnectionOutcome.Saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CodexException)
        {
            var message = ex is CodexException ? ex.Message : "账号保存失败，请检查本地文件权限。";
            ShowNotice(L.Error(message)); return new(AccountConnectionOutcome.Failed, message);
        }
        finally { if (!committed) TryRemoveProfile(record.Id); loggingIn = false; UpdateSummary(); }
    }
    private void TryRemoveProfile(string id) { try { store.DeleteProfile(id); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ShowNotice(L.T("未完成登录的目录暂时无法清理。可稍后重试。")); } }
    private void AccountMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AccountGroupViewModel group } button) return;
        if (group.IsApi) { ShowApiAccountMenu(button, group.Sources[0]); return; }
        var menu = new ContextMenu { Background = (System.Windows.Media.Brush)FindResource("Surface"), Foreground = (System.Windows.Media.Brush)FindResource("Text") };
        void Item(string text, Action action, bool enabled = true) { var item = new MenuItem { Header = text, IsEnabled = enabled }; item.Click += (_, _) => action(); menu.Items.Add(item); }
        Item(L.T("刷新此账号"), async () => { if (GetCli() is { } cli) await Task.WhenAll(group.Sources.Select(source => RefreshAccountAsync(cli, source))); }, !demo && !group.IsRefreshing);
        var managed = group.Sources.Where(source => source.Managed).ToArray();
        if (managed.Length > 0)
        {
            Item(L.T("重命名账号"), () => RenameGroup(group), !demo);
            foreach (var source in managed)
            {
                var suffix = group.HasMultipleSources ? " · " + AccountGroupViewModel.SourceName(source) + (managed.Length > 1 ? "（" + source.Name + "）" : "") : "";
                Item(L.T("重新登录") + suffix, async () => await ReloginAsync(source), !demo && !source.IsRefreshing && !loggingIn && !switching);
                Item((group.HasMultipleSources ? L.T("移除来源") : L.T("移除账号")) + suffix + "…", () => RemoveAccount(source), !demo && !source.IsRefreshing && !loggingIn && !switching);
            }
        }
        menu.PlacementTarget = button; menu.IsOpen = true;
    }
    private void RenameGroup(AccountGroupViewModel group)
    {
        if (DialogLayout.AskName(AccountDialogOwner, L.T("重命名账号"), group.EditableName) is not { } name) return;
        RenameAccountGroup(group, name);
    }
    private async Task ReloginAsync(AccountViewModel account)
    {
        if (account.Record.IsApi) { await ConnectApiAccountAsync(AccountDialogOwner, account); return; }
        var cli = GetCli(); if (cli is null || loggingIn || switching || account.IsRefreshing) return;
        var pending = new AccountRecord(); var committed = false;
        try
        {
            loggingIn = true; account.IsRefreshing = true; store.CreateProfile(pending.Id);
            var dialog = new LoginDialog(AccountDialogOwner, account.Name, lifetime.Token, (progress, ct, _) => service.LoginAccountAsync(cli, pending, progress, ct));
            if (dialog.ShowDialog() == true)
            {
                var replacement = CommitRelogin(account, pending); committed = true;
                TryRemoveProfile(account.Record.Id); ApplySettings(); await RefreshAccountAsync(cli, replacement);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CodexException)
        {
            ShowNotice(ex is CodexException ? L.Error(ex.Message) : L.T("账号保存失败，请检查本地文件权限。"));
        }
        finally { if (!committed) TryRemoveProfile(pending.Id); account.IsRefreshing = false; loggingIn = false; }
    }
    private AccountViewModel CommitRelogin(AccountViewModel account, AccountRecord pending)
    {
        if (account.Record.ImportKey is { } key)
        {
            var imported = CcSwitchImport.Scan(Path.Combine(store.ProfilePath(pending.Id), "auth.json")).Accounts;
            if (imported.Any(candidate => candidate.Key == key)) pending.ImportKey = key;
        }
        pending.CustomName = account.Record.CustomName;
        if (pending.CustomName || pending.ImportKey is not null) pending.Name = account.Record.Name;
        store.SaveAccounts(accounts.Select(source => source == account ? pending : source.Record));
        var replacement = new AccountViewModel(pending) { Privacy = settings.Privacy, Compact = settings.Compact };
        accounts[accounts.IndexOf(account)] = replacement;
        return replacement;
    }
    private void RemoveAccount(AccountViewModel account)
    {
        if (loggingIn || switching || account.IsRefreshing)
        {
            DialogLayout.Alert(AccountDialogOwner, L.T("暂时无法移除账号"), L.T("请等待账号更新或切换完成后再移除。")); return;
        }
        if (!DialogLayout.Confirm(AccountDialogOwner, L.T("移除账号"), L.F("移除“{0}”及本程序保存的认证和缓存？", "Remove “{0}” and its sign-in and cache saved by this app?", account.Name))) return;
        try
        {
            store.SaveAccounts(accounts.Where(a => a != account).Select(a => a.Record));
            try { store.DeleteProfile(account.Record.Id); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Keep the row available for retry when credential cleanup fails.
                store.SaveAccounts(accounts.Select(a => a.Record));
                account.SetError("未能完全清理本地登录目录，请再次移除或重新登录。"); UpdateSummary(); return;
            }
            accounts.Remove(account); UpdateSummary();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ShowNotice(L.T("移除操作未全部完成，请检查本地文件权限后重试。")); }
    }
    private async void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (settings.SimplifiedMode && e.Key == Key.Escape) { SetSimplifiedMode(false); e.Handled = true; return; }
        if (e.Key == Key.F5) { e.Handled = true; await RefreshAllAsync(); }
        if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; AddClick(this, new()); }
    }
    private void LoadDemo()
    {
        DemoBadge.Visibility = Visibility.Visible; accounts.Clear();
        AccountViewModel Sample(string id, string name, double primary, double weekly)
        {
            var account = new AccountViewModel(new() { Id = id, Name = name, Email = id + "@example.com" });
            var now = DateTimeOffset.UtcNow;
            UsageSnapshot Snapshot(DateTimeOffset time, double shortUsed, double weeklyUsed) => new()
            {
                FetchedAt = time, Email = id + "@example.com", AccountId = id,
                Buckets = [new() { Name = "Codex", Plan = primary < 30 ? "prolite" : primary > 80 ? "pro" : "promax", Windows =
                    [new() { Kind = "primary", UsedPercent = shortUsed, DurationMinutes = 300, ResetsAt = now.AddHours(2.5).ToUnixTimeSeconds() },
                     new() { Kind = "secondary", UsedPercent = weeklyUsed, DurationMinutes = 10080, ResetsAt = now.AddDays(3.5).ToUnixTimeSeconds() }] }]
            };
            account.SetSnapshot(Snapshot(now.AddMinutes(-15), primary - .625, weekly - .25));
            account.SetSnapshot(Snapshot(now, primary, weekly));
            SeedDemoQuota(id, Snapshot, now, primary, weekly);
            return account;
        }
        accounts.Add(Sample("current", L.T("日常工作"), 22, 47)); accounts.Add(Sample(Guid.NewGuid().ToString("N"), L.T("个人项目"), 86, 64));
        var offline = Sample(Guid.NewGuid().ToString("N"), L.T("备用账号"), 43, 68); offline.SetError("读取超时。保留上次额度，稍后可重试。", timedOut: true); accounts.Add(offline);
        accounts.Add(Sample(Guid.NewGuid().ToString("N"), "Pro500", 98, 80));
        if (settings.MonitorApiCredits) AddDemoApiAccount();
        ApplySettings(); UpdateSummary();
    }
}
