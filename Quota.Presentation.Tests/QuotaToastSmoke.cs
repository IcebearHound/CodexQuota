using System.Xml.Linq;
using Quota.Desktop;

internal static class QuotaToastSmoke
{
    internal static void CheckPayload()
    {
        const string title = "API 赠送额度即将到期";
        const string detail = "团队 A & B <测试>：下一笔额度 3 天内到期。";
        var logo = new Uri("file:///C:/Local%20AppData/CodexQuota/brand.png");
        var payload = XElement.Parse(QuotaToast.BuildPayload(title, detail, logo, "codexquota-notifications").ToString());
        var binding = payload.Element("visual")?.Element("binding");
        var image = binding?.Element("image");
        if (payload.Name != "toast" || (string?)payload.Attribute("activationType") != "protocol"
            || (string?)payload.Attribute("launch") != "codexquota-notifications:"
            || (string?)binding?.Attribute("template") != "ToastGeneric"
            || (string?)image?.Attribute("placement") != "appLogoOverride" || (string?)image.Attribute("src") != logo.AbsoluteUri
            || !binding!.Elements("text").Select(text => text.Value).SequenceEqual([title, detail]))
            throw new InvalidOperationException("The Windows toast must show the local brand, event title and unmodified message.");
    }
}
