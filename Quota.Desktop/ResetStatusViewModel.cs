using System;
using System.Diagnostics;
using System.Windows.Documents;
using Quota.Core;

namespace Quota.Desktop;

public sealed class ResetStatusViewModel : Observable
{
    public bool Visible { get; private set; }
    public string Label { get; private set; } = "";
    public string ToolbarLabel => Current?.Kind == PromotionalResetKind.Global ? L.F("全局重置", "Global reset") : Label;
    public string Tooltip { get; private set; } = "";
    public string AnnouncementTooltip => Visible ? Tooltip : "";
    public string? UpcomingGlobalReset { get; private set; }
    internal DateTimeOffset? UpcomingGlobalResetAt { get; private set; }
    internal PromotionalReset? Current { get; private set; }

    internal bool Update(PromotionalReset? reset, DateTimeOffset? now = null)
    {
        var visible = reset is not null;
        var label = reset is { Kind: PromotionalResetKind.Global } global
            ? global.ExpectedAt is { } time ? L.F("全局 {0:M/d HH:mm}", "Global {0:M/d HH:mm}", time.ToLocalTime())
                : L.F("全局重置", "Global reset")
            : visible ? L.F("重置卡预告", "Banked reset") : "";
        var tooltip = reset is not null ? TitleOf(reset) + "\n" + Describe(reset) + "\n" + SourceName : L.T("通知中心");
        var upcomingAt = reset is { Kind: PromotionalResetKind.Global, ExpectedAt: { } target } && target > (now ?? DateTimeOffset.UtcNow)
            ? (DateTimeOffset?)target : null;
        var upcoming = reset is not { Kind: PromotionalResetKind.Global } ? null
            : reset.ExpectedAt is not { } expected ? L.F("全局重置预告 · 时间未定", "Global reset · Time not announced")
            : upcomingAt is not null ? L.F("全局重置 · 预计 {0:MM-dd HH:mm}", "Global reset · Expected {0:MMM d HH:mm}", expected.ToLocalTime())
            : null;
        if ((visible, label, tooltip, reset, upcoming) == (Visible, Label, Tooltip, Current, UpcomingGlobalReset)) return false;
        (Visible, Label, Tooltip, UpcomingGlobalReset) = (visible, label, tooltip, upcoming);
        UpcomingGlobalResetAt = upcomingAt;
        Current = reset;
        Raise("");
        return true;
    }

    internal static string TitleOf(PromotionalReset evt) => evt.Kind == PromotionalResetKind.Global
        ? L.F("Codex 全局重置预告", "Codex global reset announcement")
        : L.F("Codex 重置卡（Banked Reset）", "Codex banked reset");

    internal static string IconOf(PromotionalReset evt) => evt.Kind == PromotionalResetKind.Global ? "globe" : "ticket";

    internal static string Describe(PromotionalReset evt)
    {
        var time = evt.ExpectedAt is { } target ? L.F("当地时间预计 {0:M/d HH:mm}（UTC{0:zzz}）。",
            "Expected at {0:M/d HH:mm} local (UTC{0:zzz}).", target.ToLocalTime()) : L.F("未公布具体时间。", "No specific time was announced.");
        if (evt.Kind == PromotionalResetKind.Global)
            return time + " " + L.F("各账号可能分批到账。", "Accounts may receive the reset at different times.");
        return (evt.BankedAvailable ? L.F("已观察到重置卡发放。", "A banked grant was observed.") : time) + " " +
            L.F("不会自动恢复额度，请在 Codex 使用量设置查看。", "It does not refill quota automatically. Check Codex usage settings.");
    }

    internal static string SourceName => L.F("数据：codex-reset.com", "Data: codex-reset.com");
    internal static Hyperlink SourceLink()
    {
        var link = new Hyperlink(new Run(SourceName)) { NavigateUri = new Uri(PromotionalResetFeed.Source) };
        link.SetResourceReference(TextElement.ForegroundProperty, "Accent");
        link.RequestNavigate += (_, args) =>
        {
            args.Handled = true;
            OpenSource();
        };
        return link;
    }
    internal static void OpenSource()
    {
        try { Process.Start(new ProcessStartInfo(PromotionalResetFeed.Source) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
