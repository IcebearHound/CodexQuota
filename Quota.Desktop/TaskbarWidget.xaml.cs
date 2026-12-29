using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;

public partial class TaskbarWidget : Window
{
    private static readonly DropShadowEffect LightTaskbarLampShadow = new()
    {
        Color = Colors.Black, BlurRadius = 2, ShadowDepth = 0.8, Direction = 270, Opacity = 0.45
    };
    static TaskbarWidget() => LightTaskbarLampShadow.Freeze();

    private readonly MainWindow main;
    private readonly ObservableCollection<AccountGroupViewModel> accounts;
    private readonly TaskbarWindowHost host;
    private readonly DispatcherTimer openTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer closeTimer = new() { Interval = TimeSpan.FromMilliseconds(550) };
    private readonly DispatcherTimer visibilityCheck = new(DispatcherPriority.Input) { Interval = TaskbarWindowHost.IdleInterval };
    private AccountGroupViewModel[] observed = [];
    private string? selectedApiKey;
    private bool quotaPairRequested;
    private readonly string? proofDirectory;
    private bool proofSaved;
    private TaskbarFlyout? flyout;
    private bool flyoutPinned;
    private readonly StatusLamp[] quotaLamps;
    private readonly FrameworkElement[] hoverShortcuts;
    internal bool FlyoutPinned => flyoutPinned;
    public TokenRateViewModel TokenRate => main.TokenRate;
    public ActiveQuotaPaceViewModel ActiveQuotaPace => main.HeaderMetrics.QuotaPace;
    public ResetStatusViewModel ResetStatus => main.ResetStatus;
    public NotificationInbox Inbox => main.Inbox;
    public FrenzyStatusViewModel FrenzyStatus => main.FrenzyStatus;
    private void OpenStatus(object sender, RoutedEventArgs args) { CloseAccounts(); main.OpenWidgetStatus(); }
    private void OpenFrenzy(object sender, RoutedEventArgs args) { CloseAccounts(); main.ShowFrenzyOptions(); }
    private bool openPending;
    private bool pendingActivation;
    private bool closed;
    private DispatcherOperation? queuedAlignment;
    private RgbColor? lastBackground;
    private string? lastAccent;
    private RgbColor? lastTextColor;
    private bool menuBackground;
    public bool NativeWindowAlive => host.WindowAlive;
    internal void RefreshPlacement() { host.InvalidateLayout(); Align(); }
    public int? DockError { get; private set; }
    public bool DockVisible => host.Visible;
    public bool DockSuppressed => host.Suppressed;
    public string UnavailableMessage => host.LayoutReady
        ? L.F("任务栏空位不足，额度条已暂停显示。请为任务栏腾出空位，或在外观设置中关闭任务栏额度条。", "There is not enough taskbar space. Free some taskbar space or disable the quota strip in Appearance settings.")
        : L.F("暂时无法读取任务栏布局。请稍候，或在外观设置中重新开关任务栏额度条。", "The taskbar layout is temporarily unavailable. Wait a moment or toggle the taskbar strip in Appearance settings.");
    public object DockState => new { Attached = host.IsDocked, Hosting = "independent-overlay", Detailed = main.DetailedTaskbar, Widget = host.Bounds, Taskbar = host.TaskbarBounds, host.OccupiedBounds, ActualWidth, ActualHeight, Visible = host.Visible, host.HitTestVisible, Layered = host.Layered, TaskbarBackground = host.BackgroundColor?.Hex, TextColor = PercentText.Foreground?.ToString(), RingColor = ProgressRing.Foreground?.ToString(), TrackColor = ProgressRing.Track?.ToString(), host.LayoutReady, host.Suppressed, host.ShowsApi, host.ShowsBudget, Signal = main.CodexStatus.Signal.ToString(), ReadIssue = main.CodexStatus.ReadIssue.ToString(), main.CodexStatus.Breathing, main.CodexStatus.NeedsInput, FlyoutVisible = flyout?.IsVisible == true, host.FlyoutBounds, host.FlyoutNativeVisible, host.FlyoutHitTestVisible, AccountCount = accounts.Count };
    public void ShowAccounts(bool activate = true)
    {
        if (closed) return;
        if (activate) flyoutPinned = true;
        KeepFlyoutOpen();
        if (!host.Visible) { openPending = true; pendingActivation = activate; return; }
        var panel = PrepareFlyout();
        panel.SetAccountLayout(main.DetailedTaskbar);
        panel.ShowActivated = activate;
        var offset = MonitorGeometry.FromPoint(host.Bounds.Left, host.Bounds.Top, out var work)
            && host.TaskbarBounds.CenterY < work.CenterY ? -8 : 8;
        panel.ShowAnimated(() => host.PositionFlyout(panel), offset);
        if (activate)
        {
            panel.Activate();
            // A click can pin a preview mid-animation without moving or showing its HWND.
            host.RaiseFlyout();
        }
        if (proofDirectory is not null) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, SaveFlyoutProof);
    }
    private TaskbarFlyout PrepareFlyout()
    {
        if (flyout is not null) return flyout;
        flyout = new TaskbarFlyout(this, main, accounts);
        new WindowInteropHelper(flyout).EnsureHandle();
        var body = flyout.Body;
        body.Measure(new Size(flyout.Width, 480));
        body.Arrange(new Rect(new Point(), body.DesiredSize));
        body.UpdateLayout();
        return flyout;
    }
    private void WarmFlyout()
    {
        if (closed || flyout is not null) return;
        var panel = PrepareFlyout();
        var topmost = panel.Topmost;
        panel.Topmost = false;
        panel.ShowActivated = false;
        panel.Opacity = 0;
        try { panel.Show(); panel.UpdateLayout(); }
        finally { panel.HideImmediately(); panel.Topmost = topmost; }
    }
    internal void KeepFlyoutOpen() { closeTimer.Stop(); openTimer.Stop(); }
    private void HideFlyoutForUndock()
    {
        KeepFlyoutOpen();
        if (flyout is not { IsVisible: true }) return;
        flyoutPinned = false;
        flyout.HideImmediately();
    }
    internal void CloseFlyoutLater() { openTimer.Stop(); if (!flyoutPinned) closeTimer.Start(); }
    internal void CloseAccounts() { flyoutPinned = false; KeepFlyoutOpen(); openPending = false; flyout?.HideAnimated(); }
    internal void SelectDisplayedApiAccount(AccountGroupViewModel account)
    {
        if (!account.IsApi || !main.ShowApiInTaskbar) return;
        selectedApiKey = account.Key;
        UpdateStatus();
    }
    internal void RefreshApiVisibility() { flyout?.RefreshApiVisibility(); UpdateStatus(); if (IsLoaded) QueueAlignment(); }
    private IEnumerable<AccountGroupViewModel> ApiAccounts => main.ShowApiInTaskbar ? accounts.Where(account => account.IsApi) : [];

    public TaskbarWidget(MainWindow main, ObservableCollection<AccountGroupViewModel> accounts, string? proofDirectory)
        : this(main, accounts, proofDirectory, new TaskbarWindowHost()) { }

    internal TaskbarWidget(MainWindow main, ObservableCollection<AccountGroupViewModel> accounts, string? proofDirectory, TaskbarWindowHost host)
    {
        this.host = host;
        this.main = main; this.accounts = accounts; this.proofDirectory = proofDirectory; InitializeComponent();
        StripBudget.SetBinding(DataContextProperty, main.BudgetBinding);
        Bar.MouseRightButtonUp += (_, args) =>
        {
            KeepFlyoutOpen();
            var menu = main.CreateWidgetMenu(); menu.PlacementTarget = Bar;
            menu.Closed += (_, _) => { if (!flyoutPinned) CloseFlyoutLater(); };
            menu.IsOpen = true; args.Handled = true;
        };
        quotaLamps = [RuntimeLamp, FullRuntimeLamp, PairRingLamp, PairBarLamp];
        foreach (var lamp in quotaLamps) lamp.Status = main.CodexStatus;
        hoverShortcuts = [RingStatus, BarStatus, PairRingStatus, PairBarStatus, StripFrenzyBadge];
        foreach (var target in hoverShortcuts)
        {
            target.MouseEnter += (_, _) => openTimer.Stop();
            target.MouseLeave += (_, _) => QueueHoverPreview();
        }
        Left = -10000; Top = -10000;
        SourceInitialized += (_, _) =>
        {
            TaskbarWindowHost.ConfigureOverlay(this, noActivate: true);
            if (PresentationSource.FromVisual(this) is HwndSource source) source.CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
        };
        accounts.CollectionChanged += AccountsChanged;
        openTimer.Tick += (_, _) => ShowAccounts(false);
        closeTimer.Tick += (_, _) => { closeTimer.Stop(); if (!flyoutPinned && !Bar.IsMouseOver && flyout is { IsMouseOver: false }) flyout.HideAnimated(); };
        // Use one bounded check for fullscreen and stacking. Don't react to each
        // foreground/reorder event while Explorer is opening a jump list.
        visibilityCheck.Tick += (_, _) =>
        {
            if (closed) return;
            if (host.VisibilityChanged()) Align();
            else host.RestoreIfCovered();
            UpdateMenuBackground();
            visibilityCheck.Interval = host.CheckInterval();
        };
        host.LayoutAvailable += () => { if (IsLoaded) Align(); };
        Loaded += (_, _) => { ObserveAccounts(); Align(); Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, WarmFlyout); };
        Closed += (_, _) => { closed = true; queuedAlignment?.Abort(); visibilityCheck.Stop(); host.Dispose(); flyout?.Close(); openTimer.Stop(); closeTimer.Stop(); accounts.CollectionChanged -= AccountsChanged; foreach (var account in observed) account.PropertyChanged -= AccountChanged; };
    }
    internal void QueueAlignment()
    {
        if (closed || Dispatcher.HasShutdownStarted || queuedAlignment?.Status == DispatcherOperationStatus.Pending) return;
        queuedAlignment = Dispatcher.BeginInvoke(DispatcherPriority.Background, Align);
    }
    public void Align()
    {
        if (closed) return;
        try
        {
            var docked = host.Dock(this, main.DetailedTaskbar, main.TaskbarPosition, main.TaskbarMetricsRequested, ApiAccounts.Any(),
                main.TaskbarBudgetRequested, CurrentAccount?.CurrentTaskbarPair is not null);
            DockError = null;
            if (!docked) HideFlyoutForUndock();
            else
            {
                flyout?.SetAccountLayout(main.DetailedTaskbar);
                if (flyout is { IsVisible: true, IsTransitioning: false }) host.PositionFlyout(flyout);
                if (openPending) { var activate = pendingActivation; openPending = false; ShowAccounts(activate); }
                if (proofDirectory is not null && !proofSaved) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, SaveProof);
            }
        }
        catch (Win32Exception error)
        {
            host.Hide(); HideFlyoutForUndock(); DockError = error.NativeErrorCode;
            if (proofDirectory is not null)
                try { File.WriteAllText(Path.Combine(proofDirectory, "taskbar-dock-error.txt"), error.NativeErrorCode.ToString()); }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
        visibilityCheck.IsEnabled = host.IsDocked || host.Suppressed;
        UpdateMenuBackground();
        UpdateStatus();
        if ((host.LayoutReady || host.Suppressed) && Application.Current is App app && app.EarlyStrip is { } early)
            early.TransferTo(this);
    }
    private void UpdateMenuBackground()
    {
        if (menuBackground == host.BesideMenu) return;
        menuBackground = host.BesideMenu;
        if (!menuBackground) Bar.ClearValue(System.Windows.Controls.Border.BackgroundProperty);
        else
        {
            var color = host.BackgroundColor ?? new RgbColor(32, 32, 32);
            Bar.Background = new SolidColorBrush(Color.FromRgb(color.Red, color.Green, color.Blue));
        }
    }
    private void AccountsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        ObserveAccounts();
        if (IsLoaded) QueueAlignment();
    }
    private void AccountChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or "" or nameof(AccountGroupViewModel.FocusWindow) or nameof(AccountGroupViewModel.IsCurrent) or nameof(AccountGroupViewModel.CurrentTaskbarPair)) UpdateStatus();
    }
    private void ObserveAccounts()
    {
        foreach (var account in observed) account.PropertyChanged -= AccountChanged;
        observed = accounts.ToArray();
        foreach (var account in observed) account.PropertyChanged += AccountChanged;
        UpdateStatus();
    }
    private AccountGroupViewModel? CurrentAccount => accounts.FirstOrDefault(account => account.HasCurrentLogin);

    private void UpdateStatus()
    {
        var current = CurrentAccount;
        var hasPair = current?.CurrentTaskbarPair is not null;
        if (quotaPairRequested != hasPair)
        {
            quotaPairRequested = hasPair;
            if (IsLoaded) QueueAlignment();
        }
        var showPair = hasPair && host.ShowsQuotaPair;
        CompactPanel.Visibility = !showPair && !main.DetailedTaskbar ? Visibility.Visible : Visibility.Collapsed;
        FullPanel.Visibility = !showPair && main.DetailedTaskbar ? Visibility.Visible : Visibility.Collapsed;
        CompactQuotaPair.Visibility = showPair && !main.DetailedTaskbar ? Visibility.Visible : Visibility.Collapsed;
        FullQuotaPair.Visibility = showPair && main.DetailedTaskbar ? Visibility.Visible : Visibility.Collapsed;
        StripBudget.Visibility = host.ShowsBudget ? Visibility.Visible : Visibility.Collapsed;
        StripMetrics.Visibility = host.ShowsMetrics ? Visibility.Visible : Visibility.Collapsed;
        DataContext = current;
        var api = ApiAccounts.FirstOrDefault(account => account.Key == selectedApiKey) ?? ApiAccounts.FirstOrDefault();
        StripApi.DataContext = api;
        StripApi.Visibility = host.ShowsApi && api is not null ? Visibility.Visible : Visibility.Collapsed;
        if (host.BackgroundColor is not { } background) return;
        var sourceColor = (DataContext as AccountGroupViewModel)?.CurrentTaskbarWindow?.Color ?? "#82938D";
        if (lastBackground == background && lastAccent == sourceColor) return;
        var foreground = ContrastColors.TextOn(background, lastTextColor);
        lastTextColor = foreground;
        Foreground = new SolidColorBrush(Color.FromRgb(foreground.Red, foreground.Green, foreground.Blue));
        Resources["TaskbarText"] = Foreground;
        var unread = ContrastColors.AccentOn(new(120, 202, 255), background, 4.5);
        Resources["Accent"] = new SolidColorBrush(Color.FromRgb(unread.Red, unread.Green, unread.Blue));
        var pace = ContrastColors.AccentOn(new(82, 218, 178), background);
        Resources["PaceAccent"] = new SolidColorBrush(Color.FromRgb(pace.Red, pace.Green, pace.Blue));
        var warning = ContrastColors.AccentOn(new(255, 193, 79), background, 4.5);
        Resources["Warning"] = new SolidColorBrush(Color.FromRgb(warning.Red, warning.Green, warning.Blue));
        ProgressRing.Track = new SolidColorBrush(Color.FromArgb(65, foreground.Red, foreground.Green, foreground.Blue));
        Resources["TaskbarTrack"] = ProgressRing.Track;
        var source = (Color)ColorConverter.ConvertFromString(sourceColor);
        var accent = ContrastColors.AccentOn(new(source.R, source.G, source.B), background);
        ProgressRing.Foreground = new SolidColorBrush(Color.FromRgb(accent.Red, accent.Green, accent.Blue));
        var lampShadow = ContrastColors.TextOn(background) == new RgbColor(0, 0, 0) ? LightTaskbarLampShadow : null;
        foreach (var lamp in quotaLamps) lamp.Effect = lampShadow;
        lastBackground = background; lastAccent = sourceColor;
    }
    private void BarEnter(object sender, MouseEventArgs args)
    {
        closeTimer.Stop();
        QueueHoverPreview();
    }
    private void QueueHoverPreview()
    {
        if (Bar.IsMouseOver && !flyoutPinned && !hoverShortcuts.Any(target => target.IsMouseOver))
            openTimer.Start();
    }
    private void LeaveArea(object sender, MouseEventArgs args)
    {
        if (openPending && !pendingActivation) openPending = false;
        CloseFlyoutLater();
    }
    private void ToggleFlyout(object sender, MouseButtonEventArgs args)
    {
        KeepFlyoutOpen();
        if (flyoutPinned && flyout is { IsVisible: true }) CloseAccounts(); else ShowAccounts();
        args.Handled = true;
    }
    private void CycleApiAccount(object sender, MouseWheelEventArgs args)
    {
        args.Handled = true;
        if (NextAccount(ApiAccounts, StripApi.DataContext as AccountGroupViewModel, args.Delta) is not { } next) return;
        selectedApiKey = next.Key;
        UpdateStatus();
    }
    private static AccountGroupViewModel? NextAccount(IEnumerable<AccountGroupViewModel> accounts, AccountGroupViewModel? current, int delta)
    {
        var options = accounts.ToArray();
        if (options.Length == 0) return null;
        var index = Math.Max(0, Array.IndexOf(options, current));
        return options[(index + (delta < 0 ? 1 : options.Length - 1)) % options.Length];
    }
    private void SaveProof()
    {
        if (proofDirectory is null || proofSaved || !host.IsDocked || ActualWidth <= 0 || ActualHeight <= 0 || DataContext is null) return;
        try
        {
            Directory.CreateDirectory(proofDirectory);
            var dpi = VisualTreeHelper.GetDpi(this);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(Bar.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(Bar.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(Bar);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(proofDirectory, "taskbar-preview.png"))) encoder.Save(stream);
            File.WriteAllText(Path.Combine(proofDirectory, "taskbar-proof.json"), JsonSerializer.Serialize(new { AttachedToTaskbar = host.IsDocked, Widget = host.Bounds, Taskbar = host.TaskbarBounds, ActualWidth, ActualHeight }, new JsonSerializerOptions { WriteIndented = true }));
            proofSaved = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    private void SaveFlyoutProof()
    {
        if (proofDirectory is null || flyout is not { IsVisible: true } || flyout.Body.ActualHeight <= 0) return;
        try
        {
            var body = flyout.Body;
            var dpi = VisualTreeHelper.GetDpi(body);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(body.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(body.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(body);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(proofDirectory, "taskbar-flyout-preview.png")); encoder.Save(stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
