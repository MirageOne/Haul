namespace Haul.Core.Downloads;

/// <summary>
/// What a server says about which version of a file it's sending, so pieces of two different versions are
/// never joined into one file, even when both have the same size.
/// </summary>
public sealed record FileVersion(string? ETag, DateTimeOffset? LastModified, string Host)
{
    /// <summary>Some servers date files "now", or all to the same moment decades ago: that says nothing.</summary>
    private static readonly TimeSpan TooRecent = TimeSpan.FromMinutes(1);
    private static readonly DateTimeOffset TooOld = new(1980, 1, 3, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The version a response is for, or null when the server doesn't say.</summary>
    public static FileVersion? From(HttpResponseMessage response)
    {
        var tag = response.Headers.ETag?.Tag;
        var modified = response.Content.Headers.LastModified;
        if (modified < TooOld || modified > (response.Headers.Date ?? DateTimeOffset.UtcNow) - TooRecent)
        {
            modified = null;
        }
        return tag is null && modified is null ? null : new FileVersion(tag, modified, response.RequestMessage?.RequestUri?.Host ?? "");
    }

    /// <summary>
    /// Whether this is certainly another version than <paramref name="other"/>. The date decides before the tag,
    /// because the servers behind one site often tag the same file differently; tags of different sites aren't
    /// comparable at all.
    /// </summary>
    public bool DiffersFrom(FileVersion other)
    {
        if (ETag is not null && ETag == other.ETag)
        {
            return false;
        }
        if (LastModified is { } mine && other.LastModified is { } theirs)
        {
            return mine != theirs;
        }
        return ETag is not null && other.ETag is not null && Host.Equals(other.Host, StringComparison.OrdinalIgnoreCase);
    }
}
