using System.Net;
using System.Text.Json;
using Haul.Core.Plugins.CodeHosts;

namespace Haul.Core.Plugins;

/// <summary>
/// Hugging Face models, datasets and Spaces: a repository or folder becomes its files (large ones checked against
/// their SHA-256), and a file view becomes the file. Gated or private ones need a Hugging Face access token,
/// added in Accounts for huggingface.co.
/// </summary>
public sealed class HuggingFacePlugin : ILinkPlugin
{
    private const int MaxPages = 50;

    private static readonly HashSet<string> NotOwners = new(StringComparer.OrdinalIgnoreCase)
    {
        "api", "blog", "chat", "collections", "docs", "enterprise", "join", "learn", "login", "models", "new",
        "organizations", "papers", "posts", "pricing", "settings", "tasks", "terms-of-service", "privacy", "hub",
        "inference-endpoints", "welcome", "notifications", "billing",
    };

    public string Id => "huggingface";

    public string Name => "Hugging Face";

    public string Description =>
        "Models, datasets and Spaces: a repository or folder becomes its files (large ones checked against their SHA-256), a file view the file. Add a token for huggingface.co in Accounts for gated or private ones.";

    public IReadOnlyList<string> Examples =>
    [
        "https://huggingface.co/owner/model",
        "https://huggingface.co/owner/model/tree/main/onnx",
        "https://huggingface.co/owner/model/blob/main/model.safetensors",
        "https://huggingface.co/datasets/owner/name",
    ];

    public Uri Site { get; init; } = new("https://huggingface.co/");

    public bool CanHandle(Uri uri) => Parse(uri) is not null;

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var target = Parse(uri) ?? throw new PluginException("Not a Hugging Face link Haul understands.");
        var repo = $"{Uri.EscapeDataString(target.Owner)}/{Uri.EscapeDataString(target.Name)}";
        var api = new Uri(Site, $"api/{target.Kind}/{repo}");
        var revision = Uri.EscapeDataString(target.Revision);
        var web = target.Kind == "models" ? $"{repo}/" : $"{target.Kind}/{repo}/";

        // Gated and private repositories list their files to anyone, but only send them with a token.
        using (var info = await CodeHost.GetJsonAsync(context, api, "Hugging Face", cancellationToken, missingIsNull: true, explain: Explain).ConfigureAwait(false)
            ?? throw new PluginException("Hugging Face has no repository at this address."))
        {
            if (info.RootElement.TryGetProperty("gated", out var gated) && gated.ValueKind != JsonValueKind.False)
            {
                await CheckAccessAsync(context, new Uri(Site, $"{web}resolve/{revision}/.gitattributes"), cancellationToken).ConfigureAwait(false);
            }
        }

        var folder = target.IsFile ? target.Path[..^1] : target.Path;
        var entries = await ListAsync(context, new Uri(api.AbsoluteUri + $"/tree/{revision}/{CodeHost.EscapePath(folder)}".TrimEnd('/') + (target.IsFile ? "" : "?recursive=true")),
            cancellationToken).ConfigureAwait(false);

        var prefix = folder.Length == 0 ? "" : string.Join('/', folder) + "/";
        var wanted = target.IsFile ? string.Join('/', target.Path) : null;
        var package = target.Name;
        var links = new List<ResolvedLink>();
        foreach (var entry in entries)
        {
            if (entry.String("type") != "file" || entry.String("path") is not { Length: > 0 } path || wanted is not null && path != wanted)
            {
                continue;
            }

            var relative = path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
            var slash = relative.LastIndexOf('/');
            var lfs = entry.TryGetProperty("lfs", out var l) && l.ValueKind == JsonValueKind.Object ? l : default;
            var sha256 = lfs.ValueKind == JsonValueKind.Object ? lfs.String("oid") : null;
            links.Add(new ResolvedLink(new Uri(Site, $"{web}resolve/{revision}/{CodeHost.EscapePath(path.Split('/'))}"))
            {
                FileName = path[(path.LastIndexOf('/') + 1)..],
                Size = entry.Long("size"),
                ExpectedHash = sha256 is { Length: 64 } ? "sha256:" + sha256 : null,
                Package = package,
                Folder = wanted is null && slash > 0 ? relative[..slash] : null,
            });
        }

