using System.Text.RegularExpressions;

namespace Haul.Core.Plugins.FileHosts;

/// <summary>
/// Datanodes file links. Datanodes makes visitors without Premium wait and pass a robot check on its page, and its
/// API only serves the account's own files, so Haul doesn't fetch these itself: it opens them in Haul's browser
/// window, where the user passes the check and starts the download, and Haul takes the download over from there.
/// </summary>
public sealed partial class DatanodesPlugin : ILinkPlugin
{
    public string Id => "datanodes";

    public string Name => "Datanodes";

    public string Description => "Datanodes file links open in Haul's browser window: wait out the countdown, pass the robot check and press Download there, and Haul takes the download over.";

    public IReadOnlyList<string> Examples => ["https://datanodes.to/abc123def456/file.zip"];

    [GeneratedRegex("^[a-z0-9]{12}$")]
    private static partial Regex CodePattern();

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    /// <summary>The file's code, or null.</summary>
    public static string? Parse(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme is "http" or "https" && uri.Host.ToLowerInvariant() is "datanodes.to" or "www.datanodes.to"
        && uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is [var code, ..] && CodePattern().IsMatch(code)
            ? code
            : null;

    public Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken) =>
        throw new PluginException("Datanodes asks for a robot check: open it in Haul's browser") { OpenInBrowser = true };
}
