using System.Net;
using System.Net.Sockets;
using Android.Content;
using Android.Net;
using Android.Net.Wifi;
using Wifi.Core;
using Network = Android.Net.Network;
using ParcelFileDescriptor = Android.OS.ParcelFileDescriptor;
using ProtocolType = System.Net.Sockets.ProtocolType;
using SocketType = System.Net.Sockets.SocketType;

namespace Wifi.AndroidNative;

/// <summary>Creates one callback for the host's active lifetime. The OS owns suggestion selection.</summary>
public sealed class AndroidWifi : IWifiPlatform
{
    private readonly ConnectivityManager connectivity;
    private readonly WifiManager wifi;
    private readonly Callback callback;
    private readonly object gate = new();
    private readonly Dictionary<long, (Network Network, WifiIdentity? Identity, InternetState Internet)> links = [];

    public event Action? Changed;

    public AndroidWifi(Context context)
    {
        var app = context.ApplicationContext ?? context;
        connectivity = (ConnectivityManager?)app.GetSystemService(Context.ConnectivityService) ??
            throw new InvalidOperationException("ConnectivityManager");
        wifi = (WifiManager?)app.GetSystemService(Context.WifiService) ?? throw new InvalidOperationException("WifiManager");
        callback = new(this);
        using var builder = new NetworkRequest.Builder();
        using var request = builder.AddTransportType(TransportType.Wifi)!.Build()!;
        try { connectivity.RegisterNetworkCallback(request, callback); }
        catch (Java.Lang.SecurityException ex) { callback.Dispose(); throw new UnauthorizedAccessException("Wi-Fi", ex); }
    }

    public ValueTask<WifiSnapshot> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            return ValueTask.FromResult(links.Count switch
            {
                0 => new WifiSnapshot(LinkState.Disconnected, OtherInternet: DefaultNetworkOnline()),
                1 when links.Values.Single().Identity is { } identity => new WifiSnapshot(LinkState.Connected, identity),
                1 => new WifiSnapshot(LinkState.Unavailable),
                _ => new WifiSnapshot(LinkState.Ambiguous)
            });
        }
    }

    public InternetState ReportedInternet(WifiIdentity expected)
    {
        lock (gate)
            return links.Values.SingleOrDefault(value => value.Identity == expected).Internet;
    }

    public ValueTask<IReadOnlyList<VisibleAccessPoint>> CachedAccessPointsAsync(CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<VisibleAccessPoint>>([]);

    public ValueTask<bool> JoinAsync(WifiIdentity target, string passphrase, CancellationToken ct) =>
        ValueTask.FromResult(false);

    /// <summary>Call from an explicit foreground user action. Zero indicates that Android accepted the suggestion.</summary>
    public int SuggestAuthorizedNetwork(string ssid, string bssid, string passphrase, bool hasPortal)
    {
        if (!NetworkValidation.IsWpa2Passphrase(passphrase))
            throw new ArgumentException("WPA2 passphrase is invalid.");
        _ = WifiIdentity.EncodeSsid(ssid);
        var normalized = NetworkValidation.NormalizeBssid(bssid) ?? throw new ArgumentException("BSSID is required.");
        var formatted = string.Join(":", Enumerable.Range(0, 6).Select(i => normalized.Substring(i * 2, 2)));
        using var mac = MacAddress.FromString(formatted)!;
        using var builder = new WifiNetworkSuggestion.Builder();
        builder.SetSsid(ssid);
        builder.SetBssid(mac);
        builder.SetWpa2Passphrase(passphrase);
        builder.SetIsAppInteractionRequired(hasPortal);
        using var suggestion = builder.Build()!;
        return (int)wifi.AddNetworkSuggestions([suggestion]);
    }

    public int RemoveAuthorizedSuggestions() => (int)wifi.RemoveNetworkSuggestions([]);

    public HttpClient OpenHttp(WifiIdentity network, bool cookies)
    {
        Network native;
        lock (gate)
        {
            if (!long.TryParse(network.InterfaceId, out var handle) ||
                !links.TryGetValue(handle, out var link) || link.Identity != network)
                throw new IOException("Wi-Fi association changed.");
            native = link.Network;
        }
        return new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = cookies, MaxResponseHeadersLength = 32,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            ConnectCallback = (context, ct) => ConnectAsync(native, context.DnsEndPoint, ct)
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private bool DefaultNetworkOnline()
    {
        var active = connectivity.ActiveNetwork;
        using var capabilities = active is null ? null : connectivity.GetNetworkCapabilities(active);
        return capabilities?.HasCapability(NetCapability.Validated) == true;
    }

    private static async ValueTask<Stream> ConnectAsync(Network network, DnsEndPoint target, CancellationToken ct)
    {
        Java.Net.InetAddress[] addresses;
        try { addresses = await Task.Run(() => network.GetAllByName(target.Host), ct).WaitAsync(ct) ?? []; }
        catch (Java.IO.IOException) { throw new IOException("Android network DNS failed."); }
        foreach (var candidate in addresses)
        {
            var address = candidate;
            if (!IPAddress.TryParse(address.HostAddress, out var ip)) continue;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(1.7));
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                // Android binds the underlying socket. This descriptor is a duplicate owned by the platform wrapper.
                using (var descriptor = ParcelFileDescriptor.FromFd(socket.Handle.ToInt32()) ??
                    throw new IOException("Unable to duplicate the Android Wi-Fi socket."))
                    network.BindSocket(descriptor.FileDescriptor!);
                await socket.ConnectAsync(new IPEndPoint(ip, target.Port), attempt.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or Java.IO.IOException) { socket.Dispose(); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new IOException("Android Wi-Fi route is unavailable.");
    }

    private void Update(Network network, NetworkCapabilities capabilities)
    {
        var internet = capabilities.HasCapability(NetCapability.Validated) ? InternetState.Online :
            capabilities.HasCapability(NetCapability.CaptivePortal) ? InternetState.Captive : InternetState.Unverified;
        var identity = capabilities.TransportInfo is WifiInfo info ? GetIdentity(network, info) : null;
        lock (gate) links[network.NetworkHandle] = (network, identity, internet);
        Changed?.Invoke();
    }

    private static WifiIdentity? GetIdentity(Network network, WifiInfo info)
    {
        var ssid = info.SSID;
        if (ssid is null or "<unknown ssid>") return null;
        try
        {
            var hex = ssid.Length >= 2 && ssid[0] == '"' && ssid[^1] == '"' ?
                WifiIdentity.EncodeSsid(ssid[1..^1]) : ssid.ToUpperInvariant();
            if (!NetworkValidation.IsSsid(hex)) return null;
            var bssid = NetworkValidation.NormalizeBssid(info.BSSID);
            if (bssid == "020000000000") bssid = null;
            return new(hex, bssid, network.NetworkHandle.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (ArgumentException) { return null; }
    }

    private void Lost(Network network)
    {
        lock (gate) links.Remove(network.NetworkHandle);
        Changed?.Invoke();
    }

    public void Dispose()
    {
        connectivity.UnregisterNetworkCallback(callback);
        callback.Dispose();
        lock (gate) links.Clear();
    }

    private sealed class Callback(AndroidWifi owner) : ConnectivityManager.NetworkCallback((int)NetworkCallbackFlags.IncludeLocationInfo)
    {
        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities) =>
            owner.Update(network, networkCapabilities);
        public override void OnLost(Network network) => owner.Lost(network);
    }
}
