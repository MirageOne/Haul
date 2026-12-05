using System.Net;
using System.Text.Json;

namespace Haul.Core.Plugins.CodeHosts;

/// <summary>
/// Bitbucket Cloud through its REST API: a repository's Downloads page becomes its files, a file view the raw
/// file, and a repository or branch a ZIP of its code.
/// </summary>
public sealed class BitbucketPlugin : ILinkPlugin
{
    private const int MaxPages = 20;

    private static readonly HashSet<string> NotWorkspaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "-", "account", "api", "blog", "dashboard", "product", "repo", "site", "snippets", "socialauth", "support", "workspace",
    };

    public string Id => "bitbucket";

    public string Name => "Bitbucket";

    public string Description => "A repository's Downloads page becomes its files, file views the raw file, and a repository or branch a ZIP of its code.";

    public IReadOnlyList<string> Examples =>
    [
        "https://bitbucket.org/workspace/repo/downloads/",
        "https://bitbucket.org/workspace/repo/src/main/docs/guide.pdf",
        "https://bitbucket.org/workspace/repo",
    ];

    public Uri ApiBase { get; init; } = new("https://api.bitbucket.org/2.0/");

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var target = Parse(uri) ?? throw new PluginException("Not a Bitbucket link Haul understands.");
        var repo = target.Repo;
        var web = $"https://bitbucket.org/{Uri.EscapeDataString(target.Workspace)}/{Uri.EscapeDataString(repo)}/";
        var api = new Uri(ApiBase, $"repositories/{Uri.EscapeDataString(target.Workspace)}/{Uri.EscapeDataString(repo)}/");

        switch (target.Kind)
        {
            case Kind.Repository:
            {
                using var json = await CodeHost.GetJsonAsync(context, new Uri(api.AbsoluteUri.TrimEnd('/')), "Bitbucket", cancellationToken, missingIsNull: true).ConfigureAwait(false)
                    ?? throw new PluginException("Bitbucket has no repository at this address (or it's private).");
                var branch = json.RootElement.TryGetProperty("mainbranch", out var main) ? main.String("name") : null;
                return branch is null
                    ? throw new PluginException("This Bitbucket repository has no code to download.")
                    : [Archive(web, repo, branch)];
            }

            case Kind.Source when target.Path.Length == 0:
                return [Archive(web, repo, target.Ref)];

            case Kind.Source:
            {
                var path = CodeHost.EscapePath(target.Path);
                using var json = await CodeHost.GetJsonAsync(context, new Uri(api, $"src/{Uri.EscapeDataString(target.Ref)}/{path}?format=meta"), "Bitbucket", cancellationToken).ConfigureAwait(false);
                if (json.RootElement.String("type") == "commit_directory")
                {
                    throw new PluginException("Bitbucket can't download one folder on its own. Paste the repository's link for a ZIP of all its code.");
                }
                return [new ResolvedLink(new Uri($"{web}raw/{Uri.EscapeDataString(target.Ref)}/{path}"))
                {
                    FileName = target.Path[^1],
                    Size = json.RootElement.Long("size"),
                    Package = repo,
                }];
            }

            default:
                return await DownloadsAsync(context, api, web, repo, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The files uploaded to the repository's Downloads page, across its pages.</summary>
    private static async Task<IReadOnlyList<ResolvedLink>> DownloadsAsync(PluginContext context, Uri api, string web, string repo, CancellationToken cancellationToken)
    {
        var links = new List<ResolvedLink>();
        Uri? next = new(api, "downloads?pagelen=100");
        for (var page = 0; next is not null && page < MaxPages; page++)
        {
            // Bitbucket answers 402 when the workspace's plan has no Downloads.
            using var json = (await CodeHost.GetJsonAsync(context, next, "Bitbucket", cancellationToken, explain: status => status == HttpStatusCode.PaymentRequired
                ? "This Bitbucket workspace has no Downloads page (its plan doesn't include one)."
                : null).ConfigureAwait(false))!;
            if (json.RootElement.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array)
            {
                foreach (var file in values.EnumerateArray())
                {
                    if (file.String("name") is { Length: > 0 } name)
                    {
                        links.Add(new ResolvedLink(new Uri($"{web}downloads/{Uri.EscapeDataString(name)}"))
                        {
                            FileName = name,
                            Size = file.Long("size"),
                            Package = repo,
                        });
                    }
                }
            }
            next = json.RootElement.String("next") is { } more && Uri.TryCreate(more, UriKind.Absolute, out var nextUri) && nextUri.Host == api.Host ? nextUri : null;
        }

        return links.Count > 0 ? links : throw new PluginException("This Bitbucket repository's Downloads page is empty.");
    }

    private static ResolvedLink Archive(string web, string repo, string reference) =>
        new(new Uri($"{web}get/{Uri.EscapeDataString(reference)}.zip"))
        {
            FileName = $"{repo}-{reference.Replace('/', '-')}.zip",
            Package = repo,
        };

    private enum Kind
    {
        Downloads,
        Source,
        Repository,
    }

    private sealed record Target(Kind Kind, string Workspace, string Repo, string Ref, string[] Path);

    private static Target? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Host.ToLowerInvariant() is not ("bitbucket.org" or "www.bitbucket.org"))
        {
            return null;
        }

        var s = CodeHost.Segments(uri);
        if (s.Length < 2 || NotWorkspaces.Contains(s[0]))
        {
            return null;
        }

        var (workspace, repo) = (s[0], CodeHost.TrimGit(s[1]));
        return s[2..] switch
        {
            [] => new Target(Kind.Repository, workspace, repo, "", []),
            ["downloads"] => new Target(Kind.Downloads, workspace, repo, "", []),
            ["src", var reference, .. var path] => new Target(Kind.Source, workspace, repo, reference, path),
            _ => null,
        };
    }
}
