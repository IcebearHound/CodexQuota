using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Quota.Core;

namespace Quota.Desktop;

public partial class MainWindow
{
    // Coalesce adapter events and read the Windows proxy configuration locally. No connectivity probe is sent.
    private readonly DispatcherTimer connectionTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int networkChanged;
    private bool connectionRetryPending;
    private WindowsProxySettings? lastProxySettings;

    private void StartMonitoringQuotaConnection()
    {
        if (connectionTimer.IsEnabled) return;
        lastProxySettings = WindowsProxySettings.Read();
        NetworkChange.NetworkAddressChanged += NetworkSettingsChanged;
        NetworkChange.NetworkAvailabilityChanged += NetworkSettingsChanged;
        connectionTimer.Tick += CheckQuotaConnection;
        connectionTimer.Start();
    }

    private void StopMonitoringQuotaConnection()
    {
        if (!connectionTimer.IsEnabled) return;
        connectionTimer.Stop();
        connectionTimer.Tick -= CheckQuotaConnection;
        NetworkChange.NetworkAddressChanged -= NetworkSettingsChanged;
        NetworkChange.NetworkAvailabilityChanged -= NetworkSettingsChanged;
    }

    private void NetworkSettingsChanged(object? sender, EventArgs args) => Interlocked.Exchange(ref networkChanged, 1);
    private async void CheckQuotaConnection(object? sender, EventArgs args) => await ObserveQuotaConnectionAsync(WindowsProxySettings.Read());

    private async Task ObserveQuotaConnectionAsync(WindowsProxySettings? proxySettings)
    {
        if (Interlocked.Exchange(ref networkChanged, 0) != 0) connectionRetryPending = true;
        if (proxySettings is not null)
        {
            if (lastProxySettings is not null && lastProxySettings != proxySettings) connectionRetryPending = true;
            lastProxySettings = proxySettings;
        }
        // Keep the change pending if a refresh or a credential switch is still using the old connection.
        if (!connectionRetryPending || exiting || switching || refreshing || accountRefreshes.Count > 0 || appUpdateState.Phase == "installing") return;
        connectionRetryPending = false;
        if (accounts.Any(account => account.ApiRetryAt is not null)) _ = RefreshApiAccountsAsync(retryThrough: DateTimeOffset.MaxValue);
        await RefreshQuotasAsync(unsyncedOnly: true);
    }
}
