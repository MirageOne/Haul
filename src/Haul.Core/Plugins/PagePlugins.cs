using System.Net;
using System.Text.RegularExpressions;
using Haul.Core.Util;

namespace Haul.Core.Plugins;

internal static partial class Html
{
    [GeneratedRegex(@"href\s*=\s*(?:""(?<u>[^""]*)""|'(?<u>[^']*)'|(?<u>[^\s>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex HrefRegex();

    [GeneratedRegex(@"<title[^>]*>(?<t>[^<]*)</title>", RegexOptions.IgnoreCase)]
    private static partial Regex TitleRegex();

    public static IEnumerable<Uri> Links(Uri baseUri, string html)
    {
        foreach (Match m in HrefRegex().Matches(html))
        {
            var raw = WebUtility.HtmlDecode(m.Groups["u"].Value).Trim();
            if (raw.Length == 0 || raw.StartsWith('#') || raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Uri.TryCreate(baseUri, raw, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                yield return new UriBuilder(uri) { Fragment = "" }.Uri;
            }
        }
    }

    public static string? Title(string html)
    {
        var m = TitleRegex().Match(html);
        return m.Success ? WebUtility.HtmlDecode(m.Groups["t"].Value).Trim() : null;
    }
}

/// <summary>A web server's folder listing ("Index of /…") becomes every file in that folder.</summary>
public sealed class DirectoryListingPlugin : IPagePlugin
{
    public string Id => "directory-listing";

    public string Name => "Folder listings";

    public string Description =>
        "A web server's \"Index of /…\" folder page becomes every file in that folder (subfolders are not entered).";

    public IReadOnlyList<ResolvedLink>? Extract(Uri pageUri, string html)
    {
        var title = Html.Title(html) ?? "";
        var isListing = title.StartsWith("Index of", StringComparison.OrdinalIgnoreCase)
            || html.Contains("<h1>Index of", StringComparison.OrdinalIgnoreCase)
            || html.Contains("[To Parent Directory]", StringComparison.OrdinalIgnoreCase);
        if (!isListing)
        {
            return null;
        }

        // Relative links in a listing are relative to the folder.
        var folder = pageUri.AbsolutePath.EndsWith('/') ? pageUri : new UriBuilder(pageUri) { Path = pageUri.AbsolutePath + "/" }.Uri;
        var package = FileNames.Sanitize(Uri.UnescapeDataString(folder.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? ""), folder.Host);

        return Html.Links(folder, html)
            .Where(u => u.Host == folder.Host
                && u.AbsolutePath.StartsWith(folder.AbsolutePath, StringComparison.Ordinal)
                && u.AbsolutePath.Length > folder.AbsolutePath.Length
                && !u.AbsolutePath.EndsWith('/')
                && string.IsNullOrEmpty(u.Query))
            .DistinctBy(u => u.AbsoluteUri)
            .Take(1000)
            .Select(u => new ResolvedLink(u) { Package = package })
            .ToList();
    }
}

/// <summary>Any other web page becomes the downloadable files it links to (archives, installers, videos, documents…).</summary>
public sealed class PageLinksPlugin : IPagePlugin
{
    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".xz", ".bz2", ".zst", ".iso", ".img", ".dmg",
        ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".apk", ".deb", ".rpm", ".appimage", ".torrent",
        ".pdf", ".epub", ".mobi", ".docx", ".xlsx", ".pptx", ".csv",
        ".mp4", ".mkv", ".webm", ".avi", ".mov", ".m4v", ".mp3", ".flac", ".wav", ".ogg", ".m4a", ".opus",
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bin",
    };

    public string Id => "page-links";

    public string Name => "Files linked on a page";

    public string Description =>
        "Paste the link of an ordinary web page and Haul lists the files it links to — archives, installers, videos, music, documents and images.";

    public IReadOnlyList<ResolvedLink>? Extract(Uri pageUri, string html)
    {
        var package = FileNames.Sanitize(Html.Title(html), pageUri.Host);
        var links = Html.Links(pageUri, html)
            .Where(u => FileExtensions.Contains(Path.GetExtension(u.AbsolutePath)))
            .DistinctBy(u => u.AbsoluteUri)
            .Take(500)
            .Select(u => new ResolvedLink(u) { Package = package })
            .ToList();
        return links.Count > 0 ? links : null;
    }
}
