using System.IO;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using Quota.Desktop;

internal static class QuotaToastSmoke
{
    internal static void CheckPayload()
    {
        var scenarios = new (string Kind, bool Api, QuotaToastIcon Icon)[]
        {
            ("low", false, QuotaToastIcon.CodexLow), ("low", true, QuotaToastIcon.ApiLow),
            ("reset", true, QuotaToastIcon.ApiGranted), ("expiry", true, QuotaToastIcon.ApiExpiring),
            ("expiry", false, QuotaToastIcon.ResetCardExpiring), ("expired", false, QuotaToastIcon.ResetCardExpired)
        };
        foreach (var (kind, api, expected) in scenarios)
            if (MainWindow.DescribeQuotaNotification(kind, api).Icon != expected)
                throw new InvalidOperationException($"Unexpected content icon for quota alert {kind} (API: {api}).");

        const string title = "API 赠送额度即将到期";
        const string detail = "团队 A & B <测试>：下一笔额度 3 天内到期。";
        var icon = new Uri("file:///C:/Local%20AppData/CodexQuota/ApiExpiring.png");
        var payload = XElement.Parse(QuotaToast.BuildPayload(title, detail, icon, "codexquota-notifications").ToString());
        var binding = payload.Element("visual")?.Element("binding");
        var image = binding?.Element("image");
        if (payload.Name != "toast" || (string?)payload.Attribute("activationType") != "protocol"
            || (string?)payload.Attribute("launch") != "codexquota-notifications:"
            || (string?)binding?.Attribute("template") != "ToastGeneric"
            || (string?)image?.Attribute("placement") != "appLogoOverride" || (string?)image.Attribute("src") != icon.AbsoluteUri
            || !binding!.Elements("text").Select(text => text.Value).SequenceEqual([title, detail]))
            throw new InvalidOperationException("The Windows toast must use the event icon, title and unmodified message.");
    }

    internal static void CheckIconAssets()
    {
        var rendered = new List<byte[]>();
        foreach (var icon in Enum.GetValues<QuotaToastIcon>())
        {
            var png = QuotaToastIcons.Render(icon);
            using var stream = new MemoryStream(png);
            var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.Single();
            if (frame.PixelWidth != 144 || frame.PixelHeight != 144 || rendered.Any(previous => png.AsSpan().SequenceEqual(previous)))
                throw new InvalidOperationException($"The {icon} icon must be a distinct high-DPI PNG.");
            rendered.Add(png);
        }
    }
}