        if (links.Count == 0 && wanted is not null)
        {
            // Not in the listing (e.g. an unusual name): download it as it is.
            links.Add(new ResolvedLink(new Uri(Site, $"{web}resolve/{revision}/{CodeHost.EscapePath(target.Path)}")) { FileName = target.Path[^1], Package = package });
        }
        return links.Count > 0 ? links : throw new PluginException("Hugging Face lists no files here.");
    }

    private static string? Explain(HttpStatusCode status) => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
        ? "Hugging Face has no repository at this address, or it's private (add a Hugging Face token for huggingface.co in Accounts)."
        : null;

    private static async Task CheckAccessAsync(PluginContext context, Uri file, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, file);
        using var response = await context.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new PluginException("This repository is gated: accept its terms on huggingface.co, then add a Hugging Face access token for huggingface.co in Accounts.");
        }
    }

    /// <summary>The listing's entries, across its pages (Hugging Face links the next one in a Link header).</summary>
    private static async Task<List<JsonElement>> ListAsync(PluginContext context, Uri uri, CancellationToken cancellationToken)
    {
        var entries = new List<JsonElement>();
        Uri? next = uri;
        for (var page = 0; next is not null && page < MaxPages; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, next);
            using var response = await context.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new PluginException(response.StatusCode == HttpStatusCode.NotFound
                    ? "Hugging Face has no such branch or folder in this repository."
                    : Explain(response.StatusCode) ?? $"Hugging Face answered {(int)response.StatusCode} ({response.StatusCode}).");
            }

            try
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                if (json.RootElement.ValueKind == JsonValueKind.Array)
                {
                    entries.AddRange(json.RootElement.EnumerateArray().Select(e => e.Clone()));
                }
            }
            catch (JsonException ex)
            {
                throw new PluginException("Hugging Face sent an answer Haul could not read.", ex);
            }

            next = NextPage(response, next);
        }
        return entries;
    }

    /// <summary>The rel="next" address in a Link header, on the same site.</summary>
    private static Uri? NextPage(HttpResponseMessage response, Uri current)
    {
        if (!response.Headers.TryGetValues("Link", out var values))
        {
            return null;
        }
        foreach (var part in values.SelectMany(v => v.Split(',')))
        {
            var pieces = part.Split(';', StringSplitOptions.TrimEntries);
            if (pieces.Length > 1 && pieces.Skip(1).Any(p => p.Replace(" ", "", StringComparison.Ordinal) is "rel=\"next\"" or "rel=next")
                && Uri.TryCreate(current, pieces[0].Trim('<', '>'), out var next) && next.Host == current.Host)
            {
                return next;
            }
        }
        return null;
    }

    /// <param name="Kind">"models", "datasets" or "spaces", as the API names them.</param>
    private sealed record Target(string Kind, string Owner, string Name, string Revision, string[] Path, bool IsFile);

    private static Target? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Host.ToLowerInvariant() is not ("huggingface.co" or "www.huggingface.co" or "hf.co"))
        {
            return null;
        }

        var s = CodeHost.Segments(uri);
        var kind = "models";
        if (s.Length > 0 && s[0] is "datasets" or "spaces")
        {
            kind = s[0];
            s = s[1..];
        }
        else if (s.Length > 0 && NotOwners.Contains(s[0]))
        {
            return null;
        }
        if (s.Length < 2)
        {
            return null;
        }

        var (owner, name) = (s[0], s[1]);
        return s[2..] switch
        {
            [] => new Target(kind, owner, name, "main", [], false),
            ["tree", var revision, .. var path] => new Target(kind, owner, name, revision, path, false),
            ["blob", var revision, .. var path] when path.Length > 0 => new Target(kind, owner, name, revision, path, true),
            _ => null,
        };
    }
}
