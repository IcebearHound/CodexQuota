using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Runtime.InteropServices;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private bool? appliedSimplifiedMode;
    private void PanelPointerDown(object sender, MouseButtonEventArgs args)
    {
        if (args.Handled || args.ClickCount != 2 || !IsPanelBlank(args.OriginalSource as DependencyObject)) return;
        args.Handled = true;
        SetSimplifiedMode(!settings.SimplifiedMode);
    }
    private bool IsPanelBlank(DependencyObject? source)
    {
        while (source is not null && source != this)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.ScrollBar
                or System.Windows.Controls.Primitives.Thumb or TextBox or AccountName or StatusLamp
                or TextBlock or QuotaRing or ProgressBar or AppIcon or BrandIcon) return false;
            source = source is Visual or Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return source == this;
    }
    private void SnapSimplifiedPanel()
    {
        if (settings.SimplifiedMode) WindowPlacementGuard.SnapToEdges(this);
    }
    [StructLayout(LayoutKind.Sequential)] private struct MovingRectangle { public int Left, Top, Right, Bottom; }
    private double FullPanelWidth => settings.Compact ? CompactLayout.SnapWidth(settings.Width) : settings.Width;

    private void FitAccountGrid()
    {
        var compact = settings.Compact && !settings.SimplifiedMode;
        MaxWidth = compact ? CompactLayout.Gutters + Math.Max(2, mainAccounts.Count) * CompactLayout.Cell : double.PositiveInfinity;
        // Windows can impose an intermediate width (e.g. Snap Layouts). Center complete columns there too.
        var columns = Math.Max(2, Math.Floor((ActualWidth - CompactLayout.Gutters + 1) / CompactLayout.Cell));
        FullLayout.MaxWidth = compact ? columns * CompactLayout.Cell : double.PositiveInfinity;
    }

    private bool SnapSizingPanel(int edge, nint address)
    {
        // WM_SIZING uses physical pixels. Keep the opposite edge fixed, including on corner drags.
        if (!settings.Compact || settings.SimplifiedMode || edge is 3 or 6 || address == 0) return false;
        var rect = Marshal.PtrToStructure<MovingRectangle>(address);
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var width = Math.Min(MaxWidth, CompactLayout.SnapWidth((rect.Right - rect.Left) / scale));
        var pixels = (int)Math.Round(width * scale);
        if (edge is 1 or 4 or 7) rect.Left = rect.Right - pixels;
        else rect.Right = rect.Left + pixels;
        Marshal.StructureToPtr(rect, address, false);
        return true;
    }

    private bool SnapMovingPanel(nint address)
    {
        if (!settings.SimplifiedMode || address == 0) return false;
        var rect = Marshal.PtrToStructure<MovingRectangle>(address);
        var width = (long)rect.Right - rect.Left; var height = (long)rect.Bottom - rect.Top;
        if (width is <= 0 or > int.MaxValue || height is <= 0 or > int.MaxValue) return false;
        var current = new PixelRect(rect.Left, rect.Top, (int)width, (int)height);
        var snapped = WindowPlacementGuard.SnapBounds(this, current);
        if (snapped == current) return false;
        rect.Left = snapped.Left; rect.Top = snapped.Top; rect.Right = (int)snapped.Right; rect.Bottom = (int)snapped.Bottom;
        Marshal.StructureToPtr(rect, address, false);
        return true;
    }
    private void SimplifiedModeClick(object sender, RoutedEventArgs args) => SetSimplifiedMode(true);

    internal void SetSimplifiedMode(bool enabled)
    {
        if (settings.SimplifiedMode == enabled) return;
        SavePlacement();
        settings.SimplifiedMode = enabled;
        if (settingsPage == "外观") QueueSettingsRender();
        ApplySimplifiedLayout();
        ApplyPanelTopmost();
        WindowPlacementGuard.EnsureVisible(this);
        SavePlacement();
    }

    private void ApplyPanelTopmost()
    {
        Topmost = settings.SimplifiedMode && settings.SimplifiedTopmost && !settings.DesktopOnly;
        if (notificationCenter is { } center) center.Topmost = Topmost;
        if (guideWindow is { } guide) guide.Topmost = Topmost;
    }

    private void ApplySimplifiedLayout()
    {
        var simplified = settings.SimplifiedMode;
        FullLayout.Visibility = simplified ? Visibility.Collapsed : Visibility.Visible;
        SimplifiedPanel.Visibility = simplified ? Visibility.Visible : Visibility.Collapsed;
        SimplifiedAccounts.ItemTemplate = (DataTemplate)FindResource(settings.SimplifiedLayout == "bar" ? "SimplifiedBarAccount" : "SimplifiedRingAccount");
        SimplifiedPanel.ContextMenu ??= new ContextMenu();
        MinWidth = simplified ? 220 : CompactLayout.DefaultWidth;
        MinHeight = simplified ? 84 : 280;
        ResizeMode = simplified ? ResizeMode.NoResize : ResizeMode.CanResize;
        FitAccountGrid();
        if (simplified)
        {
            Width = 252;
            ResizeSimplifiedPanel();
        }
        else if (appliedSimplifiedMode == true)
        {
            Width = FullPanelWidth; Height = settings.Height;
        }
        appliedSimplifiedMode = simplified;
    }

    private void ResizeSimplifiedPanel()
    {
        var rowHeight = settings.SimplifiedLayout == "bar" ? 46 : 72;
        Height = Math.Min(Math.Max(84, 44 + Math.Max(1, simplifiedAccounts.Count) * rowHeight), Math.Min(450, SystemParameters.WorkArea.Height - 24));
    }

    private void SimplifiedMenuOpening(object sender, ContextMenuEventArgs args)
    {
        var menu = SimplifiedPanel.ContextMenu;
        menu.Items.Clear();
        void Item(string text, string icon, Action action, bool selected = false)
        {
            var item = new MenuItem { Header = SettingsControls.Label(text, icon), IsCheckable = selected, IsChecked = selected };
            AutomationProperties.SetName(item, text);
            item.Click += (_, _) => action(); menu.Items.Add(item);
        }
        Item(L.T("返回完整界面"), "monitor", () => SetSimplifiedMode(false));
        Item(L.T("使用统计"), "chart-column", ShowStatistics);
        Item(L.T("通知中心"), "bell-compact", ShowNotifications);
        Item(L.T("圆环模式"), "rotate-cw", () => SetSimplifiedLayout("ring"), settings.SimplifiedLayout == "ring");
        Item(L.T("状态条模式"), "activity", () => SetSimplifiedLayout("bar"), settings.SimplifiedLayout == "bar");
        Item(L.T("设置"), "settings-2", () => OpenSettingsFromWidget(menu, selectWidgetPage: false));
    }

    internal void SetSimplifiedLayout(string layout)
    {
        settings.SimplifiedLayout = layout == "bar" ? "bar" : "ring";
        ApplySimplifiedLayout();
        WindowPlacementGuard.EnsureVisible(this);
        SaveSettings();
    }
}
