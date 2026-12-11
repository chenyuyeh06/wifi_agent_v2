using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wifi.Windows;

internal static class NativeWlan
{
    internal const int Acm = 8;
    internal const int Connected = 1;
    internal const int Disconnected = 4;
    internal const int Infrastructure = 1;
    internal const int CurrentConnection = 7;
    internal const int TemporaryProfile = 1;
    internal const uint AccessDenied = 5;
    internal const uint InvalidState = 5023;

    internal sealed class ClientHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => WlanCloseHandle(handle, IntPtr.Zero) == 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct InterfaceInfo
    {
        public Guid Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Description;
        public int State;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Ssid
    {
        public uint Length;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Bytes;
        public string? Hex => Length is > 0 and <= 32 ? Convert.ToHexString(Bytes.AsSpan(0, (int)Length)) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Association
    {
        public Ssid Ssid;
        public int BssType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public byte[] Bssid;
        public int PhyType;
        public uint PhyIndex, SignalQuality, RxRate, TxRate;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Connection
    {
        public int State, Mode;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Profile;
        public Association Association;
        public int SecurityEnabled, OneXEnabled, AuthAlgorithm, CipherAlgorithm;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BssEntry
    {
        public Ssid Ssid;
        public uint PhyId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public byte[] Bssid;
        public int BssType, PhyType, Rssi;
        public uint Quality;
        public byte InRegDomain;
        public ushort BeaconPeriod;
        public ulong Timestamp, HostTimestamp;
        public ushort Capability;
        public uint Frequency, RateCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 126)] public ushort[] Rates;
        public uint IeOffset, IeSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DesiredBssid
    {
        public byte Type, Revision;
        public ushort Size;
        public uint Count, TotalCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public byte[] Mac;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ConnectionRequest
    {
        public int Mode;
        public IntPtr Profile, Ssid, DesiredBssids;
        public int BssType;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Notification
    {
        public uint Source, Code;
        public Guid InterfaceId;
        public uint DataSize;
        public IntPtr Data;
    }

    internal delegate void Notify(ref Notification notification, IntPtr context);

    [DllImport("wlanapi.dll")]
    internal static extern uint WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out ClientHandle client);
    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr client, IntPtr reserved);
    [DllImport("wlanapi.dll")]
    internal static extern uint WlanEnumInterfaces(ClientHandle client, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")]
    internal static extern uint WlanQueryInterface(ClientHandle client, in Guid id, int opcode, IntPtr reserved,
        out uint dataSize, out IntPtr data, IntPtr valueType);
    [DllImport("wlanapi.dll")]
    internal static extern uint WlanRegisterNotification(ClientHandle client, int sources,
        [MarshalAs(UnmanagedType.Bool)] bool ignoreDuplicate, Notify? callback, IntPtr context, IntPtr reserved, IntPtr previous);
    [DllImport("wlanapi.dll")]
    internal static extern uint WlanGetNetworkBssList(ClientHandle client, in Guid id, IntPtr ssid, int bssType,
        [MarshalAs(UnmanagedType.Bool)] bool securityEnabled, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")]
    internal static extern uint WlanConnect(ClientHandle client, in Guid id, in ConnectionRequest request, IntPtr reserved);
    [DllImport("wlanapi.dll")]
    internal static extern void WlanFreeMemory(IntPtr memory);
}
