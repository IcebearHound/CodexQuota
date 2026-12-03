using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Quota.Core;

namespace Quota.Desktop;

public sealed class GuideWindow : Window
{
    private readonly MainWindow main;
    private readonly Grid frame = new();
    private readonly QuotaPreviewPanel quotaPreview;
    private readonly StatusPreviewPanel statusPreview = new(inGuide: true);
    private readonly StackPanel body = new();
    private readonly ScrollViewer scroll;
    private readonly CancellationTokenSource lifetime = new();
    private const int ApiCreditChapter = 2;
    private const int PlacementChapter = 4;
    internal const int FrenzyChapter = 5;
    internal const int WebSocketChapter = 6;
    internal const int StartupChapter = 7;
    private const int LastChapter = StartupChapter;
    private static readonly string[] ChapterIcons = ["timer", "log-in", "layers", "activity", "monitor", "flame", "wifi", "power"];
    private int page;
    private bool busy, closed;
    private (bool Rail, bool Compact, bool Short) layout;
    private RadioButton[] chapterChoices = [];
    private Button? nextButton;
    private Button? backButton;
    private AccountConnectionResult? connectionResult;
    internal bool WasDismissed { get; private set; }
    public GuideWindow(MainWindow main)
    {
        this.main = main;
        quotaPreview = new(main.GuideSettings.ShowUsed, inGuide: true);
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(NativeWindowMessage);
        Width = Math.Min(820, SystemParameters.WorkArea.Width - 32);
        Height = Math.Min(620, SystemParameters.WorkArea.Height - 32);
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Topmost = main.Topmost;
        if (main.IsVisible && main.ShowInTaskbar) Owner = main;
        FontFamily = main.FontFamily;
        UseLayoutRounding = true;
        SetResourceReference(BackgroundProperty, "Background");
        SetResourceReference(ForegroundProperty, "Text");
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new()
        {
            CaptionHeight = 0, ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(WindowSurface.CornerRadius), UseAeroCaptionButtons = false
        });
        scroll = new() { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var outer = new Border { Child = frame, BorderThickness = new Thickness(1) };
        outer.CornerRadius = new CornerRadius(WindowSurface.CornerRadius);
        outer.SetResourceReference(Border.BackgroundProperty, "Background");
        outer.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        Content = outer;
        Loaded += (_, _) => WindowPlacementGuard.EnsureVisible(this);
        SizeChanged += (_, _) => { if (IsLoaded && layout != GetLayout()) Render(); };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplaysChanged;
        L.LanguageChanged += LanguageChanged;
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) { args.Handled = true; Dismiss(); }
        };
        Closed += (_, _) =>
        {
            closed = true; lifetime.Cancel(); lifetime.Dispose();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplaysChanged;
            L.LanguageChanged -= LanguageChanged;
        };
        ShowPage(0);
    }
    // Owner destruction can raise Closing, so explicit UI dismissal completes onboarding.
    public void Dismiss() { WasDismissed = true; Close(); }
    private nint NativeWindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0112 && ((long)wParam & 0xFFF0) == 0xF060) WasDismissed = true;
        return 0;
    }

    public void ShowPage(int index)
    {
        if (busy || closed) return;
        page = Math.Clamp(index, 0, LastChapter);
        if (page == PlacementChapter) main.BeginGuidePlacement();
        Render();
        scroll.ScrollToTop();
        if (SystemParameters.ClientAreaAnimation)
        {
            body.BeginAnimation(OpacityProperty, new DoubleAnimation(0.65, 1, TimeSpan.FromMilliseconds(150)));
            var slide = new TranslateTransform(); body.RenderTransform = slide;
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(5, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
    }

    private static string[] Chapters =>
        [L.T("额度监测"), L.F("连接账号", "Connect accounts"), L.F("API 赠送额度", "API credits"),
        L.F("状态灯", "Status lights"), L.F("放置小组件", "Widget placement"), L.T("狂暴模式"),
        L.F("WebSocket 代理", "WebSocket proxy"), L.F("开机自启", "Start with Windows")];

    private (bool Rail, bool Compact, bool Short) GetLayout()
    {
        var w = ActualWidth > 0 ? ActualWidth : Width;
        var h = ActualHeight > 0 ? ActualHeight : Height;
        return (w >= 680 && h >= 400, w < 420, h < 480);
    }

    private void Render()
    {
        Title = L.F("Codex Quota · 使用导览", "Codex Quota · Guide");
        layout = GetLayout();
        var inset = layout.Compact ? 16 : layout.Rail ? 32 : 24;
        frame.Children.Clear();
        frame.RowDefinitions.Clear();
        frame.ColumnDefinitions.Clear();
        frame.RowDefinitions.Add(new() { Height = GridLength.Auto });
        frame.RowDefinitions.Add(new() { Height = layout.Rail ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        if (!layout.Rail) frame.RowDefinitions.Add(new());
        frame.RowDefinitions.Add(new() { Height = GridLength.Auto });
        if (layout.Rail) frame.ColumnDefinitions.Add(new() { Width = new GridLength(190) });
        frame.ColumnDefinitions.Add(new());

        var header = BuildHeader();
        Grid.SetColumnSpan(header, frame.ColumnDefinitions.Count);
        frame.Children.Add(header);
        var navigation = BuildNavigation();
        Grid.SetRow(navigation, 1);
        if (layout.Rail) Grid.SetRowSpan(navigation, 2);
        frame.Children.Add(navigation);
        var contentColumn = layout.Rail ? 1 : 0;
        var contentRow = layout.Rail ? 1 : 2;
        body.Margin = new Thickness(inset, layout.Short ? 14 : 28, inset - 10, 12);
        scroll.Margin = new Thickness(0, 0, 10, 0);
        AutomationProperties.SetName(scroll, L.F("导览内容", "Guide content"));
        Grid.SetColumn(scroll, contentColumn); Grid.SetRow(scroll, contentRow); frame.Children.Add(scroll);
        RenderPage();
        var footer = BuildFooter(inset);
        Grid.SetColumn(footer, contentColumn); Grid.SetRow(footer, contentRow + 1); frame.Children.Add(footer);
    }

    private Border BuildHeader()
    {
        var header = new Grid { MinHeight = layout.Short ? 44 : 56, Margin = new Thickness(layout.Compact ? 16 : 20, 0, 12, 0), Background = Brushes.Transparent };
        header.ColumnDefinitions.Add(new()); header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        brand.Children.Add(new BrandIcon { Width = 24, Height = 24, Margin = new Thickness(0, 0, 9, 0) });
        var wordmark = Text("Codex Quota", 14, false, 0);
        wordmark.FontWeight = FontWeights.SemiBold; wordmark.VerticalAlignment = VerticalAlignment.Center;
        brand.Children.Add(wordmark); header.Children.Add(brand);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var language = Button(L.IsEnglish ? "中文" : "English", () => main.SetGuideLanguage(L.IsEnglish ? "zh-CN" : "en"), true);
        language.IsEnabled = !busy; tools.Children.Add(language);
        var close = Button("", Dismiss, true); close.Content = Glyph("x"); close.ToolTip = L.T("关闭");
        close.Style = (Style)FindResource("IconButton"); close.Padding = new Thickness(0); close.Width = 32; close.Height = 32; tools.Children.Add(close);
        Grid.SetColumn(tools, 1); header.Children.Add(tools);
        header.MouseLeftButtonDown += (_, args) => { if (!tools.IsMouseOver && args.ButtonState == MouseButtonState.Pressed) DragMove(); };
        return Surface(header, new Thickness(0, 0, 0, 1), "SidebarFill");
    }

    private Border BuildNavigation()
    {
        var chapters = Chapters;
        var rail = new StackPanel { Margin = new Thickness(12, 24, 12, 0) };
        var steps = new UniformGrid { Columns = chapters.Length, Margin = new Thickness(12, 5, 12, 5) };
        if (layout.Rail)
        {
            var label = Text(L.F("使用导览", "SETUP GUIDE"), 11, true, 10);
            label.Margin = new Thickness(12, 0, 0, 10); label.FontWeight = FontWeights.SemiBold;
            rail.Children.Add(label);
        }
        Panel nav = layout.Rail ? rail : steps;
        chapterChoices = new RadioButton[chapters.Length];
        for (var i = 0; i < chapters.Length; i++)
        {
            var destination = i;
            var choice = new RadioButton
            {
                Content = layout.Rail ? SettingsControls.Label(chapters[i], ChapterIcons[i], 12) : (i + 1).ToString("00"),
                IsChecked = page == i, GroupName = "guide-chapters", Style = (Style)FindResource("SettingsNavigation"), IsEnabled = !busy,
                Margin = layout.Rail ? new Thickness(0, 0, 0, 3) : new Thickness(2, 0, 2, 0),
                Padding = layout.Rail ? new Thickness(12, 10, 6, 10) : new Thickness(4, 5, 4, 5),
                HorizontalContentAlignment = layout.Rail ? HorizontalAlignment.Left : HorizontalAlignment.Center,
                FontWeight = i == page ? FontWeights.SemiBold : FontWeights.Normal,
                ToolTip = layout.Rail ? null : chapters[i],
                Opacity = busy ? 0.48 : 1,
                MinHeight = layout.Rail ? 39 : 30
            };
            AutomationProperties.SetName(choice, chapters[i]);
            choice.Checked += (_, _) =>
            {
                var restoreFocus = choice.IsKeyboardFocusWithin;
                ShowPage(destination);
                if (restoreFocus) chapterChoices[destination].Focus();
            };
            chapterChoices[i] = choice;
            nav.Children.Add(choice);
        }
        return Surface(nav, layout.Rail ? new Thickness(0, 0, 1, 0) : new Thickness(0, 0, 0, 1), "SidebarFill");
    }

    private void RenderPage()
    {
        body.Children.Clear();
        switch (page)
        {
            case 0: QuotaPage(); break;
            case 1: ConnectionPage(); break;
            case ApiCreditChapter: ApiCreditPage(); break;
            case 3: StatusPage(); break;
            case PlacementChapter: PlacementPage(); break;
            case FrenzyChapter: FrenzyPage(); break;
            case WebSocketChapter: WebSocketPage(); break;
            case StartupChapter: StartupPage(); break;
        }
    }

    private Border BuildFooter(int inset)
    {
        var footer = new Grid { Margin = new Thickness(inset, layout.Short ? 6 : 11, inset, layout.Short ? 6 : 11) };
        footer.ColumnDefinitions.Add(new()); footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var skip = Button(L.F("稍后设置", "Set up later"), Dismiss, true); footer.Children.Add(skip); skip.HorizontalAlignment = HorizontalAlignment.Left;
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        backButton = null;
        if (page > 0)
        {
            var previous = Button(L.F("上一步", "Back"), () => { ShowPage(page - 1); (backButton ?? nextButton)?.Focus(); }, true);
            previous.IsEnabled = !busy; actions.Children.Add(previous); backButton = previous;
        }
        var next = Button(page == LastChapter ? L.F("完成", "Finish") : L.F("下一步", "Next"), () =>
        {
            if (page == LastChapter) Dismiss();
            else { ShowPage(page + 1); nextButton?.Focus(); }
        });
        next.Style = (Style)FindResource("GuidePrimaryButton");
        next.MinWidth = layout.Compact ? 76 : 100; next.IsEnabled = !busy; nextButton = next;
        actions.Children.Add(next); Grid.SetColumn(actions, 1); footer.Children.Add(actions);
        return Surface(footer, new Thickness(0, 1, 0, 0), "Background");
    }

    private void QuotaPage()
    {
        Heading(L.F("看清额度何时重置", "See when quota resets"), L.F("短期与每周额度独立重置。圆环显示当前最紧张的额度。", "Short-term and weekly limits reset separately. The ring shows the tighter limit."));
        quotaPreview.RefreshContent(); body.Children.Add(quotaPreview);
        main.BuildMonitoringOptions(body, inGuide: true);
    }
    internal void RefreshMonitoringOptions() { if (page == 0 && !closed) RenderPage(); }
    internal void RefreshAccountSwitchingOptions() { if (page == 1 && !closed) RenderPage(); }
    internal void RefreshApiCreditOptions() { if (page == ApiCreditChapter && !closed) RenderPage(); }
    internal void RefreshFrenzyOptions() { if (page == FrenzyChapter && !closed) RenderPage(); }
    private void ApiCreditPage()
    {
        Heading(L.F("API 赠送额度", "API promotional credits"),
            L.F("查看 OpenAI Platform 各组织的余额和到期日，与 Codex 额度分开。", "See balances and expiry dates by OpenAI Platform organization, separate from Codex quota."));
        main.BuildApiCreditOptions(body, this, inGuide: true);
    }
    private void StatusPage()
    {
        Heading(L.F("读懂状态灯", "Read the status light"), L.F("选择一个状态，预览主面板和任务栏上的状态灯。", "Pick a state to preview the light in the main window and on the taskbar."));
        statusPreview.RefreshContent(); body.Children.Add(statusPreview);
    }

    private void ConnectionPage()
    {
        Heading(L.F("连接 Codex 账号", "Connect Codex accounts"), L.F("添加账号后，可在一个面板查看各账号的额度。", "Add accounts to track their quota in one place."));
        ConnectionAction("download", L.F("从 CC Switch 导入", "Import from CC Switch"),
            L.F("导入本机已有的账号，保留自定义名称。", "Import local accounts and keep custom names."), true);
        ConnectionAction("log-in", L.F("原生登录", "Sign in with Codex"),
            L.F("在浏览器中打开 Codex 官方登录页。", "Open the official Codex sign-in page in your browser."), false);
        var feedback = busy ? L.F("正在等待额度同步，可以稍后连接。", "Waiting for quota sync. You can connect later.") : connectionResult?.Description;
        if (feedback is not null)
        {
            var message = Text(feedback, 12, true);
            AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
            body.Children.Add(message);
        }
        var label = Text(L.F("账号切换", "Account switching"), 13, false, 8);
        label.FontWeight = FontWeights.SemiBold;
        label.Margin = new Thickness(0, 12, 0, 8);
        body.Children.Add(label);
        main.BuildAccountSwitchingOptions(body, inGuide: true);
    }

    private void ConnectionAction(string icon, string title, string description, bool import)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new() { Width = new GridLength(38) }); row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() { Width = new GridLength(20) });
        var badge = new Border { Child = Glyph(icon), Width = 30, Height = 30, CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Left };
        badge.SetResourceReference(Border.BackgroundProperty, "SelectedFill");
        row.Children.Add(badge);
        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var heading = Text(title, 13, false, 3); heading.FontWeight = FontWeights.SemiBold;
        copy.Children.Add(heading); copy.Children.Add(Text(description, 12, true, 0)); Grid.SetColumn(copy, 1); row.Children.Add(copy);
        var arrow = Glyph("chevron-right"); arrow.SetResourceReference(AppIcon.ForegroundProperty, "Muted");
        Grid.SetColumn(arrow, 2); row.Children.Add(arrow);
        var action = new Button { Content = row, Style = (Style)FindResource("GuideAction"), IsEnabled = !busy };
        AutomationProperties.SetName(action, title);
        AutomationProperties.SetHelpText(action, description);
        action.Click += async (_, _) => await ConnectAsync(import);
        body.Children.Add(action);
    }

    private async Task ConnectAsync(bool import)
    {
        if (busy) return;
        if (main.GuideDemo) { connectionResult = new(AccountConnectionOutcome.Demo); Render(); return; }
        busy = true; Render();
        try
        {
            await main.PrepareGuideConnectionAsync(lifetime.Token);
            if (closed) return;
            Hide();
            connectionResult = await main.ConnectFromGuideAsync(import);
        }
        catch (Exception error) when (error is CodexException or System.IO.IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            connectionResult = error is OperationCanceledException ? new(AccountConnectionOutcome.Canceled) : new(AccountConnectionOutcome.Failed, error.Message);
        }
        finally { busy = false; if (!closed) { Show(); Render(); Activate(); } }
    }

    private void DisplaysChanged(object? sender, EventArgs args)
    {
        if (closed || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (closed) return;
            WindowPlacementGuard.EnsureVisible(this);
            Render();
        });
    }
    private void LanguageChanged(object? sender, EventArgs args) { if (!closed) Render(); }

    private void PlacementPage()
    {
        Heading(L.F("布置任务栏小组件", "Place your taskbar widget"), L.F("小组件显示当前 Codex 账号，悬停可看其他账号。", "The widget shows your active Codex account. Hover to see the others."));
        body.Children.Add(new WidgetPlacementPanel(main, inGuide: true));
        body.Children.Add(Text(L.F("提示：双击主面板空白处可切换精简模式。", "Tip: double-click an empty area in the main window to toggle compact mode."), 12, true));
    }

    private void StartupPage()
    {
        Heading(L.F("随 Windows 启动", "Start with Windows"),
            L.F("登录后即可监测额度，不必每次手动打开。", "Have quota monitoring ready when you sign in."));
        var section = new StackPanel();
        main.BuildStartupSetting(section);
        body.Children.Add(SettingsControls.Card(section));
        body.Children.Add(Text(L.F("可在「设置 → 通用 → 窗口行为」更改。", "Change this in Settings → General → Window behavior."), 12, true));
    }

    private void FrenzyPage()
    {
        Heading(L.T("狂暴模式"), L.F("额度耗尽时，用选定的备用账号继续原会话。", "Continue the original chat on selected backup accounts when quota runs out."));
        main.BuildFrenzyOptions(body, inGuide: true);
    }

    private void WebSocketPage()
    {
        Heading(L.F("让 Codex 保持连接", "Keep Codex connected"),
            L.F("普通 HTTPS 能用，不代表 WebSocket 也走了代理。会话回复和远程控制都依赖这种长连接。",
                "HTTPS can work even when WebSockets bypass the proxy. Codex relies on those long-lived connections for chat and remote control."));
        body.Children.Add(SettingsControls.Card(new WebSocketReconnectPreview(), 14));
        body.Children.Add(Text(L.F("绕过代理时，Codex 可能重试五次才回退到 HTTPS，远程控制则可能无法连接。独立 TUN 让这些连接走现有代理。",
            "Five failed retries can push chat back to HTTPS, but remote control may not connect. The independent tunnel sends these connections through your proxy."), 13, true, 12));
        var controls = new StackPanel();
        var title = L.F("打开 CodexQuota 时启动 WebSocket 代理", "Start WebSocket proxy when opening CodexQuota");
        var toggle = SettingsControls.CreateToggle(title, "wifi", main.GuideSettings.WebSocketTunnelAutoStart,
            L.F("默认开启。先配置 sing-box 和代理；Windows 启动 TUN 时仍会请求管理员授权。",
                "On by default. Set up sing-box and a proxy first. Windows still asks for administrator approval."));
        var changing = false;
        void Change(bool enabled)
        {
            if (changing || main.SetWebSocketAutoStart(enabled)) return;
            changing = true;
            toggle.IsChecked = !enabled;
            changing = false;
        }
        toggle.Checked += (_, _) => Change(true);
        toggle.Unchecked += (_, _) => Change(false);
        controls.Children.Add(toggle);
        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        var configure = SettingsControls.Action(L.F("配置并启动", "Set up and start"), "zap", () => main.ConfigureWebSocketFromGuide(this), primary: true);
        var address = SettingsControls.Action(L.F("设置代理地址", "Set proxy address"), "settings-2", main.EditWebSocketProxyFromGuide);
        configure.IsEnabled = address.IsEnabled = !main.GuideDemo;
        actions.Children.Add(configure); actions.Children.Add(address); controls.Children.Add(actions);
        body.Children.Add(SettingsControls.Card(controls, 14));
    }

    private void Heading(string title, string description)
    {
        var heading = Text(title, layout.Short || layout.Compact ? 24 : 30, false, 6);
        heading.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        body.Children.Add(heading);
        var detail = Text(description, 13, true, layout.Short ? 14 : 22); detail.LineHeight = 20; body.Children.Add(detail);
    }
    private static AppIcon Glyph(string kind) => new() { Kind = kind, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
    private static TextBlock Text(string text, int size = 13, bool muted = false, double bottom = 10)
    {
        var block = DialogLayout.Text(text, size, muted); block.Margin = new Thickness(0, 0, 0, bottom); return block;
    }
    private static Border Surface(UIElement content, Thickness edges, string fill)
    {
        var surface = new Border { Child = content, BorderThickness = edges };
        surface.SetResourceReference(Border.BackgroundProperty, fill); surface.SetResourceReference(Border.BorderBrushProperty, "BorderBrush"); return surface;
    }
    private Button Button(string label, Action action, bool quiet = false)
    {
        var button = new Button { Content = label, Padding = new Thickness(layout.Compact ? 10 : 14, 9, layout.Compact ? 10 : 14, 9), MinHeight = 34 };
        if (quiet) button.Style = (Style)FindResource("QuietButton");
        button.Click += (_, _) => action(); return button;
    }
}
