using System.Security.Cryptography;
using System.Text;

namespace Haul.Core.Archives;

/// <summary>Encrypts a short secret for the current Windows user (DPAPI), for storing it in a file.</summary>
public static class Secret
{
    private static readonly byte[] Entropy = "Haul.DownloadPassword.v1"u8.ToArray();

    public static string? Protect(string? plain) => string.IsNullOrEmpty(plain)
        ? null
        : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    /// <summary>Null when it can't be read (written by another Windows user, or damaged).</summary>
    public static string? Unprotect(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(cipher), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
