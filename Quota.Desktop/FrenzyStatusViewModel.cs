namespace Quota.Desktop;

public sealed class FrenzyStatusViewModel : Observable
{
    public string Tooltip { get; private set; } = "";
    public bool Visible => Tooltip.Length != 0;

    internal void Update(string mode)
    {
        var tooltip = mode.Length == 0 ? "" : L.F("狂暴模式：{0}", "Frenzy: {0}", mode);
        if (Tooltip == tooltip) return;
        Tooltip = tooltip;
        Raise("");
    }
}
