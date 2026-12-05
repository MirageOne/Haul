using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Haul.Core.Downloads;

namespace Haul.Core.Plugins.Mega;

public enum MegaLinkKind
{
    File,
    Folder,
}

/// <summary>
/// A MEGA link: a shared file, or a shared folder (optionally pointing at a file or subfolder in it). The key after
/// the # never leaves this PC: browsers and HttpClient don't send that part of a link.
/// </summary>
public sealed partial record MegaLink(MegaLinkKind Kind, string Handle, string Key, string? Node = null, bool NodeIsFolder = false)
{
    [GeneratedRegex("^[A-Za-z0-9_-]{6,16}$")]
    private static partial Regex HandlePattern();

    [GeneratedRegex("^[A-Za-z0-9_,-]{20,64}$")]
    private static partial Regex KeyPattern();

    public static bool IsMegaHost(string host) => host.ToLowerInvariant() is "mega.nz" or "www.mega.nz" or "mega.co.nz" or "www.mega.co.nz";

    public static MegaLink? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri || !IsMegaHost(uri.Host))
        {
            return null;
        }

        var fragment = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        MegaLink? link = null;

        if (path.Length == 2 && path[0].ToLowerInvariant() is "file" or "embed")
        {
            // https://mega.nz/file/<handle>#<key>
            link = new MegaLink(MegaLinkKind.File, path[1], fragment.Split('/', '?')[0]);
        }
        else if (path.Length == 2 && path[0].Equals("folder", StringComparison.OrdinalIgnoreCase))
        {
            // https://mega.nz/folder/<handle>#<key>[/file/<node> | /folder/<node>]
            var parts = fragment.Split('/');
            link = parts.Length >= 3 && parts[1].ToLowerInvariant() is "file" or "folder"
                ? new MegaLink(MegaLinkKind.Folder, path[1], parts[0], parts[2], parts[1].Equals("folder", StringComparison.OrdinalIgnoreCase))
                : new MegaLink(MegaLinkKind.Folder, path[1], parts[0]);
        }
        else if (path.Length == 0 && fragment.StartsWith('!'))
        {
            // The old style: https://mega.nz/#!<handle>!<key>
            var parts = fragment.Split('!');
            link = parts.Length >= 3 ? new MegaLink(MegaLinkKind.File, parts[1], parts[2]) : null;
        }
        else if (path.Length == 0 && fragment.StartsWith("F!", StringComparison.Ordinal))
        {
            // https://mega.nz/#F!<handle>!<key>[!<subfolder>]
            var parts = fragment.Split('!');
            link = parts.Length switch
            {
                3 => new MegaLink(MegaLinkKind.Folder, parts[1], parts[2]),
                >= 4 => new MegaLink(MegaLinkKind.Folder, parts[1], parts[2], parts[3], NodeIsFolder: true),
                _ => null,
            };
        }

        return link is not null && HandlePattern().IsMatch(link.Handle) && KeyPattern().IsMatch(link.Key)
            && (link.Node is null || HandlePattern().IsMatch(link.Node)) ? link : null;
    }

    /// <summary>Whether this link is one file (shared on its own, or picked out of a shared folder).</summary>
    public bool IsSingleFile => Kind == MegaLinkKind.File || (Node is not null && !NodeIsFolder);

    public Uri ToUri() => Kind == MegaLinkKind.File
        ? new Uri($"https://mega.nz/file/{Handle}#{Key}")
        : new Uri($"https://mega.nz/folder/{Handle}#{Key}" + (Node is null ? "" : $"/{(NodeIsFolder ? "folder" : "file")}/{Node}"));

    public MegaLink FileInFolder(string node) => this with { Node = node, NodeIsFolder = false };
}

public sealed record MegaNode(string Handle, string Parent, bool IsFolder, string Name, long Size, byte[] Key);

/// <summary>A shared folder's contents, names and keys decrypted.</summary>
public sealed class MegaFolder(string rootHandle, IReadOnlyDictionary<string, MegaNode> nodes, int unreadable)
{
    public string RootHandle { get; } = rootHandle;

    public IReadOnlyDictionary<string, MegaNode> Nodes { get; } = nodes;

    /// <summary>Items whose key or name couldn't be decrypted, left out.</summary>
    public int Unreadable { get; } = unreadable;

    public MegaNode Root => Nodes[RootHandle];

    /// <summary>The folder names between <paramref name="top"/> and the node (neither included).</summary>
    public IReadOnlyList<string> FoldersBetween(string top, MegaNode node)
    {
        var names = new List<string>();
        var parent = node.Parent;
        while (parent != top && Nodes.TryGetValue(parent, out var folder) && names.Count < 64)
        {
            names.Insert(0, folder.Name);
            parent = folder.Parent;
        }
        return names;
    }

