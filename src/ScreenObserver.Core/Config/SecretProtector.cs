using System.Security.Cryptography;
using System.Text;

namespace ScreenObserver.Core.Config;

/// <summary>
/// DPAPI wrapper for secrets at rest (WebDAV password). User+machine bound
/// (DataProtectionScope.CurrentUser with additional entropy).
/// </summary>
public static class SecretProtector
{
    private static readonly byte[] Entropy = "ScreenObserver.Dav.v1"u8.ToArray();

    /// <summary>Protect a plaintext secret; returns base64. Empty input returns empty.</summary>
    public static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return string.Empty;
        var raw = System.Text.Encoding.UTF8.GetBytes(plaintext);
        var protectedBytes = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    /// <summary>Unprotect a base64 secret. Returns empty string when unreadable (moved machine / cleared).</summary>
    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return string.Empty;
        try
        {
            var raw = Convert.FromBase64String(stored);
            var plain = ProtectedData.Unprotect(raw, Entropy, DataProtectionScope.CurrentUser);
            return System.Text.Encoding.UTF8.GetString(plain);
        }
        catch (Exception)
        {
            // CryptographicException (bad entropy/scope) or FormatException (not base64):
            // treat as unreadable rather than crash the upload pipeline.
            return string.Empty;
        }
    }
}
