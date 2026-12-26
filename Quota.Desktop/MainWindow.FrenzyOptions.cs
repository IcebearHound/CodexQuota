using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private static string FrenzySwitchingHint => L.F("狂暴模式按所选账号续跑，不受「额度耗尽时自动切换账号」开关影响。",
        "Frenzy uses the accounts you select and works independently of the “Switch accounts when quota runs out” setting.");

    private void FrenzyOptionsClick(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        ShowFrenzyOptions();
    }

    internal void ShowFrenzyOptions()
    {
        if (frenzyDialog is { } existing) { WindowPlacementGuard.ShowInFront(existing); return; }
        var now = DateTimeOffset.UtcNow;
        var displayed = frenzy?.Announcement ?? RecentPromotion(now);
        var canStartAgainst = displayed is { Kind: PromotionalResetKind.Global } ? displayed : null;
        var dialog = DialogLayout.Create(AccountDialogOwner, L.F("狂暴模式", "Frenzy mode"), 454);
        frenzyDialog = dialog;
        dialog.Closed += (_, _) => frenzyDialog = null;
        var root = new StackPanel { Margin = new Thickness(18, 12, 18, 18) };
        DialogLayout.Frame(dialog, root);
        if (displayed is { } evt)
        {
            var card = SettingsControls.Section(root, ResetStatusViewModel.TitleOf(evt),
                ResetStatusViewModel.IconOf(evt), ResetStatusViewModel.Describe(evt));
            var source = new TextBlock { FontSize = 11 };
            source.Inlines.Add(ResetStatusViewModel.SourceLink()); card.Children.Add(source);
        }
        if (frenzy is not null)
        {
            root.Children.Add(DialogLayout.Text(FrenzyStatus.Tooltip, 12, true));
            var stop = SettingsControls.Action(L.F("停止狂暴模式", "Stop frenzy"), "power", StopFrenzy);
            root.Children.Add(stop);
        }
        else
        {
            var warn = canStartAgainst is null;
            if (warn)
                root.Children.Add(FrenzyWarning(displayed?.Kind == PromotionalResetKind.Banked
                    ? L.F("不建议开启：重置卡不会自动恢复额度。若没有新的全局预告，模式将在 2 小时后关闭。", "Not recommended: a banked reset does not refill quota automatically. Frenzy stops after two hours unless a global reset is announced.")
                    : L.F("不建议开启：当前没有可核实的全局重置预告。若仍无预告，模式将在 2 小时后关闭。", "Not recommended: no verified global reset is announced. Frenzy stops after two hours if none is announced.")));
            root.Children.Add(DialogLayout.Text(L.F("换号后，Codex 桌面端会恢复换号前正在运行或因额度中断的所有桌面会话，以及因这次重启而暂停的目标。所选账号会收到这些会话的上下文。等待你输入或审批的会话不会自动继续。额度耗尽且正常退出超时时，会强制关闭桌面端。",
                "After switching, the Codex desktop app resumes all desktop chats that were running or quota-blocked, including goals paused by the restart. The selected account receives their context. Chats awaiting your input or approval stay pending. If quota runs out and Codex cannot quit in time, Frenzy force-closes it."), 12, true));
            if (settings.FrenzyPauseOnReset)
                root.Children.Add(DialogLayout.Text(L.F("全部参与账号确认到账后，会停止续跑并正常退出 Codex 桌面端，暂停其中的所有任务。",
                    "Once every participating account resets, Frenzy interrupts its continuation and quits the Codex desktop app to stop all desktop tasks."), 12, true));
            else
                root.Children.Add(DialogLayout.Text(L.F("「全部到账后暂停任务」已关闭。要自动停止桌面任务，请先在狂暴模式设置中开启此项。",
                    "Pause work after all accounts reset is off. Turn it on in Frenzy settings to stop desktop tasks automatically."), 12, true));
            var choices = new List<(AccountViewModel Source, string Identity, CheckBox Toggle)>();
            var current = accounts.FirstOrDefault(account => account.Record.IsCurrent);
            var currentName = visibleAccounts.FirstOrDefault(group => group.IsCurrent)?.DisplayName ?? L.T("当前 Codex 账号");
            var participants = SettingsControls.Section(root, L.F("参与账号", "Participating accounts"), "user-round",
                L.F("{0} · 当前登录", "{0} · active login", currentName) + Environment.NewLine + FrenzySwitchingHint);
            var preferred = settings.FrenzyProfiles ?? [];
            foreach (var group in visibleAccounts.Where(group => !group.IsApi))
            {
                var source = group.Sources.FirstOrDefault(source => source.Managed && FreshSnapshot(source)?.AccountId is { Length: > 0 });
                if (source is null)
                {
                    if (!group.IsCurrent && group.Sources.Any(source => source.Managed))
                    {
                        var disabled = SettingsControls.CreateToggle(group.DisplayName + " · " + L.F("请先刷新", "Refresh first"), "refresh-cw", false);
                        disabled.IsEnabled = false;
                        participants.Children.Add(disabled);
                    }
                    continue;
                }
                var identity = source.Snapshot!.AccountId!;
                var toggle = SettingsControls.CreateToggle(group.DisplayName + (group.IsCurrent ? L.F(" · 换号后仍参与", " · keep in rotation after switching") : ""),
                    "user-round", preferred.Contains(source.Record.Id, StringComparer.Ordinal));
                choices.Add((source, identity, toggle)); participants.Children.Add(toggle);
            }
            if (FreshSnapshot(current)?.AccountId is { } initialId && !choices.Any(choice => choice.Identity == initialId))
                participants.Children.Add(DialogLayout.Text(L.F("要在换号后继续核实当前账号的额度，请先将它添加为已连接账号。",
                    "To verify this account’s reset after switching away, connect a saved login for it first."), 12, true));
            var problem = DialogLayout.Text("", 12, true);
            problem.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            problem.Visibility = Visibility.Collapsed;
            root.Children.Add(problem);
            void Error(string message) { problem.Text = message; problem.Visibility = Visibility.Visible; }
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
            var cancel = SettingsControls.Action("取消", "x", dialog.Close); cancel.IsCancel = true;
            var start = new Button { Content = SettingsControls.Label(warn ? L.F("仍然开启", "Enable anyway") : L.F("开启", "Enable"), "flame"),
                IsDefault = !warn, Margin = new Thickness(0, 0, 0, 8) };
            AutomationProperties.SetName(start, warn ? L.F("仍然开启", "Enable anyway") : L.F("开启", "Enable"));
            start.Click += async (_, _) =>
            {
                if (demo || exiting || switching || loggingIn || frenzyPausingWork || appUpdateState.Phase == "installing") return;
                var selected = choices.Where(choice => choice.Toggle.IsChecked == true).ToArray();
                if (selected.Length == 0)
                {
                    Error(L.F("请至少勾选一个已同步的账号。", "Select at least one synced account.")); return;
                }
                start.IsEnabled = false;
                try
                {
                    var latest = await ReadFrenzyActivityAsync(lifetime.Token);
                    if (!ReferenceEquals(frenzyDialog, dialog) || exiting) return;
                    var started = DateTimeOffset.UtcNow;
                    var ready = latest.Turns.Where(turn => turn.IsDesktop && (turn.Kind == CodexActivityKind.Working ||
                        turn is { Kind: CodexActivityKind.Error, QuotaBlocked: true } && started - turn.LastActivityAt <= TimeSpan.FromMinutes(35)))
                        .OrderByDescending(turn => turn.Kind == CodexActivityKind.Working).ThenByDescending(turn => turn.LastActivityAt).FirstOrDefault();
                    if (FrenzyHandoff.Capture(latest, started).Length == 0)
                    {
                        Error(L.F("当前 Codex 没有可继续的任务。请先打开会话并开始任务，再开启狂暴模式。",
                            "No resumable task was found. Start a task in Codex before enabling frenzy.")); return;
                    }
                    if (FreshSnapshot(current) is not { AccountId: { Length: > 0 } currentId } live
                        || selected.Any(choice => !accounts.Contains(choice.Source) || FreshSnapshot(choice.Source)?.AccountId != choice.Identity))
                    {
                        Error(L.F("账号额度或身份尚未同步。请刷新额度后重新勾选。", "Account usage or identity is not synced. Refresh quota and select the accounts again.")); return;
                    }
                    if (canStartAgainst?.Id != (RecentPromotion(started) is { Kind: PromotionalResetKind.Global } recent ? recent.Id : null))
                    {
                        Error(L.F("公开预告已更新。请关闭并重新打开此窗口。", "The announcement changed. Close and reopen this window.")); return;
                    }
                    frenzyProfiles.Clear();
                    foreach (var choice in selected) frenzyProfiles.Add(choice.Source.Record.Id, choice.Identity);
                    frenzyExpectedCurrent = currentId;
                    frenzyAllLanded = false;
                    frenzy = new(canStartAgainst, started, frenzyProfiles.Values.Append(currentId));
                    foreach (var baseline in selected.Select(choice => choice.Source.Snapshot!).Append(live)
                        .GroupBy(snapshot => snapshot.AccountId).Select(group => group.MaxBy(snapshot => snapshot.FetchedAt)!))
                        frenzy.Observe(baseline);
                    frenzyFollowSince = started;
                    nextAutomaticRestart = default;
                    if (ready is not null) FollowFrenzyTurn(ready);
                    else UpdateFrenzyPresentation();
                    settings.FrenzyProfiles = frenzyProfiles.Keys.ToArray();
                    SaveSettings();
                    dialog.Close();
                    if (settingsPage == "狂暴模式") QueueSettingsRender();
                    await RefreshQuotasAsync(unsyncedOnly: false, frenzyOnly: true);
                }
                catch (OperationCanceledException) when (exiting) { }
                catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
                { Error(L.F("暂时无法读取当前 Codex 任务。", "Could not read the current Codex task.")); }
                finally { start.IsEnabled = true; }
            };
            actions.Children.Add(cancel); actions.Children.Add(start); root.Children.Add(actions);
        }
        WindowPlacementGuard.ShowInFront(dialog);
    }

    private static Border FrenzyWarning(string message) => new()
    {
        BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(CodexStatusViewModel.ErrorColor)),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 4, 10, 4),
        Margin = new Thickness(0, 5, 0, 8), Child = DialogLayout.Text(message, 12)
    };

    internal void BuildFrenzyOptions(Panel body, bool inGuide = false)
    {
        if (inGuide)
        {
            body.Children.Add(SettingsControls.Action(L.F("打开狂暴模式设置", "Open Frenzy settings"), "settings-2",
                () => ShowSettingsPage("狂暴模式")));
            var note = DialogLayout.Text(L.F("续跑会重启 Codex 桌面端，备用账号会收到原会话上下文。狂暴模式与普通自动换号独立。",
                "Continuing work restarts the Codex desktop app. The backup account receives the original chat context. Frenzy is separate from ordinary automatic switching."), 12, true);
            body.Children.Add(note);
        }
        else
        {
            var status = SettingsControls.Section(body, L.F("运行状态", "Status"), "flame");
            var label = DialogLayout.Text(L.F("未开启", "Off"), 13, true);
            if (frenzy is not null) label.SetBinding(TextBlock.TextProperty, new Binding(nameof(FrenzyStatusViewModel.Tooltip)) { Source = FrenzyStatus });
            status.Children.Add(label);
            status.Children.Add(SettingsControls.Action(frenzy is null ? L.F("开启狂暴模式", "Enable frenzy mode") : L.F("查看或停止狂暴模式", "View or stop frenzy"),
                "flame", ShowFrenzyOptions, primary: true));
            var intro = SettingsControls.Section(body, L.F("工作方式", "How it works"), "info", FrenzySwitchingHint);
            intro.Children.Add(SettingsControls.Heading(L.F("先用当前账号", "Start on your current account"), "user-round",
                L.F("主额度耗尽时，自动重启 Codex，用有额度的勾选账号恢复所有受影响的桌面会话和目标。正常退出超时会强制关闭。当前账号提前到账时，换到尚未到账的勾选账号。备用账号会收到原会话上下文。",
                    "When quota runs out, Frenzy restarts Codex and resumes all affected desktop chats and goals on a selected account with quota. It will force-close Codex if needed. An early reset moves work to a selected account still awaiting its reset. The backup account receives the original chat context.")));
            intro.Children.Add(SettingsControls.Heading(L.F("等待全局重置", "Wait for the global reset"), "globe",
                L.F("账号可能分批到账。重置卡需手动使用，不会自动恢复额度。开启后 2 小时内仍没有可核实的全局预告，狂暴模式会自动关闭。",
                    "Accounts may reset at different times. Redeem reset cards manually; they do not refill quota on their own. Frenzy turns off if no verified global reset is announced within two hours.")));
        }
        var afterReset = SettingsControls.Section(body, inGuide ? L.F("重置后的行为", "Reset behavior") :
            L.F("所有参与账号到账后", "After all participating accounts reset"), "check",
            inGuide ? "" : L.F("停止本轮续跑。下方两项可独立设置。", "Frenzy stops starting new continuations for this reset. These options are independent."));
        SettingsControls.Toggle(afterReset, L.F("全部到账后关闭狂暴模式", "Turn frenzy off after all accounts reset"), "power",
            settings.FrenzyStopOnReset, on => { settings.FrenzyStopOnReset = on; SaveFrenzyPreferences(inGuide); });
        SettingsControls.Toggle(afterReset, L.F("全部到账后暂停任务", "Pause work after all accounts reset"), "pause",
            settings.FrenzyPauseOnReset, on => { settings.FrenzyPauseOnReset = on; SaveFrenzyPreferences(inGuide); },
            inGuide ? L.F("尝试正常退出 Codex 桌面端。", "Tries to quit the Codex desktop app normally.") :
                L.F("停止派发续跑，并尝试正常退出 Codex 桌面端。不强制关闭独立的命令行会话。",
                "Stop dispatching continuations and attempt to quit the Codex desktop app normally. Separate CLI sessions are not force-closed."));
    }

    private void SaveFrenzyPreferences(bool inGuide)
    {
        SaveSettings();
        if (inGuide && settingsPage == "狂暴模式") QueueSettingsRender();
        if (!inGuide) guideWindow?.RefreshFrenzyOptions();
    }
}
