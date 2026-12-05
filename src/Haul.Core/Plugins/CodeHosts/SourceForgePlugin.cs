using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Haul.Core.Plugins.CodeHosts;

/// <summary>
/// SourceForge project files: a project's page becomes its latest download (the Windows one when there is one),
/// a folder its files (with their sizes and MD5s from the project's file feed), and a file its download.
/// Downloads go through downloads.sourceforge.net, which sends each one to a nearby mirror.
/// </summary>
public sealed class SourceForgePlugin : ILinkPlugin
{
    /// <summary>The most files SourceForge's feed gives (it refuses more, and has no pages): a folder lists its newest 100.</summary>
    private const int FeedLimit = 100;

    private static readonly XNamespace Media = "http://video.search.yahoo.com/mrss/";

    public string Id => "sourceforge";

    public string Name => "SourceForge";

    public string Description =>
        "A project's page becomes its latest download (the Windows one when there is one), a folder of its files becomes those files, each checked against SourceForge's checksum.";

    public IReadOnlyList<string> Examples =>
    [
        "https://sourceforge.net/projects/name/",
        "https://sourceforge.net/projects/name/files/latest/download",
        "https://sourceforge.net/projects/name/files/Folder/1.0/",
        "https://sourceforge.net/projects/name/files/Folder/1.0/setup.exe/download",
    ];

    public Uri Site { get; init; } = new("https://sourceforge.net/");

    public Uri Downloads { get; init; } = new("https://downloads.sourceforge.net/");

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var (project, path, isFile) = Parse(uri) ?? throw new PluginException("Not a SourceForge link Haul understands.");
        if (path.Length == 0)
        {
            return [await LatestAsync(context, project, cancellationToken).ConfigureAwait(false)];
        }

        var full = "/" + string.Join('/', path);
        var files = isFile ? null : await FeedAsync(context, project, full, cancellationToken).ConfigureAwait(false);
        if (files is null)
        {
            // A file (SourceForge has no feed for one): its size and checksum come from its folder's feed.
            List<FeedFile>? siblings;
            try
            {
                siblings = await FeedAsync(context, project, "/" + string.Join('/', path[..^1]), cancellationToken).ConfigureAwait(false);
            }
            catch (PluginException) when (isFile)
            {
                siblings = null;
            }
            var known = siblings?.FirstOrDefault(f => f.Path == full);

            // Not in its folder's list, which is complete (under the feed's limit), or a folder link that isn't one: nothing is there.
            if (!isFile && known is null && (siblings is null || siblings.Count < FeedLimit || uri.AbsolutePath.EndsWith('/')))
            {
                throw new PluginException("SourceForge has nothing at this address.");
            }
            return [Link(project, full, known?.Size ?? -1, known?.Hash, project, null)];
        }

        if (files.FirstOrDefault(f => f.Path == full) is { } single)
        {
            return [Link(project, full, single.Size, single.Hash, project, null)];
        }

