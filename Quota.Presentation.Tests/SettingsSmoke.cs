using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class SettingsSmoke
{
    public static async Task Run(GuideWindow guide, MainWindow main, AccountStore store, string[] args)
    {
        var screenshotFlag = Array.IndexOf(args, "--preview-dir");
        var output = screenshotFlag < 0 ? null : args[screenshotFlag + 1];
        if (output is not null) Directory.CreateDirectory(output);
        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        settings.Theme = "light";
        Call(main, "SetGuideLanguage", "zh-CN");
        guide.ShowPage(0);
        await Settle(guide);
        Descendants<RadioButton>(guide).Single(tab => tab.GroupName == "guide-chapters" && AutomationProperties.GetName(tab) == "狂暴模式").IsChecked = true;
        await Settle(guide);
        Check(Descendants<TextBlock>(guide).Any(text => text.Text.Contains("备用账号会收到原会话上下文")), "Guide explains the account hand-off");
        Check(Toggle(guide, "全部到账后暂停任务").IsChecked == true, "Pausing desktop work defaults on");
        Check(store.LoadSettings().FrenzyPauseOnReset && Field("frenzy").GetValue(main) is null, "Guide saves preferences without enabling frenzy");
        if (output is not null) await Task.Delay(250);
        Capture(guide, "guide-frenzy-zh");
        Click(Descendants<Button>(guide).Single(button => AutomationProperties.GetName(button) == "打开狂暴模式设置"));
        var dialog = (Window)Field("settingsWindow").GetValue(main)!;
        await Settle(dialog);
        Check(Selected(dialog).Tag is "狂暴模式" && Toggle(dialog, "全部到账后暂停任务").IsChecked == true, "Guide opens the matching settings page");
        Toggle(dialog, "全部到账后暂停任务").IsChecked = false;
        await Settle(guide);
        Check(Toggle(guide, "全部到账后暂停任务").IsChecked == false && !store.LoadSettings().FrenzyPauseOnReset, "Guide reflects a setting changed in Settings");
        if (args.Contains("--settings-smoke"))
        {
            guide.ShowPage(4);
            main.OpenTaskbarSettings();
            await Settle(dialog);
            bool LayoutVisible(Window window) => Descendants<RadioButton>(window).Any(radio => radio.GroupName == "任务栏布局" && radio.IsVisible);
            Check(!LayoutVisible(guide) && !LayoutVisible(dialog), "Neither window exposes a disabled taskbar layout");
            Toggle(dialog, "放置任务栏小组件").IsChecked = true;
            await Settle(guide);
            Check(LayoutVisible(guide) && LayoutVisible(dialog), "Enabling from Settings reveals layout in both windows");
            Toggle(guide, "放置任务栏小组件").IsChecked = false;
            await Settle(dialog);
            Check(!LayoutVisible(guide) && !LayoutVisible(dialog), "Disabling from the guide hides layout in both windows");
        }
        guide.Dismiss();
        if (args.Contains("--compact-pin-smoke"))
        {
            await CheckCompactPin(main, dialog, store, output);
            return;
        }
        await CheckStatusLayout(dialog, output);

        var now = DateTimeOffset.UtcNow;
        var global = new PromotionalReset("global-settings", PromotionalResetKind.Global, now, now.AddHours(1), null);
        var banked = new PromotionalReset("banked-settings", PromotionalResetKind.Banked, now, null, null, BankedAvailable: true);
        Field("promotionalReset").SetValue(main, global);
        Field("lastResetFeedSuccess").SetValue(main, now);
        Call(main, "UpdateFrenzyPresentation");
        var labels = new[] { "appearance", "widgets", "accounts", "notifications", "frenzy", "status", "monitoring", "usage", "tun", "diagnostics", "general" };
        foreach (var language in new[] { "zh-CN", "en" })
        {
            Call(main, "SetGuideLanguage", language);
            foreach (var width in new[] { 820d, 560d, 320d })
            {
                dialog.Width = width;
                dialog.Height = width == 320 ? 380 : 700;
                await Settle(dialog);
                var picker = Descendants<ToggleButton>(dialog).SingleOrDefault(button => button.Name == "SettingsPagePicker");
                Check(width < 640 ? picker is { IsChecked: false, IsVisible: true } : picker is null, "Narrow navigation starts folded");
                var tabs = Descendants<RadioButton>(dialog).Where(tab => tab.GroupName == "settings-pages").ToArray();
                Check(tabs.Length == labels.Length, "All settings pages are reachable");
                for (var i = 0; i < tabs.Length; i++)
                {
                    if (picker is not null)
                    {
                        picker.IsChecked = true;
                        await Settle(dialog);
                        if (i == 0 && width == 320 && language == "en") Capture(dialog, "sections-en-320");
                    }
                    var tab = tabs[i];
                    Check(tab.IsVisible && HasIcon(tab) && InsideWidth(tab, dialog), "Settings nav remains labeled, visible and in bounds");
                    tab.IsChecked = true;
                    tab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    await Settle(dialog);
                    Check(picker is null || (!tab.IsVisible && picker.IsChecked == false && AutomationProperties.GetName(picker).Contains(AutomationProperties.GetName(tab))),
                        "Picking a page folds the navigation and keeps the current section in the title bar");
                    var scroll = Descendants<ScrollViewer>(dialog).Single(view => view.Name == "SettingsContentScroll");
                    var context = $"{language} {width} {labels[i]}";
                    Check(scroll.ViewportHeight > 260 && scroll.ExtentWidth <= scroll.ViewportWidth + 1, "Scrollable settings content: " + context);
                    foreach (var control in Descendants<Control>((DependencyObject)scroll.Content))
                    {
                        if (control is CheckBox or RadioButton or Button && control.IsVisible)
                            Check((labels[i] == "usage" || HasIcon((ContentControl)control) || control is RadioButton { GroupName: "palette-presets" })
                                && InsideWidth(control, dialog), $"Missing or clipped icon/control: {context}, {AutomationProperties.GetName(control)}");
                        if (control is TextBox { IsVisible: true } input)
                            Check(AutomationProperties.GetLabeledBy(input) is Label label && HasIcon(label) && InsideWidth(input, dialog), "Input label/icon: " + context);
                    }
                    if (width == 820 && language == "zh-CN" || width == 320 && language == "en" && labels[i] is "notifications" or "status" or "appearance")
                        Capture(dialog, labels[i] + "-" + language + "-" + width);
                }
            }
        }
        Console.WriteLine("PASS all settings pages in Chinese and English, across wide, medium and minimum widths");

        Call(main, "SetGuideLanguage", "zh-CN");
        Call(main, "ShowSettingsPage", "通知");
        dialog.Width = 820;
        dialog.Height = 700;
        await Settle(dialog);
        var forecast = main.ResetStatus.UpcomingGlobalReset!;
        var resetSection = Details(dialog, "账号重置信息");
        Check(!resetSection.IsExpanded, "Per-account reset information starts collapsed");
        resetSection.IsExpanded = true;
        await Settle(dialog);
        Check(Descendants<TextBlock>(resetSection).Any(text => text.Text == forecast),
            "Account reset details include a single shared forecast");
        var globalToggle = Toggle(dialog, "全局重置预告与到账提醒");
        var bankedToggle = Toggle(dialog, "重置卡发放提醒");
        var expiryToggle = Toggle(dialog, "重置卡到期提醒");
        Check(globalToggle.IsChecked == true && bankedToggle.IsChecked == true, "Existing settings keep both announcement types on by default");
        TextBox Input(string name) => Descendants<TextBox>(dialog).Single(input => AutomationProperties.GetName(input) == name);
        Check(!Input("低额度阈值 (%)").IsVisible && !Input("提前提醒天数").IsVisible, "Inactive alerts do not expose dependent inputs");
        expiryToggle.IsChecked = true;
        Check(Input("提前提醒天数").IsVisible && !Input("低额度阈值 (%)").IsVisible, "Expiry and low-quota controls are independent");
        globalToggle.IsChecked = false;
        Check(store.LoadSettings() is { NotifyGlobalReset: false, NotifyBankedReset: true, NotifyCardExpiry: true }, "Global, banked and expiry preferences persist separately");
        Check(Descendants<TextBlock>(resetSection).Count(text => text.Text == forecast) == 1,
            "Muting a notification does not hide the forecast from account reset details");
        Call(main, "NotifyPromotionalReset", global);
        Check(Field("attentionNotification").GetValue(main) is null && main.ResetStatus.Visible, "Muting global announcements preserves the bell and its data");
        Call(main, "NotifyPromotionalReset", banked);
        var notice = (AttentionNotificationWindow)Field("attentionNotification").GetValue(main)!;
        Check(notice.IsVisible && notice.NotificationKey.EndsWith(banked.Id) && Field("resetPopup").GetValue(main) is null, "Banked announcement appears with pop-ups off");
        notice.Dismiss();
        globalToggle.IsChecked = true;
        bankedToggle.IsChecked = false;
        Toggle(dialog, "重置与狂暴提醒：弹窗和声音").IsChecked = true;
        var sounds = 0;
        Field("playResetSound").SetValue(main, (Action<bool>)(_ => sounds++));
        Call(main, "NotifyPromotionalReset", global);
        Call(main, "NotifyPromotionalReset", banked with { Id = "another-banked" });
        Check(!notice.IsVisible && sounds == 0, "Muted banked announcements cannot pop up or play sound; old global notices are not replayed");
        Call(main, "ApplyResetFeed", global with { Id = "another-global" }, DateTimeOffset.UtcNow);
        Check(notice.IsVisible && sounds == 1 && Field("resetPopup").GetValue(main) is Window { IsVisible: true }, "A new enabled global announcement follows the delivery preference");
        var popup = (Window)Field("resetPopup").GetValue(main)!;
        var suggest = Descendants<Button>(popup).Single(button => AutomationProperties.GetName(button) == "开启狂暴模式");
        // Queue while the global alert is still showing: opening Frenzy dismisses both surfaces.
        bankedToggle.IsChecked = true;
        Call(main, "NotifyPromotionalReset", banked with { Id = "queued-banked" });
        Check(notice.NotificationKey.EndsWith("another-global") && sounds == 1, "The banked alert waits for the global alert");
        bankedToggle.IsChecked = false;
        Click(suggest);
        Check(!popup.IsVisible && Field("frenzy").GetValue(main) is null
            && Field("frenzyDialog").GetValue(main) is Window { IsVisible: true }, "The independent popup can open the Frenzy confirmation");
        ((Window)Field("frenzyDialog").GetValue(main)!).Close();
        Check(!notice.IsVisible && sounds == 1 && store.LoadSettings().NotifyCardExpiry, "Disabling a queued announcement suppresses it, without muting expiry");
        ((Window?)Field("resetPopup").GetValue(main))?.Close();

        Toggle(dialog, "低额度提醒").IsChecked = true;
        var threshold = Input("低额度阈值 (%)");
        Check(threshold.IsVisible, "Low quota opt-in reveals its threshold in place");
        threshold.Text = "51";
        Check(store.LoadSettings().LowQuotaThreshold == 5 && AutomationProperties.GetHelpText(threshold).Contains("请输入"), "Invalid numeric inputs do not overwrite the active setting");
        threshold.Text = "12.5";
        Input("提前提醒天数").Text = "14,3";
        Check(store.LoadSettings() is { LowQuotaThreshold: 12.5, CardReminderDays: "14,3" }, "Valid notification values save from the icon-labeled inputs");
        Toggle(dialog, "低额度提醒").IsChecked = false;
        Check(!threshold.IsVisible && store.LoadSettings().LowQuotaThreshold == 12.5, "Hiding the threshold preserves its value");
        Toggle(dialog, "低额度提醒").IsChecked = true;
        Check(threshold.IsVisible && threshold.Text == "12.5", "Re-enabling alerts restores the last threshold");
        Field("lastResetFeedSuccess").SetValue(main, now.AddMinutes(-16));
        Field("nextResetFeedRead").SetValue(main, DateTimeOffset.UtcNow.AddMinutes(1));
        await (Task)Call(main, "ReadPromotionalResetAsync")!;
        await Settle(dialog);
        Check(!Descendants<TextBlock>(dialog).Any(text => text.Text == forecast), "Stale forecasts are removed from account reset details");
        await CheckDisclosure(main, dialog, store, output);
        Call(main, "ShowSettingsPage", MainWindow.StatisticsPage);
        await Settle(dialog);
        var statistics = Descendants<StatisticsDashboard>(dialog).Single();
        Check(statistics.IsVisible && Selected(dialog).Tag is MainWindow.StatisticsPage, "The Usage tab contains the full dashboard.");
        dialog.Close();
        Console.WriteLine("PASS guide hand-off, independent announcement delivery and notification persistence");

        void Capture(Window window, string name) { if (output is not null) ProductScreenshotSmoke.Capture(window, output, name + ".png"); }
    }

    private static async Task CheckDisclosure(MainWindow main, Window dialog, AccountStore store, string? output)
    {
        async Task Page(string page)
        {
            Call(main, "ShowSettingsPage", page);
            await Settle(dialog);
        }
        Button Action(string name) => Descendants<Button>(dialog).Single(button => AutomationProperties.GetName(button) == name);
        void Capture(string file) { if (output is not null) ProductScreenshotSmoke.Capture(dialog, output, file + ".png"); }

        await Page("账号");
        int VisibleAccounts() => Descendants<Button>(dialog).Count(button => button.IsVisible && button.Tag is AccountGroupViewModel);
        var more = Details(dialog, "其他 2 个账号");
        Check(!more.IsExpanded && VisibleAccounts() == 2, "Long lists start with two accounts");
        more.IsExpanded = true;
        await Settle(dialog);
        Check(VisibleAccounts() == 4, "All account menus are accessible on demand");
        more.IsExpanded = false;
        await Settle(dialog);
        var switching = Details(dialog, "账号切换");
        Check(!switching.IsExpanded && Action("原生登录").IsVisible && !Details(dialog, "Codex 个人资料修复").IsExpanded,
            "Connection actions lead; optional automation and repair actions are folded");
        var header = Descendants<ToggleButton>(switching).Single(control => control.Name == "HeaderSite");
        header.BringIntoView();
        await Settle(dialog);
        header.IsChecked = true;
        await Settle(dialog);
        var automatic = Toggle(dialog, "额度耗尽时自动切换账号");
        var resume = Toggle(dialog, "换号后自动续跑");
        Check(switching.IsExpanded && automatic.IsVisible && !resume.IsVisible, "The disclosure header reveals only applicable settings");
        automatic.IsChecked = true;
        Check(resume.IsVisible && resume.IsChecked == false, "Automatic switching does not opt in to resumption");
        resume.IsChecked = true;
        automatic.IsChecked = false;
        Check(!resume.IsVisible && store.LoadSettings().ResumeAfterAutoSwitch
            && Descendants<TextBlock>(switching).Any(t => t.IsVisible && t.Text.Contains("已保留自动续跑")), "Saved context sharing is disclosed before re-enabling");
        automatic.IsChecked = true;
        resume.IsChecked = false;
        automatic.IsChecked = false;
        await Settle(dialog);
        var viewport = (ScrollViewer)Field("settingsScroll").GetValue(main)!;
        Check(switching.TranslatePoint(new Point(), viewport).Y >= -1
            && switching.TranslatePoint(new Point(0, switching.ActualHeight), viewport).Y <= viewport.ViewportHeight + 1,
            "An expansion near the bottom reveals its controls and keeps the header in view");
        Capture("switching-zh");
        dialog.Width = 420;
        Call(main, "SetGuideLanguage", "en");
        await Settle(dialog);
        Check(Details(dialog, "Account switching").IsExpanded, "Language and breakpoint changes retain the open section");
        Details(dialog, "Account switching").BringIntoView();
        await Settle(dialog);
        Capture("switching-en-420");
        Call(main, "SetGuideLanguage", "zh-CN");
        await Settle(dialog);
        Click(Action("管理 API 额度监控"));
        await Settle(dialog);
        var monitor = Toggle(dialog, "监控 API 赠送额度");
        var scroll = (ScrollViewer)Field("settingsScroll").GetValue(main)!;
        Check(Selected(dialog).Tag is "额度监测" && monitor.TranslatePoint(new Point(), scroll).Y >= 0
            && monitor.TranslatePoint(new Point(0, monitor.ActualHeight), scroll).Y <= scroll.ViewportHeight && !Action("连接 API 账号").IsVisible,
            "The account shortcut goes directly to the API switch, without a disabled connection action");
        monitor.IsChecked = true;
        await Settle(dialog);
        Check(Action("连接 API 账号").IsVisible, "Opt-in reveals API connection");
        Capture("api-on-zh-420");
        await Page("通知");
        Toggle(dialog, "重置卡到期提醒").IsChecked = false;
        var days = Descendants<TextBox>(dialog).Single(input => AutomationProperties.GetName(input) == "提前提醒天数");
        var api = Toggle(dialog, "API 额度到期提醒");
        Check(api.IsVisible && days.IsVisible, "API expiry alone keeps the shared reminder days visible");
        api.IsChecked = false;
        Check(!days.IsVisible && store.LoadSettings().CardReminderDays == "14,3", "Turning off the last expiry source hides, but retains, reminder days");
        await Page("额度监测");
        Toggle(dialog, "监控 API 赠送额度").IsChecked = false;
        await Settle(dialog);
        var automation = Details(dialog, "额度自动化");
        automation.IsExpanded = true;
        await Settle(dialog);
        Toggle(dialog, "周额度恢复后自动开始计时").IsChecked = true;
        automation.IsExpanded = false;
        Check(AutomationProperties.GetHelpText(automation).Contains("1 / 3"), "Closing an edited section updates its summary");
        await Page("账号");
        Check(Details(dialog, "账号切换").IsExpanded && !Details(dialog, "额度自动化").IsExpanded, "Page changes keep independent disclosure states");

        dialog.Width = 820;
        await Page("小组件");
        var widget = Toggle(dialog, "放置任务栏小组件");
        Check(widget.IsChecked == false && !Action("展开任务栏账号面板").IsVisible && !Toggle(dialog, "显示总额度节奏").IsVisible,
            "The taskbar position, budget and flyout are not offered while disabled");
        widget.IsChecked = true;
        await Settle(dialog);
        Check(Action("展开任务栏账号面板").IsVisible && Toggle(dialog, "显示总额度节奏").IsVisible, "Enabling the widget reveals its options");
        Capture("widgets-on-zh");
        Toggle(dialog, "放置任务栏小组件").IsChecked = false;
        await Settle(dialog);
        await Page("通用");
        Details(dialog, "Codex 程序").IsExpanded = false;
        var notice = main.Inbox.Record("Codex", "Select Codex", NotificationCategory.Application, NotificationTone.Warning, NotificationDestination.CodexProgram);
        main.OpenNotification(notice.Id);
        await Settle(dialog);
        Check(Details(dialog, "Codex 程序").IsExpanded && Action("选择程序").IsVisible, "A notification opens its folded target");
        await Page("额度监测");
        Details(dialog, "额度示例").IsExpanded = true;
        await Settle(dialog);
        Click(Action("额度口径"));
        await Settle(dialog);
        var basis = Descendants<RadioButton>(dialog).Single(button => AutomationProperties.GetName(button) == "剩余用量");
        var appearance = (ScrollViewer)Field("settingsScroll").GetValue(main)!;
        Check(Selected(dialog).Tag is "外观" && basis.TranslatePoint(new Point(), appearance).Y >= 0
            && basis.TranslatePoint(new Point(0, basis.ActualHeight), appearance).Y <= appearance.ViewportHeight, "The quota example links to the actual display choice");
        Console.WriteLine("PASS conditional controls, disclosure state, live summaries, and direct links");
    }

    private static async Task CheckCompactPin(MainWindow main, Window dialog, AccountStore store, string? output)
    {
        Call(main, "ShowSettingsPage", "外观");
        await Settle(dialog);
        const string pin = "精简小组件置顶";
        Button ModeButton(string name) => Descendants<Button>(dialog).Single(button => AutomationProperties.GetName(button) == name);
        void CheckTopmost(bool expected, string state)
        {
            const int exStyle = -20, topmost = 0x0008;
            bool IsNativeTopmost(Window window) => (GetWindowLongPtr(new WindowInteropHelper(window).Handle, exStyle).ToInt64() & topmost) != 0;
            var native = IsNativeTopmost(main);
            Check(main.Topmost == expected && native == expected, $"{state} (expected {expected}, WPF {main.Topmost}, native {native})");
            Check(!dialog.Topmost && !IsNativeTopmost(dialog), "Settings stays out of the topmost window band: " + state);
        }

        bool PinVisible() => Descendants<CheckBox>(dialog).Any(box => box.IsVisible && AutomationProperties.GetName(box) == pin);
        Check(!PinVisible() && !store.LoadSettings().SimplifiedTopmost, "Compact pin is off and hidden outside compact mode");
        CheckTopmost(false, "Full panel with compact rings is not topmost");
        Click(ModeButton("精简模式")); await Settle(dialog);
        CheckTopmost(false, "Compact widget is not topmost without opt-in");
        var option = Toggle(dialog, pin);
        option.IsChecked = true; option.BringIntoView(); await Settle(dialog);
        CheckTopmost(true, "Opting in pins the compact widget immediately");
        Check(store.LoadSettings() is { SimplifiedMode: true, SimplifiedTopmost: true }, "Compact mode and its opt-in persist");
        if (output is not null) ProductScreenshotSmoke.Capture(dialog, output, "compact-pin-settings.png");

        dialog.Close();
        Call(main, "ShowSettingsPage", "外观");
        dialog = (Window)Field("settingsWindow").GetValue(main)!;
        await Settle(dialog);
        CheckTopmost(true, "Opening Settings while the compact widget is pinned");
        Descendants<RadioButton>(dialog).Single(button => AutomationProperties.GetName(button) == "仅桌面").IsChecked = true;
        await Settle(dialog);
        CheckTopmost(false, "Desktop-only placement overrides the pin");
        Check(!PinVisible() && store.LoadSettings().SimplifiedTopmost, "Desktop-only placement hides, but remembers the pin");
        Descendants<RadioButton>(dialog).Single(button => AutomationProperties.GetName(button) == "普通窗口").IsChecked = true;
        await Settle(dialog);
        CheckTopmost(true, "Returning to a normal window restores the compact pin");
        Check(PinVisible() && Toggle(dialog, pin).IsChecked == true, "Normal mode reveals the retained pin preference");

        Click(ModeButton("返回完整界面")); await Settle(dialog);
        CheckTopmost(false, "Returning to the full panel clears topmost immediately");
        Check(!PinVisible() && store.LoadSettings().SimplifiedTopmost, "The full panel remembers the compact-only preference");
        Click(ModeButton("精简模式")); await Settle(dialog);
        CheckTopmost(true, "Returning to compact mode restores the pin");
        Toggle(dialog, pin).IsChecked = false; await Settle(dialog);
        CheckTopmost(false, "Turning the setting off unpins the compact widget immediately");
        Click(ModeButton("返回完整界面")); await Settle(dialog);
        dialog.Close();
        Console.WriteLine("PASS only the opted-in compact widget is topmost, including native z-order, desktop placement and live mode changes");
    }

    private static async Task CheckStatusLayout(Window dialog, string? output)
    {
        dialog.Width = 820;
        dialog.Height = 820;
        Descendants<RadioButton>(dialog).Single(tab => tab.GroupName == "settings-pages" && (string)tab.Tag == "状态检测").IsChecked = true;
        await Settle(dialog);
        var preview = Descendants<StatusPreviewPanel>(dialog).Single();
        var scroll = Descendants<ScrollViewer>(dialog).Single(viewer => viewer.Name == "SettingsContentScroll");
        var wideViewport = scroll.ViewportWidth;
        var scrollbar = Descendants<ScrollBar>(scroll).Single(bar => bar.Orientation == Orientation.Vertical);
        Check(scroll.ScrollableHeight == 0 && scrollbar.Opacity == 0 && !scrollbar.IsHitTestVisible,
            "The reserved gutter is invisible and inactive when the page fits");

        dialog.Height = 430;
        await Settle(dialog);
        Check(scroll.ScrollableHeight > 0 && Math.Abs(scroll.ViewportWidth - wideViewport) < 0.1,
            $"Status settings keep the same viewport width when overflow changes ({wideViewport} → {scroll.ViewportWidth})");
        var choice = Descendants<RadioButton>(preview).Single(radio => AutomationProperties.GetName(radio) == CodexStatusExamples.Get(2).Name);
        choice.IsChecked = true;
        await Settle(dialog);
        Check(Descendants<StatusLamp>(preview).Single().Status?.Signal == CodexSignal.NeedsInput,
            "Status settings remain responsive and show the selected example");
        if (output is not null) ProductScreenshotSmoke.Capture(dialog, output, "status-settings-short.png");
        scroll.ScrollToBottom();
        await Settle(dialog);
        var issues = Descendants<Button>(dialog).Single(button => AutomationProperties.GetName(button) == L.F("异常会话", "Session issues"));
        var bounds = issues.TransformToAncestor(scroll).TransformBounds(new(0, 0, issues.ActualWidth, issues.ActualHeight));
        Check(scroll.VerticalOffset > 0 && bounds.Top >= 0 && bounds.Bottom <= scroll.ActualHeight,
            "Session issues stay reachable below the status examples");
        dialog.Height = 720;
        await Settle(dialog);
        Check(Math.Abs(scroll.ViewportWidth - wideViewport) < 0.1 && choice is { IsLoaded: true, IsChecked: true },
            "Resizing through the overflow boundary does not rebuild the status choices or reset the selection");

        Descendants<RadioButton>(dialog).Single(tab => tab.GroupName == "settings-pages" && (string)tab.Tag == "外观").IsChecked = true;
        await Settle(dialog);
        Check(scroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto, "Other settings pages keep automatic scrollbar visibility");
        Console.WriteLine("PASS status settings keep a stable viewport and reachable diagnostics when content overflows");
    }

    private static Expander Details(Window window, string label) =>
        Descendants<Expander>(window).Single(item => AutomationProperties.GetName(item) == label);

    private static CheckBox Toggle(Window window, string label) => Descendants<CheckBox>(window).Single(box => AutomationProperties.GetName(box) == label);
    private static RadioButton Selected(Window window) => Descendants<RadioButton>(window).Single(tab => tab.GroupName == "settings-pages" && tab.IsChecked == true);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static bool HasIcon(ContentControl control) => control.Content is DependencyObject content && Descendants<AppIcon>(content).Any();
    private static bool InsideWidth(FrameworkElement element, Window window)
    {
        var bounds = element.TransformToAncestor(window).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
        return bounds.Left >= -1 && bounds.Right <= window.ActualWidth + 1;
    }
    private static object? Call(MainWindow main, string name, params object?[] args)
        => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, args);
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Settle(Window window) { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout(); }
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint window, int index);
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
