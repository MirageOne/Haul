using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Haul.Core.Downloads;
using static Haul.Core.Plugins.FileHosts.HostJson;

namespace Haul.Core.Plugins.FileHosts;

/// <summary>
/// GoFile folder links, through GoFile's official API. GoFile opens its API's listings to premium accounts only,
/// so this needs the user's own GoFile API token, added as an account for gofile.io; Haul then sends it to
/// GoFile's API and its download servers.
/// </summary>
public sealed partial class GoFilePlugin : ILinkPlugin
{
    public static readonly Uri Api = new("https://api.gofile.io/");

    private const int PageSize = 1000;

    public string Id => "gofile";

    public string Name => "GoFile";

    public string Description => "GoFile folder links: the folder becomes its files, in their subfolders, each checked against GoFile's MD5. GoFile opens its API to premium accounts only: add your GoFile API token (from your GoFile profile) as an account for gofile.io.";

    public IReadOnlyList<string> Examples => ["https://gofile.io/d/AbC123"];

    [GeneratedRegex("^[A-Za-z0-9-]{4,40}$")]
    private static partial Regex CodePattern();

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    /// <summary>The folder's code or ID, or null.</summary>
    public static string? Parse(Uri uri) =>
        uri.IsAbsoluteUri && uri.Host.ToLowerInvariant() is "gofile.io" or "www.gofile.io"
        && uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is ["d", var code] && CodePattern().IsMatch(code)
            ? code
            : null;

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var code = Parse(uri) ?? throw new PluginException("Not a GoFile link Haul understands.");
        try
        {
            var (name, top) = await FolderAsync(context.Http, code, cancellationToken).ConfigureAwait(false);
            var links = new List<ResolvedLink>();
            var pending = new Queue<(List<JsonElement> Children, string Folder)>([(top, "")]);
            while (pending.Count > 0 && links.Count < MaxFiles)
            {
                var (children, folder) = pending.Dequeue();
                foreach (var child in children)
                {
                    var childName = Text(child, "name");
                    if (Text(child, "type") == "folder")
                    {
                        // Deep folders come without their contents; ask for those.
                        var inner = child.TryGetProperty("children", out var c) && c.ValueKind == JsonValueKind.Object
                            ? [.. c.EnumerateObject().Select(p => p.Value)]
                            : (await FolderAsync(context.Http, Text(child, "id"), cancellationToken).ConfigureAwait(false)).Children;
                        pending.Enqueue((inner, Join(folder, Clean(childName))));
                    }
                    else if (Uri.TryCreate(Text(child, "link"), UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps && childName.Length > 0)
                    {
                        links.Add(new ResolvedLink(link)
                        {
                            FileName = childName,
                            Size = Number(child, "size"),
                            ExpectedHash = Hash(null, Text(child, "md5")),
                            Package = name,
                            Folder = folder.Length > 0 ? folder : null,
                        });
                    }
                }
            }
            return links.Count == 0 ? throw new PluginException("This GoFile folder is empty.") : links;
        }
        catch (SourceException ex)
        {
            throw new PluginException(ex.Message, ex);
        }
    }

    private static async Task<(string Name, List<JsonElement> Children)> FolderAsync(HttpClient http, string id, CancellationToken cancellationToken)
    {
        if (id.Length == 0)
        {
            throw new SourceException("GoFile sent a folder without an ID.", permanent: false);
        }
        var children = new List<JsonElement>();
        var name = "";
        for (var page = 1; page <= 100; page++)
        {
            var (root, status) = await GetAsync(http, new Uri(Api, $"contents/{Uri.EscapeDataString(id)}?page={page}&pageSize={PageSize}"), "GoFile", cancellationToken)
                .ConfigureAwait(false);
            if (Text(root, "status") != "ok")
            {
                throw Problem(Text(root, "status"), status);
            }
            var data = root.TryGetProperty("data", out var d) ? d : default;
            if (Text(data, "type") is { Length: > 0 } type && type != "folder")
            {
                throw new SourceException("This GoFile link isn't a folder.", permanent: true);
            }
            name = Text(data, "name") is { Length: > 0 } n ? n : name;
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("children", out var c) && c.ValueKind == JsonValueKind.Object)
            {
                children.AddRange(c.EnumerateObject().Select(p => p.Value));
            }
            if (!(root.TryGetProperty("metadata", out var meta) && Flag(meta, "hasNextPage")))
            {
                break;
            }
        }
        return (name.Length > 0 ? name : id, children);
    }

    private static SourceException Problem(string status, HttpStatusCode code) => status switch
    {
        "error-notPremium" => new("GoFile opens its API to premium accounts only, and this account isn't premium. Open the link in your browser to download it there.", permanent: true),
        "error-token" or "error-auth" or "error-notAuthenticated" => new("GoFile needs your premium account's API token. Add it in Plugins > Accounts as a token for gofile.io (find it in your GoFile profile).", permanent: true),
        "error-notFound" => new("This GoFile link doesn't exist any more, or was removed.", permanent: true),
        "error-passwordRequired" or "error-passwordWrong" => new("This GoFile folder has a password, which Haul doesn't support yet. Open it in your browser.", permanent: true),
        "error-rateLimit" => new("GoFile says too many requests. Try again in a while.", permanent: false),
        _ when code == HttpStatusCode.Unauthorized => new("GoFile needs your premium account's API token. Add it in Plugins > Accounts as a token for gofile.io.", permanent: true),
        _ => new($"GoFile: {(status.Length > 0 ? status : $"error {(int)code}")}", permanent: false),
    };
}
