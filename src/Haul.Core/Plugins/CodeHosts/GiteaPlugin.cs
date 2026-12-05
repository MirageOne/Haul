using System.Text.Json;

namespace Haul.Core.Plugins.CodeHosts;

/// <summary>
/// Codeberg and other Gitea or Forgejo sites through their REST API: a release page becomes its files, a file
/// view the raw file, and a repository or branch a ZIP of its code.
/// </summary>
public sealed class GiteaPlugin : ILinkPlugin
{
    private static readonly HashSet<string> NotOwners = new(StringComparer.OrdinalIgnoreCase)
    {
        "-", "admin", "api", "assets", "explore", "issues", "login", "milestones", "notifications", "org", "pulls",
        "repo", "user", "swagger", "avatars", "attachments", "captcha", "metrics",
    };

    public string Id => "gitea";

    public string Name => "Codeberg & Gitea";

    public string Description =>
        "Codeberg, gitea.com and other Gitea or Forgejo sites: release pages become their files, file views the raw file, and a repository a ZIP of its code.";

    public IReadOnlyList<string> Examples =>
    [
        "https://codeberg.org/owner/repo/releases",
        "https://codeberg.org/owner/repo/releases/tag/v1.2.0",
        "https://codeberg.org/owner/repo/src/branch/main/docs/guide.pdf",
        "https://codeberg.org/owner/repo",
    ];

    /// <summary>The sites Haul knows, with the name it shows for each.</summary>
    public IReadOnlyDictionary<string, string> Hosts { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["codeberg.org"] = "Codeberg",
        ["gitea.com"] = "Gitea",
        ["next.forgejo.org"] = "Forgejo",
        ["git.disroot.org"] = "Disroot",
    };

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var target = Parse(uri) ?? throw new PluginException("Not a Codeberg or Gitea link Haul understands.");
        var site = Hosts[uri.Host];
        var web = $"https://{uri.Host}/{Uri.EscapeDataString(target.Owner)}/{Uri.EscapeDataString(target.Repo)}/";
        var api = new Uri($"https://{uri.Host}/api/v1/repos/{Uri.EscapeDataString(target.Owner)}/{Uri.EscapeDataString(target.Repo)}/");
        var repo = target.Repo;

        switch (target.Kind)
        {
            case Kind.Repository:
            {
                using var json = await CodeHost.GetJsonAsync(context, new Uri(api.AbsoluteUri.TrimEnd('/')), site, cancellationToken, missingIsNull: true).ConfigureAwait(false)
                    ?? throw new PluginException($"{site} has no repository at this address (or it's private).");
                var branch = json.RootElement.String("default_branch")
                    ?? throw new PluginException($"This {site} repository has no code to download.");
                return [Archive(web, repo, branch)];
            }

            case Kind.Source when target.Path.Length == 0:
                return [Archive(web, repo, target.Ref)];

            case Kind.Source:
            {
                var path = CodeHost.EscapePath(target.Path);
                using var json = await CodeHost.GetJsonAsync(context, new Uri(api, $"contents/{path}?ref={Uri.EscapeDataString(target.Ref)}"), site, cancellationToken).ConfigureAwait(false);
                if (json.RootElement.ValueKind == JsonValueKind.Array || json.RootElement.String("type") == "dir")
                {
                    throw new PluginException($"{site} can't download one folder on its own. Paste the repository's link for a ZIP of all its code.");
                }
                return [new ResolvedLink(new Uri($"{web}raw/{target.RefKind}/{Uri.EscapeDataString(target.Ref)}/{path}"))
                {
                    FileName = target.Path[^1],
                    Size = json.RootElement.Long("size"),
                    Package = repo,
                }];
            }

            default:
            {
                var path = target.Ref.Length == 0 ? "releases/latest" : $"releases/tags/{Uri.EscapeDataString(target.Ref)}";
                using var json = await CodeHost.GetJsonAsync(context, new Uri(api, path), site, cancellationToken, missingIsNull: true).ConfigureAwait(false)
                    ?? throw new PluginException(target.Ref.Length == 0 ? $"This {site} repository has no releases." : $"{site} has no release with this tag.");
                return ReadRelease(json.RootElement, web, repo);
            }
        }
    }

    private static List<ResolvedLink> ReadRelease(JsonElement release, string web, string repo)
    {
        var tag = release.String("tag_name");
        var package = CodeHost.PackageFor(repo, tag);
        var links = new List<ResolvedLink>();
        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.String("browser_download_url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    links.Add(new ResolvedLink(uri) { FileName = asset.String("name"), Size = asset.Long("size"), Package = package });
                }
            }
        }

        // A release without files of its own still has its source code.
        if (links.Count == 0 && !string.IsNullOrEmpty(tag))
        {
            links.Add(Archive(web, repo, tag) with { Package = package });
        }
        return links;
    }

    private static ResolvedLink Archive(string web, string repo, string reference) =>
        new(new Uri($"{web}archive/{Uri.EscapeDataString(reference)}.zip"))
        {
            FileName = $"{repo}-{reference.Replace('/', '-')}.zip",
            Package = repo,
        };

    private enum Kind
    {
        Release,
        Source,
        Repository,
    }

    /// <param name="Ref">The release tag ("" for the latest), or the branch, tag or commit.</param>
    /// <param name="RefKind">"branch", "tag" or "commit", for a file.</param>
    private sealed record Target(Kind Kind, string Owner, string Repo, string Ref, string RefKind, string[] Path);

    private Target? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp || !Hosts.ContainsKey(uri.Host))
        {
            return null;
        }

        var s = CodeHost.Segments(uri);
        if (s.Length < 2 || NotOwners.Contains(s[0]))
        {
            return null;
        }

        var (owner, repo) = (s[0], CodeHost.TrimGit(s[1]));
        return s[2..] switch
        {
            [] => new Target(Kind.Repository, owner, repo, "", "", []),
            ["releases"] or ["releases", "latest"] => new Target(Kind.Release, owner, repo, "", "", []),
            ["releases", "tag", var tag] => new Target(Kind.Release, owner, repo, tag, "", []),
            ["src", var kind and ("branch" or "tag" or "commit"), var reference, .. var path] => new Target(Kind.Source, owner, repo, reference, kind, path),
            _ => null,
        };
    }
}
