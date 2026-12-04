using System.Text.Json;

namespace Haul.Core.Plugins;

/// <summary>
/// GitHub through its public REST API: a release page becomes its files (with their SHA-256 checksums
/// when GitHub publishes them), a file view becomes the raw file, a repository becomes a ZIP of its code.
/// Add a GitHub token in Accounts for private repositories and a much higher rate limit.
/// </summary>
public sealed class GitHubPlugin : ILinkPlugin
{
    private static readonly HashSet<string> NotOwners = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "apps", "collections", "contact", "customer-stories", "enterprise", "explore", "features",
        "login", "logout", "marketplace", "new", "notifications", "orgs", "organizations", "pricing", "pulls",
        "issues", "search", "settings", "signup", "sponsors", "topics", "trending", "users", "codespaces",
    };

    public string Id => "github";

    public string Name => "GitHub";

    public string Description =>
        "Release pages become their files (checked against GitHub's SHA-256), file views become the raw file, and a repository link becomes a ZIP of its code.";

    public IReadOnlyList<string> Examples =>
    [
        "https://github.com/owner/repo/releases/latest",
        "https://github.com/owner/repo/releases/tag/v1.2.0",
        "https://github.com/owner/repo/blob/main/docs/guide.pdf",
        "https://github.com/owner/repo",
    ];

    public Uri ApiBase { get; init; } = new("https://api.github.com/");

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var target = Parse(uri) ?? throw new PluginException("Not a GitHub link Haul understands.");
        var (owner, repo) = (target.Owner, target.Repo);

        switch (target.Kind)
        {
            case LinkKind.File:
                return [new ResolvedLink(new Uri($"https://github.com/{owner}/{repo}/raw/{target.Rest}"))
                {
                    FileName = Uri.UnescapeDataString(target.Rest.Split('/').Last()),
                    Package = repo,
                }];

            case LinkKind.Tree:
                return [Archive(owner, repo, target.Rest, target.Rest)];

            case LinkKind.Repository:
            {
                using var json = await GetJsonAsync(context, $"repos/{owner}/{repo}", cancellationToken).ConfigureAwait(false);
                var branch = json.RootElement.GetProperty("default_branch").GetString() ?? "main";
                return [Archive(owner, repo, $"refs/heads/{branch}", branch)];
            }

            default:
            {
                var path = target.Rest is { Length: > 0 } tag
                    ? $"repos/{owner}/{repo}/releases/tags/{Uri.EscapeDataString(tag)}"
                    : $"repos/{owner}/{repo}/releases/latest";
                using var json = await GetJsonAsync(context, path, cancellationToken).ConfigureAwait(false);
                return ReadRelease(json.RootElement, owner, repo);
            }
        }
    }

    internal static IReadOnlyList<ResolvedLink> ReadRelease(JsonElement release, string owner, string repo)
    {
        var tag = release.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        var package = string.IsNullOrEmpty(tag) ? repo
            : tag.StartsWith(repo, StringComparison.OrdinalIgnoreCase) ? tag
            : $"{repo} {tag}";
        var links = new List<ResolvedLink>();

        if (release.TryGetProperty("assets", out var assets))
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var url = asset.GetProperty("browser_download_url").GetString();
                if (url is null)
                {
                    continue;
                }

                links.Add(new ResolvedLink(new Uri(url))
                {
                    FileName = asset.GetProperty("name").GetString(),
                    Size = asset.TryGetProperty("size", out var size) ? size.GetInt64() : -1,
                    Package = package,
                    ExpectedHash = asset.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.String
                        ? digest.GetString()
                        : null,
                });
            }
        }

        // A release without uploaded files still has its source code.
        if (links.Count == 0 && tag.Length > 0)
        {
            links.Add(Archive(owner, repo, $"refs/tags/{tag}", tag) with { Package = package });
        }

        return links;
    }

    private static ResolvedLink Archive(string owner, string repo, string reference, string label) =>
        new(new Uri($"https://github.com/{owner}/{repo}/archive/{reference}.zip"))
        {
            FileName = $"{repo}-{label.Replace('/', '-')}.zip",
            Package = repo,
        };

    private async Task<JsonDocument> GetJsonAsync(PluginContext context, string path, CancellationToken cancellationToken)
    {
        var text = await context.GetStringAsync(new Uri(ApiBase, path), cancellationToken, "application/vnd.github+json").ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new PluginException("GitHub sent an answer Haul could not read.", ex);
        }
    }

    private enum LinkKind
    {
        Release,
        File,
        Tree,
        Repository,
    }

    private sealed record Target(LinkKind Kind, string Owner, string Repo, string Rest);

    private static Target? Parse(Uri uri)
    {
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || NotOwners.Contains(parts[0]))
        {
            return null;
        }

        var owner = parts[0];
        var repo = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
        var rest = string.Join('/', parts.Skip(3).Select(Uri.UnescapeDataString));

        if (parts.Length == 2)
        {
            return new Target(LinkKind.Repository, owner, repo, "");
        }

        return parts[2].ToLowerInvariant() switch
        {
            "releases" when parts.Length == 3 => new Target(LinkKind.Release, owner, repo, ""),
            "releases" when parts.Length == 4 && parts[3] == "latest" => new Target(LinkKind.Release, owner, repo, ""),
            "releases" when parts.Length >= 5 && parts[3] == "tag" => new Target(LinkKind.Release, owner, repo, string.Join('/', parts.Skip(4).Select(Uri.UnescapeDataString))),
            "blob" when parts.Length >= 5 => new Target(LinkKind.File, owner, repo, string.Join('/', parts.Skip(3))),
            "tree" when parts.Length == 4 => new Target(LinkKind.Tree, owner, repo, rest),
            _ => null,
        };
    }
}
