using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Haul.Core.Plugins;
using Haul.Core.Util;

namespace Haul.Core.Links;

/// <summary>
/// Reads Metalink files (.meta4, RFC 5854, and the older .metalink 3.0): each file they describe, with its size,
/// checksum and the servers that have it. Each server becomes its own link, with the same name and size, so the
/// grabber treats them as mirrors of one download, and the checksum is checked once it's done.
/// </summary>
public static class Metalink
{
    public const string Rfc5854Namespace = "urn:ietf:params:xml:ns:metalink";
    public const string Version3Namespace = "http://www.metalinker.org/";

    /// <summary>A Metalink bigger than this isn't one.</summary>
    public const int MaxSize = 4 << 20;

    /// <summary>Strongest first; the names <see cref="Checksums.FileHash"/> knows.</summary>
    private static readonly string[] HashPreference = ["sha512", "sha256", "sha1", "md5"];

    public static bool IsMetalinkName(string pathOrName) =>
        Path.GetExtension(pathOrName).ToLowerInvariant() is ".meta4" or ".metalink";

    /// <summary>The links in a Metalink document, best server first for each file, in the package given.</summary>
    /// <exception cref="FormatException">It isn't a Metalink file.</exception>
    public static IReadOnlyList<ResolvedLink> Parse(string xml, string? package) =>
        Parse(XmlReader.Create(new StringReader(xml), ReaderSettings), package);

    /// <summary>The same, from the file's bytes, in whatever encoding it declares.</summary>
    public static IReadOnlyList<ResolvedLink> Parse(byte[] data, int length, string? package) =>
        Parse(XmlReader.Create(new MemoryStream(data, 0, length, writable: false), ReaderSettings), package);

    private static XmlReaderSettings ReaderSettings => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxSize,
    };

    private static IReadOnlyList<ResolvedLink> Parse(XmlReader reader, string? package)
    {
        XDocument doc;
        try
        {
            using (reader)
            {
                doc = XDocument.Load(reader);
            }
        }
        catch (XmlException ex)
        {
            throw new FormatException("This isn't a readable Metalink file: " + ex.Message, ex);
        }

        var root = doc.Root;
        if (root is null || root.Name.LocalName != "metalink" || root.Name.NamespaceName is not (Rfc5854Namespace or Version3Namespace))
        {
            throw new FormatException("This isn't a Metalink file.");
        }

        XNamespace ns = root.Name.NamespaceName;
        var v3 = root.Name.NamespaceName == Version3Namespace;
        var files = v3 ? root.Elements(ns + "files").Elements(ns + "file") : root.Elements(ns + "file");
        var links = new List<ResolvedLink>();
        foreach (var file in files)
        {
            var (folder, name) = SplitName((string?)file.Attribute("name"));
            if (name is null)
            {
                continue;
            }

            var size = long.TryParse(file.Element(ns + "size")?.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : -1;
            var hashes = (v3 ? file.Elements(ns + "verification").Elements(ns + "hash") : file.Elements(ns + "hash"))
                .Select(h => (Type: ((string?)h.Attribute("type") ?? "").Replace("-", "", StringComparison.Ordinal).ToLowerInvariant(), Value: h.Value.Trim()))
                .Where(h => h.Value.Length > 0 && h.Value.All(Uri.IsHexDigit))
                .ToList();
            var hash = HashPreference.Select(type => hashes.FirstOrDefault(h => h.Type == type))
                .FirstOrDefault(h => h.Value is not null);

            var urls = v3 ? file.Elements(ns + "resources").Elements(ns + "url") : file.Elements(ns + "url");
            var ranked = urls
                .Select((url, order) => (Url: ToHttp(url.Value), Rank: Rank(url, v3), Order: order))
                .Where(u => u.Url is not null)
                .OrderBy(u => u.Rank).ThenBy(u => u.Order)
                .Select(u => u.Url!)
                .DistinctBy(u => u.AbsoluteUri);
            foreach (var url in ranked)
            {
                links.Add(new ResolvedLink(url)
                {
                    FileName = name,
                    Size = size,
                    Package = package,
                    Folder = folder,
                    ExpectedHash = hash.Value is null ? null : $"{hash.Type}:{hash.Value.ToLowerInvariant()}",
                });
            }
        }

        return links;
    }

    /// <summary>The package a Metalink's files go in: its own name, without the extension.</summary>
    public static string? PackageFor(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>Lower is better: v4 priority (1 is best, none is last), or v3 preference (100 is best).</summary>
    private static long Rank(XElement url, bool v3)
    {
        if (v3)
        {
            return int.TryParse((string?)url.Attribute("preference"), NumberStyles.None, CultureInfo.InvariantCulture, out var preference)
                ? 1000 - Math.Min(preference, 1000)
                : 1000;
        }
        return long.TryParse((string?)url.Attribute("priority"), NumberStyles.None, CultureInfo.InvariantCulture, out var priority) && priority > 0
            ? priority
            : 1_000_000;
    }

    private static Uri? ToHttp(string text) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? uri : null;

    /// <summary>"dir/sub/file.iso" → ("dir/sub", "file.iso"), dropping levels like ".." that would leave the folder.</summary>
    private static (string? Folder, string? Name) SplitName(string? name)
    {
        var levels = (name ?? "").Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(level => level.Trim('.', ' ').Length > 0)
            .Select(level => FileNames.Sanitize(level))
            .ToList();
        return levels.Count == 0 ? (null, null) : (levels.Count == 1 ? null : string.Join('/', levels[..^1]), levels[^1]);
    }
}
