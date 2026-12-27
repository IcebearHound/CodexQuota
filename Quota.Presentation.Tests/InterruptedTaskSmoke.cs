using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class InterruptedTaskSmoke
{
    public static async Task Run(MainWindow main)
    {
        var activityField = typeof(MainWindow).GetField("activity", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var opener = typeof(MainWindow).GetField("openThread", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var original = activityField.GetValue(main); var originalOpener = opener.GetValue(main); var language = L.Language;
        var update = typeof(MainWindow).GetMethod("UpdateCodexStatus", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var groups = (ObservableCollection<AccountGroupViewModel>)typeof(MainWindow).GetField("visibleAccounts", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(main)!;
        var latest = Guid.NewGuid().ToString("D"); var earlier = Guid.NewGuid().ToString("D");
        var originalHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        var fixture = Path.Combine(Path.GetTempPath(), "session-list-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(fixture);
        File.WriteAllText(Path.Combine(fixture, "session_index.jsonl"), "incomplete\n" + JsonSerializer.Serialize(new { id = latest, thread_name = "代码生成与结果核对" }) + "\n" + JsonSerializer.Serialize(new { id = earlier, thread_name = "多会话分析任务" }) + "\n");
        var sessions = Directory.CreateDirectory(Path.Combine(fixture, "sessions")).FullName;
        var now = DateTimeOffset.UtcNow;
        void WriteRollout(string id, string threadSource, string activityType, DateTimeOffset timestamp)
        {
            File.WriteAllLines(Path.Combine(sessions, id + ".jsonl"),
                [JsonSerializer.Serialize(new { timestamp, type = "session_meta", payload = new { id, thread_source = threadSource } }),
                 JsonSerializer.Serialize(new { timestamp, type = "event_msg", payload = new { type = activityType } })]);
        }
        WriteRollout(latest, "user", "turn_aborted", now);
        WriteRollout(earlier, "agent_created_thread", "turn_aborted", now.AddHours(-1));
        WriteRollout(Guid.NewGuid().ToString("D"), "user", "task_started", now);
        WriteRollout(Guid.NewGuid().ToString("D"), "subagent", "turn_aborted", now.AddSeconds(1));
        var snapshot = new CodexActivityMonitor(fixture).ReadSince(now.AddHours(-2));
        var first = snapshot.SessionIssues!.Single(issue => issue.ThreadId == latest);
        var second = snapshot.SessionIssues!.Single(issue => issue.ThreadId == earlier);
        Environment.SetEnvironmentVariable("CODEX_HOME", fixture);
        var links = new List<Uri>(); opener.SetValue(main, (Action<Uri>)links.Add);
        var strip = new TaskbarWidget(main, groups, null);
        var flyout = new TaskbarFlyout(strip, main, groups);
        SessionIssuesWindow? dialog = null;
        try
        {
            flyout.Left = SystemParameters.WorkArea.Left + 20; flyout.Top = SystemParameters.WorkArea.Top + 20; flyout.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            activityField.SetValue(main, snapshot);
            update.Invoke(main, null);
            var lamps = new[] { (StatusLamp)main.FindName("RuntimeLamp"),
                (StatusLamp)strip.FindName("RuntimeLamp"), (StatusLamp)strip.FindName("FullRuntimeLamp"), Descendants<StatusLamp>(flyout).Single() };
            var parentClicks = 0; ((Border)strip.FindName("Bar")).MouseLeftButtonUp += (_, _) => parentClicks++;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            foreach (var shortcut in new[] { strip.RingStatus, strip.BarStatus, main.CompactNotificationButton, flyout.FlyoutNotificationButton })
            {
                Check(AutomationProperties.GetName(shortcut) == L.T("异常会话"), "Status shortcuts announce the active action");
                shortcut.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(Application.Current.Windows.OfType<SessionIssuesWindow>().Single().IsVisible &&
                    !Application.Current.Windows.OfType<NotificationCenterWindow>().Any(), "Session issues take priority over notifications");
            }
            foreach (var lamp in lamps)
            {
                var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent };
                lamp.RaiseEvent(click);
                Check(click.Handled && lamp.Focusable && lamp.Cursor == Cursors.Hand, "interruption click opens its list and stops parent actions");
                var peer = UIElementAutomationPeer.CreatePeerForElement(lamp)!;
                Check(peer.GetAutomationControlType() == AutomationControlType.Button, "interruption lamp exposes a button role");
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!).Invoke();
            }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            dialog = Application.Current.Windows.OfType<SessionIssuesWindow>().Single();
            Check(Descendants<TextBlock>(dialog).Any(text => text.Text == "代码生成与结果核对"), "session index titles are shown after malformed lines");
            var arguments = Environment.GetCommandLineArgs(); var previewIndex = Array.IndexOf(arguments, "--preview-dir");
            if (previewIndex >= 0 && arguments.Length > previewIndex + 1)
            {
                dialog.UpdateLayout();
                var image = new RenderTargetBitmap((int)dialog.ActualWidth, (int)dialog.ActualHeight, 96, 96, PixelFormats.Pbgra32); image.Render(dialog);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
                using var stream = File.Create(Path.Combine(arguments[previewIndex + 1], "session-issues.png")); encoder.Save(stream);
            }
            Check(links.Count == 0 && parentClicks == 0, "all surfaces open one list without launching a chat");
            Check(main.CodexStatus.UnreadSessionCount == 2 && Buttons(dialog, L.F("打开会话", "Open chat")).Count() == 2,
                "only real chats contribute to the count and rendered rows, even when a newer subagent interruption exists");
            Click(Buttons(dialog, L.F("打开会话", "Open chat")).First());
            Check(links.Single().AbsoluteUri == "codex://threads/" + latest, "a list row opens its own chat");
            Console.WriteLine("PASS main taskbar and flyout lamps open one actionable session issue list");
            Check(!Buttons(dialog, L.F("已读", "Mark read")).Any(), "session rows expose one ignore action");
            Click(Buttons(dialog, L.F("忽略", "Ignore")).First());
            Check(main.CodexStatus.UnreadSessionCount == 1 && main.CodexStatus.Signal == CodexSignal.Paused, "one ignore leaves the remaining issue active");
            Click(Buttons(dialog, L.F("忽略", "Ignore")).First());
            Check(main.CodexStatus.UnreadSessionCount == 0 && main.CodexStatus.SessionIssues.Count == 0 && main.CodexStatus.Signal == CodexSignal.Working && !main.CodexStatus.Flashing, "ignoring the other row releases interruption flashing");
            for (var index = 0; index < 5; index++) update.Invoke(main, null);
            Check(!main.CodexStatus.Flashing, "polling keeps ignored occurrences acknowledged");
            var fresh = first with { Occurrence = "second", OccurredAt = DateTimeOffset.UtcNow.AddSeconds(1) };
            activityField.SetValue(main, new CodexActivitySnapshot(CodexActivityKind.Paused, Running: 1, SessionIssues: [fresh, second])); update.Invoke(main, null);
            Check(main.CodexStatus.UnreadSessionCount == 1 && main.CodexStatus.Flashing, "a fresh interruption in the same chat becomes unread");
            Click(Buttons(dialog, L.F("全部忽略", "Ignore all")).Single());
            Check(main.CodexStatus.UnreadSessionCount == 0 && main.CodexStatus.Signal == CodexSignal.Working && !main.CodexStatus.Flashing, "bulk read clears outstanding interruption alerts");
            typeof(MainWindow).GetMethod("OpenSessionThread", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(main, [fresh]);
            Check(links.Count == 1, "an obsolete row cannot reopen a chat after its issue is cleared");
            Console.WriteLine("PASS single ignore bulk ignore and repeated interruptions update all status lights");
            L.Apply("en"); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(dialog.Title == "Session issues" && !Buttons(dialog, "Ignore all").Single().IsEnabled, "read state and disabled bulk action survive a language change");
            dialog.Width = 340; dialog.UpdateLayout();
            var scroll = Descendants<ScrollViewer>(dialog).Single();
            Check(scroll.ExtentWidth <= scroll.ViewportWidth + 1, "small session issue lists avoid horizontal overflow");
            var unidentified = new CodexSessionIssue("legacy", null, CodexActivityKind.Paused, null, "legacy");
            activityField.SetValue(main, new CodexActivitySnapshot(CodexActivityKind.Paused, SessionIssues: [unidentified])); update.Invoke(main, null);
            Check(!Buttons(dialog, "Open chat").Single().IsEnabled, "unidentified legacy rows expose read and ignore without an invented chat target");
            Click(Buttons(dialog, "Ignore all").Single());
            Check(main.CodexStatus.Signal == CodexSignal.Idle && !main.CodexStatus.Flashing, "acknowledging interrupted work reports idle");
            Check(Descendants<TextBlock>(dialog).Any(text => text.Text == "No session issues"), "ignoring the final row shows the empty list");
            Console.WriteLine("PASS session list handles localization narrow layouts legacy IDs and empty state");
            activityField.SetValue(main, new CodexActivitySnapshot(CodexActivityKind.Working)); update.Invoke(main, null);
            Check(!main.CodexStatus.CanOpenInterruptedTask && !lamps[0].Focusable
                && UIElementAutomationPeer.CreatePeerForElement(lamps[0])!.GetPattern(PatternInterface.Invoke) is null, "resuming removes the interrupted-chat action");

            activityField.SetValue(main, new CodexActivitySnapshot(CodexActivityKind.NeedsInput, Waiting: 1, AttentionToken: "fixture-request")
            { Turns = [new(latest, "fixture-turn", now, now, CodexActivityKind.NeedsInput, false) { IsDesktop = true, WaitingForInput = true }] });
            update.Invoke(main, null);
            var notification = main.Inbox.Entries[0];
            var toast = Application.Current.Windows.OfType<AttentionNotificationWindow>().Single(window => window.IsVisible);
            Click(Descendants<Button>(toast).Single(button => AutomationProperties.GetName(button).StartsWith("Open related content:")));
            Check(links.Count == 2 && links[^1].AbsoluteUri == "codex://threads/" + latest
                && main.Inbox.Entries.Single(entry => entry.Id == notification.Id).IsRead,
                "clicking an input notification marks it read and opens the waiting chat");
            var archived = Directory.CreateDirectory(Path.Combine(fixture, "archived_sessions")).FullName;
            File.Move(Path.Combine(sessions, latest + ".jsonl"), Path.Combine(archived, latest + ".jsonl"));
            main.OpenNotification(notification.Id);
            var details = Application.Current.Windows.OfType<Window>().Single(window => window.IsVisible && window.Title == notification.Title);
            Check(links.Count == 2 && Descendants<TextBlock>(details).Any(text => text.Text.StartsWith("Could not open the original chat.")),
                "an unavailable chat opens the original notification with a recovery link instead");
            details.Close();
            File.Move(Path.Combine(archived, latest + ".jsonl"), Path.Combine(sessions, latest + ".jsonl"));
            Console.WriteLine("PASS session notifications open the exact chat and explain unavailable chats");

            CodexObservedTurn Waiting(string id) => new(id, "turn", now, now, CodexActivityKind.NeedsInput, false)
                { IsDesktop = true, WaitingForInput = true };
            var pending = new CodexActivitySnapshot(CodexActivityKind.Error, Waiting: 1, AttentionToken: "another-request")
                { Turns = [Waiting(latest) with { WaitingForInput = false }, Waiting(earlier)] };
            L.Apply("zh-CN");
            activityField.SetValue(main, pending); update.Invoke(main, null);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var prompt = flyout.FlyoutInputButton;
            Check(prompt.IsVisible && AutomationProperties.GetName(prompt).Contains("打开会话"), "input prompt is actionable even with an error lamp");
            if (previewIndex >= 0 && arguments.Length > previewIndex + 1)
            {
                var previous = main.ResetStatus.Current;
                try
                {
                    main.ResetStatus.Update(new("preview", PromotionalResetKind.Global, now, now.AddHours(19), now.AddHours(19)));
                    flyout.UpdateLayout();
                    ProductScreenshotSmoke.Capture(flyout.Body, arguments[previewIndex + 1], "flyout-input.png");
                }
                finally { main.ResetStatus.Update(previous); }
            }
            toast.Dismiss();
            Click(prompt);
            Check(links.Count == 3 && links[^1].AbsoluteUri == "codex://threads/" + earlier && main.Inbox.Entries[0].IsRead,
                "after toast dismissal the input banner opens only the waiting chat and marks the matching entry read");
            activityField.SetValue(main, pending with { Waiting = 2, AttentionToken = "both", Turns = [Waiting(latest), Waiting(earlier)] });
            update.Invoke(main, null);
            Check(AutomationProperties.GetName(prompt).Contains("2 个会话"), "the input action reflects multiple waiting chats");
            Click(prompt);
            var chooser = Application.Current.Windows.OfType<Window>().Single(window => window.IsVisible && window != toast && window.Title == main.Inbox.Entries[0].Title);
            Check(links.Count == 3 && Buttons(chooser, "代码生成与结果核对").Any(), "multiple requests offer named chats instead of opening an arbitrary one");
            Click(Buttons(chooser, "多会话分析任务").Single());
            Check(links.Count == 4 && links[^1].AbsoluteUri == "codex://threads/" + earlier, "the selected waiting chat opens");
            activityField.SetValue(main, new CodexActivitySnapshot(CodexActivityKind.Idle)); update.Invoke(main, null);
            Click(prompt);
            Check(!prompt.IsVisible && links.Count == 4, "a resolved input cannot be reopened through a stale prompt");
            Console.WriteLine("PASS flyout input routes single and multiple waiting chats and clears resolved actions");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", originalHome);
            dialog?.Close(); flyout.Close(); strip.Close(); opener.SetValue(main, originalOpener); L.Apply(language);
            activityField.SetValue(main, original); update.Invoke(main, null);
        }
    }
    private static IEnumerable<Button> Buttons(DependencyObject parent, string name) => Descendants<Button>(parent).Where(button => AutomationProperties.GetName(button) == name);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
