using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Haul.Core.Downloads;
using static Haul.Core.Plugins.FileHosts.HostJson;

namespace Haul.Core.Plugins.FileHosts;

public sealed record YandexFile(string Path, string Name, long Size, string? Hash, string Folder);

/// <summary>A Yandex Disk public link: the share's key, and a path inside a shared folder ("" for the share itself).</summary>
public sealed record YandexLink(string Host, string Kind, string Key, string Path)
{
    /// <summary>The share's own public link, which the API takes as its key.</summary>
    public string PublicKey => $"https://{Host}/{Kind}/{Key}";

    public Uri ToUri() => new(PublicKey + string.Concat(Path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => "/" + Uri.EscapeDataString(p))));
}

/// <summary>Yandex Disk's REST API for public resources: metadata (with MD5/SHA-256) and download addresses. No account needed.</summary>
public sealed class YandexDiskClient(HttpClient http)
{
    public static readonly Uri Api = new("https://cloud-api.yandex.net/v1/disk/public/");

    private const int PageSize = 200;

    /// <summary>The resource's metadata, and for a folder its items (one page).</summary>
    public async Task<JsonElement> ResourceAsync(YandexLink link, string path, int offset, CancellationToken cancellationToken) =>
        await CallAsync("resources", link, path, $"&limit={PageSize}&offset={offset}", cancellationToken).ConfigureAwait(false);

