using System.Text.RegularExpressions;
using System.Web;

namespace Haul.Core.Plugins;

/// <summary>
/// Share links from cloud storage open a preview page; this turns them into the provider's own direct
/// download link. Only works for files shared publicly ("anyone with the link").
/// </summary>
public sealed partial class CloudSharePlugin : ILinkPlugin
{
    public string Id => "cloud-share";

    public string Name => "Cloud share links";

    public string Description =>
        "Dropbox and Google Drive links that are shared with \"anyone with the link\" download the file instead of the preview page.";

    public IReadOnlyList<string> Examples =>
    [
        "https://www.dropbox.com/scl/fi/abc123/report.pdf?rlkey=xyz&dl=0",
        "https://drive.google.com/file/d/FILE_ID/view?usp=sharing",
    ];

    [GeneratedRegex(@"^/(?:file/d/|uc$|open$)", RegexOptions.IgnoreCase)]
    private static partial Regex DrivePath();

    public bool CanHandle(Uri uri) => Transform(uri) is not null || IsDriveFolder(uri);

    public Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        if (IsDriveFolder(uri))
        {
            throw new PluginException("Google Drive folders can't be downloaded as a whole. Open the folder and copy the links of the files.");
        }

        var direct = Transform(uri) ?? throw new PluginException("Not a share link Haul understands.");
        return Task.FromResult<IReadOnlyList<ResolvedLink>>([new ResolvedLink(direct)]);
    }

    /// <summary>The direct download link for a share link, or null if it isn't one.</summary>
    public static Uri? Transform(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();

        if (host is "dropbox.com" or "www.dropbox.com"
            && (uri.AbsolutePath.StartsWith("/s/") || uri.AbsolutePath.StartsWith("/scl/fi/") || uri.AbsolutePath.StartsWith("/sh/") || uri.AbsolutePath.StartsWith("/scl/fo/")))
        {
            var query = HttpUtility.ParseQueryString(uri.Query);
            if (query["dl"] == "1")
            {
                return null; // already direct
            }
            query["dl"] = "1";
            return new UriBuilder(uri) { Host = "www.dropbox.com", Query = query.ToString() }.Uri;
        }

        if (host is "drive.google.com" or "docs.google.com" && DrivePath().IsMatch(uri.AbsolutePath))
        {
            var id = DriveFileId(uri);
            return id is null ? null : new Uri($"https://drive.usercontent.google.com/download?id={Uri.EscapeDataString(id)}&export=download&confirm=t");
        }

        return null;
    }

    private static string? DriveFileId(Uri uri)
    {
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 && parts[0] == "file" && parts[1] == "d")
        {
            return parts[2];
        }

        return HttpUtility.ParseQueryString(uri.Query)["id"];
    }

    private static bool IsDriveFolder(Uri uri) =>
        uri.Host.Equals("drive.google.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.Contains("/folders/", StringComparison.OrdinalIgnoreCase);
}
