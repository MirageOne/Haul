using System.Net;
using System.Text.RegularExpressions;
using Haul.Core.Plugins;
using Haul.Core.Util;

namespace Haul.Core.Video;

/// <summary>Finds the HLS and DASH streams a page's video player names, to be downloaded as video files with yt-dlp.</summary>
public sealed partial class StreamsPlugin : IPagePlugin
{
    private const int Max = 20;

    [GeneratedRegex(@"[""'=\s>](?<u>[^""'\s<>()\\]+\.(?:m3u8|mpd)(?:\?[^""'\s<>\\]*)?)(?=[""'\s<>\\]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex StreamRegex();

    public string Id => "streams";

    public string Name => "Video streams on a page";

    public string Description =>
        "Paste the link of a page with a video player, and Haul finds the HLS (.m3u8) and DASH (.mpd) streams it names and saves them as video files, with yt-dlp. Copy-protected streams can't be saved.";

    /// <summary>Whether an address is a stream's playlist rather than a file.</summary>
    public static bool IsStream(Uri uri) => Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".m3u8" or ".mpd";

    public IReadOnlyList<ResolvedLink>? Extract(Uri pageUri, string html)
    {
        // Players often have the address in JSON inside a script: https:\/\/…
        var text = WebUtility.HtmlDecode(html).Replace("\\/", "/", StringComparison.Ordinal).Replace("\\u002F", "/", StringComparison.OrdinalIgnoreCase)
            .Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase);
        var streams = StreamRegex().Matches(text)
            .Select(m => Uri.TryCreate(pageUri, m.Groups["u"].Value, out var uri) && uri.Scheme is "http" or "https" ? uri : null)
            .OfType<Uri>()
            .Where(IsStream)
            .DistinctBy(u => u.AbsoluteUri)
            .Take(Max)
            .ToList();
        return streams.Count == 0 ? null : [.. streams.Select((u, i) => Link(u, Html.Title(html), pageUri.AbsoluteUri, streams.Count > 1 ? i + 1 : null))];
    }

    /// <summary>A stream as a video to download, named after the page it plays on.</summary>
    public static ResolvedLink Link(Uri stream, string? title, string? page, int? number = null)
    {
        var name = FileNames.Sanitize(title, stream.Host);
        name = name.Length > 150 ? name[..150].TrimEnd() : name;
        return new ResolvedLink(stream)
        {
            FileName = name + (number is null ? "" : $" ({number})") + ".mp4",
            Package = name,
            Handler = YtDlp.Handler,
            Referrer = page,
        };
    }
}
