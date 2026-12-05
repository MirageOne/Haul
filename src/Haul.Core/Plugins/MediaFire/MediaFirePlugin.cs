using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Haul.Core.Downloads;

namespace Haul.Core.Plugins.MediaFire;

public sealed record MediaFireFile(string QuickKey, string Name, long Size, string? Hash)
{
    /// <summary>Folders between the shared folder and the file, "/" between them; empty at the top.</summary>
    public string Folder { get; init; } = "";
}

/// <summary>MediaFire's public API (names, sizes, checksums, folder contents) and its file pages (the download address).</summary>
public sealed partial class MediaFireClient(HttpClient http, Uri? site = null)
{
    private const int MaxFiles = 10_000;

    private readonly Uri _site = site ?? new Uri("https://www.mediafire.com/");

    [GeneratedRegex("""<a\b[^>]*\bid\s*=\s*["']downloadButton["'][^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex DownloadButton();

    [GeneratedRegex("""\bdata-scrambled-url\s*=\s*["']([^"']+)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex ScrambledUrl();

    [GeneratedRegex("""\bhref\s*=\s*["']([^"']+)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex Href();

    [GeneratedRegex("""https?://download\d*\.mediafire\.com/[^"'\s<>]+""", RegexOptions.IgnoreCase)]
    private static partial Regex AnyDownloadUrl();

    public static Uri FileLink(string quickKey) => new($"https://www.mediafire.com/file/{quickKey}");

    public async Task<MediaFireFile> FileInfoAsync(string quickKey, CancellationToken cancellationToken)
    {
        var info = await CallAsync("file/get_info.php", $"quick_key={Uri.EscapeDataString(quickKey)}", cancellationToken).ConfigureAwait(false);
        return File(info.TryGetProperty("file_info", out var f) ? f : default)
            ?? throw new SourceException("MediaFire sent something unexpected for this file.", permanent: false);
    }

    /// <summary>A folder's name and every file in it and the folders inside it.</summary>
    public async Task<(string Name, IReadOnlyList<MediaFireFile> Files)> ListFolderAsync(string folderKey, CancellationToken cancellationToken)
    {
        var info = await CallAsync("folder/get_info.php", $"folder_key={Uri.EscapeDataString(folderKey)}", cancellationToken).ConfigureAwait(false);
        var name = info.TryGetProperty("folder_info", out var fi) ? Text(fi, "name") : "";

        var files = new List<MediaFireFile>();
        var pending = new Queue<(string Key, string Path)>([(folderKey, "")]);
        var seen = new HashSet<string>();
        while (pending.Count > 0 && files.Count < MaxFiles)
        {
            var (key, path) = pending.Dequeue();
            if (!seen.Add(key))
            {
                continue;
            }
            await foreach (var file in ContentAsync(key, "files", cancellationToken).ConfigureAwait(false))
            {
                if (File(file) is { } f)
                {
                    files.Add(f with { Folder = path });
                }
            }
            await foreach (var folder in ContentAsync(key, "folders", cancellationToken).ConfigureAwait(false))
            {
                var sub = Text(folder, "folderkey");
                if (sub.Length > 0)
                {
                    var subName = Text(folder, "name");
                    pending.Enqueue((sub, path.Length == 0 ? subName : $"{path}/{subName}"));
                }
            }
        }
        return (name.Length > 0 ? name : folderKey, files);
    }

    private async IAsyncEnumerable<JsonElement> ContentAsync(string folderKey, string type,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var chunk = 1; chunk <= 100; chunk++)
        {
            var response = await CallAsync("folder/get_content.php",
                $"folder_key={Uri.EscapeDataString(folderKey)}&content_type={type}&chunk={chunk}&chunk_size=1000&filter=public",
                cancellationToken).ConfigureAwait(false);
            if (!response.TryGetProperty("folder_content", out var content))
            {
                yield break;
            }
            if (content.TryGetProperty(type, out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in list.EnumerateArray())
                {
                    yield return entry;
                }
            }
            if (Text(content, "more_chunks") != "yes")
            {
                yield break;
            }
        }
    }

    /// <summary>The address the file page's download button points at right now (they expire).</summary>
    public async Task<Uri> DownloadUrlAsync(string quickKey, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(_site, $"file/{Uri.EscapeDataString(quickKey)}"), cancellationToken).ConfigureAwait(false);
        var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var final = response.RequestMessage?.RequestUri;
        if (final?.AbsolutePath.Contains("error.php", StringComparison.OrdinalIgnoreCase) == true
            || html.Contains("Something appears to be missing", StringComparison.OrdinalIgnoreCase)
            || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            throw new SourceException("This MediaFire file doesn't exist any more, or was removed.", permanent: true);
        }

        if (DownloadButton().Match(html) is { Success: true } button)
        {
            if (ScrambledUrl().Match(button.Value) is { Success: true } scrambled && Decode(scrambled.Groups[1].Value) is { } decoded)
            {
                return decoded;
            }
            if (Href().Match(button.Value) is { Success: true } href
                && Uri.TryCreate(WebUtility.HtmlDecode(href.Groups[1].Value), UriKind.Absolute, out var link) && link.Scheme is "https" or "http")
            {
                return link;
            }
        }
        if (AnyDownloadUrl().Match(html) is { Success: true } any && Uri.TryCreate(WebUtility.HtmlDecode(any.Value), UriKind.Absolute, out var found))
        {
            return found;
        }

        throw html.Contains("captcha", StringComparison.OrdinalIgnoreCase) || html.Contains("Just a moment", StringComparison.OrdinalIgnoreCase)
            ? new SourceException("MediaFire wants to check you're not a robot, which Haul doesn't get around. Open the link in your browser.", permanent: false)
            : new SourceException("MediaFire's page didn't show a download link for this file.", permanent: false);
    }

    private static Uri? Decode(string base64)
    {
        try
        {
            var padded = base64 + new string('=', (4 - (base64.Length % 4)) % 4);
            return Uri.TryCreate(Encoding.UTF8.GetString(Convert.FromBase64String(padded)), UriKind.Absolute, out var url)
                && url.Scheme is "https" or "http" ? url : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private async Task<JsonElement> CallAsync(string path, string query, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(_site, $"api/1.5/{path}?{query}&response_format=json"), cancellationToken).ConfigureAwait(false);
        JsonElement root;
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            root = json.RootElement.TryGetProperty("response", out var r) ? r.Clone() : default;
        }
        catch (JsonException ex)
        {
            throw new SourceException($"MediaFire answered {(int)response.StatusCode}.", permanent: false, ex);
        }

        if (root.ValueKind == JsonValueKind.Object && Text(root, "result") == "Success")
        {
            return root;
        }
        var code = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var e) && e.TryGetInt32(out var c) ? c : 0;
        throw code switch
        {
            110 => new SourceException("This MediaFire file doesn't exist any more, or was removed.", permanent: true),
            112 => new SourceException("This MediaFire folder doesn't exist any more, or was removed.", permanent: true),
            _ => new SourceException($"MediaFire: {(Text(root, "message") is { Length: > 0 } m ? m : $"error {code}")}", permanent: false),
        };
    }

    private static MediaFireFile? File(JsonElement e)
    {
        var key = Text(e, "quickkey");
        if (e.ValueKind != JsonValueKind.Object || key.Length == 0)
        {
            return null;
        }
        var size = long.TryParse(Text(e, "size"), out var s) ? s : e.TryGetProperty("size", out var n) && n.TryGetInt64(out var ns) ? ns : -1;
        var hash = Text(e, "hash").ToLowerInvariant() switch
        {
            { Length: 64 } h => "sha256:" + h,
            { Length: 32 } h => "md5:" + h,
            _ => null,
        };
        return new MediaFireFile(key, Text(e, "filename"), size, hash);
    }

    private static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
}

/// <summary>MediaFire file and folder links (a folder becomes its files, in their subfolders, with MediaFire's checksums).</summary>
public sealed class MediaFirePlugin(Uri? site = null) : ILinkPlugin
{
    public string Id => "mediafire";

    public string Name => "MediaFire";

    public string Description => "MediaFire file and folder links: a folder becomes its files, in their subfolders, each checked against MediaFire's checksum.";

    public IReadOnlyList<string> Examples =>
    [
        "https://www.mediafire.com/file/QUICKKEY/name.zip/file",
        "https://www.mediafire.com/folder/FOLDERKEY/Name",
    ];

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    /// <summary>(isFolder, key) for a MediaFire file or folder link, or null.</summary>
    public static (bool IsFolder, string Key)? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Host.ToLowerInvariant() is not ("mediafire.com" or "www.mediafire.com"))
        {
            return null;
        }
        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        (bool, string)? link = path switch
        {
            [var kind, var key, ..] when kind.ToLowerInvariant() is "file" or "file_premium" or "download" or "view" => (false, key),
            ["folder", var key, ..] => (true, key),
            [] when uri.Query.Length > 1 => (false, uri.Query[1..].Split('/', '&')[0]),
            _ => null,
        };
        return link is { } l && Regex.IsMatch(l.Item2, "^[A-Za-z0-9]{6,20}$") ? l : null;
    }

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var (isFolder, key) = Parse(uri) ?? throw new PluginException("Not a MediaFire link Haul understands.");
        var client = new MediaFireClient(context.Http, site);
        try
        {
            if (!isFolder)
            {
                var file = await client.FileInfoAsync(key, cancellationToken).ConfigureAwait(false);
                return [Link(file, null)];
            }

            var (name, files) = await client.ListFolderAsync(key, cancellationToken).ConfigureAwait(false);
            return files.Count == 0
                ? throw new PluginException("This MediaFire folder has no public files.")
                : [.. files.Select(f => Link(f, name))];
        }
        catch (SourceException ex)
        {
            throw new PluginException(ex.Message, ex);
        }
    }

    private static ResolvedLink Link(MediaFireFile file, string? package) => new(MediaFireClient.FileLink(file.QuickKey))
    {
        FileName = file.Name,
        Size = file.Size,
        ExpectedHash = file.Hash,
        Package = package,
        Folder = file.Folder.Length > 0 ? file.Folder : null,
    };
}

/// <summary>MediaFire files: the download address from the file's page, fresh for each run.</summary>
public sealed class MediaFireSource(Uri? site = null) : IDownloadSource
{
    public bool CanHandle(Uri link) => MediaFirePlugin.Parse(link) is (false, _);

    public async Task<SourceInfo> InspectAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var file = await new MediaFireClient(http, site).FileInfoAsync(Key(link), cancellationToken).ConfigureAwait(false);
        return new SourceInfo(file.Name, file.Size);
    }

    public async Task<SourceTarget> OpenAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var client = new MediaFireClient(http, site);
        var key = Key(link);
        var file = await client.FileInfoAsync(key, cancellationToken).ConfigureAwait(false);
        var url = await client.DownloadUrlAsync(key, cancellationToken).ConfigureAwait(false);
        return new SourceTarget(url, file.Name, file.Size);
    }

    private static string Key(Uri link) => MediaFirePlugin.Parse(link) is (false, var key)
        ? key
        : throw new SourceException("Not a MediaFire file link.", permanent: true);
}
