using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private static readonly (string Page, string Icon)[] SettingsPages =
    [
        ("外观", "palette"), ("小组件", "layout-grid"), ("账号", "user-round"), ("通知", "bell"),
        ("狂暴模式", "flame"), ("状态检测", "activity"), ("额度监测", "timer"), (StatisticsPage, "chart-column"),
        (TunPage, "wifi"), (DiagnosticsPage, "shield-check"), ("通用", "settings-2")
    ];
    private Window? settingsWindow;
    private string settingsPage = "外观";
    private string? renderedSettingsPage, settingsChromeLanguage;
    private ScrollViewer? settingsScroll;
    private Panel? settingsNavigation;
    private FrameworkElement? codexProgramHeading;
    private bool narrowSettings;
    private bool settingsRenderPending;
    private AccountConnectionResult? settingsConnectionResult;
    private Window AccountDialogOwner => settingsWindow is { IsVisible: true } preferences ? preferences : this;

    internal void OpenSettingsFromWidget(FrameworkElement source, bool selectWidgetPage)
    {
        var inputTime = WindowPlacementGuard.LastInputTime();
        if (selectWidgetPage) OpenTaskbarSettings();
        else SettingsClick(this, new());
        if (settingsWindow is { } dialog && inputTime is { } time)
            WindowPlacementGuard.ConfirmAfterDismissal(dialog, source, time);
    }

    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        if (settingsWindow is { } existing) { WindowPlacementGuard.ShowInFront(existing); return; }
        var dialog = DialogLayout.Create(null, L.T("设置"), 820);
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.Height = Math.Min(700, SystemParameters.WorkArea.Height - 32);
        dialog.ResizeMode = ResizeMode.CanResize;
        dialog.MinWidth = Math.Min(320, dialog.Width);
        dialog.MinHeight = Math.Min(380, dialog.Height);
        dialog.ShowInTaskbar = true;
        dialog.Topmost = false;
        System.Windows.Shell.WindowChrome.SetWindowChrome(dialog, new()
        {
            CaptionHeight = 0, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false
        });
        dialog.PreviewKeyDown += SettingsEscape;
        settingsWindow = dialog;
        dialog.Closed += (_, _) =>
        {
            tunDiscoveryStarted = false;
            storageCleanupFeedback = null;
            diagnosticsPanel?.Dispose();
            diagnosticsPanel = null;
            statisticsDashboard = null;
            settingsWindow = null; settingsScroll = null; settingsNavigation = null; renderedSettingsPage = null;
            L.LanguageChanged -= SettingsLanguageChanged;
        };
        L.LanguageChanged += SettingsLanguageChanged;
        dialog.SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged || !dialog.IsLoaded) return;
            if ((dialog.ActualWidth < 640) != narrowSettings) QueueSettingsRender();
            else if (narrowSettings && (args.PreviousSize.Width < 500) != (args.NewSize.Width < 500))
                UpdateSettingsTabLabels(compact: args.NewSize.Width < 500);
        };
        dialog.Activated += (_, _) =>
        {
            TryShowUpdatePrompt();
            if (settingsPage == "小组件") { QueueSettingsRender(); taskbarWidget?.RefreshPlacement(); }
            else if (settingsPage == "通用") QueueSettingsRender();
        };
        RenderSettings(); WindowPlacementGuard.ShowInFront(dialog);
    }

    private void SettingsLanguageChanged(object? sender, EventArgs args)
    {
        diagnosticsPanel?.Dispose();
        diagnosticsPanel = null;
        QueueSettingsRender();
    }
    private void QueueSettingsRender()
    {
        if (settingsRenderPending || settingsWindow is null) return;
        settingsRenderPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            settingsRenderPending = false;
            if (settingsWindow is not null) RenderSettings();
        });
    }
    private void CommitSettings() { ApplySettings(); SaveSettings(); }
    private void NotificationsClick(object sender, RoutedEventArgs e) => ShowNotifications();
    private void ShowSettingsPage(string page)
    {
        OpenSettingsPage(page);
        SettingsClick(this, new RoutedEventArgs());
    }

    private void OpenSettingsPage(string page)
    {
        if (settingsPage == page) return;
        settingsPage = page; RenderSettings();
        if (settingsNavigation?.IsKeyboardFocusWithin == false && KeyboardFocusWasLost())
            settingsNavigation.Children.OfType<RadioButton>().FirstOrDefault(tab => tab.IsChecked == true)?.Focus();
    }
    private bool KeyboardFocusWasLost() => settingsWindow is { IsActive: true, IsKeyboardFocusWithin: false };

    private void RenderSettings()
    {
        if (settingsWindow is not { } dialog) return;
        dialog.Title = L.T("设置");
        var offset = renderedSettingsPage == settingsPage ? settingsScroll?.VerticalOffset ?? 0 : 0;
        var width = dialog.IsLoaded ? dialog.ActualWidth : dialog.Width;
        var narrow = width < 640;
        if (settingsScroll is null || narrowSettings != narrow || settingsChromeLanguage != L.Language)
        {
            if (settingsScroll is { } previous) previous.Content = null;
            narrowSettings = narrow;
            settingsChromeLanguage = L.Language;
            settingsNavigation = narrow
                ? new UniformGrid { Columns = 3, VerticalAlignment = VerticalAlignment.Top }
                : new StackPanel();
            foreach (var (page, _) in SettingsPages)
            {
                var tab = new RadioButton { Tag = page, GroupName = "settings-pages", Style = (Style)FindResource("SettingsNavigation") };
                AutomationProperties.SetName(tab, L.T(page));
                tab.Checked += (_, _) => OpenSettingsPage(page); settingsNavigation.Children.Add(tab);
            }
            UpdateSettingsTabLabels(compact: narrow && width < 500);
            SettingsFrame(dialog, settingsNavigation, narrow);
        }
        foreach (RadioButton tab in settingsNavigation!.Children)
            tab.IsChecked = Equals(tab.Tag, settingsPage);
        var scroll = settingsScroll!;
        if (settingsPage is DiagnosticsPage or StatisticsPage)
        {
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Visible;
            scroll.Content = settingsPage == DiagnosticsPage ? GetDiagnosticsPanel() : GetStatisticsDashboard();
            scroll.ScrollToVerticalOffset(offset);
            renderedSettingsPage = settingsPage;
            return;
        }
        var body = new StackPanel { Margin = new Thickness(0, 2, 10, 16), MaxWidth = 740 };
        var description = settingsPage switch
        {
            "外观" => L.F("调整主题、显示方式与窗口层级。", "Choose your theme, display and window behavior."),
            "小组件" => L.F("任务栏小组件的开关、位置和精简布局。", "Taskbar widget visibility, position and simplified layout."),
            "账号" => L.F("连接账号，管理认证来源与隐私。", "Connect accounts and manage authentication and privacy."),
            "通知" => L.F("管理额度、全局重置和重置卡提醒。", "Manage alerts for quota, global resets and reset cards."),
            "狂暴模式" => L.F("额度耗尽时，用选定的备用账号继续原会话。", "Continue the original chat on selected backup accounts when quota runs out."),
            "状态检测" => L.F("选择状态查看灯色、动画与含义。", "Select a state to see its light, animation and meaning."),
            "额度监测" => L.F("通过示例了解额度口径与独立重置窗口。", "Explore quota display and independent reset windows with examples."),
            TunPage => L.F("让 Codex 会话和远程连接通过你现有的代理。", "Route Codex chat and remote connections through your existing proxy."),
            _ => L.F("语言、刷新频率与 Codex 程序。", "Language, refresh frequency and the Codex executable.")
        };
        var title = DialogLayout.Text(settingsPage, narrow ? 23 : 26);
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new Thickness(0, 0, 0, 5);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        body.Children.Add(title);
        var subtitle = DialogLayout.Text(description, 13, true);
        subtitle.LineHeight = narrow ? 18 : 20; subtitle.Margin = new Thickness(0, 0, 0, narrow ? 12 : 16); body.Children.Add(subtitle);
        switch (settingsPage)
        {
            case "外观": BuildAppearanceSettings(body); break;
            case "小组件": BuildWidgetSettings(body); break;
            case "账号": BuildAccountSettings(body); break;
            case "通知": BuildNotificationSettings(body); break;
            case "狂暴模式": BuildFrenzyOptions(body); break;
            case TunPage: BuildTunSettings(body); break;
            case "状态检测":
                body.Children.Add(new StatusPreviewPanel());
                var issues = SettingsControls.Section(body, L.F("会话诊断", "Session diagnostics"), "activity");
                issues.Children.Add(SettingsControls.Action(L.F("异常会话", "Session issues"), "info", ShowSessionIssues));
                break;
            case "额度监测":
                BuildMonitoringOptions(body);
                BuildApiCreditOptions(body, dialog);
                body.Children.Add(new QuotaPreviewPanel(settings.ShowUsed));
                body.Children.Add(SettingsControls.Action("额度口径", "settings-2", () => OpenSettingsPage("外观")));
                break;
            default: BuildGeneralSettings(body); break;
        }
        // Reserve the gutter on this page so vertical overflow cannot flip the preview's width breakpoint.
        scroll.VerticalScrollBarVisibility = settingsPage == "状态检测" ? ScrollBarVisibility.Visible : ScrollBarVisibility.Auto;
        scroll.Content = body;
        scroll.ScrollToVerticalOffset(offset);
        renderedSettingsPage = settingsPage;
    }

    private void UpdateSettingsTabLabels(bool compact)
    {
        if (settingsNavigation is null) return;
        for (var i = 0; i < SettingsPages.Length; i++)
        {
            var (page, icon) = SettingsPages[i];
            var tab = (RadioButton)settingsNavigation.Children[i];
            var label = compact && L.IsEnglish ? page switch
            {
                "通知" => "Alerts",
                "狂暴模式" => "Frenzy",
                "状态检测" => "Status",
                "额度监测" => "Quota",
                StatisticsPage => "Usage",
                DiagnosticsPage => "Diagnostics",
                TunPage => "TUN",
                _ => L.T(page)
            } : L.T(page);
            tab.Content = compact ? SettingsControls.StackedLabel(label, icon, size: 11, iconSize: 14, gap: 3) : SettingsControls.Label(label, icon, 13);
            tab.ToolTip = compact ? L.T(page) : null;
            tab.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            if (narrowSettings)
            {
                tab.Padding = compact ? new Thickness(4, 4, 4, 4) : new Thickness(7, 6, 4, 6);
                tab.Margin = new Thickness(0, 0, 4, 4);
            }
        }
    }

    private void SettingChoices(Panel parent, string title, string icon, string[] labels, string[] values, string[] icons, string selected,
        Action<string> change, string description = "", bool grouped = false)
    {
        if (grouped) parent.Children.Add(SettingsControls.Heading(title, icon, description));
        var section = grouped ? parent : SettingsControls.Section(parent, title, icon, description);
        SettingsControls.Choices(section, title, labels, values, icons, selected, value => { change(value); CommitSettings(); });
    }

    private void BuildAppearanceSettings(Panel body)
    {
        var visuals = SettingsControls.Section(body, L.F("主题与材质", "Theme and material"), "palette");
        SettingChoices(visuals, "主题", "sun", ["跟随系统", "深色", "浅色"], ["system", "dark", "light"], ["monitor", "moon", "sun"],
            settings.Theme, value => settings.Theme = value, grouped: true);
        SettingsControls.Divider(visuals);
        BuildPaletteSettings(visuals);
        var panel = SettingsControls.Section(body, L.F("主面板", "Main panel"), "panel-top");
        SettingChoices(panel, "显示模式", "layout-grid", ["紧凑圆环", "圆环 + 账号条"], ["compact", "normal"], ["rotate-cw", "activity"], settings.Compact ? "compact" : "normal", value =>
        {
            settings.Compact = value == "compact";
            settings.Width = settings.Compact ? CompactLayout.DefaultWidth : 560; settings.Height = settings.Compact ? 464 : 350;
            if (!settings.SimplifiedMode) { Width = settings.Width; Height = settings.Height; }
        }, grouped: true);
        SettingsControls.Divider(panel);
        SettingChoices(panel, "主面板精简布局", "minimize-2", ["圆环模式", "状态条模式"], ["ring", "bar"], ["rotate-cw", "activity"],
            settings.SimplifiedLayout, value => settings.SimplifiedLayout = value, grouped: true);
        panel.Children.Add(SettingsControls.Action(settings.SimplifiedMode ? "返回完整界面" : "精简模式", "minimize-2", () => { SetSimplifiedMode(!settings.SimplifiedMode); QueueSettingsRender(); }));
        SettingsControls.Toggle(panel, "精简小组件置顶", "pin", settings.SimplifiedTopmost,
            on => { settings.SimplifiedTopmost = on; CommitSettings(); },
            "仅在主面板处于精简模式、窗口位置为「普通窗口」时生效。");
        SettingsControls.Divider(panel);
        SettingChoices(panel, "额度口径", "timer", ["剩余用量", "已用量"], ["remaining", "used"], ["minus", "plus"],
            settings.ShowUsed ? "used" : "remaining", value => settings.ShowUsed = value == "used", grouped: true);
        SettingChoices(body, "窗口位置", "monitor", ["普通窗口", "仅桌面"], ["normal", "desktop"], ["layout-grid", "monitor"],
            settings.DesktopOnly ? "desktop" : "normal", value => settings.DesktopOnly = value == "desktop");
        body.Children.Add(SettingsControls.Action("设置小组件位置", "monitor", () => OpenSettingsPage("小组件")));
    }

    private void BuildWidgetSettings(Panel body)
    {
        body.Children.Add(new WidgetPlacementPanel(this, showFlyoutAction: true));
        var api = SettingsControls.Section(body, L.F("显示 API 额度", "Show API credits"), "layers",
            L.F("分别控制各组件显示，不影响账单查询或提醒。", "Choose where API credits appear without changing billing checks or alerts."));
        void Toggle(string zh, string en, string icon, bool value, Action<bool> set, string hint = "") => SettingsControls.Toggle(api, L.F(zh, en), icon, value,
            on => { set(on); ApplyAccountVisibility(); UpdateSummary(); SaveSettings(); }, hint);
        Toggle("完整主面板", "Full main panel", "panel-top", settings.ShowApiInMain, value => settings.ShowApiInMain = value);
        Toggle("精简小组件", "Simplified widget", "minimize-2", settings.ShowApiInSimplified, value => settings.ShowApiInSimplified = value);
        Toggle("任务栏常驻组件", "Taskbar strip", "panel-bottom", settings.ShowApiInTaskbar, value => settings.ShowApiInTaskbar = value,
            L.F("有空位时并排显示 Codex 与 API。将鼠标移到 API 区域后滚动，可切换 API 账号。",
                "Show Codex and API side by side when space allows. Scroll over the API section to change API accounts."));
        Toggle("任务栏展开面板", "Taskbar flyout", "layers", settings.ShowApiInFlyout, value => settings.ShowApiInFlyout = value);
    }

    private void BuildAccountSettings(Panel body)
    {
        BuildQuotaRecoveryOptions(body);
        var connections = SettingsControls.Section(body, L.F("连接账号", "Connect accounts"), "log-in");
        connections.Children.Add(SettingsControls.ConnectionCard("download", L.F("从 CC Switch 导入", "Import from CC Switch"), L.F("同步已有认证和原始名称，并保留手动编辑的名称。", "Sync existing credentials and original names, preserving your custom names."), async () => await SettingsConnectionAsync(true)));
        connections.Children.Add(SettingsControls.ConnectionCard("log-in", L.F("原生登录", "Sign in with Codex"), L.F("通过官方浏览器页面登录，为每个账号独立保存认证。", "Sign in through the official browser flow. Each account has its own credentials."), async () => await SettingsConnectionAsync(false)));
        connections.Children.Add(SettingsControls.Action(L.F("管理 API 额度监控", "Manage API credit monitoring"), "layers", () => OpenSettingsPage("额度监测")));
        var actions = new WrapPanel();
        actions.Children.Add(SettingsControls.Action("选择认证 JSON 文件", "folder-search", BrowseCcSwitch));
        actions.Children.Add(SettingsControls.Action("删除同步账号", "x", () => { RemoveSyncedAccounts(); QueueSettingsRender(); })); connections.Children.Add(actions);
        if (settingsConnectionResult is { } result) connections.Children.Add(DialogLayout.Text(result.Description, 12, true));
        BuildAccountSwitchingOptions(body);
        BuildProfileRecovery(body);
        var management = SettingsControls.Section(body, "管理账号", "user-round");
        SettingsControls.Toggle(management, "隐藏账号邮箱", "eye-off", settings.Privacy, value => { settings.Privacy = value; CommitSettings(); QueueSettingsRender(); });
        foreach (var group in visibleAccounts.ToArray())
        {
            SettingsControls.Divider(management);
            var row = new Grid { Margin = new Thickness(0, 6, 0, 10) };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(26) });
            row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(new AppIcon { Kind = group.IsApi ? "layers" : "user-round", HorizontalAlignment = HorizontalAlignment.Left });
            var details = new StackPanel();
            var name = DialogLayout.Text(group.Name, 12); name.FontWeight = FontWeights.SemiBold; name.Margin = new Thickness(0, 0, 0, 4); details.Children.Add(name);
            var status = DialogLayout.Text(group.Plan + " · " + group.Status, 12, true); status.Margin = new Thickness(0); details.Children.Add(status);
            Grid.SetColumn(details, 1); row.Children.Add(details);
            var manage = new Button { Content = new AppIcon { Kind = "ellipsis" }, Style = (Style)FindResource("IconButton"), Tag = group, ToolTip = L.T("账号操作") };
            AutomationProperties.SetName(manage, L.F("管理 {0}", "Manage {0}", group.Name));
            manage.Click += AccountMenu; Grid.SetColumn(manage, 2); row.Children.Add(manage); management.Children.Add(row);
        }
    }

    private async Task SettingsConnectionAsync(bool import)
    {
        var dialog = settingsWindow;
        if (dialog is null) return;
        settingsConnectionResult = await ConnectFromGuideAsync(import);
        if (dialog == settingsWindow) QueueSettingsRender();
    }

    private void BuildNotificationSettings(Panel body)
    {
        var reset = RecentPromotion(DateTimeOffset.UtcNow);
        var announcements = SettingsControls.Section(body, L.F("活动重置预告", "Reset announcements"), "bell");
        SettingsControls.Toggle(announcements, L.F("全局重置预告与到账提醒", "Global reset announcements and arrivals"), "globe", settings.NotifyGlobalReset,
            on => { settings.NotifyGlobalReset = on; SaveSettings(); },
            L.F("公开预告发布和监测账号确认到账时提醒。你的账号可能分批到账。", "Notify when a reset is announced and when monitors observe it. Your accounts may reset in batches."));
        SettingsControls.Toggle(announcements, L.F("重置卡发放提醒", "Banked reset announcements"), "ticket", settings.NotifyBankedReset,
            on => { settings.NotifyBankedReset = on; SaveSettings(); },
            L.F("公开预告发放重置卡时提醒。卡需在 Codex 中手动使用。", "Notify when a banked reset is announced. Redeem the card manually in Codex."));
        SettingsControls.Divider(announcements);
        announcements.Children.Add(SettingsControls.Heading(reset is null ? L.F("暂无活动重置预告", "No current reset announcement") : ResetStatusViewModel.TitleOf(reset),
            reset is null ? "info" : ResetStatusViewModel.IconOf(reset), reset is null ? "" : ResetStatusViewModel.Describe(reset)));
        var source = new TextBlock { FontSize = 12, Margin = new Thickness(26, 0, 0, 2) };
        source.Inlines.Add(ResetStatusViewModel.SourceLink()); announcements.Children.Add(source);

        var delivery = SettingsControls.Section(body, L.F("提醒方式", "Delivery"), "bell-ring");
        SettingsControls.Toggle(delivery, L.F("重置与狂暴提醒：弹窗和声音", "Reset and frenzy alerts: pop-up and sound"), "bell-ring",
            settings.PromotionalPopups, on => { settings.PromotionalPopups = on; SaveSettings(); },
            L.F("为已开启的活动重置、自然重置及狂暴模式提醒加上弹窗和声音。关闭时只在右下角显示。",
                "Add a pop-up and sound to enabled announcements, scheduled resets and Frenzy alerts. When off, these appear only in the bottom-right corner."));

        var quota = SettingsControls.Section(body, L.F("额度提醒", "Quota alerts"), "activity",
            L.F("也适用于 API 赠送额度。账单未提供发放总额时，无法计算低额度百分比。",
                "Also applies to API credits. Low-balance alerts require the original grant amount."));
        SettingsControls.Toggle(quota, "低额度提醒", "activity", settings.NotifyLowQuota, value => { settings.NotifyLowQuota = value; SaveSettings(); });
        SettingsControls.Input(quota, "低额度阈值 (%)", "settings-2", settings.LowQuotaThreshold.ToString(CultureInfo.InvariantCulture), value =>
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number) || number < 1 || number > 50) return false;
            settings.LowQuotaThreshold = number; SaveSettings(); return true;
        }, L.T("可设置 1–50，达到阈值后提醒。"), L.F("请输入 1–50 之间的数字。", "Enter a number from 1 to 50."));
        SettingsControls.Toggle(quota, "额度用尽时提醒", "minus", settings.NotifyExhausted, value => { settings.NotifyExhausted = value; SaveSettings(); });
        SettingsControls.Toggle(quota, L.F("额度自然重置提醒", "Scheduled quota reset alerts"), "rotate-cw", settings.NotifyReset,
            value => { settings.NotifyReset = value; SaveSettings(); });

        var expiry = SettingsControls.Section(body, L.F("到期提醒", "Expiry alerts"), "clock");
        SettingsControls.Toggle(expiry, "重置卡到期提醒", "ticket", settings.NotifyCardExpiry, value => { settings.NotifyCardExpiry = value; SaveSettings(); },
            L.F("按各账号已领取重置卡的到期时间提醒。", "Use the expiry dates of reset cards already issued to each account."));
        SettingsControls.Toggle(expiry, L.F("API 额度到期提醒", "API credit expiry alerts"), "layers", settings.NotifyApiExpiry,
            value => { settings.NotifyApiExpiry = value; SaveSettings(); },
            L.F("监控 API 赠送额度时生效。", "Applies while API credit monitoring is enabled."));
        SettingsControls.Input(expiry, "提前提醒天数", "clock", settings.CardReminderDays, value =>
        {
            var days = value.Split(',');
            if (days.Any(day => !int.TryParse(day.Trim(), out var number) || number < 0 || number > 365)) return false;
            settings.CardReminderDays = value; SaveSettings(); return true;
        }, L.F("重置卡和 API 赠送额度共用。用英文逗号分隔，例如 3,1；到期当天也会提醒。",
            "Shared by reset cards and API credits. Use commas, e.g. 3,1. The expiry day is always included."),
            L.F("请输入 0–365 的整天数，用英文逗号分隔。", "Enter whole days from 0 to 365, separated by commas."));

        var cards = SettingsControls.Section(body, "账号重置信息", "ticket", L.T("自动从账号读取可用重置卡和真实到期时间。"));
        if (ResetStatus.UpcomingGlobalReset is { } global)
            cards.Children.Add(SettingsControls.Heading(global, "globe", L.F("各账号可能分批到账。", "Accounts may receive the reset at different times.")));
        cards.Children.Add(SettingsControls.Action("刷新重置卡", "refresh-cw", async () => { await RefreshAllAsync(); QueueSettingsRender(); }));
        foreach (var group in visibleAccounts.Where(group => !group.IsApi).ToArray())
        {
            SettingsControls.Divider(cards);
            var row = SettingsControls.Heading(group.DisplayName, "user-round");
            var detail = DialogLayout.Text("", 12, true);
            detail.SetBinding(TextBlock.TextProperty, new Binding(nameof(AccountGroupViewModel.ResetCardSummary)) { Source = group });
            detail.Margin = new Thickness(26, 0, 0, 0);
            row.Margin = new Thickness(0, 2, 0, 4);
            cards.Children.Add(row); cards.Children.Add(detail);
        }
    }

    private void BuildGeneralSettings(Panel body)
    {
        var language = SettingsControls.Section(body, "语言", "languages");
        SettingsControls.Choices(language, "语言", ["简体中文", "English"], ["zh-CN", "en"], ["languages", "languages"], settings.Language, SetGuideLanguage);
        SettingChoices(body, "自动刷新", "clock", ["1 分钟", "5 分钟", "15 分钟", "30 分钟"], ["1", "5", "15", "30"], ["clock", "clock", "clock", "clock"], settings.RefreshMinutes.ToString(), value =>
        {
            settings.RefreshMinutes = int.Parse(value, CultureInfo.InvariantCulture); nextRefresh = DateTimeOffset.UtcNow.AddMinutes(settings.RefreshMinutes);
            nextApiRefresh = DateTimeOffset.UtcNow.AddMinutes(Math.Max(5, settings.RefreshMinutes));
        });
        var behavior = SettingsControls.Section(body, L.F("窗口行为", "Window behavior"), "layout-grid");
        SettingsControls.Toggle(behavior, "关闭窗口时收起到托盘", "inbox", settings.CloseToTray, value => { settings.CloseToTray = value; CommitSettings(); });
        BuildStartupSetting(behavior);
        var cli = SettingsControls.Section(body, "Codex 程序", "folder-search");
        codexProgramHeading = (FrameworkElement)cli.Children[0];
        cli.Children.Add(DialogLayout.Text(Quota.Core.CliLocator.Find(settings.CodexPath) ?? L.T("未找到程序，请手动选择。"), 11, true));
        var actions = new WrapPanel();
        actions.Children.Add(SettingsControls.Action("选择程序", "folder-search", async () =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Codex (codex.exe)|codex.exe", CheckFileExists = true };
            if (picker.ShowDialog(settingsWindow) != true) return;
            settings.CodexPath = picker.FileName; CommitSettings(); QueueSettingsRender(); await RefreshAllAsync();
        }));
        actions.Children.Add(SettingsControls.Action("自动查找", "refresh-cw", async () =>
        {
            await Task.Run(() => Quota.Core.CliLocator.Find()); settings.CodexPath = null; CommitSettings(); QueueSettingsRender(); await RefreshAllAsync();
        })); cli.Children.Add(actions);
        var help = SettingsControls.Section(body, L.F("帮助", "Help"), "info");
        help.Children.Add(SettingsControls.Action("使用导览与说明书", "info", () => ShowUserGuide()));
        BuildUpdateSettings(body);
        BuildStorageCleanup(body);
    }

    private void SettingsFrame(Window dialog, UIElement navigation, bool narrow)
    {
        var frame = new Grid(); frame.RowDefinitions.Add(new() { Height = GridLength.Auto }); frame.RowDefinitions.Add(new());
        var header = new Grid { Height = 50, Margin = new Thickness(17, 0, 12, 0), Background = Brushes.Transparent };
        header.ColumnDefinitions.Add(new()); header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new BrandIcon { Width = 23, Height = 23, Margin = new Thickness(0, 0, 8, 0) });
        var caption = DialogLayout.Text("设置", 13); caption.VerticalAlignment = VerticalAlignment.Center; caption.FontWeight = FontWeights.SemiBold; caption.Margin = new Thickness(0);
        title.Children.Add(caption); header.Children.Add(title);
        var close = new Button { Content = new AppIcon { Kind = "x" }, Style = (Style)FindResource("IconButton"), ToolTip = L.T("关闭"), Width = 32, Height = 32 };
        close.Click += (_, _) => dialog.Close(); Grid.SetColumn(close, 1); header.Children.Add(close);
        header.MouseLeftButtonDown += (_, args) => { if (args.OriginalSource is TextBlock || args.OriginalSource == header) dialog.DragMove(); };
        var chrome = new Border { Child = header, BorderThickness = new Thickness(0, 0, 0, 1) };
        chrome.SetResourceReference(Border.BorderBrushProperty, "BorderBrush"); frame.Children.Add(chrome);
        var layout = new Grid(); Grid.SetRow(layout, 1); frame.Children.Add(layout);
        var scroll = settingsScroll = new ScrollViewer { Name = "SettingsContentScroll", VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = narrow ? new Thickness(14, 12, 4, 0) : new Thickness(24, 18, 9, 0) };
        if (narrow)
        {
            layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new());
            var nav = new Border { Child = navigation, Padding = new Thickness(10, 8, 10, 4), BorderThickness = new Thickness(0, 0, 0, 1) };
            nav.SetResourceReference(Border.BackgroundProperty, "SidebarFill");
            nav.SetResourceReference(Border.BorderBrushProperty, "BorderBrush"); layout.Children.Add(nav); Grid.SetRow(scroll, 1);
        }
        else
        {
            layout.ColumnDefinitions.Add(new() { Width = new GridLength(172) }); layout.ColumnDefinitions.Add(new());
            var sidebar = new DockPanel();
            var saved = SettingsControls.Label(L.F("自动保存", "Auto-save"), "check", 11); saved.Margin = new Thickness(10, 16, 0, 4);
            DockPanel.SetDock(saved, Dock.Bottom); sidebar.Children.Add(saved);
            sidebar.Children.Add(new ScrollViewer { Content = navigation, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            var nav = new Border { Child = sidebar, Padding = new Thickness(10, 12, 10, 14), BorderThickness = new Thickness(0, 0, 1, 0) };
            nav.SetResourceReference(Border.BackgroundProperty, "SidebarFill"); nav.SetResourceReference(Border.BorderBrushProperty, "BorderBrush"); layout.Children.Add(nav); Grid.SetColumn(scroll, 1);
        }
        layout.Children.Add(scroll);
        if (dialog.Content is not Border outer)
        {
            outer = new Border { BorderThickness = new Thickness(1) };
            outer.SetResourceReference(Border.BackgroundProperty, "Background");
            outer.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            dialog.Content = outer;
        }
        outer.Child = frame;
    }

    private static void SettingsEscape(object sender, System.Windows.Input.KeyEventArgs args)
    {
        if (args.Key == System.Windows.Input.Key.Escape && sender is Window window) { args.Handled = true; window.Close(); }
    }
}
