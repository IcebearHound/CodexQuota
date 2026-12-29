using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;

namespace Quota.Desktop;

public partial class TaskbarFlyout : Window
{
    private readonly TaskbarWidget strip;
    private readonly MainWindow main;
    private readonly ListCollectionView displayedAccounts;
    private bool wasActivated;
    private bool transitioning, hiding, closed;
    private bool? appliedBarLayout;
    private int transitionVersion;
    private double restingTop, motionOffset = 8;
    internal bool IsTransitioning => transitioning;
    internal bool IsHiding => hiding;
    public CodexStatusViewModel CodexStatus => main.CodexStatus;
    public ResetStatusViewModel ResetStatus => main.ResetStatus;
    public NotificationInbox Inbox => main.Inbox;
    public FrenzyStatusViewModel FrenzyStatus => main.FrenzyStatus;
    public RefreshStatusViewModel RefreshStatus => main.RefreshStatus;
    internal Border Body => FlyoutBody;

    public TaskbarFlyout(TaskbarWidget strip, MainWindow main, ObservableCollection<AccountGroupViewModel> accounts)
    {
        this.strip = strip;
        this.main = main;
        InitializeComponent();
        SourceInitialized += (_, _) => TaskbarWindowHost.ConfigureOverlay(this, noActivate: false);
        FlyoutBudget.SetBinding(ContentControl.ContentProperty, main.BudgetBinding);
        FlyoutTitleButton.ContextMenu = new HeartMenu(main);
        Left = -10000;
        Top = -10000;
        displayedAccounts = new(accounts) { Filter = item => item is AccountGroupViewModel group && (!group.IsApi || main.ShowApiInFlyout) };
        AccountCards.ItemsSource = displayedAccounts;
        SetAccountLayout(main.DetailedTaskbar);
        Activated += (_, _) => wasActivated = true;
        Deactivated += (_, _) => { if (wasActivated && !strip.FlyoutPinned) HideAnimated(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) { wasActivated = false; ResetTransition(); } };
        SystemParameters.StaticPropertyChanged += AnimationPreferenceChanged;
        Closed += (_, _) => { closed = true; ResetTransition(); displayedAccounts.DetachFromSourceCollection(); SystemParameters.StaticPropertyChanged -= AnimationPreferenceChanged; };
        PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) { strip.CloseAccounts(); args.Handled = true; } };
    }
    internal void RefreshApiVisibility() => displayedAccounts.Refresh();

    internal void SetAccountLayout(bool statusBar)
    {
        if (appliedBarLayout == statusBar) return;
        appliedBarLayout = statusBar;
        AccountCards.ItemsPanel = (ItemsPanelTemplate)FindResource(statusBar ? "FlyoutBarList" : "FlyoutRingGrid");
        AccountCards.ItemTemplate = (DataTemplate)FindResource(statusBar ? "TaskbarBarAccount" : "TaskbarRingAccount");
        AccountsScroll.ScrollToTop();
    }

    internal void ShowAnimated(Action position, double offset = 8)
    {
        if (closed) return;
        var wasVisible = IsVisible;
        var reversing = hiding;
        if (wasVisible && !reversing) { if (!transitioning) position(); return; }
        var opacity = wasVisible ? Opacity : 0;
        var top = Top;
        ResetTransition(preserveCurrent: wasVisible);
        motionOffset = offset;
        // Position the native window while transparent so its first frame is at the anchor.
        if (!wasVisible) { Opacity = SystemParameters.ClientAreaAnimation ? 0 : 1; Show(); }
        position(); restingTop = Top;
        IsHitTestVisible = true;
        if (!SystemParameters.ClientAreaAnimation) { Opacity = 1; return; }
        StartTransition(opacity, 1, reversing ? top : restingTop + motionOffset, restingTop, false);
    }

    internal void HideAnimated()
    {
        if (closed || !IsVisible || hiding) return;
        if (!SystemParameters.ClientAreaAnimation) { HideImmediately(); return; }
        var opacity = Opacity; var top = Top;
        if (!transitioning) restingTop = top;
        ResetTransition(preserveCurrent: true);
        StartTransition(opacity, 0, top, restingTop + motionOffset, true);
    }

    internal void HideImmediately()
    {
        transitionVersion++;
        // Hide the HWND before clearing opacity clocks. Restoring opacity while the
        // compositor still presents the window can expose a black final frame.
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != 0) ShowNativeWindow(handle, 0);
        if (!closed && IsVisible) Hide();
        ResetTransition();
    }

    private void StartTransition(double fromOpacity, double toOpacity, double fromTop, double toTop, bool hide)
    {
        transitioning = true; hiding = hide; IsHitTestVisible = !hide;
        var version = ++transitionVersion;
        var duration = TimeSpan.FromMilliseconds(hide ? 130 : 180);
        var fade = new DoubleAnimation(fromOpacity, toOpacity, duration) { EasingFunction = new QuadraticEase { EasingMode = hide ? EasingMode.EaseIn : EasingMode.EaseOut } };
        var slide = new DoubleAnimation(fromTop, toTop, duration) { EasingFunction = new CubicEase { EasingMode = hide ? EasingMode.EaseIn : EasingMode.EaseOut } };
        fade.Completed += (_, _) =>
        {
            if (closed || version != transitionVersion) return;
            if (hide) HideImmediately();
            else ResetTransition();
        };
        BeginAnimation(TopProperty, slide, HandoffBehavior.SnapshotAndReplace);
        BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    private void ResetTransition(bool preserveCurrent = false)
    {
        transitionVersion++;
        var restoreTop = transitioning;
        var top = preserveCurrent || !restoreTop ? Top : restingTop;
        var opacity = preserveCurrent ? Opacity : 1;
        transitioning = false; hiding = false;
        // Set the base values first, so removing a clock preserves the current frame.
        SetValue(TopProperty, top); SetValue(OpacityProperty, opacity);
        BeginAnimation(TopProperty, null); BeginAnimation(OpacityProperty, null);
        IsHitTestVisible = true;
    }

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool ShowNativeWindow(nint window, int command);

    private void AnimationPreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(SystemParameters.ClientAreaAnimation) || SystemParameters.ClientAreaAnimation || closed) return;
        Dispatcher.BeginInvoke(() => { if (closed) return; if (hiding) HideImmediately(); else ResetTransition(); });
    }

    private void FlyoutEnter(object sender, MouseEventArgs args) => strip.KeepFlyoutOpen();
    private void LeaveArea(object sender, MouseEventArgs args) => strip.CloseFlyoutLater();
    private void SelectApiAccount(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: AccountGroupViewModel { IsApi: true } account } && main.ShowApiInTaskbar)
        {
            strip.SelectDisplayedApiAccount(account);
            if (!strip.FlyoutPinned) HideAnimated();
        }
    }
    private void SwitchAccount(object sender, RoutedEventArgs args) { strip.CloseAccounts(); main.SwitchFromTaskbar(sender, args); }
    private void ShowIssue(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: AccountGroupViewModel account }) { strip.CloseAccounts(); main.ShowTaskbarIssues(account); }
    }
    private async void RefreshAccounts(object sender, RoutedEventArgs args) => await main.RefreshFromPanelAsync();
    private void ClosePanel(object sender, RoutedEventArgs args) => strip.CloseAccounts();
    private void OpenSessionIssues(object sender, RoutedEventArgs args) { strip.CloseAccounts(); main.ShowSessionIssues(); }
    private void OpenWaitingInput(object sender, RoutedEventArgs args) { strip.CloseAccounts(); main.OpenWaitingInput(); }
    private void OpenBudget(object sender, RoutedEventArgs args) { strip.CloseAccounts(); main.ShowBudget(); }
    private void OpenSettings(object sender, RoutedEventArgs args)
    {
        // Hand off the foreground before hiding the window that received the click.
        main.OpenSettingsFromWidget(this, selectWidgetPage: true);
        strip.CloseAccounts();
    }
    private void OpenStatus(object sender, RoutedEventArgs args) { strip.CloseAccounts(); main.OpenWidgetStatus(); }
    private void OpenMain(object sender, RoutedEventArgs args) { strip.CloseAccounts(); main.ShowFromTray(); }
    private void OpenTitle(object sender, RoutedEventArgs args)
    {
        strip.CloseAccounts();
        main.ShowFrenzyOptions();
    }
}
