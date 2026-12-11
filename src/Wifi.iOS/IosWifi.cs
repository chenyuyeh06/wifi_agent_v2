using CoreFoundation;
using Foundation;
using Network;
using NetworkExtension;
using UIKit;
using Wifi.Core;

namespace Wifi.IosNative;

public enum IosConfigurationResult { Accepted, DeniedOrUnavailable, RequiresForeground }

/// <summary>Path observation and user-initiated hotspot configuration for a normal iOS app.</summary>
public sealed class IosWifi : IDisposable
{
    private readonly NWPathMonitor monitor = new(NWInterfaceType.Wifi);
    private readonly DispatchQueue queue = new("IntelligentWifi.WifiPath");
    private volatile int pathState;
    private int disposed, configuring;

    public event Action? Changed;

    public IosWifi()
    {
        monitor.SnapshotHandler = path =>
        {
            var next = path.Status == Network.NWPathStatus.Satisfied ? 2 : 1;
            if (Volatile.Read(ref disposed) != 0) return;
            pathState = next;
            Changed?.Invoke();
        };
        monitor.SetQueue(queue);
        monitor.Start();
    }

    public async ValueTask<WifiSnapshot> ReadAsync(CancellationToken ct)
    {
        if (pathState == 1) return new(LinkState.Disconnected);
        var pending = new TaskCompletionSource<WifiIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        NEHotspotNetwork.FetchCurrent(network =>
        {
            try
            {
                var identity = network is null ? null : new WifiIdentity(WifiIdentity.EncodeSsid(network.Ssid),
                    NetworkValidation.NormalizeBssid(network.Bssid), "ios-wifi");
                pending.TrySetResult(identity);
            }
            catch (ArgumentException) { pending.TrySetResult(null); }
        });
        var result = await pending.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        return result is null ? new(LinkState.Unavailable) : new(LinkState.Connected, result);
    }

    /// <summary>Call following a foreground user gesture. A successful API reply is a configuration result.</summary>
    public async Task<IosConfigurationResult> ConfigureAuthorizedNetworkAsync(string ssid, string? passphrase,
        bool joinOnce, CancellationToken ct)
    {
        _ = WifiIdentity.EncodeSsid(ssid);
        if (passphrase is not null && !NetworkValidation.IsWpa2Passphrase(passphrase))
            throw new ArgumentException("WPA2 passphrase is invalid.");
        if (Interlocked.Exchange(ref configuring, 1) != 0) return IosConfigurationResult.DeniedOrUnavailable;
        var pending = new TaskCompletionSource<IosConfigurationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatchQueue.MainQueue.DispatchAsync(() =>
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref disposed) != 0 ||
                UIApplication.SharedApplication.ApplicationState != UIApplicationState.Active)
            {
                Interlocked.Exchange(ref configuring, 0);
                pending.TrySetResult(IosConfigurationResult.RequiresForeground);
                return;
            }
            var configuration = passphrase is null ? new NEHotspotConfiguration(ssid) :
                new NEHotspotConfiguration(ssid, passphrase, false, false);
            configuration.JoinOnce = joinOnce;
            NEHotspotConfigurationManager.SharedManager.ApplyConfiguration(configuration, error =>
            {
                configuration.Dispose();
                Interlocked.Exchange(ref configuring, 0);
                pending.TrySetResult(error is null || error.Code == (long)NEHotspotConfigurationError.AlreadyAssociated
                    ? IosConfigurationResult.Accepted : IosConfigurationResult.DeniedOrUnavailable);
            });
        });
        return await pending.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        monitor.Cancel();
        monitor.Dispose();
        queue.Dispose();
    }
}
