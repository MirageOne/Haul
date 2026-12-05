using System.Text.Json;
using System.Text.RegularExpressions;
using Haul.Core.Downloads;
using static Haul.Core.Plugins.FileHosts.HostJson;

namespace Haul.Core.Plugins.FileHosts;

public sealed record PCloudFile(long FileId, string Name, long Size, string Folder);

/// <summary>
/// pCloud public links: <c>showpublink</c> for names, sizes and folder contents, <c>getpublinkdownload</c> for a
/// download address, asked for only when downloading (pCloud's addresses expire, and it asks apps not to fetch
/// them for files they won't download).
/// </summary>
public sealed class PCloudClient(HttpClient http)
{
    public static readonly Uri Us = new("https://api.pcloud.com/");
    public static readonly Uri Europe = new("https://eapi.pcloud.com/");

    /// <summary>The shared item: its name, whether it's a folder, and every file in it (one, for a file link).</summary>
    public async Task<(string Name, bool IsFolder, IReadOnlyList<PCloudFile> Files)> ShowAsync(PCloudLink link, CancellationToken cancellationToken)
    {
        var root = await CallAsync(link, $"showpublink?code={Uri.EscapeDataString(link.Code)}", cancellationToken).ConfigureAwait(false);
        var metadata = root.TryGetProperty("metadata", out var m) ? m : default;
        var name = Text(metadata, "name");
        var isFolder = Flag(metadata, "isfolder");
        var files = new List<PCloudFile>();
        if (isFolder)
        {
            Collect(metadata, "", files);
        }
        else if (Number(metadata, "fileid") is var id and >= 0)
        {
            files.Add(new PCloudFile(id, name, Number(metadata, "size"), ""));
        }
        return (name.Length > 0 ? name : link.Code, isFolder, files);
    }

    private static void Collect(JsonElement folder, string path, List<PCloudFile> files)
    {
        if (!folder.TryGetProperty("contents", out var contents) || contents.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var entry in contents.EnumerateArray())
        {
            if (files.Count >= MaxFiles)
            {
                return;
            }
            var name = Text(entry, "name");
            if (Flag(entry, "isfolder"))
            {
                Collect(entry, Join(path, Clean(name)), files);
            }
            else if (Number(entry, "fileid") is var id and >= 0 && name.Length > 0)
            {
                files.Add(new PCloudFile(id, name, Number(entry, "size"), path));
            }
        }
    }

    /// <summary>Where to download the file from right now.</summary>
    public async Task<Uri> DownloadUrlAsync(PCloudLink link, CancellationToken cancellationToken)
    {
        var query = $"getpublinkdownload?code={Uri.EscapeDataString(link.Code)}" + (link.FileId is { } id ? $"&fileid={id}" : "");
        var root = await CallAsync(link, query, cancellationToken).ConfigureAwait(false);
        var path = Text(root, "path");
        var host = root.TryGetProperty("hosts", out var hosts) && hosts.ValueKind == JsonValueKind.Array
            ? hosts.EnumerateArray().Where(h => h.ValueKind == JsonValueKind.String).Select(h => h.GetString()!).FirstOrDefault(h => h.Length > 0)
            : null;
        return host is not null && path.StartsWith('/') && Uri.TryCreate($"https://{host}{path}", UriKind.Absolute, out var url)
            ? url
            : throw new SourceException("pCloud didn't give a download address for this file.", permanent: false);
    }

    private async Task<JsonElement> CallAsync(PCloudLink link, string query, CancellationToken cancellationToken)
    {
        // A link's region is a guess from its address; a code pCloud doesn't know may live in the other one.
        var first = link.Europe ? Europe : Us;
        var root = await GetAsync(http, new Uri(first, query), "pCloud", cancellationToken).ConfigureAwait(false);
        if (Number(root.Root, "result") == 7001)
        {
            root = await GetAsync(http, new Uri(link.Europe ? Us : Europe, query), "pCloud", cancellationToken).ConfigureAwait(false);
        }
        var result = Number(root.Root, "result");
        return result == 0 ? root.Root : throw Problem(result, Text(root.Root, "error"));
    }

    private static SourceException Problem(long result, string error) => result switch
    {
        7001 or 7002 or 2009 => new("This pCloud link doesn't exist any more, or was removed.", permanent: true),
        7004 => new("This pCloud link has expired.", permanent: true),
        7005 => new("This pCloud link has used up its traffic for now. Try again later.", permanent: false),
        7006 => new("This pCloud link has reached its maximum number of downloads.", permanent: true),
        7003 or 7008 or 7009 => new("This pCloud link needs a password or is limited, which Haul doesn't support. Open it in your browser.", permanent: true),
        _ => new($"pCloud: {(error.Length > 0 ? error : $"error {result}")}", permanent: false),
    };
}

