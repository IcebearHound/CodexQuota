using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Quota.Core;

namespace Quota.Desktop;

internal sealed partial class CodexDiagnosticsPanel
{
    private async Task RefreshIpv6Async(CodexScanReport scan, CodexIpv6ProxyIssue issue)
    {
        if (busy || demo || report != scan || issue.Adapter is not { } adapter) return;
        if (!DialogLayout.Confirm(Window.GetWindow(this), L.F("刷新 DHCPv6 租约？", "Refresh the DHCPv6 lease?"),
            L.F("网卡：{0}\nWindows 将先释放再续租这块网卡的 IPv6 地址。现有连接可能短暂中断，也可能需要管理员授权。",
                "Adapter: {0}\nWindows will release and renew its DHCPv6 lease. Active connections may briefly drop, and administrator approval may be required.", adapter.Name),
            L.F("释放并续租", "Release and renew"))) return;

        await WorkAsync(L.F("正在刷新 DHCPv6 租约…", "Refreshing the DHCPv6 lease…"), async token =>
        {
            var attempt = await workflow.RefreshIpv6Async(scan, issue, token);
            if (closed) return;
            switch (attempt.Outcome)
            {
                case Ipv6RefreshOutcome.Canceled:
                    FooterNote(L.F("已取消管理员授权，未刷新租约。", "Administrator approval was canceled. No lease was refreshed."), "Warning");
                    return;
                case Ipv6RefreshOutcome.Unavailable:
                    FooterNote(L.F("无法运行 Windows 的 IPv6 刷新。请检查管理员权限后重试。", "Windows could not refresh IPv6. Check administrator permissions and try again."), "Warning");
                    return;
                case Ipv6RefreshOutcome.Busy:
                    FooterNote(L.F("另一项 IPv6 刷新正在进行。请稍后重新扫描。", "Another IPv6 refresh is running. Scan again when it finishes."), "Warning");
                    return;
            }
            FooterNote(L.F("正在复查 IPv6 地址和代理连通性…", "Rechecking the IPv6 address and proxy connectivity…"));
            var updated = await workflow.ScanAsync(scan.Preferences, scan.Home, scan.Local?.Selected?.Path, false, null, token);
            if (closed) return;
            Present(updated, animate: true);
            if (attempt.Ipv6Lines is { Count: > 0 } lines)
            {
                var details = new Expander { Header = L.F("查看 ipconfig 的 IPv6 输出", "View IPv6 output from ipconfig"),
                    Margin = new Thickness(4, 6, 4, 10), Content = Copy(string.Join(System.Environment.NewLine, lines), 11, true) };
                details.SetResourceReference(Control.ForegroundProperty, "Text");
                results.Children.Insert(1, details);
            }
            var connectionRestored = issue.Endpoints.All(host => updated.Network.Any(check => check.Host == host && check.Code == CodexDiagnosticCode.Ok));
            if (attempt.Outcome == Ipv6RefreshOutcome.ScanChanged)
                FooterNote(L.F("代理或网卡状态已变化。已更新扫描结果，没有释放租约。", "The proxy or adapter changed. The scan was updated without releasing a lease."));
            else if (attempt.HasAddress == true && connectionRestored)
                FooterNote(L.F("网卡已有 IPv6 地址，受影响的代理连接已通过复查。", "The adapter has IPv6 and the affected proxy connections passed the rescan."), "DataTeal");
            else if (attempt.Outcome == Ipv6RefreshOutcome.RenewFailed)
                FooterNote(L.F("DHCPv6 续租失败。请检查路由器或 DHCPv6 服务，再尝试续租。", "DHCPv6 renewal failed. Check the router or DHCPv6 service before retrying."), "Warning");
            else if (attempt.HasAddress != true)
                FooterNote(L.F("刷新后仍未确认可用 IPv6 地址。请检查路由器是否分配 IPv6。", "A usable IPv6 address was not confirmed. Check whether the router assigns IPv6 addresses."), "Warning");
            else
                FooterNote(L.F("网卡已有 IPv6 地址，但代理仍未通过检查。请查看扫描结果。", "The adapter has IPv6, but the proxy still fails. Review the scan results."), "Warning");
        });
    }
}
