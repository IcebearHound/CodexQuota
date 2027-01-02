using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace Quota.Desktop;

internal static class SettingsControls
{
    internal static Grid Label(string text, string icon, int size = 12)
        => Label(text, new AppIcon { Kind = icon, HorizontalAlignment = HorizontalAlignment.Left }, size);

    internal static Grid Label(string text, UIElement icon, int size = 12)
    {
        var label = new Grid();
        label.ColumnDefinitions.Add(new() { Width = new GridLength(25) });
        label.ColumnDefinitions.Add(new());
        label.Children.Add(icon);
        var title = new TextBlock { Text = L.T(text), FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        title.SetBinding(TextBlock.ForegroundProperty, new Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Control), 1) });
        Grid.SetColumn(title, 1); label.Children.Add(title);
        return label;
    }

    internal static Border Card(UIElement content, int padding = 16)
    {
        var card = new Border { Child = content, Padding = new Thickness(padding), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 10) };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        return card;
    }

    internal static StackPanel StackedLabel(string text, string icon, int size = 12, int iconSize = 16, int gap = 5)
    {
        var label = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        label.Children.Add(new AppIcon { Kind = icon, Width = iconSize, Height = iconSize, Margin = new Thickness(0, 0, 0, gap) });
        var caption = new TextBlock { Text = L.T(text), FontSize = size, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        caption.SetBinding(TextBlock.ForegroundProperty, new Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Control), 1) });
        label.Children.Add(caption);
        return label;
    }

    internal static StackPanel Section(Panel parent, string title, string icon, string description = "")
    {
        var content = new StackPanel();
        content.Children.Add(Heading(title, icon, description, size: 15));
        parent.Children.Add(Card(content));
        return content;
    }

    internal static Grid Heading(string title, string icon, string description = "", int size = 13)
    {
        var heading = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        heading.ColumnDefinitions.Add(new() { Width = new GridLength(26) });
        heading.ColumnDefinitions.Add(new());
        var glyph = new AppIcon { Kind = icon, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, size > 14 ? 3 : 1, 0, 0) };
        glyph.SetResourceReference(AppIcon.ForegroundProperty, "Accent"); heading.Children.Add(glyph);
        var details = new StackPanel();
        var name = DialogLayout.Text(title, size); name.FontWeight = FontWeights.SemiBold; name.Margin = new Thickness(0); details.Children.Add(name);
        if (description.Length > 0)
        {
            var text = DialogLayout.Text(description, 12, true); text.Margin = new Thickness(0, 4, 0, 0); details.Children.Add(text);
        }
        Grid.SetColumn(details, 1); heading.Children.Add(details);
        return heading;
    }

    internal static Button Action(string label, string icon, Action action, bool primary = false)
    {
        var button = new Button { Content = Label(label, icon), Margin = new Thickness(0, 0, 8, 8), HorizontalAlignment = HorizontalAlignment.Left };
        if (primary)
        {
            button.SetResourceReference(Control.BackgroundProperty, "SelectedFill");
            button.SetResourceReference(Control.BorderBrushProperty, "Accent");
        }
        AutomationProperties.SetName(button, L.T(label));
        button.Click += (_, _) => action();
        return button;
    }

    internal static void Divider(Panel parent)
    {
        var line = new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6) };
        line.SetResourceReference(Border.BackgroundProperty, "BorderBrush");
        parent.Children.Add(line);
    }

    internal static UniformGrid Choices(Panel parent, string label, string[] labels, string[] values, string[] icons, string selected, Action<string> change, bool compact = false)
    {
        var grid = new UniformGrid { Columns = labels.Length, Margin = new Thickness(0, 0, -6, 0) };
        for (var index = 0; index < labels.Length; index++)
        {
            var value = values[index];
            var radio = new RadioButton { Content = compact ? L.T(labels[index]) : StackedLabel(labels[index], icons[index]), IsChecked = selected == value,
                GroupName = label, Style = (Style)Application.Current.FindResource("IntervalChoice"), Margin = new Thickness(0, 0, 6, 6), VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(radio, L.T(labels[index]));
            radio.Checked += (_, _) => change(value); grid.Children.Add(radio);
        }
        parent.Children.Add(grid);
        return grid;
    }

    internal static CheckBox CreateToggle(string label, string icon, bool value, string description = "")
    {
        var content = Label(label, icon, 13);
        if (description.Length > 0)
        {
            content.RowDefinitions.Add(new()); content.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var hint = DialogLayout.Text(description, 12, true);
            hint.Margin = new Thickness(0, 4, 0, 0);
            Grid.SetRow(hint, 1); Grid.SetColumn(hint, 1); content.Children.Add(hint);
        }
        var toggle = new CheckBox { Content = content, IsChecked = value, Style = (Style)Application.Current.FindResource("SettingsToggle") };
        AutomationProperties.SetName(toggle, L.T(label));
        if (description.Length > 0) AutomationProperties.SetHelpText(toggle, L.T(description));
        return toggle;
    }

    internal static CheckBox Toggle(Panel parent, string label, string icon, bool value, Action<bool> change, string description = "")
    {
        var toggle = CreateToggle(label, icon, value, description);
        toggle.Checked += (_, _) => change(true);
        toggle.Unchecked += (_, _) => change(false);
        parent.Children.Add(toggle);
        return toggle;
    }

    internal static void RevealWhenChecked(FrameworkElement detail, ToggleButton toggle)
    {
        detail.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(toggle.IsChecked)) { Source = toggle, Converter = new BoolVisibility() });
        detail.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(toggle.IsChecked)) { Source = toggle });
    }

    internal static Grid Input(Panel parent, string label, string icon, string value, Func<string, bool> update, string hint, string invalidHint)
    {
        var row = new Grid { Margin = new Thickness(0, 4, 0, 8) };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var input = new TextBox { Text = value, FontSize = 13, Width = 86, Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var title = new Label { Content = Label(label, icon, 13), Target = input, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(Control.ForegroundProperty, "Text");
        AutomationProperties.SetLabeledBy(input, title);
        AutomationProperties.SetName(input, L.T(label));
        var feedback = DialogLayout.Text(hint, 12, true); feedback.Margin = new Thickness(25, 4, 0, 0);
        input.TextChanged += (_, _) =>
        {
            var valid = update(input.Text.Trim());
            feedback.Text = valid ? hint : invalidHint;
            input.SetResourceReference(Control.BorderBrushProperty, valid ? "BorderBrush" : "Error");
            feedback.SetResourceReference(TextBlock.ForegroundProperty, valid ? "Muted" : "Error");
            AutomationProperties.SetHelpText(input, feedback.Text);
        };
        AutomationProperties.SetHelpText(input, hint);
        Grid.SetColumn(input, 1); Grid.SetRow(feedback, 1); Grid.SetColumnSpan(feedback, 2);
        row.Children.Add(title); row.Children.Add(input); row.Children.Add(feedback); parent.Children.Add(row);
        return row;
    }

    internal static Button ConnectionCard(string icon, string title, string description, Action connect, bool enabled = true)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new() { Width = new GridLength(38) }); row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() { Width = new GridLength(20) });
        var badge = new Border { Child = new AppIcon { Kind = icon }, Width = 30, Height = 30, CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Left };
        badge.SetResourceReference(Border.BackgroundProperty, "SelectedFill");
        row.Children.Add(badge);
        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var heading = DialogLayout.Text(title, 13); heading.Margin = new Thickness(0, 0, 0, 3); heading.FontWeight = FontWeights.SemiBold;
        var hint = DialogLayout.Text(description, 12, true); hint.Margin = new Thickness(0);
        copy.Children.Add(heading); copy.Children.Add(hint); Grid.SetColumn(copy, 1); row.Children.Add(copy);
        var arrow = new AppIcon { Kind = "chevron-right" }; arrow.SetResourceReference(AppIcon.ForegroundProperty, "Muted");
        Grid.SetColumn(arrow, 2); row.Children.Add(arrow);
        var action = new Button { Content = row, Style = (Style)Application.Current.FindResource("GuideAction"), IsEnabled = enabled };
        AutomationProperties.SetName(action, title);
        AutomationProperties.SetHelpText(action, description);
        action.Click += (_, _) => connect();
        return action;
    }
}
