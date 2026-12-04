namespace Haul.Core.Downloads;

public enum DuplicateKind
{
    /// <summary>The download list already has it and it hasn't finished.</summary>
    InList,

    /// <summary>The download list has it and it finished.</summary>
    Downloaded,

    /// <summary>Not in the list, but a file with the same name and size is already in the target folder.</summary>
    OnDisk,

    /// <summary>Not in the list any more, but the history says it was downloaded.</summary>
    DownloadedBefore,
}

/// <summary>Why a link counts as a duplicate: the download it matches, or the file it matches.</summary>
public sealed record Duplicate(DuplicateKind Kind, DownloadItem? Item, string? Path, HistoryEntry? Entry = null)
{
    public string Describe() => Kind switch
    {
        DuplicateKind.InList => "Already in your list",
        DuplicateKind.Downloaded => "Already downloaded",
        DuplicateKind.DownloadedBefore => $"Downloaded before, {Entry?.CompletedAt.ToLocalTime():d}",
        _ => "Already in the folder",
    };
}

public static class Duplicates
{
    /// <summary>
    /// What two links must share to be the same download: host, port and path with query. The scheme and the
    /// #fragment are left out, since http:// and https:// (or a link to a spot in the page) serve the same file.
    /// </summary>
    public static string UrlKey(Uri uri) =>
        uri.IdnHost.ToLowerInvariant() + (uri.IsDefaultPort ? "" : ":" + uri.Port) + uri.PathAndQuery;

    public static string? UrlKey(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? UrlKey(uri) : null;
}
