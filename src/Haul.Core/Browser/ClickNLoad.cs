using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Haul.Core.Browser;

/// <summary>
/// Click'n'Load: the "send to download manager" buttons on download sites. A page posts its links to
/// <c>http://127.0.0.1:9666/flash/add</c> as plain text, or to <c>/flash/addcrypted2</c> encrypted with AES-128-CBC,
/// where the key comes as a tiny JavaScript function (<c>function f(){ return '3132…'; }</c>) and doubles as the IV.
/// The function is never run: the key is read out of it, and anything more complicated is refused.
/// </summary>
public static partial class ClickNLoad
{
    /// <summary>The links from an addcrypted2 post, or null if it can't be read.</summary>
    public static string? Decrypt(string? crypted, string? jk)
    {
        if (string.IsNullOrWhiteSpace(crypted) || string.IsNullOrWhiteSpace(jk))
        {
            return null;
        }

        var match = KeyPattern().Match(jk);
        if (!match.Success)
        {
            return null;
        }

        try
        {
            var key = Convert.FromHexString(match.Groups["key"].Value);
            var data = Convert.FromBase64String(crypted.Trim().Replace(' ', '+'));
            if (data.Length == 0 || data.Length % 16 != 0)
            {
                return null;
            }

            using var aes = Aes.Create();
            aes.Key = key;
            var plain = aes.DecryptCbc(data, key, PaddingMode.None);
            return Encoding.UTF8.GetString(plain).TrimEnd('\0', ' ', '\r', '\n');
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Encrypts links the way a site does; for tests.</summary>
    public static (string Crypted, string Jk) Encrypt(string links, byte[] key)
    {
        var bytes = Encoding.UTF8.GetBytes(links);
        Array.Resize(ref bytes, (bytes.Length + 15) / 16 * 16); // zero padding
        using var aes = Aes.Create();
        aes.Key = key;
        var data = aes.EncryptCbc(bytes, key, PaddingMode.None);
        return (Convert.ToBase64String(data), $"function f(){{ return '{Convert.ToHexString(key)}';}}");
    }

    /// <summary>Reads <c>a=1&amp;b=two+words</c> form posts.</summary>
    public static Dictionary<string, string> ParseForm(string body)
    {
        var form = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var name = Unescape(eq < 0 ? pair : pair[..eq]);
            var value = eq < 0 ? "" : Unescape(pair[(eq + 1)..]);
            form[name] = value;
        }
        return form;

        static string Unescape(string s)
        {
            try
            {
                return Uri.UnescapeDataString(s.Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                return s;
            }
        }
    }

    // 16-byte (AES-128) keys only, as a quoted hex string returned by the function.
    [GeneratedRegex(@"return\s*\(?\s*['""](?<key>[0-9a-fA-F]{32})['""]")]
    private static partial Regex KeyPattern();
}
