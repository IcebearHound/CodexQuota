using System;
using System.Diagnostics;
using System.Windows.Documents;
using Quota.Core;

namespace Quota.Desktop;

public sealed class ResetStatusViewModel : Observable
{
    public bool Visible { get; private set; }
    public string Label { get; private set; } = "";
    public string Tooltip { get; private set; } = "";

    internal void Update(PromotionalReset? reset, string mode, PromotionalReset? watching)
    {
        var evt = watching ?? reset;
        var visible = evt is not null || mode.Length != 0;
        var label = evt is { Kind: PromotionalResetKind.Global } global
            ? global.ExpectedAt is { } time ? L.F("全局 {0:M/d HH:mm}", "Global {0:M/d HH:mm}", time.ToLocalTime())
                : L.F("全局重置", "Global reset")
            : evt is not null ? L.F("重置卡", "Banked") : L.F("狂暴模式", "Frenzy");
        var tooltip = evt is not null ? TitleOf(evt) + "\n" + Describe(evt) + "\n" + SourceName : label;
        if (mode.Length != 0) tooltip += "\n" + L.F("狂暴模式：{0}", "Frenzy: {0}", mode);
        if ((visible, label, tooltip) == (Visible, Label, Tooltip)) return;
        (Visible, Label, Tooltip) = (visible, label, tooltip);
        Raise("");
    }

    internal static string TitleOf(PromotionalReset evt) => evt.Kind == PromotionalResetKind.Global
        ? L.F("Codex 全局重置预告", "Codex global reset announcement")
        : L.F("Codex 重置卡（Banked Reset）", "Codex banked reset");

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
            try { Process.Start(new ProcessStartInfo(PromotionalResetFeed.Source) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { }
        };
        return link;
    }
}
