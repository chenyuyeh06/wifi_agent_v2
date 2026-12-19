using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Wifi.Core;
using LinkState = Wifi.Core.LinkState;
using WifiMonitor = Wifi.Core.Monitor;

namespace Wifi.Windows;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--native-check", StringComparer.Ordinal))
            return NativeCheck(args.Contains("--verify-network", StringComparer.Ordinal));
        ApplicationConfiguration.Initialize();
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IntelligentWifi");
        try
        {
            Directory.CreateDirectory(directory);
            using var instance = LockInstance(directory);
            if (instance is null) return 0;
            var store = new StateStore(directory, new WindowsProtection());
            var providers = new ProviderRegistry([new LouisaProvider()]);
            using var dashboard = new Dashboard(store, providers);
            var monitor = new WifiMonitor(new WindowsWifi(), store, ConnectivityProbe.Default(), providers,
                [new HttpPortalAdapter(PortalKind.Form), new HttpPortalAdapter(PortalKind.Json)],
                fallbackInterval: TimeSpan.FromSeconds(120), startImmediately: false);
            dashboard.Attach(monitor);
            monitor.Start();
            if (!args.Contains("--tray", StringComparer.Ordinal)) dashboard.Show();
            try { Application.Run(); }
            finally { monitor.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            System.Text.Json.JsonException or CryptographicException)
        {
            MessageBox.Show("無法讀取本機設定。請確認 Windows 使用者對資料資料夾有存取權，並檢查 state.json。",
                "智慧 Wi-Fi", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static FileStream? LockInstance(string directory)
    {
        try
        {
            return new FileStream(Path.Combine(directory, "instance.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33) { return null; }
    }

    private static int NativeCheck(bool verifyNetwork)
    {
        if (Marshal.SizeOf<NativeWlan.InterfaceInfo>() != 532 || Marshal.SizeOf<NativeWlan.Connection>() != 604 ||
            Marshal.SizeOf<NativeWlan.BssEntry>() != 360 || Marshal.SizeOf<NativeWlan.DesiredBssid>() != 20)
            return 1;
        var protection = new WindowsProtection();
        var clear = "native-check"u8.ToArray();
        byte[] encrypted;
        try
        {
            encrypted = protection.Protect(clear, "smoke");
            if (encrypted.AsSpan().SequenceEqual(clear) ||
                !protection.Unprotect(encrypted, "smoke").AsSpan().SequenceEqual(clear))
                return 2;
        }
        catch (CryptographicException)
        {
            Console.Error.WriteLine("DPAPI is unavailable for this Windows user session.");
            return 2;
        }
        try
        {
            protection.Unprotect(encrypted, "different-profile");
            return 3;
        }
        catch (CryptographicException) { }
        using var wifi = new WindowsWifi();
        var state = wifi.ReadAsync(CancellationToken.None).Result;
        Console.WriteLine($"DPAPI and WLAN ABI verified. WLAN snapshot: {state.State}");
        if (verifyNetwork && state.Identity is { } network)
        {
            using var client = wifi.OpenHttp(network, cookies: false);
            var result = ConnectivityProbe.Default().CheckAsync(client, CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine($"Wi-Fi-bound connectivity probe: {result}");
            return result == InternetState.Online ? 0 : 5;
        }
        return state.State == LinkState.Unavailable ? 4 : 0;
    }
}
