using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Quota.Core;
using Quota.Desktop;

internal static class UpdatePromptSmoke
{
    public static async Task Run(GuideWindow guide, MainWindow main, AccountStore store, string[] args)
    {
        var settings = (WidgetSettings)Field("settings").GetValue(main)!;
        var state = Field("appUpdateState").GetValue(main)!;
        var check = Method("CheckForAppUpdateAsync");
        var setPhase = state.GetType().GetMethod("Set", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var nextVersion = new Version(typeof(MainWindow).Assembly.GetName().Version!.Major + 1, 0, 0);
        var next = new AppUpdate(nextVersion, $"CodexQuota-{nextVersion}-win-x64.zip",
            new($"https://github.com/IcebearHound/CodexQuota/releases/download/v{nextVersion}/CodexQuota-{nextVersion}-win-x64.zip"),
            68 * 1024 * 1024, new string('a', 64), new($"https://github.com/IcebearHound/CodexQuota/releases/tag/v{nextVersion}"))
        {
            PublishedAt = new DateTimeOffset(2026, 11, 18, 6, 0, 0, TimeSpan.Zero),
            ReleaseNotes = "# Codex Quota 4.7\n\n- **更快启动**：从托盘恢复时更快看到额度。\n"
                + "- 改进任务栏小组件的状态刷新。\n- 修复部分显示器上弹窗位置偏移的问题。\n"
                + "![screenshot](https://example.invalid/image.png)"
        };
        Window? Prompt() => (Window?)Field("updatePrompt").GetValue(main);
        Task Fetch(bool automatic, Func<CancellationToken, Task<AppUpdate?>> respond, bool rateLimited = false)
            => (Task)check.Invoke(main, [automatic, respond, (Func<bool>)(() => rateLimited)])!;
        Task Found(AppUpdate release, bool automatic = true) => Fetch(automatic, _ => Task.FromResult<AppUpdate?>(release));
        void Tomorrow() => settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow.AddDays(-1);
        Button Action(Window window, string name) => Descendants<Button>(window).Single(button => Equals(button.Content, name));
        Button SettingsAction(Window window, string name) => Descendants<Button>(window).Single(button => AutomationProperties.GetName(button) == name);
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var preview = Array.IndexOf(args, "--preview-dir");
        void Capture(Window window, string name)
        {
            if (preview >= 0) ProductScreenshotSmoke.Capture(window, args[preview + 1], name);
        }
        void AnswerNeverRemind(Window prompt, bool turnOff)
        {
            Exception? failure = null;
            var response = main.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                var dialog = Application.Current.Windows.OfType<Window>().SingleOrDefault(window => window.Owner == prompt);
                try
                {
                    Check(dialog is { IsVisible: true }, "Never remind opens an owned warning popup");
                    dialog!.UpdateLayout();
                    var heading = Descendants<TextBlock>(dialog).Single(block => block.Text == L.F("不建议关闭更新提醒", "Not recommended"));
                    Check(Equals(heading.Foreground, dialog.FindResource("Error")) && Descendants<TextBlock>(dialog)
                        .Any(block => block.Text.Contains(L.F("功能修复和针对严重安全漏洞的更新", "bug fixes and critical security updates"))),
                        "warning highlights the recommendation in red and explains what may be missed");
                    Check(store.LoadSettings().AutoCheckUpdates, "opening the warning does not change the saved preference");
                    var keep = Action(dialog, L.F("保留提醒", "Keep reminders"));
                    var disable = Action(dialog, L.F("确认关闭", "Turn off reminders"));
                    Check(keep.IsDefault && keep.IsCancel && !disable.IsDefault, "the safe decision is the default");
                    Capture(dialog, L.IsEnglish ? "update-never-remind-en.png" : "update-never-remind.png");
                    Click(turnOff ? disable : keep);
                }
                catch (Exception error) { failure = error; dialog?.Close(); }
            });
            Click(Action(prompt, L.F("永不提醒", "Never remind me")));
            Check(!response.Abort(), "the confirmation completed before returning to the update popup");
            if (failure is not null) throw new InvalidOperationException("Never remind warning failed", failure);
        }

