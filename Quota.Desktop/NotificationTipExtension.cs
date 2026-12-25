using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Markup;

namespace Quota.Desktop;

// Keep counts off the small glyphs. Each shortcut retains its own action and context.
public sealed class NotificationTipExtension : MarkupExtension, IMultiValueConverter
{
    public bool Frenzy { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var window = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Window), 1);
        var tip = new MultiBinding { Converter = this, Mode = BindingMode.OneWay };
        tip.Bindings.Add(new Binding { Path = new PropertyPath(AutomationProperties.NameProperty), RelativeSource = RelativeSource.Self });
        tip.Bindings.Add(new Binding("Inbox.UnreadCount") { RelativeSource = window });
        tip.Bindings.Add(new Binding("Inbox.Badge") { RelativeSource = window });
        tip.Bindings.Add(new Binding(Frenzy ? "FrenzyStatus.Tooltip" : "ResetStatus.AnnouncementTooltip") { RelativeSource = window });
        return tip.ProvideValue(serviceProvider);
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [string name, int count, NotificationBadge badge, string context]) return DependencyProperty.UnsetValue;
        var title = Frenzy ? context : name;
        if (count > 0)
        {
            title += L.F(" · {0} 条未读", " · {0} unread", count);
            if (badge == NotificationBadge.Important) title += L.F("（含重要通知）", " (includes important alerts)");
        }
        return Frenzy || context.Length == 0 ? title : title + "\n" + context;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
