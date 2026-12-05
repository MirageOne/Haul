using System.Text.Json;

namespace Haul.Core.Plugins.CodeHosts;

/// <summary>
/// GitLab (gitlab.com and well-known public instances) through its REST API: a release page becomes its files,
/// a file view becomes the raw file, a folder or a project becomes a ZIP of its code.
/// </summary>
public sealed class GitLabPlugin : ILinkPlugin
{
    /// <summary>First path levels that are GitLab's own pages, not groups.</summary>
    private static readonly HashSet<string> NotGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "-", "admin", "api", "assets", "dashboard", "explore", "groups", "help", "oauth", "profile", "projects",
        "public", "search", "snippets", "uploads", "users", "s", "sitemap", "abuse_reports", "jwt",
    };

    public string Id => "gitlab";

    public string Name => "GitLab";

    public string Description =>
        "gitlab.com and public GitLab sites such as GNOME, freedesktop.org, KDE and Debian: release pages become their files, file views the raw file, folders and projects a ZIP of their code.";

    public IReadOnlyList<string> Examples =>
    [
        "https://gitlab.com/group/project/-/releases",
        "https://gitlab.com/group/project/-/releases/v1.2.0",
        "https://gitlab.com/group/project/-/blob/main/docs/guide.pdf",
        "https://gitlab.com/group/project",
    ];

    /// <summary>The GitLab sites Haul knows.</summary>
    public IReadOnlySet<string> Hosts { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "gitlab.com", "www.gitlab.com", "gitlab.gnome.org", "gitlab.freedesktop.org", "invent.kde.org",
        "salsa.debian.org", "framagit.org", "gitlab.archlinux.org", "gitlab.xfce.org", "code.videolan.org",
    };

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var target = Parse(uri) ?? throw new PluginException("Not a GitLab link Haul understands.");
        var site = $"https://{uri.Host}/";
        var project = CodeHost.EscapePath(target.Project);
        var name = target.Project[^1];
        var api = new Uri($"{site}api/v4/projects/{Uri.EscapeDataString(string.Join('/', target.Project))}/");

        switch (target.Kind)
        {
            case Kind.File:
                return [new ResolvedLink(new Uri($"{site}{project}/-/raw/{Uri.EscapeDataString(target.Ref)}/{CodeHost.EscapePath(target.Path)}"))
                {
                    FileName = target.Path[^1],
                    Package = name,
                }];

            case Kind.Folder:
                return [Archive(site, project, name, target.Ref, target.Path)];

            case Kind.Project:
            {
                using var json = await CodeHost.GetJsonAsync(context, new Uri(api.AbsoluteUri.TrimEnd('/')), "GitLab", cancellationToken, missingIsNull: true).ConfigureAwait(false)
                    ?? throw new PluginException("GitLab has no project at this address (or it's private).");
                var branch = json.RootElement.String("default_branch")
                    ?? throw new PluginException("This GitLab project has no code to download.");
                return [Archive(site, project, name, branch, [])];
            }

            default:
            {
                var path = target.Ref.Length == 0 ? "releases/permalink/latest" : $"releases/{Uri.EscapeDataString(target.Ref)}";
                using var json = await CodeHost.GetJsonAsync(context, new Uri(api, path), "GitLab", cancellationToken, missingIsNull: true).ConfigureAwait(false)
                    ?? throw new PluginException(target.Ref.Length == 0 ? "This GitLab project has no releases." : "GitLab has no release with this tag.");
                return ReadRelease(json.RootElement, name);
            }
        }
    }

    private static List<ResolvedLink> ReadRelease(JsonElement release, string name)
    {
        var tag = release.String("tag_name");
        var package = CodeHost.PackageFor(name, tag);
        var links = new List<ResolvedLink>();
        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Object)
        {
            if (assets.TryGetProperty("links", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                foreach (var file in files.EnumerateArray())
                {
                    if ((file.String("direct_asset_url") ?? file.String("url")) is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri))
                    {
                        links.Add(new ResolvedLink(uri) { FileName = file.String("name"), Package = package });
                    }
                }
            }

            // A release without files of its own still has its source code.
            if (links.Count == 0 && assets.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array)
            {
                var zip = sources.EnumerateArray().FirstOrDefault(s => s.String("format") == "zip").String("url");
                if (zip is not null && Uri.TryCreate(zip, UriKind.Absolute, out var uri))
                {
                    links.Add(new ResolvedLink(uri) { FileName = Uri.UnescapeDataString(uri.Segments[^1]), Package = package });
                }
            }
        }
        return links;
    }

    /// <summary>GitLab's ZIP of a branch or tag, or of one folder in it.</summary>
    private static ResolvedLink Archive(string site, string project, string name, string reference, string[] folder)
    {
        var label = string.Join('-', [reference.Replace('/', '-'), .. folder]);
        var file = $"{name}-{reference.Replace('/', '-')}.zip";
        var query = folder.Length == 0 ? "" : "?path=" + Uri.EscapeDataString(string.Join('/', folder));
        return new ResolvedLink(new Uri($"{site}{project}/-/archive/{Uri.EscapeDataString(reference)}/{Uri.EscapeDataString(file)}{query}"))
        {
            FileName = $"{name}-{label}.zip",
            Package = name,
        };
    }

    private enum Kind
    {
        Release,
        File,
        Folder,
        Project,
    }

    /// <param name="Ref">The tag for a release ("" for the latest), or the branch, tag or commit.</param>
    private sealed record Target(Kind Kind, string[] Project, string Ref, string[] Path);

    private Target? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp || !Hosts.Contains(uri.Host))
        {
            return null;
        }

        var s = CodeHost.Segments(uri);
        var dash = Array.IndexOf(s, "-");
        if (dash < 0)
        {
            return s.Length >= 2 && !NotGroups.Contains(s[0])
                ?new Target(Kind.Project, [.. s[..^1], CodeHost.TrimGit(s[^1])], "", [])
                : null;
        }
        if (dash < 2 || NotGroups.Contains(s[0]))
        {
            return null;
        }

        var project = s[..dash];
        return s[(dash + 1)..] switch
        {
            ["releases"] or ["releases", "permalink", "latest"] => new Target(Kind.Release, project, "", []),
            ["releases", var tag] when tag != "permalink" => new Target(Kind.Release, project, tag, []),
            ["blob", var reference, .. var path] when path.Length > 0 => new Target(Kind.File, project, reference, path),
            ["tree", var reference, .. var path] => new Target(Kind.Folder, project, reference, path),
            _ => null,
        };
    }
}