        var package = path[^1];
        var links = files
            .Where(f => f.Path.StartsWith(full + "/", StringComparison.Ordinal))
            .Select(f =>
            {
                var relative = f.Path[(full.Length + 1)..];
                var slash = relative.LastIndexOf('/');
                return Link(project, f.Path, f.Size, f.Hash, package, slash < 0 ? null : relative[..slash]);
            })
            .ToList();
        return links.Count > 0 ? links : throw new PluginException("SourceForge lists no files in this folder.");
    }

    /// <summary>The project's latest file, preferring the one SourceForge offers Windows visitors.</summary>
    private async Task<ResolvedLink> LatestAsync(PluginContext context, string project, CancellationToken cancellationToken)
    {
        using var json = await CodeHost.GetJsonAsync(context, new Uri(Site, $"projects/{Uri.EscapeDataString(project)}/best_release.json"), "SourceForge", cancellationToken, missingIsNull: true).ConfigureAwait(false)
            ?? throw new PluginException("SourceForge has no project at this address.");
        var root = json.RootElement;
        var release = root.TryGetProperty("platform_releases", out var platforms) && platforms.ValueKind == JsonValueKind.Object
            && platforms.TryGetProperty("windows", out var windows) && windows.String("filename") is not null
                ? windows
                : root.TryGetProperty("release", out var main) ? main : default;
        var file = release.ValueKind == JsonValueKind.Object ? release.String("filename") : null;
        if (string.IsNullOrEmpty(file))
        {
            throw new PluginException("This SourceForge project has no files to download.");
        }

        var hash = release.String("sha256sum") is { Length: 64 } sha256 ? "sha256:" + sha256.ToLowerInvariant()
            : release.String("md5sum") is { Length: 32 } md5 ? "md5:" + md5.ToLowerInvariant()
            : null;
        return Link(project, file.StartsWith('/') ? file : "/" + file, release.Long("bytes"), hash, project, null);
    }

    private ResolvedLink Link(string project, string path, long size, string? hash, string package, string? folder) =>
        new(new Uri(Downloads, $"project/{Uri.EscapeDataString(project)}/{CodeHost.EscapePath(path.Split('/', StringSplitOptions.RemoveEmptyEntries))}"))
        {
            FileName = path[(path.LastIndexOf('/') + 1)..],
            Size = size,
            ExpectedHash = hash,
            Package = package,
            Folder = folder,
        };

    private sealed record FeedFile(string Path, long Size, string? Hash);

    /// <summary>The files in and under <paramref name="path"/>, from the project's file feed, or null when it isn't a folder.</summary>
    private async Task<List<FeedFile>?> FeedAsync(PluginContext context, string project, string path, CancellationToken cancellationToken)
    {
        var uri = new Uri(Site, $"projects/{Uri.EscapeDataString(project)}/rss?path={Uri.EscapeDataString(path)}&limit={FeedLimit}");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await context.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no such project, or not a folder
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new PluginException($"SourceForge answered {(int)response.StatusCode} ({response.StatusCode}).");
        }

        XDocument feed;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, Async = true });
            feed = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken).ConfigureAwait(false);
        }
        catch (XmlException ex)
        {
            throw new PluginException("SourceForge sent a file list Haul could not read.", ex);
        }

        var files = new List<FeedFile>();
        foreach (var item in feed.Descendants("item"))
        {
            var title = item.Element("title")?.Value.Trim();
            if (string.IsNullOrEmpty(title) || !title.StartsWith('/'))
            {
                continue;
            }
            var content = item.Element(Media + "content");
            var size = long.TryParse((string?)content?.Attribute("filesize"), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : -1;
            var md5 = content?.Elements(Media + "hash").FirstOrDefault(h => ((string?)h.Attribute("algo"))?.Equals("md5", StringComparison.OrdinalIgnoreCase) == true)?.Value.Trim();
            files.Add(new FeedFile(title, size, md5 is { Length: 32 } && md5.All(Uri.IsHexDigit) ? "md5:" + md5.ToLowerInvariant() : null));
        }
        return files;
    }

    /// <summary>(project, path under its files, whether the link says it's a file), or null.</summary>
    private static (string Project, string[] Path, bool IsFile)? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Host.ToLowerInvariant() is not ("sourceforge.net" or "www.sourceforge.net" or "sf.net" or "www.sf.net"))
        {
            return null;
        }

        var s = CodeHost.Segments(uri);
        return s switch
        {
            ["projects", var p] => (p, [], false),
            ["projects", var p, "files"] => (p, [], false),
            ["projects", var p, "files", "latest", ..] => (p, [], false),
            ["projects", var p, "files", .. var path, "download"] when path.Length > 0 => (p, path, true),
            ["projects", var p, "files", .. var path] when path.Length > 0 => (p, path, false),
            _ => null,
        };
    }
}
