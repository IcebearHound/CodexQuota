namespace Quota.Core;

// Device-independent pixels. The gutters leave room for a scrollbar outside the grid.
public static class CompactLayout
{
    public const double Cell = 164;
    public const double Gutters = 32;
    public const double DefaultGridWidth = 2 * Cell;
    public const double DefaultWidth = DefaultGridWidth + Gutters;

    public static double SnapWidth(double width) =>
        DefaultWidth + Cell * Math.Max(0, Math.Round((width - DefaultWidth) / Cell));
}
