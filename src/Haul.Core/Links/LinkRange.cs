using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Haul.Core.Util;

namespace Haul.Core.Links;

/// <summary>
/// A link that stands for a numbered (or lettered) series: <c>https://site/img_[001-200].jpg</c> is 200 links.
/// A number written with leading zeros keeps its width. Several ranges in one link give every combination.
/// </summary>
/// <param name="Pattern">The link as written, with its ranges.</param>
/// <param name="Count">How many links it stands for.</param>
/// <param name="Links">Them, in order; empty when there are more than <see cref="Max"/>.</param>
/// <param name="Package">A name for them together.</param>
public sealed partial record LinkRange(string Pattern, long Count, IReadOnlyList<string> Links, string Package)
{
    /// <summary>More links than this at once is surely a slip.</summary>
    public const int Max = 5000;

    [GeneratedRegex(@"\[(?:(?<a>\d{1,9})-(?<b>\d{1,9})|(?<a>[a-z])-(?<b>[a-z])|(?<a>[A-Z])-(?<b>[A-Z]))\]")]
    private static partial Regex RangeRegex();

    /// <summary>The ranges among the links in some text, and the text without them.</summary>
    public static (IReadOnlyList<LinkRange> Ranges, string Remaining) Find(string? text)
    {
        var decoded = WebUtility.HtmlDecode(text ?? "");
        var ranges = new List<LinkRange>();
        var rest = LinkExtractor.UrlRegex().Replace(decoded, match =>
        {
            var url = LinkExtractor.TrimTrailing(match.Value);
            if (Parse(url) is not { } range)
            {
                return match.Value;
            }
            if (ranges.All(r => r.Pattern != range.Pattern))
            {
                ranges.Add(range);
            }
            return " ";
        });
        return (ranges, ranges.Count == 0 ? text ?? "" : rest);
    }

    private static LinkRange? Parse(string url)
    {
        var parts = new List<(string Before, IReadOnlyList<string> Values)>();
        long count = 1;
        var at = 0;
        foreach (Match match in RangeRegex().Matches(url))
        {
            string a = match.Groups["a"].Value, b = match.Groups["b"].Value;
            var letters = !char.IsAsciiDigit(a[0]);
            long from = letters ? a[0] : long.Parse(a, CultureInfo.InvariantCulture), to = letters ? b[0] : long.Parse(b, CultureInfo.InvariantCulture);
            var size = Math.Abs(to - from) + 1;
            count = Math.Min(count * size, long.MaxValue / 1_000_000_000);
            var width = a[0] == '0' || b[0] == '0' ? Math.Max(a.Length, b.Length) : 1;
            parts.Add((url[at..match.Index], count > Max ? [] :
                [.. Enumerable.Range(0, (int)size).Select(i => from + (to < from ? -i : i))
                    .Select(n => letters ? ((char)n).ToString() : n.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0'))]));
            at = match.Index + match.Length;
        }
        if (count < 2)
        {
            return null;
        }

        IReadOnlyList<string> links = [];
        if (count <= Max)
        {
            IEnumerable<string> built = [""];
            foreach (var (before, values) in parts)
            {
                built = [.. built.SelectMany(start => values.Select(v => start + before + v))];
            }
            links = [.. built.Select(start => start + url[at..])];
            if (!Uri.TryCreate(links[0], UriKind.Absolute, out _))
            {
                return null;
            }
        }
        return new LinkRange(url, count, links, PackageFor(url));
    }

    /// <summary>"img_[001-200].jpg" → "img"; the folder or site when only the range tells the files apart.</summary>
    private static string PackageFor(string url)
    {
        if (!Uri.TryCreate(RangeRegex().Replace(url, ""), UriKind.Absolute, out var uri))
        {
            return "Links";
        }
        var name = FileNames.FromUrl(uri) ?? "";
        var stem = Path.GetFileNameWithoutExtension(name).Trim(' ', '.', '-', '_');
        if (stem.Length == 0)
        {
            var folders = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            stem = folders.Length > 1 ? Uri.UnescapeDataString(folders[^2]) : uri.Host;
        }
        return FileNames.Sanitize(stem, uri.Host);
    }
}