/// <summary>A pCloud public link: its code, its region, and the file in a shared folder Haul picked.</summary>
public sealed record PCloudLink(string Code, bool Europe, long? FileId)
{
    public Uri ToUri() => new($"https://{(Europe ? "e" : "u")}.pcloud.link/publink/show?code={Uri.EscapeDataString(Code)}"
        + (FileId is { } id ? $"&fileid={id}" : ""));
}

/// <summary>pCloud public file and folder links (a folder becomes its files, in their subfolders).</summary>
public sealed partial class PCloudPlugin : ILinkPlugin
{
    public string Id => "pcloud";

    public string Name => "pCloud";

    public string Description => "pCloud public file and folder links: a folder becomes its files, in their subfolders. The download address is asked for when each download starts, since pCloud's expire.";

    public IReadOnlyList<string> Examples => ["https://u.pcloud.link/publink/show?code=XZ...", "https://e.pcloud.link/publink/show?code=XZ..."];

    [GeneratedRegex("^[A-Za-z0-9]{8,64}$")]
    private static partial Regex CodePattern();

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    public static PCloudLink? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
        {
            return null;
        }
        var host = uri.Host.ToLowerInvariant();
        bool europe;
        if (host is "u.pcloud.link" or "my.pcloud.com" or "pcloud.com" or "www.pcloud.com")
        {
            europe = false;
        }
        else if (host is "e.pcloud.link" or "e.pcloud.com" or "e1.pcloud.link")
        {
            europe = true;
        }
        else
        {
            return null;
        }

        // ".../publink/show?code=…", or the older "my.pcloud.com/#page=publink&code=…".
        var query = Query(uri.Query);
        if (!uri.AbsolutePath.Contains("publink", StringComparison.OrdinalIgnoreCase))
        {
            query = Query(uri.Fragment);
            if (!query.TryGetValue("page", out var page) || page != "publink")
            {
                return null;
            }
        }
        return query.TryGetValue("code", out var code) && CodePattern().IsMatch(code)
            ? new PCloudLink(code, europe, query.TryGetValue("fileid", out var f) && long.TryParse(f, out var id) && id >= 0 ? id : null)
            : null;
    }

    private static Dictionary<string, string> Query(string text) =>
        text.TrimStart('?', '#').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2)
            .GroupBy(p => p[0], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1]), StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var link = Parse(uri) ?? throw new PluginException("Not a pCloud link Haul understands.");
        try
        {
            var (name, isFolder, files) = await new PCloudClient(context.Http).ShowAsync(link with { FileId = null }, cancellationToken).ConfigureAwait(false);
            if (link.FileId is { } picked)
            {
                files = [.. files.Where(f => f.FileId == picked)];
            }
            if (files.Count == 0)
            {
                throw new PluginException(isFolder ? "This pCloud folder is empty." : "pCloud didn't list this file.");
            }
            return [.. files.Select(f => new ResolvedLink((link with { FileId = isFolder ? f.FileId : null }).ToUri())
            {
                FileName = f.Name,
                Size = f.Size,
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

/// <summary>pCloud files: a fresh download address for each run.</summary>
public sealed class PCloudSource : IDownloadSource
{
    public bool CanHandle(Uri link) => PCloudPlugin.Parse(link) is not null;

    public async Task<SourceInfo> InspectAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var file = await FileAsync(new PCloudClient(http), Parse(link), cancellationToken).ConfigureAwait(false);
        return new SourceInfo(file.Name, file.Size);
    }

    public async Task<SourceTarget> OpenAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var client = new PCloudClient(http);
        var parsed = Parse(link);
        var file = await FileAsync(client, parsed, cancellationToken).ConfigureAwait(false);
        var url = await client.DownloadUrlAsync(parsed, cancellationToken).ConfigureAwait(false);
        return new SourceTarget(url, file.Name, file.Size);
    }

    private static async Task<PCloudFile> FileAsync(PCloudClient client, PCloudLink link, CancellationToken cancellationToken)
    {
        var (_, isFolder, files) = await client.ShowAsync(link with { FileId = null }, cancellationToken).ConfigureAwait(false);
        if (isFolder && link.FileId is null)
        {
            throw new SourceException("This pCloud link is a folder. Add it with the pCloud plugin on to get its files.", permanent: true);
        }
        return (link.FileId is { } id ? files.FirstOrDefault(f => f.FileId == id) : files.FirstOrDefault())
            ?? throw new SourceException("This file isn't in the pCloud link any more.", permanent: true);
    }

    private static PCloudLink Parse(Uri link) => PCloudPlugin.Parse(link)
        ?? throw new SourceException("Not a pCloud link.", permanent: true);
}
