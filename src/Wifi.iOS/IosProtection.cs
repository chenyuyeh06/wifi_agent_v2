using System.Security.Cryptography;
using System.Text;
using Foundation;
using Security;
using Wifi.Core;

namespace Wifi.IosNative;

public sealed class IosProtection : ISecretProtector
{
    private static readonly object Gate = new();
    private readonly string service = (NSBundle.MainBundle.BundleIdentifier ?? "IntelligentWifi") + ".vault.v1";

    public byte[] Protect(byte[] clear, string purpose)
    {
        var key = GetKey(create: true);
        try
        {
            using var cipher = new AesGcm(key, 16);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[clear.Length];
            var tag = new byte[16];
            cipher.Encrypt(nonce, clear, ciphertext, tag, Encoding.UTF8.GetBytes(purpose));
            return [.. nonce, .. tag, .. ciphertext];
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public byte[] Unprotect(byte[] encrypted, string purpose)
    {
        if (encrypted.Length < 28) throw new CryptographicException("Invalid credential envelope.");
        var key = GetKey(create: false);
        var clear = new byte[encrypted.Length - 28];
        try
        {
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(encrypted.AsSpan(0, 12), encrypted.AsSpan(28), encrypted.AsSpan(12, 16), clear,
                Encoding.UTF8.GetBytes(purpose));
            return clear;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(clear);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private byte[] GetKey(bool create)
    {
        lock (Gate)
        {
            using var query = new SecRecord(SecKind.GenericPassword)
            {
                Service = service, Account = "AES256", Synchronizable = false
            };
            using var existing = SecKeyChain.QueryAsRecord(query, out var status);
            if (status == SecStatusCode.Success)
            {
                using var value = existing?.ValueData;
                var bytes = value?.ToArray();
                if (bytes?.Length == 32) return bytes;
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
                throw new CryptographicException("Invalid Keychain key.");
            }
            if (status != SecStatusCode.ItemNotFound || !create)
                throw new CryptographicException("The Keychain key is unavailable.");
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                using var value = NSData.FromArray(key);
                using var entry = new SecRecord(SecKind.GenericPassword)
                {
                    Service = service, Account = "AES256", Synchronizable = false, ValueData = value,
                    Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly
                };
                if (SecKeyChain.Add(entry) != SecStatusCode.Success)
                    throw new CryptographicException("Failed to create the Keychain key.");
                return key;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(key);
                throw;
            }
        }
    }
}
