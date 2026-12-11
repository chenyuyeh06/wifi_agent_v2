using System.Security.Cryptography;
using System.Text;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Wifi.Core;
using CipherMode = Javax.Crypto.CipherMode;

namespace Wifi.AndroidNative;

public sealed class AndroidProtection : ISecretProtector
{
    private const string Alias = "IntelligentWifi.AES.1";
    private static readonly object Gate = new();

    public byte[] Protect(byte[] clear, string purpose) => Transform(clear, purpose, true);
    public byte[] Unprotect(byte[] encrypted, string purpose) => Transform(encrypted, purpose, false);

    private static byte[] Transform(byte[] source, string purpose, bool encrypt)
    {
        lock (Gate)
        {
            try
            {
                using var store = KeyStore.GetInstance("AndroidKeyStore")!;
                store.Load(null);
                if (!store.ContainsAlias(Alias))
                {
                    if (!encrypt) throw new CryptographicException("The Android Keystore key is missing.");
                    using var generator = KeyGenerator.GetInstance("AES", "AndroidKeyStore")!;
                    using var builder = new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
                    using var specification = builder.SetKeySize(256)!.SetBlockModes("GCM")!.SetEncryptionPaddings("NoPadding")!.Build()!;
                    generator.Init(specification);
                    generator.GenerateKey()?.Dispose();
                }
                using var key = store.GetKey(Alias, null) ?? throw new CryptographicException("The Android Keystore key is unavailable.");
                using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
                if (encrypt)
                {
                    cipher.Init(CipherMode.EncryptMode, key);
                    cipher.UpdateAAD(Encoding.UTF8.GetBytes(purpose));
                    var iv = cipher.GetIV()!;
                    if (iv.Length != 12) throw new CryptographicException("Unexpected GCM nonce size.");
                    return [.. iv, .. cipher.DoFinal(source)!];
                }
                if (source.Length < 28) throw new CryptographicException("Invalid credential envelope.");
                using var spec = new GCMParameterSpec(128, source, 0, 12);
                cipher.Init(CipherMode.DecryptMode, key, spec);
                cipher.UpdateAAD(Encoding.UTF8.GetBytes(purpose));
                return cipher.DoFinal(source, 12, source.Length - 12)!;
            }
            catch (Exception ex) when (ex is GeneralSecurityException or Java.IO.IOException)
            {
                throw new CryptographicException("Android Keystore operation failed.", ex);
            }
        }
    }
}
