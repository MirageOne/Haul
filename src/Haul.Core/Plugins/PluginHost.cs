using System.Net.Http.Headers;
using System.Text;

namespace Haul.Core.Plugins;

public enum ResolutionKind
{
    /// <summary>No plugin applied: download the link as it is.</summary>
    Direct,

    /// <summary>A plugin turned the link into these files.</summary>
    Expanded,
}

public sealed record Resolution(ResolutionKind Kind, IReadOnlyList<ResolvedLink> Links, string? PluginName)
{
    public static Resolution Direct(Uri uri) => new(ResolutionKind.Direct, [new ResolvedLink(uri)], null);
}

/// <summary>Runs the enabled plugins over a link.</summary>
public sealed class PluginHost(HttpClient http, Func<string, bool> isEnabled)
{
    private const int MaxPageBytes = 4 * 1024 * 1024;

    private readonly PluginContext _context = new(http);

    public IReadOnlyList<ILinkPlugin> LinkPlugins { get; init; } = BuiltInPlugins.Link();

    public IReadOnlyList<IPagePlugin> PagePlugins { get; init; } = BuiltInPlugins.Page();

    public async Task<Resolution> ResolveAsync(Uri uri, CancellationToken cancellationToken)
    {
        var linkPlugin = LinkPlugins.FirstOrDefault(p => isEnabled(p.Id) && p.CanHandle(uri));
        if (linkPlugin is not null)
        {
            var links = await linkPlugin.ResolveAsync(uri, _context, cancellationToken).ConfigureAwait(false);
            if (links.Count == 0)
            {
                throw new PluginException($"{linkPlugin.Name} found no files behind this link.");
            }
            return new Resolution(ResolutionKind.Expanded, links, linkPlugin.Name);
        }

        var pagePlugins = PagePlugins.Where(p => isEnabled(p.Id)).ToList();
        if (pagePlugins.Count > 0)
        {
            var html = await TryReadHtmlAsync(uri, cancellationToken).ConfigureAwait(false);
            if (html is not null)
            {
                // A page can both play streams and link to files: those come together.
                IReadOnlyList<ResolvedLink> streams = [];
                var by = "";
                foreach (var plugin in pagePlugins)
                {
                    var links = plugin.Extract(uri, html);
                    if (links is not { Count: > 0 })
                    {
                        continue;
                    }
                    if (plugin is not Video.StreamsPlugin)
                    {
                        return new Resolution(ResolutionKind.Expanded, [.. streams, .. links], streams.Count > 0 ? by : plugin.Name);
                    }
                    (streams, by) = (links, plugin.Name);
                }
                if (streams.Count > 0)
                {
                    return new Resolution(ResolutionKind.Expanded, streams, by);
                }
            }
        }

        return Resolution.Direct(uri);
    }

    /// <summary>The page's HTML if the link is a web page, otherwise null (without downloading the file).</summary>
    private async Task<string?> TryReadHtmlAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode || type is not ("text/html" or "application/xhtml+xml"))
            {
                return null;
            }

            if (response.Content.Headers.ContentLength > MaxPageBytes)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[MaxPageBytes];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
            }

            var encoding = GetEncoding(response.Content.Headers.ContentType);
            return encoding.GetString(buffer, 0, total);
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    private static Encoding GetEncoding(MediaTypeHeaderValue? type)
    {
        try
        {
            return type?.CharSet is { Length: > 0 } charset ? Encoding.GetEncoding(charset.Trim('"')) : Encoding.UTF8;
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }
}

public static class BuiltInPlugins
{
    public static IReadOnlyList<ILinkPlugin> Link() =>
    [
        new GitHubPlugin(),
        new CloudSharePlugin(),
        new Mega.MegaPlugin(),
        new OneDrive.OneDrivePlugin(),
        new MediaFire.MediaFirePlugin(),
        new FileHosts.PixelDrainPlugin(),
        new FileHosts.GoFilePlugin(),
        new FileHosts.PCloudPlugin(),
        new FileHosts.YandexDiskPlugin(),
        new FileHosts.DatanodesPlugin(),
        new CodeHosts.GitLabPlugin(),
        new CodeHosts.GiteaPlugin(),
        new CodeHosts.BitbucketPlugin(),
        new CodeHosts.SourceForgePlugin(),
        new HuggingFacePlugin(),
        new InternetArchivePlugin(),
        new MetalinkPlugin(),
    ];

    public static IReadOnlyList<IPagePlugin> Page() =>
    [
        new DirectoryListingPlugin(),
        new Video.StreamsPlugin(),
        new PageLinksPlugin(),
    ];
}