    /// <summary>Every file in <paramref name="top"/> and the folders inside it.</summary>
    public IEnumerable<MegaNode> FilesUnder(string top)
    {
        var children = Nodes.Values.ToLookup(n => n.Parent);
        var pending = new Stack<string>([top]);
        var seen = new HashSet<string>();
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            if (!seen.Add(folder))
            {
                continue;
            }
            foreach (var child in children[folder].OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (child.IsFolder)
                {
                    pending.Push(child.Handle);
                }
                else
                {
                    yield return child;
                }
            }
        }
    }
}

public sealed record MegaFile(string Name, long Size, MegaFileKey Key, Uri? DownloadUrl);

/// <summary>MEGA's API: what's behind a link, and where to download it right now.</summary>
public sealed class MegaClient(HttpClient http, Uri? api = null)
{
    public static readonly Uri DefaultApi = new("https://g.api.mega.co.nz/cs");

    private static readonly TimeSpan FolderCacheTime = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<string, (DateTime At, Task<MegaFolder> Listing)> FolderCache = new();
    private static int _sequence = Random.Shared.Next(1, int.MaxValue / 2);

    private readonly Uri _api = api ?? DefaultApi;

    /// <summary>How long to wait before asking again when MEGA says to (tests make it short).</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public async Task<MegaFile> GetFileAsync(MegaLink link, bool withUrl, CancellationToken cancellationToken)
    {
        if (!link.IsSingleFile)
        {
            throw new SourceException("This MEGA link is a folder, not a file.", permanent: true);
        }

        if (link.Kind == MegaLinkKind.File)
        {
            var key = FileKey(link.Key);
            var result = await CallAsync(withUrl
                ? new JsonObject { ["a"] = "g", ["g"] = 1, ["ssl"] = 2, ["p"] = link.Handle }
                : new JsonObject { ["a"] = "g", ["p"] = link.Handle }, null, cancellationToken).ConfigureAwait(false);
            var name = MegaCrypto.DecryptName(Text(result, "at"), key.AesKey)
                ?? throw new SourceException("The key in this MEGA link doesn't open the file. Check the whole link was copied.", permanent: true);
            return new MegaFile(name, Number(result, "s"), key, withUrl ? DownloadUrl(result) : null);
        }

        var folder = await GetFolderAsync(link, cancellationToken).ConfigureAwait(false);
        if (!folder.Nodes.TryGetValue(link.Node!, out var node) || node.IsFolder)
        {
            throw new SourceException("This file is no longer in the shared MEGA folder.", permanent: true);
        }

        var fileKey = new MegaFileKey(node.Key);
        Uri? url = null;
        if (withUrl)
        {
            var result = await CallAsync(new JsonObject { ["a"] = "g", ["g"] = 1, ["ssl"] = 2, ["n"] = node.Handle },
                link.Handle, cancellationToken).ConfigureAwait(false);
            url = DownloadUrl(result);
        }
        return new MegaFile(node.Name, node.Size, fileKey, url);
    }

    /// <summary>A shared folder's contents (kept for a few minutes: checking and downloading its files each need it).</summary>
    public Task<MegaFolder> GetFolderAsync(MegaLink link, CancellationToken cancellationToken)
    {
        var cacheKey = $"{_api}|{link.Handle}|{link.Key}";
        if (FolderCache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow - cached.At < FolderCacheTime
            && !cached.Listing.IsFaulted && !cached.Listing.IsCanceled)
        {
            return cached.Listing;
        }

        // Not tied to this caller's cancellation: others may be waiting on the same listing.
        var listing = ListFolderAsync(link, CancellationToken.None);
        FolderCache[cacheKey] = (DateTime.UtcNow, listing);
        return listing.WaitAsync(cancellationToken);
    }

    private async Task<MegaFolder> ListFolderAsync(MegaLink link, CancellationToken cancellationToken)
    {
        var shareKey = DecodeKey(link.Key, 16, "folder");
        var result = await CallAsync(new JsonObject { ["a"] = "f", ["c"] = 1, ["ca"] = 1, ["r"] = 1 },
            link.Handle, cancellationToken).ConfigureAwait(false);
        if (!result.TryGetProperty("f", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new SourceException("MEGA sent something unexpected for this folder.", permanent: false);
        }

        var raw = list.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Object).ToList();
        var handles = raw.Select(n => Text(n, "h")).ToHashSet();
        var nodes = new Dictionary<string, MegaNode>();
        var unreadable = 0;
        foreach (var n in raw)
        {
            var type = n.TryGetProperty("t", out var t) && t.TryGetInt32(out var ti) ? ti : -1;
            if (type is not (0 or 1))
            {
                continue;
            }

            var node = ReadNode(n, type == 1, shareKey, handles);
            if (node is null)
            {
                unreadable++;
                continue;
            }
            nodes[node.Handle] = node;
        }

        var root = nodes.Values.FirstOrDefault(n => n.IsFolder && !nodes.ContainsKey(n.Parent))
            ?? throw new SourceException("The key in this MEGA link doesn't open the folder. Check the whole link was copied.", permanent: true);
        return new MegaFolder(root.Handle, nodes, unreadable);
    }

