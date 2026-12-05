using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Haul.Core.Downloads;
using static Haul.Core.Plugins.FileHosts.HostJson;

namespace Haul.Core.Plugins.FileHosts;

public sealed record PixelDrainFile(string Id, string Name, long Size, string? Hash);

/// <summary>PixelDrain's public API: file details (with SHA-256) and lists.</summary>
public sealed class PixelDrainClient(HttpClient http)
{
    public static readonly Uri Site = new("https://pixeldrain.com/");

    public static Uri FileLink(string id) => new(Site, $"u/{id}");

    public static Uri DownloadUrl(string id) => new(Site, $"api/file/{id}?download");

    public async Task<PixelDrainFile> FileAsync(string id, CancellationToken cancellationToken)
    {
        var info = await CallAsync($"api/file/{id}/info", cancellationToken).ConfigureAwait(false);
        return File(info) ?? throw new SourceException("PixelDrain sent something unexpected for this file.", permanent: false);
    }

    /// <summary>The file's details, and a reason it can't be downloaded right now, or null when it can.</summary>
    public async Task<(PixelDrainFile File, string? Blocked)> CheckAsync(string id, CancellationToken cancellationToken)
    {
        var info = await CallAsync($"api/file/{id}/info", cancellationToken).ConfigureAwait(false);
        var file = File(info) ?? throw new SourceException("PixelDrain sent something unexpected for this file.", permanent: false);
        var availability = Text(info, "availability");
        return (file, availability.Length > 0 ? availability
            : info.TryGetProperty("can_download", out var can) && can.ValueKind == JsonValueKind.False ? "cannot_download" : null);
    }

    public async Task<(string Title, IReadOnlyList<PixelDrainFile> Files)> ListAsync(string id, CancellationToken cancellationToken)
    {
        var list = await CallAsync($"api/list/{id}", cancellationToken).ConfigureAwait(false);
        var files = list.TryGetProperty("files", out var f) && f.ValueKind == JsonValueKind.Array
            ? f.EnumerateArray().Select(File).OfType<PixelDrainFile>().Take(MaxFiles).ToList()
            : [];
        return (Text(list, "title") is { Length: > 0 } t ? t : id, files);
    }

    private async Task<JsonElement> CallAsync(string path, CancellationToken cancellationToken)
    {
        var (root, status) = await GetAsync(http, new Uri(Site, path), "PixelDrain", cancellationToken).ConfigureAwait(false);
        if ((int)status is >= 200 and < 300 && !(root.ValueKind == JsonValueKind.Object && root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.False))
        {
            return root;
        }
        throw Problem(Text(root, "value"), Text(root, "message"), status);
    }

    /// <summary>What to tell the user about one of PixelDrain's reasons for refusing a download.</summary>
    public static SourceException Problem(string value, string message = "", HttpStatusCode status = HttpStatusCode.Forbidden) => value switch
    {
        "not_found" or "file_not_found" or "list_not_found" => new("This PixelDrain link doesn't exist any more, or was removed.", permanent: true),
        _ when value.EndsWith("_captcha_required", StringComparison.Ordinal) => new(
            $"PixelDrain wants a captcha solved before this download ({Reason(value)}). Haul doesn't solve captchas: open the link in your browser, or try again later.",
            permanent: false),
        "transfer_limit_exceeded" or "download_limit_exceeded" => new("You've reached PixelDrain's free download limit. Try again later, or download it in your browser.", permanent: false),
        "max_concurrent_downloads" => new("PixelDrain allows only a few downloads at once. Wait for the others to finish.", permanent: false),
        "hotlink_detected" => new("PixelDrain refused the download because it looked like a hotlink. Open the link in your browser.", permanent: false),
        "cannot_download" => new("PixelDrain doesn't let this file be downloaded.", permanent: true),
        _ when status == HttpStatusCode.NotFound => new("This PixelDrain link doesn't exist any more, or was removed.", permanent: true),
        _ => new($"PixelDrain: {(message.Length > 0 ? message : value.Length > 0 ? value : $"error {(int)status}")}", permanent: false),
    };

