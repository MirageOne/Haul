using System.Text.RegularExpressions;
using Haul.Core.Downloads;
using Haul.Core.Links;

namespace Haul.Core.Plugins.OneDrive;

/// <summary>
/// OneDrive personal share links (a folder becomes its files, in their subfolders) and SharePoint / OneDrive for
/// work or school links shared with "Anyone with the link".
/// </summary>
public sealed partial class OneDrivePlugin(OneDriveEndpoints? endpoints = null) : ILinkPlugin
{
    public string Id => "onedrive";

    public string Name => "OneDrive & SharePoint";

    public string Description =>
        "OneDrive share links (a folder becomes its files) and SharePoint or OneDrive for work or school links shared with \"Anyone with the link\". "
        + "Personal links are read the way OneDrive's own page reads them for a visitor, which Microsoft may change without notice.";

    public IReadOnlyList<string> Examples =>
    [
        "https://1drv.ms/u/c/abc123/EXAMPLE",
        "https://onedrive.live.com/?cid=ABC&resid=ABC!123&authkey=KEY",
        "https://contoso.sharepoint.com/:u:/g/personal/name_contoso_com/EXAMPLE?e=abc",
    ];

    // SharePoint share links look like /:x:/s/site/… (the letter says what kind of item: f is a folder).
    [GeneratedRegex("^/:([a-z]):/", RegexOptions.IgnoreCase)]
    private static partial Regex SharePointLinkPath();

    public bool CanHandle(Uri uri) => OneDriveClient.IsShareLink(uri) || IsSharePointLink(uri, out _);

    public static bool IsSharePointLink(Uri uri, out bool isFolder)
    {
        isFolder = false;
        if (!uri.IsAbsoluteUri || uri.Scheme != "https" || !uri.Host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var match = SharePointLinkPath().Match(uri.AbsolutePath);
        isFolder = match.Success && match.Groups[1].Value.Equals("f", StringComparison.OrdinalIgnoreCase);
        return match.Success;
    }

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        if (IsSharePointLink(uri, out var isFolder))
        {
            return [await ResolveSharePointAsync(uri, isFolder, context, cancellationToken).ConfigureAwait(false)];
        }

        var client = new OneDriveClient(context.Http, endpoints);
        try
        {
            var item = await client.GetItemAsync(uri, cancellationToken).ConfigureAwait(false);
            if (!item.IsFolder)
            {
                return [new ResolvedLink(uri) { FileName = item.Name, Size = item.Size, ExpectedHash = item.Hash }];
            }

            var files = await client.ListAsync(uri, cancellationToken).ConfigureAwait(false);
            if (files.Count == 0)
            {
                throw new PluginException("This OneDrive folder is empty, or OneDrive won't list it for visitors.");
            }
            return [.. files.Select(f => new ResolvedLink(OneDriveClient.FileInFolder(uri, f.Id))
            {
                FileName = f.Name,
                Size = f.Size,
                ExpectedHash = f.Hash,
                Package = item.Name,
                Folder = f.Folder.Length > 0 ? f.Folder : null,
            })];
        }
        catch (SourceException ex)
        {
            throw new PluginException(ex.Message, ex);
        }
    }

    /// <summary>The share link with download=1, which makes SharePoint send the file instead of its viewer.</summary>
    public static Uri SharePointDownload(Uri uri)
    {
        var query = uri.Query.TrimStart('?');
        if (query.Split('&').Any(p => p.StartsWith("download=", StringComparison.OrdinalIgnoreCase)))
        {
            query = string.Join('&', query.Split('&').Where(p => !p.StartsWith("download=", StringComparison.OrdinalIgnoreCase)));
        }
        query = query.Length == 0 ? "download=1" : query + "&download=1";
        return new UriBuilder(uri) { Query = query, Fragment = "" }.Uri;
    }

    private static async Task<ResolvedLink> ResolveSharePointAsync(Uri uri, bool isFolder, PluginContext context, CancellationToken cancellationToken)
    {
        if (isFolder)
        {
            throw new PluginException("SharePoint and OneDrive for work or school folders can't be downloaded as a whole. Open the folder and copy the files' links.");
        }

        var download = SharePointDownload(uri);
        ProbeResult probe;
        try
        {
            probe = await LinkProbe.ProbeAsync(context.Http, download, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new PluginException(ex.StatusCode is System.Net.HttpStatusCode.NotFound
                ? "This SharePoint link doesn't exist, or was turned off."
                : "SharePoint refused the link. It may need a sign-in, or not be shared with \"Anyone with the link\".", ex);
        }

        // A sign-in page instead of the file: the link isn't open to anyone.
        if (probe.ContentType is "text/html" || probe.FinalUri.AbsolutePath.Contains("/_forms/", StringComparison.OrdinalIgnoreCase)
            || probe.FinalUri.Host.Equals("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginException("This SharePoint link needs a sign-in. Only links shared with \"Anyone with the link\" can be downloaded.");
        }
        return new ResolvedLink(download) { FileName = probe.FileName, Size = probe.Size };
    }
}

/// <summary>OneDrive personal files: a fresh download address for each run (OneDrive's last about an hour).</summary>
public sealed class OneDriveSource(OneDriveEndpoints? endpoints = null) : IDownloadSource
{
    public bool CanHandle(Uri link) => OneDriveClient.IsShareLink(link);

    public async Task<SourceInfo> InspectAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var item = await FileAsync(http, link, cancellationToken).ConfigureAwait(false);
        return new SourceInfo(item.Name, item.Size);
    }

    public async Task<SourceTarget> OpenAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var item = await FileAsync(http, link, cancellationToken).ConfigureAwait(false);
        var url = item.DownloadUrl ?? throw new SourceException("OneDrive didn't give an address to download this file from.", permanent: false);
        return new SourceTarget(url, item.Name, item.Size);
    }

    private async Task<OneDriveItem> FileAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var item = await new OneDriveClient(http, endpoints).GetItemAsync(link, cancellationToken).ConfigureAwait(false);
        return item.IsFolder
            ? throw new SourceException("This OneDrive link is a folder. Add it in the link grabber with the OneDrive plugin on, and its files are listed.", permanent: true)
            : item;
    }
}
