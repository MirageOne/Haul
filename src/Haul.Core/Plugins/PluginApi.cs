namespace Haul.Core.Plugins;

/// <summary>A file a plugin found behind a link.</summary>
public sealed record ResolvedLink(Uri Url)
{
    public string? FileName { get; init; }

    /// <summary>Size in bytes, or -1 when unknown.</summary>
    public long Size { get; init; } = -1;

    public string? Package { get; init; }

    /// <summary>"sha256:..." etc., verified after the download.</summary>
    public string? ExpectedHash { get; init; }

    /// <summary>A folder inside the package to save it in ("Photos/2024"), keeping a shared folder's layout.</summary>
    public string? Folder { get; init; }

    /// <summary>The helper program that downloads it ("yt-dlp" for videos), or null for Haul's own downloader.</summary>
    public string? Handler { get; init; }

    /// <summary>The page it plays on, for streams: many sites only send them to their own page.</summary>
    public string? Referrer { get; init; }
}

/// <summary>
/// Turns a link the user pasted into the files behind it, e.g. a GitHub release page into its assets,
/// or a cloud-storage share link into a direct download link.
/// </summary>
public interface ILinkPlugin
{
    /// <summary>Stable id used in settings.</summary>
    string Id { get; }

    string Name { get; }

    string Description { get; }

    /// <summary>A few example links this plugin understands, shown in the UI.</summary>
    IReadOnlyList<string> Examples { get; }

    bool CanHandle(Uri uri);

    Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Looks inside a web page the user pasted (when no link plugin claimed it) and pulls out the files it
/// links to, e.g. a server's folder listing.
/// </summary>
public interface IPagePlugin
{
    string Id { get; }

    string Name { get; }

    string Description { get; }

    /// <summary>Returns the files on the page, or null when the page is not this plugin's kind.</summary>
    IReadOnlyList<ResolvedLink>? Extract(Uri pageUri, string html);
}

/// <summary>What plugins may use: an HTTP client that already adds account credentials.</summary>
public sealed class PluginContext(HttpClient http)
{
    public HttpClient Http { get; } = http;

    public async Task<string> GetStringAsync(Uri uri, CancellationToken cancellationToken, string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (accept is not null)
        {
            request.Headers.Accept.ParseAdd(accept);
        }

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new PluginException(response.StatusCode switch
            {
                System.Net.HttpStatusCode.NotFound => "Not found. The link may be wrong, or it is private and needs an account.",
                System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                    "Access denied. Add an account for this site in Plugins, or the site's rate limit was reached.",
                _ => $"The site answered {(int)response.StatusCode} ({response.StatusCode}).",
            });
        }

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>A plugin could not resolve a link; the message is shown to the user.</summary>
public sealed class PluginException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The page needs a person (a robot check, a countdown): Haul offers to open it in its browser window.</summary>
    public bool OpenInBrowser { get; init; }
}
