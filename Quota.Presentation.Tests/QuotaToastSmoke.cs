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
        var id = Guid.NewGuid();
        var payload = XElement.Parse(QuotaToast.BuildPayload(title, detail, icon, "codexquota-notifications", id).ToString());
        var binding = payload.Element("visual")?.Element("binding");
        var image = binding?.Element("image");
        if (payload.Name != "toast" || (string?)payload.Attribute("activationType") != "protocol"
            || (string?)payload.Attribute("launch") != "codexquota-notifications:" + id.ToString("N")
            || (string?)binding?.Attribute("template") != "ToastGeneric"
            || (string?)image?.Attribute("placement") != "appLogoOverride" || (string?)image.Attribute("src") != icon.AbsoluteUri
            || !binding!.Elements("text").Select(text => text.Value).SequenceEqual([title, detail]))
            throw new InvalidOperationException("The Windows toast must use the event icon, title and unmodified message.");
        var uri = "codexquota-notifications-test:" + id.ToString("N");
        if (!QuotaToast.TryReadArguments([QuotaToast.OpenArgument, "--data-dir", "fixture", "--notification-uri", uri], out var profile, out var parsed)
            || profile != "fixture" || !QuotaToast.TryReadId(parsed, ".test", out var received) || received != id ||
            QuotaToast.TryReadId(parsed, "", out _) || QuotaToast.TryReadId(parsed + "/extras", ".test", out _) ||
            QuotaToast.TryReadArguments([QuotaToast.OpenArgument, "--notification-uri", uri, "--demo"], out _, out _)
            || !QuotaToast.TryReadId("codexquota-notifications-test:", ".test", out var legacy) || legacy != Guid.Empty)
            throw new InvalidOperationException("Only a matching, strictly formed notification activation can route to an entry; old toasts still open history.");

        var channel = "Local\\CodexQuota.ToastTest." + Guid.NewGuid().ToString("N");
        using var listener = new NotificationWake(channel);
        using (var sender = new NotificationWake(channel)) sender.Send(id);
        if (!listener.Signal.WaitOne(1000) || listener.Take() != id || listener.Take() is not null)
            throw new InvalidOperationException("The running instance must receive the clicked notification ID once.");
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