    /// <summary>The name and files behind the link: one for a file, all of a folder's (with subfolders) for a folder.</summary>
    public async Task<(string Name, bool IsFolder, IReadOnlyList<YandexFile> Files)> ListAsync(YandexLink link, CancellationToken cancellationToken)
    {
        var top = await ResourceAsync(link, link.Path, 0, cancellationToken).ConfigureAwait(false);
        var name = Text(top, "name");
        if (Text(top, "type") != "dir")
        {
            return (name, false, [File(top, link.Path, "") ?? throw new SourceException("Yandex Disk sent something unexpected for this file.", permanent: false)]);
        }

        var files = new List<YandexFile>();
        var pending = new Queue<(string Path, string Folder, JsonElement? First)>([(link.Path, "", top)]);
        while (pending.Count > 0 && files.Count < MaxFiles)
        {
            var (path, folder, first) = pending.Dequeue();
            for (var offset = 0; files.Count < MaxFiles; offset += PageSize)
            {
                var page = offset == 0 && first is { } f ? f : await ResourceAsync(link, path, offset, cancellationToken).ConfigureAwait(false);
                if (!page.TryGetProperty("_embedded", out var embedded) || !embedded.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                {
                    break;
                }
                var count = 0;
                foreach (var item in items.EnumerateArray())
                {
                    count++;
                    var itemName = Text(item, "name");
                    var itemPath = Text(item, "path") is { Length: > 0 } p ? p : $"{path.TrimEnd('/')}/{itemName}";
                    if (Text(item, "type") == "dir")
                    {
                        pending.Enqueue((itemPath, Join(folder, Clean(itemName)), null));
                    }
                    else if (File(item, itemPath, folder) is { } file)
                    {
                        files.Add(file);
                    }
                }
                if (count < PageSize || offset + count >= Number(embedded, "total"))
                {
                    break;
                }
            }
        }
        return (name.Length > 0 ? name : link.Key, true, files);
    }

    /// <summary>Where to download the resource from right now (a folder comes as a zip).</summary>
    public async Task<Uri> DownloadUrlAsync(YandexLink link, CancellationToken cancellationToken)
    {
        var root = await CallAsync("resources/download", link, link.Path, "", cancellationToken).ConfigureAwait(false);
        return Uri.TryCreate(Text(root, "href"), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
            ? url
            : throw new SourceException("Yandex Disk didn't give a download address for this file.", permanent: false);
    }

    private async Task<JsonElement> CallAsync(string endpoint, YandexLink link, string path, string extra, CancellationToken cancellationToken)
    {
        var query = $"?public_key={Uri.EscapeDataString(link.PublicKey)}" + (path.Length > 0 ? $"&path={Uri.EscapeDataString(path)}" : "") + extra;
        var (root, status) = await GetAsync(http, new Uri(Api, endpoint + query), "Yandex Disk", cancellationToken).ConfigureAwait(false);
        if ((int)status is >= 200 and < 300)
        {
            return root;
        }
        var error = Text(root, "error");
        var description = Text(root, "description") is { Length: > 0 } d ? d : Text(root, "message");
        throw status switch
        {
            HttpStatusCode.NotFound => new SourceException("This Yandex Disk link doesn't exist any more, or was removed.", permanent: true),
            HttpStatusCode.TooManyRequests => new SourceException("Yandex Disk says too many requests. Try again in a while.", permanent: false),
            HttpStatusCode.Forbidden when error.Contains("Limit", StringComparison.OrdinalIgnoreCase) =>
                new SourceException("This Yandex Disk link has reached its download limit for now. Try again later.", permanent: false),
            _ => new SourceException($"Yandex Disk: {(description.Length > 0 ? description : error.Length > 0 ? error : $"error {(int)status}")}", permanent: false),
        };
    }

    private static YandexFile? File(JsonElement e, string path, string folder)
    {
        var name = Text(e, "name");
        return name.Length == 0 ? null : new YandexFile(path, name, Number(e, "size"), Hash(Text(e, "sha256"), Text(e, "md5")), folder);
    }
}

/// <summary>Yandex Disk public file and folder links (a folder becomes its files, in their subfolders, with Yandex's checksums).</summary>
public sealed partial class YandexDiskPlugin : ILinkPlugin
{
    public string Id => "yandex-disk";

    public string Name => "Yandex Disk";

    public string Description => "Yandex Disk public file and folder links: a folder becomes its files, in their subfolders, each checked against Yandex's checksum. No account needed.";

    public IReadOnlyList<string> Examples => ["https://disk.yandex.com/d/AbCdEf123", "https://yadi.sk/i/AbCdEf123"];

    [GeneratedRegex(@"^(?:www\.)?(?:yadi\.sk|disk\.yandex\.(?:ru|com|com\.tr|kz|by|ua|az|uz|com\.am|com\.ge|co\.il|kg|lt|lv|md|tj|tm|ee|fr|de))$")]
    private static partial Regex HostPattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{4,64}$")]
    private static partial Regex KeyPattern();

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    public static YandexLink? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri || !HostPattern().IsMatch(uri.Host.ToLowerInvariant()))
        {
            return null;
        }
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (parts is not [var kind, var key, ..] || kind is not ("d" or "i") || !KeyPattern().IsMatch(key))
        {
            return null;
        }
        var path = parts.Length > 2 ? "/" + string.Join('/', parts[2..]) : "";
        return new YandexLink(uri.Host.ToLowerInvariant(), kind, key, path);
    }

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var link = Parse(uri) ?? throw new PluginException("Not a Yandex Disk link Haul understands.");
        try
        {
            var (name, isFolder, files) = await new YandexDiskClient(context.Http).ListAsync(link, cancellationToken).ConfigureAwait(false);
            return files.Count == 0
                ? throw new PluginException("This Yandex Disk folder is empty.")
                : [.. files.Select(f => new ResolvedLink((link with { Path = f.Path }).ToUri())
                {
                    FileName = f.Name,
                    Size = f.Size,
                    ExpectedHash = f.Hash,
                    Package = isFolder ? name : null,
                    Folder = f.Folder.Length > 0 ? f.Folder : null,
                })];
        }
        catch (SourceException ex)
        {
            throw new PluginException(ex.Message, ex);
        }
    }
}

/// <summary>Yandex Disk files: a fresh download address for each run (Yandex's expire).</summary>
public sealed class YandexDiskSource : IDownloadSource
{
    public bool CanHandle(Uri link) => YandexDiskPlugin.Parse(link) is not null;

    public async Task<SourceInfo> InspectAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var meta = await new YandexDiskClient(http).ResourceAsync(Parse(link), Parse(link).Path, 0, cancellationToken).ConfigureAwait(false);
        return Info(meta);
    }

    public async Task<SourceTarget> OpenAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var client = new YandexDiskClient(http);
        var parsed = Parse(link);
        var info = Info(await client.ResourceAsync(parsed, parsed.Path, 0, cancellationToken).ConfigureAwait(false));
        var url = await client.DownloadUrlAsync(parsed, cancellationToken).ConfigureAwait(false);
        return new SourceTarget(url, info.FileName, info.Size);
    }

    private static SourceInfo Info(JsonElement meta) => Text(meta, "type") == "dir"
        ? new SourceInfo(Text(meta, "name") + ".zip", -1)
        : new SourceInfo(Text(meta, "name"), Number(meta, "size"));

    private static YandexLink Parse(Uri link) => YandexDiskPlugin.Parse(link)
        ?? throw new SourceException("Not a Yandex Disk link.", permanent: true);
}
