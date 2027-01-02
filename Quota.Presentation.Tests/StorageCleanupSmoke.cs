using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class StorageCleanupSmoke
{
    internal static async Task CheckApiCache(MainWindow main, AccountStore store)
    {
        var id = Guid.NewGuid().ToString("N");
        var parent = new WindowInteropHelper(main).EnsureHandle();
        var profile = new DirectoryInfo(store.ProfilePath(id));
        store.CreateApiBrowserProfile(id);
        var original = profile.GetAccessControl();
        var sections = AccessControlSections.Owner | AccessControlSections.Access;
        var expected = original.GetSecurityDescriptorSddlForm(sections);
        Check(original.AreAccessRulesProtected, "The browser profile does not inherit permissions from the data folder.");
        original.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        profile.SetAccessControl(original);
        store.CreateApiBrowserProfile(id);
        Check(profile.GetAccessControl().GetSecurityDescriptorSddlForm(sections) == expected,
            "Reopening an API profile repairs an extra permission even if inheritance is disabled.");

        using var changes = new FileSystemWatcher(profile.Parent!.FullName, id) { NotifyFilter = NotifyFilters.Security };
        var rewritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changes.Changed += (_, _) => rewritten.TrySetResult();
        changes.EnableRaisingEvents = true;
        var environment = await ApiBillingBrowser.OpenProfileAsync(store, id);
        var controller = await environment.CreateCoreWebView2ControllerAsync(parent);
        try
        {
            controller.IsVisible = false;
            var cookies = controller.CoreWebView2.CookieManager;
            var cookie = cookies.CreateCookie("quota_cleanup_fixture", "preserve", "platform.openai.com", "/");
            cookies.AddOrUpdateCookie(cookie);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Check(!await ApiBillingBrowser.ClearSavedDiskCacheAsync(store, Guid.NewGuid().ToString("N"), parent, timeout.Token),
                "An unused API profile is not created during cleanup.");
            Check(await ApiBillingBrowser.ClearSavedDiskCacheAsync(store, id, parent, timeout.Token), "The existing WebView2 disk cache is cleared.");
            Check((await cookies.GetCookiesAsync(ApiBillingBrowser.Overview)).Any(item => item.Name == cookie.Name && item.Value == "preserve"),
                "The browser's real disk cache cleanup leaves an API sign-in cookie intact.");
        }
        finally { controller.Close(); }
        Check(!rewritten.Task.IsCompleted, "Routine WebView2 opens must not propagate an unchanged ACL through the browser cache.");
        Console.WriteLine("PASS API browser profile repairs changed permissions without rewriting valid ones");
        Console.WriteLine("PASS real WebView2 disk cache cleanup preserves API login cookies and skips unopened profiles");
    }

    internal static async Task Run(MainWindow main, AccountStore store, string[] args)
    {
        main.Inbox.Load(store);
        main.Inbox.Record("A historical notice", "This is safe to clear.", NotificationCategory.Application, NotificationTone.Warning);
        var dump = Path.Combine(store.Root, "last-error.txt");
        var history = Path.Combine(store.Root, "notification-history.json");
        var backup = history + ".bak";
        File.WriteAllText(dump, "old log");
        File.Copy(history, backup);
        store.SaveCache("current", new UsageSnapshot());
        var settings = Path.Combine(store.Root, "settings.json");
        var savedSettings = File.ReadAllText(settings);
        var userFile = Path.Combine(store.Root, "account-quota-history.json");
        File.WriteAllText(userFile, "kept statistics");

        Click((Button)main.FindName("SettingsButton"));
        var preferences = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "Settings");
        await Settle(preferences);
        Descendants<RadioButton>(preferences).Single(tab => AutomationProperties.GetName(tab) == "General").IsChecked = true;
        await Settle(preferences);
        var cleanup = Descendants<Expander>(preferences).Single(item => AutomationProperties.GetName(item) == "Clean up storage");
        Check(!cleanup.IsExpanded, "Cleanup is disclosed before a destructive action is offered.");
        cleanup.IsExpanded = true;
        await Settle(preferences);
        FindButton(preferences, "Clean up now").BringIntoView();
        await Settle(preferences);
        await Confirm(false);
        Check(File.Exists(dump) && main.Inbox.UnreadCount == 1 && File.Exists(backup), "Cancel keeps both files and unread history.");

        await Confirm(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!Descendants<TextBlock>(preferences).Any(text => text.Text.StartsWith("Files removed: 4") && text.Text.EndsWith("Notifications cleared: 1")))
            await Task.Delay(30, timeout.Token);
        await Settle(preferences);
        var feedback = Descendants<TextBlock>(preferences).Single(text => text.Text.StartsWith("Files removed: 4"));
        var bottom = feedback.TranslatePoint(new Point(0, feedback.ActualHeight), preferences).Y;
        Check(bottom <= preferences.ActualHeight, "Completion feedback is scrolled into view without another user action.");
        Check(!File.Exists(dump) && !File.Exists(history) && !File.Exists(backup) &&
            !File.Exists(Path.Combine(store.Root, "cache", "current.json")) && main.Inbox is { HasUnread: false, Badge: NotificationBadge.None },
            "The cleanup clears the files and refreshes the inbox badge.");
        Check(File.ReadAllText(settings) == savedSettings && File.ReadAllText(userFile) == "kept statistics",
            "The action does not write settings or statistics.");
        var preview = Array.IndexOf(args, "--preview-dir");
        if (preview >= 0)
        {
            Directory.CreateDirectory(args[preview + 1]);
            ProductScreenshotSmoke.Capture(preferences, args[preview + 1], "storage-cleanup.png");
        }
        await Confirm(true);
        while (!Descendants<TextBlock>(preferences).Any(text => text.Text == "No files or notification history to clean."))
            await Task.Delay(30, timeout.Token);
        Console.WriteLine("PASS confirm/cancel, physical cleanup, unread badge, preservation, and empty repeat in Settings");

        async Task Confirm(bool proceed)
        {
            var choose = Dispatcher.CurrentDispatcher.InvokeAsync(() =>
            {
                var dialog = Application.Current.Windows.OfType<Window>().Single(window => window.Title == "Clean up storage?");
                Check(Descendants<TextBlock>(dialog).Any(text => text.Text.Contains("recovery backups are kept") &&
                    text.Text.Contains("Downloads folder is not scanned")), "Confirmation explains what is protected.");
                var buttons = Descendants<Button>(dialog);
                Click(buttons.Single(button => proceed ? button.IsDefault : button.IsCancel));
            }, DispatcherPriority.ApplicationIdle);
            Click(FindButton(preferences, "Clean up now"));
            await choose;
        }
    }

    private static Button FindButton(Window window, string name) =>
        Descendants<Button>(window).Single(button => AutomationProperties.GetName(button) == name);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static async Task Settle(Window window)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
    private static void Check(bool success, string hint) { if (!success) throw new InvalidOperationException(hint); }
}
