using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Win32;
using Wifi.Core;
using LinkState = Wifi.Core.LinkState;
using static Wifi.Windows.NativeWlan;

namespace Wifi.Windows;

internal sealed class WindowsWifi : IWifiPlatform, IPositionSource
{
    private readonly object gate = new();
    private readonly Notify callback;
    private ClientHandle? client;
    private volatile bool suspended;

    public event Action? Changed;

    public WindowsWifi()
    {
        callback = OnWlanNotification;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        SystemEvents.PowerModeChanged += OnPowerChanged;
    }

    public async Task<PositionFix?> LocateAsync(CancellationToken ct)
    {
        try
        {
            var locator = new global::Windows.Devices.Geolocation.Geolocator();
            var position = await locator.GetGeopositionAsync(TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(3)).AsTask(ct);
            var coordinate = position.Coordinate;
            var point = coordinate.Point.Position;
            return new(point.Latitude, point.Longitude, coordinate.Accuracy, coordinate.Timestamp);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is UnauthorizedAccessException
            or COMException or InvalidOperationException or TimeoutException or OperationCanceledException)
        { return null; }
    }

    public ValueTask<WifiSnapshot> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (suspended) return ValueTask.FromResult(new WifiSnapshot(LinkState.Unavailable));
        lock (gate)
        {
            try
            {
                var handle = Open();
                var interfaces = Interfaces(handle);
                var connected = interfaces.Where(i => i.State == Connected).ToArray();
                if (connected.Length > 1) return ValueTask.FromResult(new WifiSnapshot(LinkState.Ambiguous));
                if (connected.Length == 0)
                {
                    if (interfaces.Any(i => i.State is not Disconnected and not 0))
                        return ValueTask.FromResult(new WifiSnapshot(LinkState.Ambiguous));
                    return ValueTask.FromResult(new WifiSnapshot(LinkState.Disconnected, OtherInternet: SystemHasInternet()));
                }
                var adapter = connected[0];
                var result = WlanQueryInterface(handle, adapter.Id, CurrentConnection, IntPtr.Zero,
                    out var size, out var buffer, IntPtr.Zero);
                if (result == InvalidState) return ValueTask.FromResult(new WifiSnapshot(LinkState.Ambiguous));
                Check(result);
                try
                {
                    if (size < Marshal.SizeOf<Connection>()) return ValueTask.FromResult(new WifiSnapshot(LinkState.Unavailable));
                    var connection = Marshal.PtrToStructure<Connection>(buffer);
                    var ssid = connection.Association.Ssid.Hex;
                    var bssid = Convert.ToHexString(connection.Association.Bssid);
                    if (ssid is null || connection.State != Connected)
                        return ValueTask.FromResult(new WifiSnapshot(LinkState.Ambiguous));
                    return ValueTask.FromResult(new WifiSnapshot(LinkState.Connected,
                        new WifiIdentity(ssid, NetworkValidation.IsBssid(bssid) ? bssid : null, adapter.Id.ToString("D"))));
                }
                finally { WlanFreeMemory(buffer); }
            }
            catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or COMException)
            {
                client?.Dispose();
                client = null;
                return ValueTask.FromResult(new WifiSnapshot(LinkState.Unavailable));
            }
        }
    }

    public ValueTask<IReadOnlyList<VisibleAccessPoint>> CachedAccessPointsAsync(CancellationToken ct)
    {
        lock (gate)
        {
            var handle = Open();
            var items = new List<VisibleAccessPoint>();
            foreach (var adapter in Interfaces(handle).Where(i => i.State == Disconnected))
            {
                ct.ThrowIfCancellationRequested();
                Check(WlanGetNetworkBssList(handle, adapter.Id, IntPtr.Zero, 3, false, IntPtr.Zero, out var buffer));
                try
                {
                    var totalBytes = Marshal.ReadInt32(buffer);
                    var count = Marshal.ReadInt32(buffer, 4);
                    var size = Marshal.SizeOf<BssEntry>();
                    if (totalBytes < 8 || count < 0 || count > (totalBytes - 8) / size)
                        throw new IOException("WLAN_BSS_LIST");
                    for (var index = 0; index < count; index++)
                    {
                        var entry = Marshal.PtrToStructure<BssEntry>(IntPtr.Add(buffer, 8 + index * size));
                        var bssid = Convert.ToHexString(entry.Bssid);
                        if (entry.BssType == Infrastructure && (entry.Capability & 0x10) != 0 &&
                            entry.Ssid.Hex is { } hex && NetworkValidation.IsBssid(bssid))
                            items.Add(new(new(hex, bssid, adapter.Id.ToString("D")), entry.Rssi));
                    }
                }
                finally { WlanFreeMemory(buffer); }
            }
            return ValueTask.FromResult<IReadOnlyList<VisibleAccessPoint>>(items);
        }
    }

    public async ValueTask<bool> JoinAsync(WifiIdentity target, string passphrase, CancellationToken ct)
    {
        if (!NetworkValidation.IsSsid(target.SsidHex) || !NetworkValidation.IsBssid(target.Bssid) ||
            !NetworkValidation.IsWpa2Passphrase(passphrase) || !Guid.TryParse(target.InterfaceId, out var id))
            return false;
        var current = await ReadAsync(ct);
        if (current.State != LinkState.Disconnected || current.OtherInternet) return false;
        lock (gate)
        {
            var handle = Open();
            if (Interfaces(handle).Any(i => i.State is not Disconnected and not 0) || SystemHasInternet())
                return false;
            ct.ThrowIfCancellationRequested();
            if (!Connect(handle, id, target, passphrase)) return false;
        }
        for (var i = 0; i < 18; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            var state = await ReadAsync(ct);
            if (state.State == LinkState.Connected) return state.Identity == target;
            if (state.State == LinkState.Unavailable || state.OtherInternet) return false;
        }
        return false;
    }

    public HttpClient OpenHttp(WifiIdentity network, bool cookies)
    {
        return new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = cookies,
            AllowAutoRedirect = false,
            MaxResponseHeadersLength = 32,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            ConnectCallback = (context, ct) => ConnectBoundAsync(network, context.DnsEndPoint, ct)
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static async ValueTask<Stream> ConnectBoundAsync(WifiIdentity network, DnsEndPoint endpoint, CancellationToken ct)
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces().SingleOrDefault(i =>
            Guid.TryParse(i.Id, out var nic) && nic == Guid.Parse(network.InterfaceId));
        if (adapter is not { OperationalStatus: OperationalStatus.Up })
            throw new IOException("Wi-Fi interface unavailable.");

        var properties = adapter.GetIPProperties();
        var v4 = properties.GetIPv4Properties()?.Index ?? 0;
        var v6 = properties.GetIPv6Properties()?.Index ?? 0;
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, ct);
        foreach (var address in addresses.Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            var ipv4 = address.AddressFamily == AddressFamily.InterNetwork;
            var index = ipv4 ? v4 : v6;
            if (index == 0) continue;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(1.7));
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                // Winsock option 31 uses network byte order for IPv4 and host order for IPv6.
                socket.SetSocketOption(ipv4 ? SocketOptionLevel.IP : SocketOptionLevel.IPv6, (SocketOptionName)31,
                    ipv4 ? IPAddress.HostToNetworkOrder(index) : index);
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), attempt.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new IOException("No Wi-Fi route.");
    }

    private ClientHandle Open()
    {
        if (client is { IsInvalid: false, IsClosed: false }) return client;
        Check(WlanOpenHandle(2, IntPtr.Zero, out _, out var handle));
        try
        {
            Check(WlanRegisterNotification(handle, Acm, true, callback, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
            client = handle;
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static InterfaceInfo[] Interfaces(ClientHandle handle)
    {
        Check(WlanEnumInterfaces(handle, IntPtr.Zero, out var buffer));
        try
        {
            var count = Marshal.ReadInt32(buffer);
            if (count is < 0 or > 512) throw new IOException("WLAN_INTERFACE_INFO_LIST");
            var items = new InterfaceInfo[count];
            var size = Marshal.SizeOf<InterfaceInfo>();
            for (var i = 0; i < count; i++)
                items[i] = Marshal.PtrToStructure<InterfaceInfo>(IntPtr.Add(buffer, 8 + i * size));
            return items;
        }
        finally { WlanFreeMemory(buffer); }
    }

    private static bool Connect(ClientHandle handle, Guid id, WifiIdentity target, string password)
    {
        XNamespace ns = "http://www.microsoft.com/networking/WLAN/profile/v1";
        var xml = new XElement(ns + "WLANProfile",
            new XElement(ns + "name", "IntelligentWifi-" + target.SsidHex),
            new XElement(ns + "SSIDConfig", new XElement(ns + "SSID", new XElement(ns + "hex", target.SsidHex))),
            new XElement(ns + "connectionType", "ESS"), new XElement(ns + "connectionMode", "manual"),
            new XElement(ns + "MSM", new XElement(ns + "security",
                new XElement(ns + "authEncryption", new XElement(ns + "authentication", "WPA2PSK"),
                    new XElement(ns + "encryption", "AES"), new XElement(ns + "useOneX", "false")),
                new XElement(ns + "sharedKey", new XElement(ns + "keyType", "passPhrase"),
                    new XElement(ns + "protected", "false"), new XElement(ns + "keyMaterial", password)))));
        var bssidSize = Marshal.SizeOf<DesiredBssid>();
        var desiredBssid = Marshal.AllocHGlobal(bssidSize);
        var nativeProfile = IntPtr.Zero;
        try
        {
            Marshal.StructureToPtr(new DesiredBssid
            {
                Type = 0x80, Revision = 1, Size = (ushort)bssidSize, Count = 1, TotalCount = 1,
                Mac = Convert.FromHexString(target.Bssid!)
            }, desiredBssid, false);
            nativeProfile = Marshal.StringToHGlobalUni(xml.ToString(SaveOptions.DisableFormatting));
            var request = new ConnectionRequest
            {
                Mode = TemporaryProfile, Profile = nativeProfile, DesiredBssids = desiredBssid, BssType = Infrastructure
            };
            var result = WlanConnect(handle, id, request, IntPtr.Zero);
            if (result == AccessDenied) Check(result);
            return result == 0;
        }
        finally
        {
            if (nativeProfile != IntPtr.Zero) Marshal.ZeroFreeGlobalAllocUnicode(nativeProfile);
            Marshal.FreeHGlobal(desiredBssid);
        }
    }

    private static bool SystemHasInternet()
    {
        var type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"), throwOnError: true)!;
        dynamic manager = Activator.CreateInstance(type)!;
        try { return manager.IsConnectedToInternet; }
        finally { Marshal.FinalReleaseComObject(manager); }
    }

    private static void Check(uint result)
    {
        if (result == AccessDenied) throw new UnauthorizedAccessException("WLAN access denied.");
        if (result != 0) throw new Win32Exception((int)result);
    }

    private void OnWlanNotification(ref Notification notification, IntPtr context) => Changed?.Invoke();
    private void OnAddressChanged(object? sender, EventArgs args) => Changed?.Invoke();
    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => Changed?.Invoke();
    private void OnPowerChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode is not (PowerModes.Resume or PowerModes.Suspend)) return;
        suspended = args.Mode == PowerModes.Suspend;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
        SystemEvents.PowerModeChanged -= OnPowerChanged;
        lock (gate)
        {
            if (client is null) return;
            WlanRegisterNotification(client, 0, true, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            client.Dispose();
            client = null;
        }
    }
}
