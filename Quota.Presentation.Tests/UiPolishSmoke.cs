using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class UiPolishSmoke
{
    public static async Task Run(MainWindow main, string[] args)
    {
        if (!args.Contains("--account-layout-smoke")) await CheckSettings(main);
        var preview = Array.IndexOf(args, "--preview-dir");
        await CheckAccountLayouts(main, preview >= 0 ? args[preview + 1] : null);
        await InteractionSmoke.CheckNormalLayout(main);
    }

    private static async Task CheckSettings(MainWindow main)
    {
        Method("SettingsClick").Invoke(main, [main, new RoutedEventArgs()]);
        var dialog = (Window)Field("settingsWindow").GetValue(main)!;
        try
        {
            await Settle(dialog);
            var scroll = Descendants<ScrollViewer>(dialog).Single(v => v.Name == "SettingsContentScroll");
            var chrome = WindowChrome.GetWindowChrome(dialog);
            var root = dialog.Content;
            if (SystemParameters.ClientAreaAnimation && SystemParameters.WheelScrollLines > 0)
            {
                var step = 20d * SystemParameters.WheelScrollLines;
                var offsets = new List<double>();
                scroll.ScrollChanged += (_, e) => { if (e.VerticalChange != 0) offsets.Add(e.VerticalOffset); };
                var body = (StackPanel)scroll.Content;
                Wheel(body, -120); Wheel(body, -120); Wheel(body, -120);
                await Task.Delay(360);
                var expected = Math.Min(step * 3, scroll.ScrollableHeight);
                Check(Math.Abs(scroll.VerticalOffset - expected) < 1 && offsets.Count > 2 &&
                    offsets.Zip(offsets.Skip(1)).All(pair => pair.First <= pair.Second),
                    $"wheel bursts are coalesced and stepped through rendered offsets (actual {scroll.VerticalOffset:0.0}, expected {expected:0.0}, frames {offsets.Count})");
                Wheel(body, 120); await Task.Delay(360);
                Check(Math.Abs(scroll.VerticalOffset - Math.Max(0, expected - step)) < 1, "opposite wheel input reverses the scroll direction");
                var start = scroll.VerticalOffset;
                Wheel(body, -30); Wheel(body, -30);
                await Settle(dialog);
                Check(Math.Abs(scroll.VerticalOffset - Math.Min(start + step / 2, scroll.ScrollableHeight)) < 1, "high-resolution wheel deltas add without an extra animation");
                Wheel(body, -120);
                scroll.ScrollToTop(); await Task.Delay(220);
                Check(scroll.VerticalOffset == 0, "direct scroll requests can take over from wheel motion");
            }

            scroll.ScrollToEnd(); await Settle(dialog);
            var before = scroll.VerticalOffset;
            Method("RenderSettings").Invoke(main, null); await Settle(dialog);
            Check(ReferenceEquals(chrome, WindowChrome.GetWindowChrome(dialog)) && ReferenceEquals(root, dialog.Content) &&
                ReferenceEquals(scroll, Descendants<ScrollViewer>(dialog).Single(v => v.Name == "SettingsContentScroll")) &&
                Math.Abs(scroll.VerticalOffset - before) < 1, "rebuilding a page keeps its offset, HWND chrome and outer surface");
            dialog.Width = 320; dialog.Height = 540; await Settle(dialog);
            var narrow = Descendants<ScrollViewer>(dialog).Single(v => v.Name == "SettingsContentScroll");
            var picker = Descendants<ToggleButton>(dialog).Single(button => button.Name == "SettingsPagePicker");
            picker.IsChecked = true;
            await Settle(dialog);
            var pages = Descendants<RadioButton>(dialog).Where(button => button.GroupName == "settings-pages").ToArray();
            Check(pages.Length == 11 && pages.All(page => page.IsVisible && Bounds(page, dialog).Right <= dialog.ActualWidth + 1) &&
                narrow.ViewportHeight > 220 && narrow.ExtentWidth <= narrow.ViewportWidth + 1, "narrow settings navigation and content stay inside the viewport");
            var alerts = pages.Single(page => AutomationProperties.GetName(page) == L.T("通知"));
            alerts.IsChecked = true;
            alerts.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Settle(dialog);
            Check(picker.IsChecked == false && narrow.VerticalOffset == 0 && ReferenceEquals(root, dialog.Content), "new settings page starts at the top without replacing the window surface");
            Console.WriteLine("PASS frame-paced wheel bursts, precision deltas, narrow settings and stable navigation");
        }
        finally { dialog.Close(); }
    }

    private static async Task CheckAccountLayouts(MainWindow main, string? previewDir)
    {
        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        var groups = (ObservableCollection<AccountGroupViewModel>)Field("visibleAccounts").GetValue(main)!;
        var sources = (ObservableCollection<AccountViewModel>)Field("accounts").GetValue(main)!;
        var original = (settings.Compact, settings.DetailedTaskbar, main.Width, main.Height);
        var account = sources.First();
        var originalName = account.Name;
        account.Rename("very-long-account-name-for-testing-ellipsis@example.test");
        settings.Compact = true;
        settings.DetailedTaskbar = false;
        main.Width = main.MinWidth;
        main.Height = main.MinHeight;
        Method("ApplySettings").Invoke(main, null);
        var widget = new TaskbarWidget(main, groups, null);
        var flyout = new TaskbarFlyout(widget, main, groups)
        {
            Left = SystemParameters.WorkArea.Left + 30,
            Top = SystemParameters.WorkArea.Top + 30
        };
        try
        {
            await Settle(main);
            var compact = (ItemsControl)main.FindName("AccountList");
            var scroll = (ScrollViewer)main.FindName("CompactPanel");
            var narrow = CardBounds();
            Check(narrow.Length >= 3 && Math.Abs(narrow[0].Top - narrow[1].Top) < 1 && narrow[2].Top >= narrow[0].Bottom,
                "square cards form two columns at the minimum window width");
            Check(scroll.ScrollableHeight > 0 && scroll.ScrollableWidth == 0 && narrow.All(card => card.Right <= scroll.ViewportWidth + 1),
                "all cards fit horizontally while extra rows are scrollable");
            Check(narrow.All(card => Math.Abs(card.Width - card.Height) < 1 && SameSize(card, narrow[0])),
                "all account cards are equal squares");
            CheckEdges(360);
            Capture("main-cards-narrow.png");
            scroll.ScrollToEnd(); await Settle(main);
            Check(Bounds(AccountCard(Cards(compact)[^1]), scroll).Bottom <= scroll.ViewportHeight + 1,
                "scrolling reaches the last account card");

            var scale = VisualTreeHelper.GetDpi(main).DpiScaleX;
            var handle = new WindowInteropHelper(main).Handle;
            foreach (var edge in new[] { 1, 8 })
            {
                var proposed = new NativeRect { Left = -100, Right = (int)Math.Round(530 * scale) - 100, Top = 50, Bottom = 500 };
                var rect = proposed;
                SendMessage(handle, 0x0214, edge, ref rect);
                Check(Math.Abs((rect.Right - rect.Left) / scale - 524) < 1 && rect.Top == proposed.Top && rect.Bottom == proposed.Bottom &&
                    (edge == 1 ? rect.Right == proposed.Right : rect.Left == proposed.Left), "horizontal sizing snaps to three columns at the dragged edge");
            }
            main.Width = 524; main.Height = original.Height;
            await Settle(main);
            CheckEdges(524);
            Check(CardBounds()[3].Top >= CardBounds()[0].Bottom, "the fourth account wraps below three columns");

            main.Width = 700;
            await Settle(main);
            var wide = CardBounds();
            Check(wide.All(card => Math.Abs(card.Top - wide[0].Top) < 1 && SameSize(card, narrow[0])),
                "widening the window adds columns without resizing cards");
            Check(compact.HorizontalAlignment == HorizontalAlignment.Stretch
                && Math.Abs(wide[0].Left - narrow[0].Left) < 1 && wide[0].Left <= 4 && wide[0].Top <= 4,
                "the square grid starts at the top-left");
            CheckEdges(688);
            foreach (var item in Cards(compact))
            {
                var card = AccountCard(item);
                var ring = Descendants<QuotaRing>(card).Single();
                var metric = Descendants<FrameworkElement>(card).Single(element => element.Name == "CompactMetric");
                Check(Bounds(ring, metric).Top >= -1 && Bounds(ring, metric).Bottom <= metric.ActualHeight + 1,
                    "quota ring fits its reserved row");
                AssertBefore(card, "CompactMetric", "CompactReset");
                AssertBefore(card, "CompactPlan", "CompactStatus", horizontal: true);
            }
            Capture("main-cards-wide.png");

            flyout.Show(); await Settle(flyout);
            var cards = (ItemsControl)flyout.FindName("AccountCards");
            foreach (var card in Cards(cards))
            {
                AssertBefore(card, "RingAccountName", "RingSwitch", horizontal: true);
                AssertBefore(card, "RingSwitch", "RingMetric");
                AssertBefore(card, "RingMetric", "RingReset");
                AssertBefore(card, "RingReset", "RingStatus");
            }
            Check(cards.Items.Count == groups.Count && Cards(cards).All(card => Descendants<QuotaRing>(card).Count(ring => ring.IsVisible)
                == (card.DataContext is AccountGroupViewModel { FlyoutShowsPair: true } ? 2 : 1)), "ring mode discloses exactly one ring per displayed quota window");
            Check(Bounds(Cards(cards)[0], cards).Top == Bounds(Cards(cards)[1], cards).Top, "ring cards form two columns");
            Method("SetTaskbarLayout").Invoke(main, [true]);
            typeof(TaskbarFlyout).GetMethod("SetAccountLayout", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(flyout, [true]);
            await Settle(flyout);
            Check(cards.Items.Count == groups.Count && Cards(cards).All(card => Descendants<ProgressBar>(card).Count(bar => bar.IsVisible)
                == (card.DataContext is AccountGroupViewModel { FlyoutShowsPair: true } ? 2 : 1)) && !Descendants<QuotaRing>(cards).Any(),
                "bar mode discloses exactly one bar per displayed quota window and no rings");
            var rows = Cards(cards);
            Check(Bounds(rows[0], cards).Bottom <= Bounds(rows[1], cards).Top, "bar accounts form a single column");
            var label = Descendants<ContentControl>(rows[1]).Single(control => control.Name == "BarAccountName");
            Check(!Descendants<Button>(label).Any(), "bar account names no longer replace the logged-in quota");
            var others = sources.Skip(1).ToArray();
            try
            {
                foreach (var other in others) sources.Remove(other);
                await Settle(main);
                CheckEdges(360);
                Capture("main-single.png");
            }
            finally { foreach (var other in others) sources.Add(other); }
            Console.WriteLine("PASS aligned summary and window edges, fixed square grid, scrolling, native resize and single-column taskbar bars");

            void CheckEdges(double width)
            {
                var summary = Bounds(main.BudgetSummary, main);
                var cardsInWindow = Cards(compact).Select(item => Bounds(AccountCard(item), main)).ToArray();
                Check(Math.Abs(main.ActualWidth - width) < 1 && Math.Abs(summary.Left - (main.ActualWidth - summary.Right)) <= 1
                    && Math.Abs(summary.Left - cardsInWindow.Min(c => c.Left)) < 1 && Math.Abs(summary.Right - cardsInWindow.Max(c => c.Right)) < 1,
                    $"summary and account edges align with balanced margins at {width} (actual {main.ActualWidth}, summary {summary}, cards {cardsInWindow.First()} to {cardsInWindow.Last()})");
            }
            Rect[] CardBounds() => Cards(compact).Select(item => Bounds(AccountCard(item), scroll)).ToArray();
            void Capture(string name)
            {
                if (previewDir is null) return;
                System.IO.Directory.CreateDirectory(previewDir);
                ProductScreenshotSmoke.Capture(main, previewDir, name);
            }
        }
        finally
        {
            flyout.Close(); widget.Close(); account.Rename(originalName);
            (settings.Compact, settings.DetailedTaskbar, main.Width, main.Height) = original;
            Method("ApplySettings").Invoke(main, null);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern nint SendMessage(nint window, int message, nint wParam, ref NativeRect rect);
    private static Border AccountCard(FrameworkElement item) => Descendants<Border>(item).Single(border => border.Name == "CompactAccountCard");
    private static bool SameSize(Rect first, Rect second) => Math.Abs(first.Width - second.Width) < 1 && Math.Abs(first.Height - second.Height) < 1;
    private static void Wheel(UIElement target, int delta) => target.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
    private static FrameworkElement[] Cards(ItemsControl control) => Enumerable.Range(0, control.Items.Count)
        .Select(index => (FrameworkElement)control.ItemContainerGenerator.ContainerFromIndex(index)).ToArray();
    private static void AssertBefore(FrameworkElement card, string first, string second, bool horizontal = false)
    {
        var a = Bounds(Descendants<FrameworkElement>(card).Single(element => element.Name == first), card);
        var b = Bounds(Descendants<FrameworkElement>(card).Single(element => element.Name == second), card);
        Check(horizontal ? a.Right <= b.Left + 0.1 : a.Bottom <= b.Top + 0.1, $"{first} and {second} occupy separate slots");
    }
    private static Rect Bounds(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static MethodInfo Method(string name) => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static async Task Settle(Window window) { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout(); }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
