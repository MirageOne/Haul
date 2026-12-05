using System.Globalization;
using System.Text.Json;
using Haul.Core.Plugins.CodeHosts;

namespace Haul.Core.Plugins;

/// <summary>
/// Internet Archive items: an item becomes its original files (not the copies the Archive makes from them), a
/// folder in it the files under it, and a file the file, each checked against the Archive's SHA-1.
/// </summary>
public sealed class InternetArchivePlugin : ILinkPlugin
{
    public string Id => "archive.org";

    public string Name => "Internet Archive";

    public string Description =>
        "archive.org items: an item becomes its original files (in their folders), a file link the file, each checked against the Archive's SHA-1.";

    public IReadOnlyList<string> Examples =>
    [
        "https://archive.org/details/identifier",
        "https://archive.org/download/identifier/",
        "https://archive.org/download/identifier/file.iso",
    ];

    public Uri Site { get; init; } = new("https://archive.org/");

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var (item, path) = Parse(uri) ?? throw new PluginException("Not an Internet Archive link Haul understands.");
        using var json = await CodeHost.GetJsonAsync(context, new Uri(Site, $"metadata/{Uri.EscapeDataString(item)}"), "The Internet Archive", cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            throw new PluginException(root.ValueKind == JsonValueKind.Object && root.TryGetProperty("is_dark", out _)
                ? "This Internet Archive item has been taken down."
                : "The Internet Archive has no item at this address.");
        }

        var title = root.TryGetProperty("metadata", out var metadata) ? Title(metadata) : null;
        var package = string.IsNullOrWhiteSpace(title) ? item : title.Trim();
        var wanted = string.Join('/', path);
        var all = files.EnumerateArray().Where(f => f.String("name") is { Length: > 0 }).ToList();

        List<JsonElement> chosen;
        string prefix;
        if (wanted.Length > 0 && all.FirstOrDefault(f => f.String("name") == wanted) is { ValueKind: JsonValueKind.Object } single)
        {
            chosen = [single];
            prefix = wanted[..(wanted.LastIndexOf('/') + 1)];
        }
        else
        {
            prefix = wanted.Length == 0 ? "" : wanted + "/";
            chosen = all.Where(f => f.String("name")!.StartsWith(prefix, StringComparison.Ordinal) && f.String("source") == "original").ToList();
            if (chosen.Count == 0)
            {
                throw new PluginException(wanted.Length == 0 ? "This Internet Archive item has no files." : "This Internet Archive item has nothing at this address.");
            }
        }

        var open = chosen.Where(f => f.String("private") != "true").ToList();
        if (open.Count == 0)
        {
            throw new PluginException("The Internet Archive only lends these files (or keeps them private); Haul can't download them.");
        }

        return open.Select(f =>
        {
            var name = f.String("name")!;
            var relative = name[prefix.Length..];
            var slash = relative.LastIndexOf('/');
            var sha1 = f.String("sha1");
            var md5 = f.String("md5");
            return new ResolvedLink(new Uri(Site, $"download/{Uri.EscapeDataString(item)}/{CodeHost.EscapePath(name.Split('/'))}"))
            {
                FileName = name[(name.LastIndexOf('/') + 1)..],
                Size = long.TryParse(f.String("size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : -1,
                ExpectedHash = sha1 is { Length: 40 } ? "sha1:" + sha1.ToLowerInvariant() : md5 is { Length: 32 } ? "md5:" + md5.ToLowerInvariant() : null,
                Package = package,
                Folder = slash > 0 ? relative[..slash] : null,
            };
        }).ToList();
    }

    /// <summary>The item's title: a string, or the first of a list.</summary>
    private static string? Title(JsonElement metadata) =>
        metadata.ValueKind != JsonValueKind.Object || !metadata.TryGetProperty("title", out var title) ? null
        : title.ValueKind == JsonValueKind.String ? title.GetString()
        : title.ValueKind == JsonValueKind.Array ? title.EnumerateArray().Select(t => t.ValueKind == JsonValueKind.String ? t.GetString() : null).FirstOrDefault(t => t is not null)
        : null;

    /// <summary>(item, path in it) for an item, folder or file link, or null.</summary>
    private static (string Item, string[] Path)? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Host.ToLowerInvariant() is not ("archive.org" or "www.archive.org"))
        {
            return null;
        }

        var s = CodeHost.Segments(uri);
        return s switch
        {
            [var kind, var item, .. var path] when kind is "details" or "download" && !item.StartsWith('@') && item.Length > 0 => (item, path),
            _ => null,
        };
    }
}