    private static string Reason(string value) => value switch
    {
        "ip_download_limited_captcha_required" => "too many downloads from your connection",
        "file_rate_limited_captcha_required" => "this file is downloaded a lot",
        "virus_detected_captcha_required" => "it may contain a virus",
        "server_overload_captcha_required" => "PixelDrain is busy",
        _ => value.Replace('_', ' '),
    };

    private static PixelDrainFile? File(JsonElement e)
    {
        var id = Text(e, "id");
        return e.ValueKind == JsonValueKind.Object && PixelDrainPlugin.IsId(id)
            ? new PixelDrainFile(id, Text(e, "name") is { Length: > 0 } n ? n : id, Number(e, "size"), Hash(Text(e, "hash_sha256"), null))
            : null;
    }
}

/// <summary>PixelDrain file and list links, checked against PixelDrain's SHA-256.</summary>
public sealed partial class PixelDrainPlugin : ILinkPlugin
{
    public string Id => "pixeldrain";

    public string Name => "PixelDrain";

    public string Description => "PixelDrain file and list links: a list becomes its files, each checked against PixelDrain's SHA-256. When PixelDrain asks for a captcha, Haul says so instead of downloading.";

    public IReadOnlyList<string> Examples => ["https://pixeldrain.com/u/abc123", "https://pixeldrain.com/l/abc123"];

    [GeneratedRegex("^[A-Za-z0-9_-]{4,32}$")]
    private static partial Regex IdPattern();

    public static bool IsId(string id) => IdPattern().IsMatch(id);

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    /// <summary>(isList, id) for a PixelDrain file or list link, or null.</summary>
    public static (bool IsList, string Id)? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Host.ToLowerInvariant() is not ("pixeldrain.com" or "www.pixeldrain.com" or "pixeldrain.net" or "pixeldra.in"))
        {
            return null;
        }
        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        (bool, string)? link = path switch
        {
            ["u", var id, ..] => (false, id),
            ["l", var id, ..] => (true, id),
            ["api", "file", var id, ..] => (false, id),
            ["api", "list", var id, ..] => (true, id),
            _ => null,
        };
        return link is { } l && IsId(l.Item2) ? l : null;
    }

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var (isList, id) = Parse(uri) ?? throw new PluginException("Not a PixelDrain link Haul understands.");
        var client = new PixelDrainClient(context.Http);
        try
        {
            if (!isList)
            {
                return [Link(await client.FileAsync(id, cancellationToken).ConfigureAwait(false), null)];
            }
            var (title, files) = await client.ListAsync(id, cancellationToken).ConfigureAwait(false);
            return files.Count == 0
                ? throw new PluginException("This PixelDrain list is empty.")
                : [.. files.Select(f => Link(f, title))];
        }
        catch (SourceException ex)
        {
            throw new PluginException(ex.Message, ex);
        }
    }

    private static ResolvedLink Link(PixelDrainFile file, string? package) => new(PixelDrainClient.FileLink(file.Id))
    {
        FileName = file.Name,
        Size = file.Size,
        ExpectedHash = file.Hash,
        Package = package,
    };
}

/// <summary>PixelDrain files: checks the file can be downloaded right now (no captcha, no limit), then downloads it.</summary>
public sealed class PixelDrainSource : IDownloadSource
{
    public bool CanHandle(Uri link) => PixelDrainPlugin.Parse(link) is (false, _);

    public async Task<SourceInfo> InspectAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var file = await new PixelDrainClient(http).FileAsync(Id(link), cancellationToken).ConfigureAwait(false);
        return new SourceInfo(file.Name, file.Size);
    }

    public async Task<SourceTarget> OpenAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var (file, blocked) = await new PixelDrainClient(http).CheckAsync(Id(link), cancellationToken).ConfigureAwait(false);
        return blocked is null
            ? new SourceTarget(PixelDrainClient.DownloadUrl(file.Id), file.Name, file.Size)
            : throw PixelDrainClient.Problem(blocked);
    }

    private static string Id(Uri link) => PixelDrainPlugin.Parse(link) is (false, var id)
        ? id
        : throw new SourceException("Not a PixelDrain file link.", permanent: true);
}