        guide.Dismiss();
        main.Hide();
        if (!args.Contains("--demo")) await Task.Delay(TimeSpan.FromMilliseconds(3200)); // Let the real startup hook observe the persisted opt-out.
        await Fetch(true, _ => throw new InvalidOperationException("disabled check hit the network"));
        Check(!store.LoadSettings().AutoCheckUpdates && settings.LastUpdateCheckUtc is null, "automatic checking is disabled by the saved setting");
        settings.AutoCheckUpdates = true;
        var started = 0;
        var finish = new TaskCompletionSource<AppUpdate?>();
        var first = Fetch(true, token => { started++; return finish.Task.WaitAsync(token); });
        var concurrent = Fetch(true, _ => { started++; return Task.FromResult<AppUpdate?>(next); });
        await concurrent;
        Check(started == 1 && !first.IsCompleted && Prompt() is null, "concurrent automatic starts are coalesced without a prompt");
        finish.SetResult(next); await first;
        Check(Prompt() is null && store.LoadSettings().LastUpdateCheckUtc is not null, "tray-only result waits for a visible window");

        L.Apply("zh-CN");
        settings.Theme = "light";
        Method("ApplySettings").Invoke(main, null);
        main.Show(); main.Activate();
        await Settle(main);
        var prompt = Prompt() ?? throw new InvalidOperationException("available update was not shown on opening");
        await Settle(prompt);
        Check(main.IsActive && !prompt.IsActive && prompt.Owner == main, "popup does not take focus and stays with its owner");
        var update = Action(prompt, "下载并更新");
        var skip = Action(prompt, "跳过本次更新");
        var never = Action(prompt, "永不提醒");
        var texts = Descendants<TextBlock>(prompt).Select(block => block.Text).ToArray();
        Check(texts.Contains($"Codex Quota {next.Version}") && texts.Any(text => text.Contains("68.0 MB"))
            && texts.Any(text => text.Contains("• 更快启动") && !text.Contains("example.invalid")), "release version, size and plain-text notes are visible");
        var updatePosition = update.TranslatePoint(new Point(update.ActualWidth, update.ActualHeight), prompt);
        var skipPosition = skip.TranslatePoint(new Point(skip.ActualWidth, skip.ActualHeight), prompt);
        var neverPosition = never.TranslatePoint(new Point(never.ActualWidth, never.ActualHeight), prompt);
        Check(updatePosition.X > prompt.ActualWidth / 2 && updatePosition.X > skipPosition.X
            && skipPosition.X > neverPosition.X && neverPosition.Y > prompt.ActualHeight - 32
            && updatePosition.Y > prompt.ActualHeight - 32, "all three actions are in the lower-right footer");
        Capture(prompt, "update-prompt.png");
        AnswerNeverRemind(prompt, turnOff: false);
        Check(ReferenceEquals(Prompt(), prompt) && store.LoadSettings().AutoCheckUpdates && settings.SkippedUpdateVersion is null,
            "keeping reminders returns to the same version without saving a skip or opt-out");

        var updateState = (AppUpdateState)state;
        Field("refreshing").SetValue(main, true);
        var reads = (Dictionary<AccountViewModel, Task>)Field("accountRefreshes").GetValue(main)!;
        var account = new AccountViewModel(new() { Id = "current" });
        var reading = new TaskCompletionSource();
        reads[account] = reading.Task;
        foreach (var blocker in new[] { "loggingIn", "switching", "frenzyPausingWork" })
        {
            Field(blocker).SetValue(main, true);
            Check(!main.TryBeginUpdateHandoff(CancellationToken.None) && updateState.Phase == "available", $"update protects {blocker}");
            Field(blocker).SetValue(main, false);
        }
        Check(main.TryBeginUpdateHandoff(CancellationToken.None) && updateState.Phase == "installing" && !reading.Task.IsCompleted,
            "verified packages hand off immediately during an in-flight background quota refresh");
        var notStarted = (Task)Method("RefreshAccountAsync").Invoke(main, ["unused-fixture-cli", new AccountViewModel(new())])!;
        Check(notStarted.IsCompletedSuccessfully && reads.Count == 1, "no new quota read starts during handoff");
        reads.Remove(account); Field("refreshing").SetValue(main, false); updateState.Set("available");

