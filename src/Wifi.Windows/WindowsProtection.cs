using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Wifi.Core;

namespace Wifi.Windows;

internal sealed class WindowsProtection : ISecretProtector
{
    public byte[] Protect(byte[] clear, string purpose) => Transform(clear, purpose, true);
    public byte[] Unprotect(byte[] encrypted, string purpose) => Transform(encrypted, purpose, false);

    private static byte[] Transform(byte[] input, string purpose, bool encrypt)
    {
        var blob = new Blob { Length = input.Length, Data = Marshal.AllocHGlobal(input.Length) };
        var entropyBytes = SHA256.HashData(Encoding.UTF8.GetBytes("IntelligentWifi/1/" + purpose));
        var entropy = new Blob { Length = entropyBytes.Length, Data = IntPtr.Zero };
        Blob output = default;
        try
        {
            entropy.Data = Marshal.AllocHGlobal(entropy.Length);
            Marshal.Copy(input, 0, blob.Data, input.Length);
            Marshal.Copy(entropyBytes, 0, entropy.Data, entropy.Length);
            const int forbidUi = 1;
            var ok = encrypt
                ? CryptProtectData(ref blob, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, forbidUi, out output)
                : CryptUnprotectData(ref blob, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, forbidUi, out output);
            if (!ok) throw new CryptographicException("DPAPI", new Win32Exception(Marshal.GetLastWin32Error()));
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            Zero(blob);
            Marshal.FreeHGlobal(blob.Data);
            if (entropy.Data != IntPtr.Zero) Marshal.FreeHGlobal(entropy.Data);
            if (output.Data != IntPtr.Zero)
            {
                Zero(output);
                LocalFree(output.Data);
            }
        }
    }

    private static void Zero(Blob blob)
    {
        for (var i = 0; i < blob.Length; i++) Marshal.WriteByte(blob.Data, i, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved,
        IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved,
        IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
