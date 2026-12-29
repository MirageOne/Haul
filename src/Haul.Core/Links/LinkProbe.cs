using System.Net;
using System.Net.Http.Headers;
using Haul.Core.Util;

namespace Haul.Core.Links;

public sealed record ProbeResult(Uri FinalUri, string FileName, long Size, bool SupportsRanges, string? ContentType,
    Downloads.FileVersion? Version = null);

/// <summary>Asks a server what a link points at, without downloading it.</summary>
public static class LinkProbe
{
    private static readonly Dictionary<string, string> ExtensionByContentType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/zip"] = ".zip",
        ["application/pdf"] = ".pdf",
        ["application/x-msdownload"] = ".exe",
        ["application/x-7z-compressed"] = ".7z",
        ["application/vnd.rar"] = ".rar",
        ["application/gzip"] = ".gz",
        ["application/json"] = ".json",
        ["text/html"] = ".html",
        ["text/plain"] = ".txt",
        ["image/jpeg"] = ".jpg",
        ["image/png"] = ".png",
        ["image/gif"] = ".gif",
        ["image/webp"] = ".webp",
        ["video/mp4"] = ".mp4",
        ["video/webm"] = ".webm",
        ["audio/mpeg"] = ".mp3",
    };

    public static async Task<ProbeResult> ProbeAsync(HttpClient http, Uri uri, CancellationToken cancellationToken,
        IReadOnlyList<Downloads.IDownloadSource>? sources = null)
    {
        if (Downloads.DownloadSources.For(uri, sources) is { } source)
        {
            // The site gives a temporary address and maybe encoded bytes: ask it, and keep the link as the address.
            var info = await source.InspectAsync(http, uri, cancellationToken).ConfigureAwait(false);
            return new ProbeResult(uri, FileNames.Sanitize(info.FileName, uri.Host), info.Size, info.Size > 0, null);
        }

        // A one-byte range request tells us the size and whether ranges work in a single round trip,
        // and works on servers that reject HEAD.
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        var finalUri = response.RequestMessage?.RequestUri ?? uri;
        long size = -1;
        var ranges = false;

        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var contentRange = response.Content.Headers.ContentRange;
            if (contentRange?.Length is long length)
            {
                size = length;
                ranges = true;
            }
        }
        else if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // Typical for an empty file.
            size = response.Content.Headers.ContentRange?.Length ?? 0;
        }
        else
        {
            response.EnsureSuccessStatusCode();
            size = response.Content.Headers.ContentLength ?? -1;
        }

        var contentType = response.Content.Headers.ContentType?.MediaType;
        var name = FileNames.FromContentDisposition(response.Content.Headers.ContentDisposition)
            ?? FileNames.FromUrl(finalUri)
            ?? FileNames.FromUrl(uri);

        name = FileNames.Sanitize(name, finalUri.Host);
        if (!Path.HasExtension(name) && contentType is not null && ExtensionByContentType.TryGetValue(contentType, out var ext))
        {
            name += ext;
        }

        return new ProbeResult(finalUri, name, size, ranges, contentType, Downloads.FileVersion.From(response));
    }
}
