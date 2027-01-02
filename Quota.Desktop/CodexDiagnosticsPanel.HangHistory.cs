using System;
using System.Diagnostics.Eventing.Reader;
using System.Security;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;

namespace Quota.Desktop;

internal sealed partial class CodexDiagnosticsPanel
{
    private readonly TextBlock hangHistory = Copy("", 13, true);
    private bool readingHistory;

    private async void RefreshHangHistory()
    {
        if (closed || readingHistory) return;
        readingHistory = true;
        var last = await Task.Run(LastCodexHang);
        readingHistory = false;
        if (closed) return;
        hangHistory.Visibility = last is null ? Visibility.Collapsed : Visibility.Visible;
        hangHistory.Margin = new Thickness(46, 0, 0, 8);
        if (last is { } time)
            hangHistory.Text = L.F("上次未响应：{0:MM-dd HH:mm:ss}（Windows 事件 1002）",
                "Last hang: {0:MMM d, HH:mm:ss} (Windows event 1002)", time);
    }

    // Historical evidence is separate from the live status: a past hang is
    // neither an active freeze nor grounds for a profile repair prompt.
    internal static DateTime? LastCodexHang()
    {
        const string query = "*[System[Provider[@Name='Application Hang'] and EventID=1002 and " +
            "TimeCreated[timediff(@SystemTime) <= 86400000]] and EventData[Data[@Name='AppName']='ChatGPT.exe']]";
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, query) { ReverseDirection = true });
            while (reader.ReadEvent() is { } record)
            {
                using (record)
                {
                    var xml = XElement.Parse(record.ToXml());
                    var ns = xml.Name.Namespace;
                    if (xml.Element(ns + "EventData") is not { } data) continue;
                    foreach (var field in data.Elements(ns + "Data"))
                        if ((string?)field.Attribute("Name") == "PackageFullName" && IsCodexPackage(field.Value))
                            return record.TimeCreated;
                }
            }
        }
        catch (Exception error) when (error is EventLogException or UnauthorizedAccessException or SecurityException or System.Xml.XmlException) { }
        return null;
    }

    internal static bool IsCodexPackage(string name) => name.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)
        && name.EndsWith("__2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase);
}