        if (!args.Contains("--demo"))
        {
            var accepted = false;
            _ = main.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                var alert = Application.Current.Windows.OfType<Window>().SingleOrDefault(window => window.Title == "原地更新不可用");
                accepted = alert is not null;
                alert?.Close();
            });
            Click(update);
            await Settle(prompt);
            Check(accepted && ReferenceEquals(prompt, Prompt()), "update button enters the existing installer guard without a second confirmation");
        }
        setPhase.Invoke(state, ["downloading", null]); await Settle(prompt);
        Check(Action(prompt, "取消下载").IsVisible && Descendants<ProgressBar>(prompt).Single().IsVisible
            && !update.IsVisible && !skip.IsVisible && !never.IsVisible, "download progress and cancellation replace the decision actions");
        updateState.Set(AppUpdateState.OutcomePhase(new("failed", next.Version.ToString(), PermissionDenied: true)));
        await Settle(prompt);
        Check(Action(prompt, "以管理员身份重试").IsVisible && Action(prompt, "打开 GitHub 下载页").IsVisible && !update.IsVisible && !never.IsVisible
            && Descendants<TextBlock>(prompt).Any(text => text.Text.Contains("复用已校验的更新包")),
            "a permission failure offers an elevated retry using the verified package");
        Capture(prompt, "update-permission.png");
        updateState.Set("elevation-canceled"); await Settle(prompt);
        Check(Action(prompt, "以管理员身份重试").IsVisible && Descendants<TextBlock>(prompt).Any(text => text.Text.Contains("更新包已保留")),
            "canceling UAC keeps the app and the retry action available");
        setPhase.Invoke(state, ["available", null]); await Settle(prompt);
        Click(skip);
        Check(Prompt() is null && store.LoadSettings().SkippedUpdateVersion == next.Version.ToString(), "skip closes the prompt and persists its exact version");
        await Fetch(true, _ => { started++; return Task.FromResult<AppUpdate?>(next); });
        Check(started == 1 && Prompt() is null, "reopening on the same day does not check again");
        Tomorrow();
        await Found(next);
        Check(Prompt() is null, "the skipped release is not prompted on later days");
        Tomorrow();
        await Fetch(true, _ => Task.FromResult<AppUpdate?>(next), rateLimited: true);
        Check(Prompt() is null, "the fallback feed honours the skipped version too");
        await Found(next, automatic: false);
        Check(Prompt() is null && Equals(Field("availableUpdate").GetValue(main), next), "skipped release remains available to manual checks");

        L.Apply("en");
        settings.Theme = "dark";
        Method("ApplySettings").Invoke(main, null);
        Tomorrow();
        var newerRelease = next with
        {
            Version = new Version(nextVersion.Major, 0, 1),
            ReleaseNotes = "## Improvements\n- The dashboard opens faster from the tray.\n- Fixed update dialog placement on secondary displays."
        };
        await Fetch(true, _ => Task.FromResult<AppUpdate?>(newerRelease), rateLimited: true);
        var newer = Prompt() ?? throw new InvalidOperationException("different version was suppressed");
        await Settle(newer);
        Check(Action(newer, "Download and update").IsVisible && Action(newer, "Skip this update").IsVisible && Action(newer, "Never remind me").IsVisible,
            "a verified newer version found by the fallback feed uses the same popup and actions");
        Capture(newer, "update-prompt-en.png");
        newer.Close();

        Field("settingsPage").SetValue(main, "通用");
        Method("SettingsClick").Invoke(main, [main, new RoutedEventArgs()]);
        var preferences = (Window)Field("settingsWindow").GetValue(main)!;
        preferences.Activate();
        await Settle(preferences);
        CheckBox AutoToggle() => Descendants<CheckBox>(preferences).Single(box => AutomationProperties.GetName(box) == "Check for updates automatically");
        Tomorrow();
        var cancellation = false;
        var request = Fetch(true, async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); return null; }
            catch (OperationCanceledException) { cancellation = true; throw; }
        });
        AutoToggle().IsChecked = false;
        await request;
        Check(cancellation && !store.LoadSettings().AutoCheckUpdates && Prompt() is null, "settings toggle cancels an automatic check and saves the opt-out");
        AutoToggle().IsChecked = true;
        Tomorrow();
        await Fetch(true, _ => Task.FromResult<AppUpdate?>(newerRelease with { ReleaseNotes = null }), rateLimited: true);
        newer = Prompt() ?? throw new InvalidOperationException("update popup was not shown over settings");
        await Settle(newer);
        Check(newer.Owner == preferences && Descendants<TextBlock>(newer).Any(block => block.Text == "No update summary available.")
            && Action(newer, "Full release notes on GitHub ↗").IsVisible,
            "the active settings window owns the popup and missing notes fall back to the full release link");
        AnswerNeverRemind(newer, turnOff: true);
        await Settle(preferences);
        Check(Prompt() is null && !store.LoadSettings().AutoCheckUpdates && AutoToggle().IsChecked == false
            && store.LoadSettings().SkippedUpdateVersion == next.Version.ToString(),
            "confirming Never remind closes the popup and saves the same setting shown in preferences without changing the version skip");
        Tomorrow();
        var attempted = false;
        await Fetch(true, _ => { attempted = true; return Task.FromResult<AppUpdate?>(newerRelease); });
        Check(!attempted && Prompt() is null, "Never remind suppresses automatic checks even on a later day");
        await Found(newerRelease, automatic: false);
        Check(SettingsAction(preferences, "Download and update").IsVisible && Prompt() is null, "manual checks can still expose an update");
        updateState.Set(AppUpdateState.OutcomePhase(new("rolled-back", newerRelease.Version.ToString(), PermissionDenied: true)));
        await Settle(preferences);
        Check(SettingsAction(preferences, "Open GitHub downloads").IsVisible && SettingsAction(preferences, "Retry as administrator").IsVisible
            && !SettingsAction(preferences, "Download and update").IsVisible
            && Descendants<TextBlock>(preferences).Any(text => text.Text.Contains("Retry as administrator")),
            "settings present the same permission-specific action in English");
        Check(AppUpdateState.OutcomePhase(new("rolled-back", newerRelease.Version.ToString())) == "rolled-back"
            && AppUpdateState.OutcomePhase(new("recovery-needed", newerRelease.Version.ToString(), PermissionDenied: true)) == "recovery-permission-required",
            "permission recovery stays distinct from generic rollback");
        await Fetch(false, _ => Task.FromResult<AppUpdate?>(null));
        Check((string)state.GetType().GetField("Phase", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(state)! == "current",
            "manual checks still work with automatic checks disabled");
        await Fetch(false, _ => throw new UpdateRateLimitedException());
        await Settle(preferences);
        var limited = Prompt() ?? throw new InvalidOperationException("rate-limit prompt was not shown");
        await Settle(limited);
        Check(Action(limited, "Open GitHub").IsVisible && limited.Owner?.IsVisible == true,
            "a manual rate-limited check offers the official download page on the visible owner even when automatic checks are disabled");
        Check(SettingsAction(preferences, "Open GitHub downloads").IsVisible
            && Descendants<TextBlock>(preferences).Any(text => text.Text.Contains("rate limiting update checks")),
            "manual rate-limited checks explain the blocker and offer the official download page");
        if (preview >= 0)
        {
            ProductScreenshotSmoke.Capture(limited, args[preview + 1], "update-rate-limited.png");
        }
        Click(Action(limited, "Later"));
        Check(Prompt() is null, "Later dismisses the reminder");
        await Fetch(false, _ => Task.FromResult<AppUpdate?>(next), rateLimited: true);
        limited = Prompt() ?? throw new InvalidOperationException("successful fallback did not present the rate-limit reminder");
        await Settle(limited);
        Check(Descendants<TextBlock>(limited).Any(text => text.Text.Contains(next.Version.ToString()))
            && SettingsAction(preferences, "Download and update").IsVisible, "verified fallback offers both manual and in-app update routes");
        limited.Close();
        await Fetch(false, _ => Task.FromResult<AppUpdate?>(null), rateLimited: true);
        limited = Prompt() ?? throw new InvalidOperationException("up-to-date fallback did not identify the throttled API");
        await Settle(limited);
        Check(Descendants<TextBlock>(limited).Any(text => text.Text.Contains("confirmed you're up to date")), "an up-to-date result does not instruct the user to reinstall");
        limited.Close();
        await Fetch(false, _ => throw new HttpRequestException("offline fixture"));
        Check(Descendants<TextBlock>(preferences).Any(text => text.Text.StartsWith("Could not check for updates")),
            "a check failure is distinct from an installation failure");
        await Fetch(false, _ => throw new System.IO.InvalidDataException("invalid manifest fixture"));
        Check(SettingsAction(preferences, "Open GitHub downloads").IsVisible && !SettingsAction(preferences, "Download and update").IsVisible,
            "invalid metadata does not terminate the app or enable installation");
        await Fetch(false, _ => Task.FromResult<AppUpdate?>(null));
        AutoToggle().IsChecked = true;
        Check(store.LoadSettings().AutoCheckUpdates, "re-enabling automatic checks saves the opt-in");
        foreach (var rateLimited in new[] { false, true })
        {
            Tomorrow();
            await Fetch(true, _ => Task.FromResult<AppUpdate?>(null), rateLimited);
            await Settle(preferences);
            Check(Prompt() is null && Descendants<TextBlock>(preferences).Any(text => text.Text == "You are running the latest stable release."),
                $"an automatic up-to-date result only updates the settings status (API rate limited: {rateLimited})");
        }
        Tomorrow();
        await Fetch(true, _ => throw new HttpRequestException("offline fixture"));
        Check(Prompt() is null && Equals(state.GetType().GetField("Phase", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(state), "current"),
            "an automatic network failure leaves the UI undisturbed");
        preferences.Close(); main.Hide(); Tomorrow();
        await Fetch(true, _ => Task.FromResult<AppUpdate?>(null), rateLimited: true);
        Check(Prompt() is null && Field("pendingRateLimitPrompt").GetValue(main) is false,
            "an up-to-date fallback does not queue a reminder while the app is in the tray");
        Tomorrow();
        await Fetch(true, _ => throw new UpdateRateLimitedException());
        Check(Prompt() is null && Field("pendingRateLimitPrompt").GetValue(main) is true,
            "background rate limiting queues the reminder without summoning a tray-only window");
        L.Apply("zh-CN"); main.ShowFromTray(); await Settle(main);
        Check(main.IsActive, "reopening the app activates the dashboard");
        limited = Prompt() ?? throw new InvalidOperationException("deferred rate-limit prompt was not shown when the app reopened");
        await Settle(limited);
        Check(limited.Owner == main && Action(limited, "前往 GitHub").IsVisible, "reopening the app shows the localized manual update action");
        if (preview >= 0) ProductScreenshotSmoke.Capture(limited, args[preview + 1], "update-rate-limited-zh.png");
        limited.Close();
        Console.WriteLine("PASS update summary, install action, version skip, Never remind confirmation, daily opt-out, silent automatic up-to-date checks, background deferral, and rate-limit reminders");
    }

    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static MethodInfo Method(string name) => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static async Task Settle(Window window) { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout(); }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
    private static void Check(bool success, string message) { if (!success) throw new InvalidOperationException(message); }
}