    private static MegaNode? ReadNode(JsonElement n, bool isFolder, byte[] shareKey, HashSet<string> handles)
    {
        // "k" is "<handle>:<key>", or several of those separated by "/"; the share's own is the one that opens it.
        var entries = Text(n, "k").Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.Split(':', 2)).Where(p => p.Length == 2).ToList();
        var entry = entries.FirstOrDefault(p => handles.Contains(p[0])) ?? entries.FirstOrDefault();
        if (entry is null)
        {
            return null;
        }

        try
        {
            var encrypted = MegaCrypto.FromBase64Url(entry[1]);
            if (encrypted.Length != (isFolder ? 16 : 32))
            {
                return null;
            }
            var key = MegaCrypto.DecryptKey(encrypted, shareKey);
            var name = MegaCrypto.DecryptName(Text(n, "a"), isFolder ? key : new MegaFileKey(key).AesKey);
            return name is null ? null : new MegaNode(Text(n, "h"), Text(n, "p"), isFolder, name, Number(n, "s"), key);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Sends one command; retries while MEGA says to try again; throws <see cref="SourceException"/> for its errors.</summary>
    private async Task<JsonElement> CallAsync(JsonObject command, string? folder, CancellationToken cancellationToken)
    {
        var body = new JsonArray(command).ToJsonString();
        for (var attempt = 0; ; attempt++)
        {
            var uri = new Uri($"{_api}?id={Interlocked.Increment(ref _sequence)}" + (folder is null ? "" : "&n=" + Uri.EscapeDataString(folder)));
            int code;
            using (var content = new StringContent(body, Encoding.UTF8, "application/json"))
            using (var response = await http.PostAsync(uri, content, cancellationToken).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    code = response.StatusCode is HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500 ? -3 : 0;
                    if (code == 0)
                    {
                        throw new SourceException($"MEGA answered {(int)response.StatusCode}.", permanent: false);
                    }
                }
                else
                {
                    JsonElement root;
                    try
                    {
                        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                        root = json.RootElement.Clone();
                    }
                    catch (JsonException ex)
                    {
                        throw new SourceException("MEGA sent something unexpected.", permanent: false, ex);
                    }

                    var first = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 ? root[0] : root;
                    if (first.ValueKind == JsonValueKind.Object)
                    {
                        if (first.TryGetProperty("e", out var e) && e.TryGetInt32(out var error) && error < 0)
                        {
                            code = error;
                        }
                        else
                        {
                            return first;
                        }
                    }
                    else
                    {
                        code = first.ValueKind == JsonValueKind.Number && first.TryGetInt32(out var c) ? c : 0;
                    }
                }
            }

            if (code is -3 or -4 or -18 && attempt < 5)
            {
                await Task.Delay(RetryDelay * Math.Pow(2, attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }
            throw Error(code);
        }
    }

    private static SourceException Error(int code) => code switch
    {
        -2 => new SourceException("MEGA doesn't recognise this link. Check the whole link was copied.", permanent: true),
        -3 or -4 or -18 => new SourceException("MEGA is busy right now. Haul tries again in a little while.", permanent: false),
        -9 => new SourceException("This file or folder no longer exists on MEGA.", permanent: true),
        -11 => new SourceException("MEGA refused access to this link.", permanent: true),
        -16 => new SourceException("MEGA has taken this file or folder down.", permanent: true),
        -17 => new SourceException("MEGA's free transfer quota is used up for now. It refills after a while; try again later.", permanent: true),
        _ => new SourceException($"MEGA couldn't give this file (error {code}).", permanent: false),
    };

    private static Uri DownloadUrl(JsonElement result) =>
        Uri.TryCreate(Text(result, "g"), UriKind.Absolute, out var url) && url.Scheme is "https" or "http"
            ? url
            : throw new SourceException("MEGA didn't give an address to download this file from.", permanent: false);

    private static MegaFileKey FileKey(string key) => new(DecodeKey(key, 32, "file"));

    private static byte[] DecodeKey(string key, int length, string what)
    {
        try
        {
            var bytes = MegaCrypto.FromBase64Url(key);
            if (bytes.Length == length)
            {
                return bytes;
            }
        }
        catch (FormatException)
        {
        }
        throw new SourceException($"The key in this MEGA {what} link is incomplete. Check the whole link was copied.", permanent: true);
    }

    private static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private static long Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : -1;
}
