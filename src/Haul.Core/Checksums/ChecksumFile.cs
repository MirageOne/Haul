using System.Text.RegularExpressions;

namespace Haul.Core.Checksums;

/// <summary>One file listed in a checksum file. <see cref="Algorithm"/> is crc32, md5, sha1, sha256 or sha512.</summary>
public sealed record ChecksumEntry(string FileName, string Algorithm, string Hash)
{
    /// <summary>"sha256:ab12…", the form <c>DownloadItem.ExpectedHash</c> uses.</summary>
    public string Expected => $"{Algorithm}:{Hash}";
}

/// <summary>
/// Reads the checksum files that come with downloads: .sfv (CRC32), the md5sum/sha256sum format
/// (<c>hash  name</c>, also as MD5SUMS / SHA256SUMS), the BSD format (<c>SHA256 (name) = hash</c>), and a
/// file that holds only the hash of the file it's named after (<c>setup.exe.sha256</c>).
/// </summary>
public static partial class ChecksumFile
{
    /// <summary>Checksum files are small; anything bigger isn't one.</summary>
    public const long MaxSize = 4 << 20;

    private static readonly string[] Extensions =
        [".sfv", ".md5", ".sha1", ".sha256", ".sha512", ".md5sum", ".sha1sum", ".sha256sum", ".sha512sum"];

    public static bool IsChecksumFile(string fileName)
    {
        var name = Path.GetFileName(fileName);
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (Extensions.Contains(ext))
        {
            return true;
        }

        // MD5SUMS, SHA256SUMS, sha256sums.txt, SHA512SUMS.asc isn't (that's a signature).
        var stem = Path.GetFileNameWithoutExtension(name);
        return SumsName().IsMatch(ext is ".txt" ? stem : name);
    }

    public static IReadOnlyList<ChecksumEntry> Read(string path) =>
        new FileInfo(path).Length > MaxSize ? [] : Parse(Path.GetFileName(path), File.ReadAllText(path));

    public static IReadOnlyList<ChecksumEntry> Parse(string fileName, string text)
    {
        var sfv = fileName.EndsWith(".sfv", StringComparison.OrdinalIgnoreCase);
        var named = AlgorithmFromName(fileName);
        var entries = new List<ChecksumEntry>();
        var lines = text.Split('\n').Select(l => l.Trim().TrimStart('\uFEFF')).Where(l => l.Length > 0).ToList();

        // "setup.exe.sha256" holding just the hash; with a name after it, the line is read like any other.
        if (!sfv && lines.Count == 1 && OnlyHash().Match(lines[0]) is { Success: true } only
            && AlgorithmFor(only.Groups["hash"].Value) is { } onlyAlgorithm)
        {
            var target = Path.GetFileNameWithoutExtension(fileName);
            return target.Length > 0 ? [new ChecksumEntry(target, onlyAlgorithm, only.Groups["hash"].Value.ToLowerInvariant())] : [];
        }

        foreach (var line in lines)
        {
            if (line.StartsWith(';') || line.StartsWith('#'))
            {
                continue;
            }

            if (sfv)
            {
                // "name with spaces.rar 1A2B3C4D"
                var space = line.LastIndexOf(' ');
                if (space > 0 && line[(space + 1)..] is { Length: 8 } crc && IsHex(crc))
                {
                    Add(line[..space].TrimEnd(), "crc32", crc);
                }
                continue;
            }

            if (Bsd().Match(line) is { Success: true } bsd)
            {
                var algorithm = bsd.Groups["alg"].Value.ToLowerInvariant().Replace("-", "");
                Add(bsd.Groups["name"].Value, algorithm, bsd.Groups["hash"].Value);
            }
            else if (Gnu().Match(line) is { Success: true } gnu)
            {
                var hash = gnu.Groups["hash"].Value;
                if ((named ?? AlgorithmFor(hash)) is { } algorithm && AlgorithmFor(hash) == algorithm)
                {
                    Add(gnu.Groups["name"].Value, algorithm, hash);
                }
            }
        }

        return entries;

        void Add(string name, string algorithm, string hash)
        {
            // Only the file name counts: downloads land side by side in one folder.
            name = Path.GetFileName(name.Replace('\\', '/').TrimEnd('/'));
            if (name.Length > 0 && algorithm is "crc32" or "md5" or "sha1" or "sha256" or "sha512")
            {
                entries.Add(new ChecksumEntry(name, algorithm, hash.ToLowerInvariant()));
            }
        }
    }

    /// <summary>The algorithm a hex hash of this length belongs to.</summary>
    public static string? AlgorithmFor(string hash) => !IsHex(hash) ? null : hash.Length switch
    {
        8 => "crc32",
        32 => "md5",
        40 => "sha1",
        64 => "sha256",
        128 => "sha512",
        _ => null,
    };

    /// <summary>"SHA-256", "CRC32"…, for messages.</summary>
    public static string Display(string algorithm) => algorithm.ToLowerInvariant() switch
    {
        "crc32" => "CRC32",
        "md5" => "MD5",
        "sha1" => "SHA-1",
        "sha512" => "SHA-512",
        _ => "SHA-256",
    };

    private static string? AlgorithmFromName(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        foreach (var algorithm in new[] { "sha512", "sha256", "sha1", "md5" })
        {
            if (lower.Contains(algorithm))
            {
                return algorithm;
            }
        }
        return null;
    }

    private static bool IsHex(string s) => s.Length > 0 && s.All(Uri.IsHexDigit);

    [GeneratedRegex(@"^(md5|sha1|sha256|sha512)sums?$", RegexOptions.IgnoreCase)]
    private static partial Regex SumsName();

    [GeneratedRegex(@"^(?<hash>[0-9a-fA-F]+)$")]
    private static partial Regex OnlyHash();

    [GeneratedRegex(@"^(?<alg>MD5|SHA-?1|SHA-?256|SHA-?512)\s*\((?<name>.+)\)\s*=\s*(?<hash>[0-9a-fA-F]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Bsd();

    [GeneratedRegex(@"^(?<hash>[0-9a-fA-F]{32,128})\s+\*?(?<name>.+)$")]
    private static partial Regex Gnu();
}
