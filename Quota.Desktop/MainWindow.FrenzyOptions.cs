using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    private void FrenzyOptionsClick(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        ShowFrenzyOptions();
    }

    internal void ShowFrenzyOptions()
    {
        if (frenzyDialog is { } existing) { existing.Activate(); return; }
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
            var card = new StackPanel();
            card.Children.Add(DialogLayout.Text(ResetStatusViewModel.TitleOf(evt), 14));
            card.Children.Add(DialogLayout.Text(ResetStatusViewModel.Describe(evt), 12, true));
            var source = new TextBlock { FontSize = 11 };
            source.Inlines.Add(ResetStatusViewModel.SourceLink()); card.Children.Add(source);
            root.Children.Add(SettingsControls.Card(card));
        }
        if (frenzy is not null)
        {
            root.Children.Add(DialogLayout.Text(ResetStatus.Tooltip, 12, true));
            var stop = new Button { Content = L.F("停止狂暴模式", "Stop frenzy"), HorizontalAlignment = HorizontalAlignment.Right };
            stop.Click += (_, _) => StopFrenzy();
            root.Children.Add(stop);
            if (frenzyContinuationScope is { } running)
            {
                var cancelTurn = new Button { Content = L.F("中止正在续跑的任务", "Interrupt the continuation"), HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 8, 0, 0) };
                cancelTurn.Click += (_, _) => { if (ReferenceEquals(frenzyContinuationScope, running)) running.Cancel(); dialog.Close(); };
                root.Children.Add(cancelTurn);
            }
        }
        else
        {
            var warn = canStartAgainst is null;
            if (warn)
                root.Children.Add(FrenzyWarning(displayed?.Kind == PromotionalResetKind.Banked
                    ? L.F("不建议开启：重置卡不会自动恢复额度。若没有新的全局预告，模式将在 2 小时后关闭。", "Not recommended: a banked reset does not refill quota automatically. Frenzy stops after two hours unless a global reset is announced.")
                    : L.F("不建议开启：当前没有可核实的全局重置预告。若仍无预告，模式将在 2 小时后关闭。", "Not recommended: no verified global reset is announced. Frenzy stops after two hours if none is announced.")));
            root.Children.Add(DialogLayout.Text(L.F("先使用当前账号；确认任务因订阅额度耗尽停下后，按勾选账号的显示顺序续跑原会话。所选账号会收到原会话上下文。",
                "Start on the active account. If the turn stops because subscription quota is exhausted, continue it on a selected account in list order. Those accounts receive the original chat context."), 12, true));
            var prompt = DialogLayout.Text(L.F("续跑消息：{0} 遇到审批或输入请求时停止续跑。",
                "Continuation message: {0} Continuation stops if approval or input is required.", ContinuationPrompt), 12, true);
            root.Children.Add(prompt);
            var choices = new List<(AccountViewModel Source, string Identity, CheckBox Toggle)>();
            var current = accounts.FirstOrDefault(account => account.Record.IsCurrent);
            root.Children.Add(DialogLayout.Text(L.F("参与账号", "Participating accounts"), 14));
            var currentName = visibleAccounts.FirstOrDefault(group => group.IsCurrent)?.DisplayName ?? L.T("当前 Codex 账号");
            root.Children.Add(DialogLayout.Text(L.F("{0} · 当前登录", "{0} · active login", currentName), 12, true));
            var preferred = settings.FrenzyProfiles ?? [];
            foreach (var group in visibleAccounts.Where(group => !group.IsApi))
            {
                var source = group.Sources.FirstOrDefault(source => source.Managed && FreshSnapshot(source)?.AccountId is { Length: > 0 });
                if (source is null)
                {
                    if (!group.IsCurrent && group.Sources.Any(source => source.Managed))
                        root.Children.Add(new CheckBox { Content = group.DisplayName + " · " + L.F("请先刷新", "Refresh first"), IsEnabled = false });
                    continue;
                }
                var identity = source.Snapshot!.AccountId!;
                var toggle = new CheckBox { Content = group.DisplayName + (group.IsCurrent ? L.F(" · 换号后仍参与", " · keep in rotation after switching") : ""),
                    IsChecked = preferred.Contains(source.Record.Id, StringComparer.Ordinal) };
                AutomationProperties.SetName(toggle, toggle.Content.ToString()!);
                choices.Add((source, identity, toggle)); root.Children.Add(toggle);
            }
            var problem = DialogLayout.Text("", 12, true);
            problem.Visibility = Visibility.Collapsed;
            root.Children.Add(problem);
            void Error(string message) { problem.Text = message; problem.Visibility = Visibility.Visible; }
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
            var cancel = new Button { Content = L.F("取消", "Cancel"), IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
            var start = new Button { Content = warn ? L.F("仍然开启", "Enable anyway") : L.F("开启", "Enable"), IsDefault = !warn };
            cancel.Click += (_, _) => dialog.Close();
            start.Click += async (_, _) =>
            {
                if (demo || exiting || switching || loggingIn || frenzyContinuing || frenzyPausingWork) return;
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
                    var ready = latest.Turns.Where(turn => turn.Kind == CodexActivityKind.Working ||
                        turn is { Kind: CodexActivityKind.Error, QuotaBlocked: true } && started - turn.LastActivityAt <= TimeSpan.FromMinutes(35))
                        .OrderByDescending(turn => turn.Kind == CodexActivityKind.Working).ThenByDescending(turn => turn.LastActivityAt).FirstOrDefault();
                    if (ready is null || latest.Kind == CodexActivityKind.Offline)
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
                    frenzy.Observe(live);
                    foreach (var choice in selected) frenzy.Observe(choice.Source.Snapshot!);
                    frenzyFollowSince = started;
                    nextAutomaticRestart = default;
                    FollowFrenzyTurn(ready);
                    settings.FrenzyProfiles = frenzyProfiles.Keys.ToArray();
                    SaveSettings();
                    dialog.Close();
                    if (settingsPage == "额度监测") QueueSettingsRender();
                    await RefreshQuotasAsync(unsyncedOnly: false, frenzyOnly: true);
                }
                catch (OperationCanceledException) when (exiting) { }
                catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
                { Error(L.F("暂时无法读取当前 Codex 任务。", "Could not read the current Codex task.")); }
                finally { start.IsEnabled = true; }
            };
            actions.Children.Add(cancel); actions.Children.Add(start); root.Children.Add(actions);
        }
        dialog.Show();
    }

    private static Border FrenzyWarning(string message) => new()
    {
        BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(CodexStatusViewModel.ErrorColor)),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 4, 10, 4),
        Margin = new Thickness(0, 5, 0, 8), Child = DialogLayout.Text(message, 12)
    };

    private void BuildFrenzyOptions(Panel body)
    {
        var card = SettingsControls.Section(body, L.F("全局重置与狂暴模式", "Global resets and frenzy"), "zap",
            L.F("监视公开活动预告和各账号的实际到账，不会自动使用重置卡。", "Watch public announcements and each account's actual delivery. Banked resets are never redeemed automatically."));
        var source = new TextBlock { FontSize = 11, Margin = new Thickness(0, 2, 0, 6) };
        source.Inlines.Add(ResetStatusViewModel.SourceLink()); card.Children.Add(source);
        card.Children.Add(SettingsControls.Action(frenzy is null ? L.F("设置狂暴模式", "Configure frenzy") : L.F("查看或停止狂暴模式", "View or stop frenzy"), "zap", ShowFrenzyOptions));
        SettingsControls.Toggle(card, L.F("全部到账后关闭狂暴模式", "Turn frenzy off after all accounts reset"), "power",
            settings.FrenzyStopOnReset, on => { settings.FrenzyStopOnReset = on; SaveSettings(); });
        SettingsControls.Toggle(card, L.F("全部到账后暂停任务", "Pause work after all accounts reset"), "activity",
            settings.FrenzyPauseOnReset, on => { settings.FrenzyPauseOnReset = on; SaveSettings(); },
            L.F("若无法直接暂停桌面会话和目标，则正常退出 Codex 桌面端。不强制关闭命令行会话。", "If desktop chats and goals cannot be paused directly, quit the Codex desktop app normally. CLI sessions are not force-closed."));
        SettingsControls.Toggle(card, L.F("重置与狂暴提醒：弹窗和声音", "Reset and frenzy alerts: pop-up and sound"), "bell",
            settings.PromotionalPopups, on => { settings.PromotionalPopups = on; SaveSettings(); },
            L.F("关闭时只显示右下角通知。", "When off, show only the bottom-right notification."));
    }
}
