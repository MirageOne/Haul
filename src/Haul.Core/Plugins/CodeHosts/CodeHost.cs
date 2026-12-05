using System.Net;
using System.Text.Json;

namespace Haul.Core.Plugins.CodeHosts;

/// <summary>What the code-host plugins share: reading a site's JSON API with plain messages when it says no.</summary>
internal static class CodeHost
{
    /// <summary>The JSON at <paramref name="uri"/>, or null when the site says it isn't there and <paramref name="missingIsNull"/>.</summary>
    public static async Task<JsonDocument?> GetJsonAsync(PluginContext context, Uri uri, string site, CancellationToken cancellationToken, bool missingIsNull = false, Func<HttpStatusCode, string?>? explain = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await context.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound && missingIsNull)
        {
            return null;
        }
        if (!response.IsSuccessStatusCode && explain?.Invoke(response.StatusCode) is { } message)
        {
            throw new PluginException(message);
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new PluginException(response.StatusCode switch
            {
                HttpStatusCode.NotFound => $"{site} says this isn't there. The link may be wrong, or it's private.",
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => $"{site} refused (it's private, or its limit for visitors was reached; try again later).",
                HttpStatusCode.TooManyRequests => $"{site}'s limit for visitors was reached. Try again later.",
                _ => $"{site} answered {(int)response.StatusCode} ({response.StatusCode}).",
            });
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new PluginException($"{site} sent an answer Haul could not read.", ex);
        }
    }

    public static async Task<JsonDocument> GetJsonAsync(PluginContext context, Uri uri, string site, CancellationToken cancellationToken) =>
        (await GetJsonAsync(context, uri, site, cancellationToken, missingIsNull: false).ConfigureAwait(false))!;

    public static string? String(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static long Long(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : -1;

    /// <summary>"repo v1.2" from a repository and tag, or the tag when it already names the repository.</summary>
    public static string PackageFor(string repo, string? tag) =>
        string.IsNullOrEmpty(tag) ? repo
        : tag.StartsWith(repo, StringComparison.OrdinalIgnoreCase) ? tag
        : $"{repo} {tag}";

    /// <summary>Path segments, decoded, each escaped again for use in a URL.</summary>
    public static string EscapePath(IEnumerable<string> segments) => string.Join('/', segments.Select(Uri.EscapeDataString));

    public static string[] Segments(Uri uri) =>
        uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();

    public static string TrimGit(string repo) => repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? repo[..^4] : repo;
}
