using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Quota.Desktop;

public partial class HeartMenu : ContextMenu
{
    private readonly MainWindow main;
    private int index = -1;
    private static readonly (string Zh, string En)[] Wishes =
    [
        ("愿今天的代码一次跑通。", "May it run on the first try."),
        ("愿每一次等待都换来绿灯。", "May all your tests turn green."),
        ("额度会重置，你也可以休息。", "Time for a little reset, too."),
        ("愿半年后的你也读得懂这行注释。", "May future you love this code."),
        ("祝你今天，零冲突合并。", "May your merges be smooth.")
    ];

    internal HeartMenu(MainWindow main)
    {
        this.main = main;
        InitializeComponent();
    }

    private void MenuOpened(object sender, RoutedEventArgs e)
    {
        Width = L.IsEnglish ? 290 : 280;
        ThemeLabel.Text = main.HeartTheme ? L.F("恢复原配色", "Restore previous palette") : L.F("换上心动主题", "Use Heartbeat theme");
        DrawWish(sender, e);
    }

    private void ToggleTheme(object sender, RoutedEventArgs e) => main.HeartTheme = !main.HeartTheme;

    private void DrawWish(object sender, RoutedEventArgs e)
    {
        index = (index + 1) % Wishes.Length;
        Wish.Text = L.F(Wishes[index].Zh, Wishes[index].En);
        if (!SystemParameters.ClientAreaAnimation) return;
        var beat = new DoubleAnimation(1, 1.14, TimeSpan.FromMilliseconds(130)) { AutoReverse = true, RepeatBehavior = new RepeatBehavior(2), FillBehavior = FillBehavior.Stop };
        Mark.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, beat);
        Mark.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, beat);
    }
}
