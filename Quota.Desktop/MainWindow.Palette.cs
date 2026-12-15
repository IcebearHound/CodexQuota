using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace Quota.Desktop;

public partial class MainWindow
{
    private string ActivePalette => settings.HeartTheme ? ThemeService.Heart.Key : settings.Palette;

    internal bool HeartTheme
    {
        get => settings.HeartTheme;
        set
        {
            settings.HeartTheme = value;
            CommitSettings();
            QueueSettingsRender();
        }
    }

    private void BuildPaletteSettings(Panel parent)
    {
        parent.Children.Add(SettingsControls.Heading("调色板", "palette"));
        ThemeService.PalettePreset[] presets = HeartTheme ? [.. ThemeService.Palettes, ThemeService.Heart] : ThemeService.Palettes;
        var choices = new UniformGrid { Columns = presets.Length, Margin = new Thickness(0, 0, -6, 0) };
        choices.SizeChanged += (_, args) =>
        {
            if (args.WidthChanged) choices.Columns = args.NewSize.Width < 76 * presets.Length ? 3 : presets.Length;
        };
        foreach (var preset in presets)
        {
            var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var preview = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 6) };
            foreach (var color in new[] { preset.LightBackground, preset.LightAccent, preset.DarkSurface })
            {
                var chip = new Border
                {
                    Width = 12, Height = 12, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
                    Margin = new Thickness(1, 0, 1, 0), Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color))
                };
                chip.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
                preview.Children.Add(chip);
            }
            content.Children.Add(preview);
            var caption = new TextBlock { Text = L.T(preset.Name), FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
            caption.SetBinding(TextBlock.ForegroundProperty, new Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(RadioButton), 1) });
            content.Children.Add(caption);
            var choice = new RadioButton { Content = content, Tag = preset.Key, IsChecked = ActivePalette == preset.Key, GroupName = "palette-presets", Style = (Style)FindResource("IntervalChoice"), Margin = new Thickness(0, 0, 6, 4) };
            AutomationProperties.SetName(choice, L.T(preset.Name));
            choice.Checked += (_, _) =>
            {
                if (preset == ThemeService.Heart) return;
                var leavingHeart = settings.HeartTheme;
                settings.HeartTheme = false;
                settings.Palette = preset.Key;
                if (preset.Key == "monochrome") settings.Theme = "system";
                CommitSettings();
                if (leavingHeart || preset.Key == "monochrome") QueueSettingsRender();
            };
            choices.Children.Add(choice);
        }
        parent.Children.Add(choices);
        SettingsControls.Divider(parent);
        SettingChoices(parent, "面板材质", "layers", ["纯色面板", "液态玻璃"], ["solid", "glass"], ["layout-grid", "layers"], settings.Material,
            value => settings.Material = value,
            L.F("液态玻璃以原生模糊和中性雾面柔化背景。", "Liquid glass softens the background with native blur and a neutral frost."), grouped: true);

    }
}
