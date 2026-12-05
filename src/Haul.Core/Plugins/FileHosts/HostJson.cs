using System.Net;
using System.Text.Json;
using Haul.Core.Downloads;

namespace Haul.Core.Plugins.FileHosts;

/// <summary>Small helpers the file-host plugins share for reading their APIs' JSON.</summary>
internal static class HostJson
{
    public const int MaxFiles = 10_000;

    public static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    public static long Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.Number when v.TryGetInt64(out var n) => n,
                JsonValueKind.String when long.TryParse(v.GetString(), out var s) => s,
                _ => -1,
            }
            : -1;

    public static bool Flag(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>"sha256:…" or "md5:…" for a hex digest of the right length, or null.</summary>
    public static string? Hash(string? sha256, string? md5) =>
        sha256 is { Length: 64 } s ? "sha256:" + s.ToLowerInvariant()
        : md5 is { Length: 32 } m ? "md5:" + m.ToLowerInvariant()
        : null;

    /// <summary>GETs a JSON document; returns its root (cloned) and the status, or throws when it isn't JSON.</summary>
    public static async Task<(JsonElement Root, HttpStatusCode Status)> GetAsync(HttpClient http, Uri uri, string site, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var json = JsonDocument.Parse(body);
            return (json.RootElement.Clone(), response.StatusCode);
        }
        catch (JsonException ex)
        {
            throw response.StatusCode is HttpStatusCode.TooManyRequests
                ? new SourceException($"{site} says too many requests. Try again in a while.", permanent: false, ex)
                : new SourceException($"{site} answered {(int)response.StatusCode} with something Haul didn't expect.", permanent: false, ex);
        }
    }

    /// <summary>"a/b" from a folder path and a name, without empty parts.</summary>
    public static string Join(string folder, string name) => folder.Length == 0 ? name : $"{folder}/{name}";

    /// <summary>A name that is safe as one folder level.</summary>
    public static string Clean(string name) => string.Join("_", name.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)).Trim();
}
