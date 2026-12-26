using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;

// The small first-read view has its own message pump, so clicks and fullscreen
// changes still work while the dashboard is constructing its visual tree.
internal sealed class StartupStrip : IDisposable
{
    private volatile Dispatcher? dispatcher;
    private volatile bool stopped;
    private Action? redraw;
    private volatile QuotaWindow? live;
    private bool pinned;
    private bool transferring;
    internal bool Active => !stopped;

    internal StartupStrip(string directory)
    {
        var thread = new Thread(() => Run(directory))
            { IsBackground = true, Name = "Taskbar first read" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    internal void ShowQuota(UsageSnapshot snapshot)
    {
        if (stopped) return;
        live = snapshot.PlusQuotaWindows()?.Short ?? snapshot.Buckets.SelectMany(bucket => bucket.Windows).MinBy(window => window.Remaining);
        dispatcher?.BeginInvoke(() => redraw?.Invoke());
    }

    private void Run(string directory)
    {
        try
        {
            var store = new AccountStore(directory);
            var settings = store.LoadSettings();
            if (!settings.TaskbarWidgetEnabled || stopped) return;
            dispatcher = Dispatcher.CurrentDispatcher;
            if (stopped) return;
            using var host = new TaskbarWindowHost();
            host.BeginInitialLayout();
            using var source = new HwndSource(new HwndSourceParameters("Codex Quota Start", 1, 1)
            {
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP, hidden until safely placed
                ExtendedWindowStyle = 0x08000080, // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                UsesPerPixelOpacity = true
            });
            var visual = new DrawingVisual();
            source.RootVisual = visual;
            var last = store.LoadCache("current")?.FetchedAt.ToLocalTime();
            void Paint()
            {
                if (host.Visible) Draw(visual, host, settings, last, live, pinned);
            }
            redraw = Paint;
            HwndSourceHook click = (nint hwnd, int message, nint w, nint l, ref bool handled) =>
            {
                if (message == 0x0202 && host.Visible) // WM_LBUTTONUP
                {
                    pinned = !pinned;
                    Paint();
                    handled = true;
                }
                return 0;
            };
            source.AddHook(click);
            void Align()
            {
                if (stopped) return;
                if (host.DockHandle(source.Handle, null, settings.DetailedTaskbar, settings.TaskbarPlacement,
                    settings.ShowTokenRate || settings.ShowQuotaPace, false, false, false)) Paint();
            }
            host.LayoutAvailable += Align;
            // Source creation can pump messages, including a completed probe.
            Align();
            var timer = new DispatcherTimer { Interval = TaskbarWindowHost.IdleInterval };
            var started = Environment.TickCount64;
            timer.Tick += (_, _) =>
            {
                // Never leave a stale independent overlay behind if Explorer
                // becomes unavailable during the regular strip's layout pass.
                if (Environment.TickCount64 - started > 5000) { Dispose(); return; }
                if (host.VisibilityChanged()) Align();
                else host.RestoreIfCovered();
            };
            timer.Start();
            Dispatcher.Run();
            GC.KeepAlive(click);
            timer.Stop();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception or ArgumentException)
        {
            // This view is optional. The normal startup path owns error reporting.
        }
        finally { stopped = true; redraw = null; dispatcher = null; }
    }

    private static void Draw(DrawingVisual visual, TaskbarWindowHost host, WidgetSettings settings, DateTimeOffset? last, QuotaWindow? reading, bool pinned)
    {
        var dpi = VisualTreeHelper.GetDpi(visual);
        var width = host.Bounds.Width / dpi.DpiScaleX;
        var height = host.Bounds.Height / dpi.DpiScaleY;
        var light = host.BackgroundColor is { } color && ContrastColors.TextOn(color).Red == 0;
        var text = light ? Brushes.Black : Brushes.White;
        var accent = light ? Brushes.RoyalBlue : Brushes.DeepSkyBlue;
        using var dc = visual.RenderOpen();
        var fill = new SolidColorBrush(Color.FromArgb(pinned ? (byte)38 : (byte)1, 120, 155, 195));
        dc.DrawRoundedRectangle(fill, null, new Rect(0, 3, width, Math.Max(1, height - 6)), 6, 6);
        var english = settings.Language == "en";
        var wide = width >= 110;
        var x = wide ? 22 : width / 2;
        var y = height / 2;
        var ring = wide ? y : y - 6;
        var face = new Typeface("Segoe UI, Microsoft YaHei UI");
        void Label(string label, double left, double top, double size, bool center = false)
        {
            var line = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, text, dpi.PixelsPerDip);
            dc.DrawText(line, new Point(center ? left - line.Width / 2 : left, top - line.Height / 2));
        }
        var window = reading is null ? null : new WindowViewModel(reading) { ShowUsed = settings.ShowUsed };
        var value = window?.Value ?? 0;
        var track = new SolidColorBrush(Color.FromArgb(82, text.Color.R, text.Color.G, text.Color.B));
        if (settings.DetailedTaskbar && wide)
        {
            dc.DrawRoundedRectangle(track, null, new Rect(11, y - 14, 5, 28), 2, 2);
            var filled = 28 * value / 100;
            dc.DrawRoundedRectangle(accent, null, new Rect(11, y + 14 - filled, 5, filled), 2, 2);
            Label(window?.Percent ?? "—", 35, y, 11, true);
        }
        else
        {
            QuotaRing.Draw(dc, new Point(x, ring), 11, 2, track, accent, value);
            Label(window?.Percent ?? "—", x, ring, value >= 99.5 ? 8 : 9, true);
            dc.DrawEllipse(accent, null, new Point(x + 13, ring - 10), 2.4, 2.4);
        }
        if (wide)
        {
            var start = settings.DetailedTaskbar ? 57 : 44;
            var caption = last is { } at ? (english ? "Last " : "上次 ") + at.ToString(at.Date == DateTime.Today ? "HH:mm" : "MM-dd")
                : english ? "Starting…" : "启动中";
            Label(pinned ? (english ? "Opening…" : "正在展开…") : "Codex", start, y - 8, 12);
            Label(window?.CompactResetText ?? caption, start, y + 8, 11);
        }
        else Label(pinned ? (english ? "Open" : "展开") : window?.CompactResetText ?? (english ? "Start" : "启动中"), x, y + 13, 10, true);
    }

    internal void TransferTo(TaskbarWidget widget)
    {
        if (transferring || stopped) return;
        transferring = true;
        // Keep the first view until WPF has rendered the regular strip.
        widget.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (dispatcher is not { } ui) { Dispose(); return; }
            ui.BeginInvoke(() =>
            {
                if (pinned) widget.Dispatcher.BeginInvoke(() => widget.ShowAccounts());
                Dispose();
            });
        });
    }

    public void Dispose()
    {
        if (stopped) return;
        stopped = true;
        dispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
    }
}
