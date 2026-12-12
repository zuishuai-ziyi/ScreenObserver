using System.Security.Cryptography;
using System.Text;

namespace ScreenObserver.Core.Config;

/// <summary>
/// Seals JSON payloads with AES-256-GCM; the content key itself is wrapped with DPAPI
/// (CurrentUser + entropy). Plaintext config and WebDAV credentials never touch the disk (PLN-001 §3.10).
/// </summary>
public static class ConfigCrypto
{
    private static readonly byte[] Entropy = "ScreenObserver.Config.v1"u8.ToArray();

    private const byte FormatVersion = 1;

    /// <summary>Encrypt JSON payload into the sealed binary format: [ver][dpapiLen][dpapiKey][nonce][tag][ciphertext].</summary>
    public static byte[] Seal(string json)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = System.Text.Encoding.UTF8.GetBytes(json);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plain, cipher, tag);
        }

        var wrappedKey = ProtectedData.Protect(key, Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        var ms = new MemoryStream(1 + 2 + wrappedKey.Length + nonce.Length + tag.Length + cipher.Length);
        ms.WriteByte(FormatVersion);
        ms.Write([(byte)(wrappedKey.Length & 0xFF), (byte)(wrappedKey.Length >> 8)]);
        ms.Write(wrappedKey);
        ms.Write(nonce);
        ms.Write(tag);
        ms.Write(cipher);
        return ms.ToArray();
    }

    /// <summary>Decrypt a sealed payload back to JSON. Unwrap prefers CurrentUser, then falls back to LocalMachine.</summary>
    public static string Unseal(byte[] sealedData)
    {
        if (sealedData.Length < 1 + 2 + 12 + 16 + 1) throw new CryptographicException("Sealed blob too small.");
        if (sealedData[0] != FormatVersion) throw new CryptographicException($"Unsupported seal format {sealedData[0]}.");
        int keyLen = sealedData[1] | (sealedData[2] << 8);
        int offset = 3;
        if (keyLen <= 0 || sealedData.Length < offset + keyLen) throw new CryptographicException("Corrupt seal header.");
        var wrappedKey = new byte[keyLen];
        Array.Copy(sealedData, offset, wrappedKey, 0, keyLen);
        offset += keyLen;

        byte[] key;
        try
        {
            key = ProtectedData.Unprotect(wrappedKey, Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            key = ProtectedData.Unprotect(wrappedKey, Entropy, System.Security.Cryptography.DataProtectionScope.LocalMachine);
        }

        var nonce = new byte[12];
        Array.Copy(sealedData, offset, nonce, 0, 12);
        offset += 12;
        var tag = new byte[16];
        Array.Copy(sealedData, offset, tag, 0, 16);
        offset += 16;
        var cipher = new byte[sealedData.Length - offset];
        Array.Copy(sealedData, offset, cipher, 0, cipher.Length);

        using var aes = new AesGcm(key, 16);
        var plain = new byte[cipher.Length];
        aes.Decrypt(nonce, cipher, tag, plain);
        return System.Text.Encoding.UTF8.GetString(plain);
    }
}
