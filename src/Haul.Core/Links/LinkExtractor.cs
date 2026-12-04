using System.Net;
using System.Text.RegularExpressions;

namespace Haul.Core.Links;

/// <summary>Finds downloadable links in pasted text, HTML or clipboard content.</summary>
public static partial class LinkExtractor
{
    [GeneratedRegex(@"https?://[^\s<>""'`{}|\\^]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(\.part\d+\.rar|\.r\d{2}|\.z\d{2}|\.\d{3}|\.tar\.gz|\.tar\.xz|\.tar\.bz2|\.[a-z0-9]{1,5})$", RegexOptions.IgnoreCase)]
    private static partial Regex ExtensionRegex();

    /// <summary>Distinct http(s) links in the order they first appear.</summary>
    public static IReadOnlyList<Uri> Extract(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var decoded = WebUtility.HtmlDecode(text);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Uri>();

        foreach (Match match in UrlRegex().Matches(decoded))
        {
            var candidate = TrimTrailing(match.Value);
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                && !string.IsNullOrEmpty(uri.Host)
                && seen.Add(uri.AbsoluteUri))
            {
                result.Add(uri);
            }
        }

        return result;
    }

    /// <summary>
    /// A package name for a file, so that "Movie.part1.rar" and "Movie.part2.rar" land together.
    /// </summary>
    public static string SuggestPackage(string fileName)
    {
        var stem = ExtensionRegex().Replace(fileName, "");
        stem = stem.Trim(' ', '.', '-', '_');
        return stem.Length == 0 ? fileName : stem;
    }

    private static string TrimTrailing(string url)
    {
        // Sentence punctuation and unbalanced closing brackets are not part of the link.
        while (url.Length > 0)
        {
            var last = url[^1];
            if (last is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"' or '*')
            {
                url = url[..^1];
            }
            else if (last == ')' && url.Count(c => c == '(') < url.Count(c => c == ')'))
            {
                url = url[..^1];
            }
            else if (last == ']' && url.Count(c => c == '[') < url.Count(c => c == ']'))
            {
                url = url[..^1];
            }
            else
            {
                break;
            }
        }

        return url;
    }
}
