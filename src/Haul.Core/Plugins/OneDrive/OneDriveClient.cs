using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Haul.Core.Downloads;

namespace Haul.Core.Plugins.OneDrive;

/// <summary>A file or folder behind a OneDrive share link.</summary>
public sealed record OneDriveItem(string Id, string DriveId, string Name, long Size, bool IsFolder, Uri? DownloadUrl, string? Hash)
{
    /// <summary>Folders between the shared folder and this item, "/" between them; empty at the top.</summary>
    public string Folder { get; init; } = "";
}

/// <summary>Where Microsoft's services are (tests point them at a fake).</summary>
public sealed record OneDriveEndpoints(Uri Token, Uri LegacyApi, Uri PersonalApi)
{
    public static OneDriveEndpoints Microsoft { get; } = new(
        new Uri("https://api-badgerp.svc.ms/v1.0/token"),
        new Uri("https://api.onedrive.com/v1.0/"),
        new Uri("https://my.microsoftpersonalcontent.com/_api/v2.0/"));
}

/// <summary>
/// OneDrive personal share links, read the way OneDrive's own page does for a visitor who isn't signed in. Links
/// from accounts Microsoft moved to its newer storage ("redeem" links) need an anonymous visitor token from an
/// undocumented service; older links use the classic anonymous API. Download addresses expire after about an hour.
/// </summary>
public sealed class OneDriveClient(HttpClient http, OneDriveEndpoints? endpoints = null)
{
    /// <summary>The identity OneDrive's web page uses for anonymous visitors.</summary>
    private const string VisitorAppId = "5cbed6ac-a083-4e14-b191-b4ba07653de2";
    private const string VisitorAppNumber = "1141147648";

    /// <summary>Marks one file of a shared folder: the folder's link plus this.</summary>
    public const string ItemMarker = "haul-item=";

    private static readonly TimeSpan ListingCacheTime = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<string, (DateTime At, Task<IReadOnlyList<OneDriveItem>> Files)> Listings = new();
    private static readonly ConcurrentDictionary<Uri, (DateTime Until, string Token)> Tokens = new();

    private readonly OneDriveEndpoints _endpoints = endpoints ?? OneDriveEndpoints.Microsoft;

    public static bool IsShareLink(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("https" or "http"))
        {
            return false;
        }
        var host = uri.Host.ToLowerInvariant();
        if (host == "1drv.ms")
        {
            return uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Length >= 2;
        }
        if (host is "onedrive.live.com" or "www.onedrive.live.com")
        {
            var query = HttpUtility.ParseQueryString(uri.Query);
            return query["redeem"] is not null || query["resid"] is not null || (query["id"]?.Contains('!') ?? false);
        }
        return false;
    }

    /// <summary>The file or folder the link shares (a link to one file of a shared folder: that file).</summary>
    public async Task<OneDriveItem> GetItemAsync(Uri link, CancellationToken cancellationToken)
    {
        var (share, itemId) = Split(link);
        if (itemId is not null)
        {
            var files = await ListAsync(share, cancellationToken).ConfigureAwait(false);
            return files.FirstOrDefault(f => f.Id == itemId)
                ?? throw new SourceException("This file is no longer in the shared OneDrive folder.", permanent: true);
        }

        return (await OpenShareAsync(share, cancellationToken).ConfigureAwait(false)).Item;
    }

    /// <summary>Every file in a shared folder and the folders inside it (kept for a few minutes).</summary>
    public Task<IReadOnlyList<OneDriveItem>> ListAsync(Uri share, CancellationToken cancellationToken)
    {
        var key = $"{_endpoints.PersonalApi}|{share.AbsoluteUri}";
        if (Listings.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < ListingCacheTime
            && !cached.Files.IsFaulted && !cached.Files.IsCanceled)
        {
            return cached.Files;
        }

        var listing = ListFreshAsync(share, CancellationToken.None);
        Listings[key] = (DateTime.UtcNow, listing);
        return listing.WaitAsync(cancellationToken);
    }

    /// <summary>The link for one file of a shared folder.</summary>
    public static Uri FileInFolder(Uri share, string itemId) =>
        new(new UriBuilder(share) { Fragment = ItemMarker + Uri.EscapeDataString(itemId) }.Uri.AbsoluteUri);

    private static (Uri Share, string? ItemId) Split(Uri link)
    {
        var fragment = link.Fragment.TrimStart('#');
        if (!fragment.StartsWith(ItemMarker, StringComparison.Ordinal))
        {
            return (link, null);
        }
        var share = new UriBuilder(link) { Fragment = "" }.Uri;
        return (share, Uri.UnescapeDataString(fragment[ItemMarker.Length..]));
    }

    private async Task<IReadOnlyList<OneDriveItem>> ListFreshAsync(Uri share, CancellationToken cancellationToken)
    {
        var (access, top) = await OpenShareAsync(share, cancellationToken).ConfigureAwait(false);
        if (!top.IsFolder)
        {
            return [top];
        }

        var files = new List<OneDriveItem>();
        var pending = new Queue<(OneDriveItem Folder, string Path, bool IsTop)>([(top, "", true)]);
        while (pending.Count > 0 && files.Count < 10_000)
        {
            var (folder, path, isTop) = pending.Dequeue();
            IReadOnlyList<OneDriveItem> children;
            try
            {
                children = await ChildrenAsync(access, folder, isTop, cancellationToken).ConfigureAwait(false);
            }
            catch (SourceException) when (!isTop)
            {
                continue; // a subfolder OneDrive won't list for a visitor: skip it rather than lose the rest
            }

            foreach (var child in children.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (child.IsFolder)
                {
                    pending.Enqueue((child, path.Length == 0 ? child.Name : $"{path}/{child.Name}", false));
                }
                else
                {
                    files.Add(child with { Folder = path });
                }
            }
        }
        return files;
    }

    // ---- How a link is reached ----

    private enum AccessKind
    {
        /// <summary>Moved to Microsoft's newer storage: the visitor token and the "redeem" code.</summary>
        Redeem,

        /// <summary>The classic API by drive and item id, with the link's authkey.</summary>
        Legacy,

        /// <summary>The classic API by the encoded link.</summary>
        Shares,
    }

    private sealed record Access(AccessKind Kind, string Id, string? Drive = null, string? AuthKey = null);

    private async Task<Access> AccessForAsync(Uri share, CancellationToken cancellationToken)
    {
        var target = share;
        if (share.Host.Equals("1drv.ms", StringComparison.OrdinalIgnoreCase))
        {
            // The short link redirects to onedrive.live.com with what identifies the item.
            target = await ExpandAsync(share, cancellationToken).ConfigureAwait(false);
        }

        var query = HttpUtility.ParseQueryString(target.Query);
        if (query["redeem"] is { Length: > 0 } redeem)
        {
            return new Access(AccessKind.Redeem, redeem);
        }

        var resid = query["resid"] ?? (query["id"] is { } id && id.Contains('!') ? id : null);
        var cid = query["cid"] ?? resid?.Split('!')[0];
        if (resid is not null && !string.IsNullOrEmpty(cid))
        {
            return new Access(AccessKind.Legacy, resid, cid, query["authkey"]);
        }

        return new Access(AccessKind.Shares, Encode(share));
    }

    private async Task<Uri> ExpandAsync(Uri share, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, share);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SourceException("This OneDrive link doesn't exist, or was turned off.", permanent: true);
        }
        var final = response.RequestMessage?.RequestUri ?? share;
        // HttpClient follows redirects itself; one it left (a cross-scheme one) still says where to go.
        if (final.Host.Equals("1drv.ms", StringComparison.OrdinalIgnoreCase) && response.Headers.Location is { } location)
        {
            final = location.IsAbsoluteUri ? location : new Uri(share, location);
        }
        return final;
    }

    /// <summary>"u!" and the link in base64url, as OneDrive's shares API takes it.</summary>
    private static string Encode(Uri share) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(share.AbsoluteUri)).TrimEnd('=').Replace('/', '_').Replace('+', '-');

    /// <summary>The shared item, and the way that reached it (the same way lists a folder's contents).</summary>
    private async Task<(Access Access, OneDriveItem Item)> OpenShareAsync(Uri share, CancellationToken cancellationToken)
    {
        var access = await AccessForAsync(share, cancellationToken).ConfigureAwait(false);
        try
        {
            return (access, Item(await SendAsync(access, ItemPath(access), cancellationToken).ConfigureAwait(false)));
        }
        catch (OneDriveRefusedException) when (access.Kind != AccessKind.Redeem)
        {
            // The classic API turns away links of accounts Microsoft has moved: try the way their page works.
            var moved = new Access(AccessKind.Redeem, Encode(share));
            return (moved, Item(await SendAsync(moved, ItemPath(moved), cancellationToken).ConfigureAwait(false)));
        }
    }

    private static string ItemPath(Access access) => access.Kind switch
    {
        AccessKind.Redeem => $"shares/u!{access.Id}/driveitem",
        AccessKind.Legacy => $"drives/{Uri.EscapeDataString(access.Drive!)}/items/{Uri.EscapeDataString(access.Id)}" + AuthKey(access, first: true),
        _ => $"shares/u!{access.Id}/root",
    };

    private async Task<IReadOnlyList<OneDriveItem>> ChildrenAsync(Access access, OneDriveItem folder, bool isTop, CancellationToken cancellationToken)
    {
        var path = (access.Kind, isTop) switch
        {
            (AccessKind.Redeem, true) => $"shares/u!{access.Id}/driveitem/children",
            (AccessKind.Shares, true) => $"shares/u!{access.Id}/root/children",
            (AccessKind.Legacy, _) => $"drives/{Uri.EscapeDataString(access.Drive!)}/items/{Uri.EscapeDataString(folder.Id)}/children" + AuthKey(access, first: true),
            _ => $"drives/{Uri.EscapeDataString(folder.DriveId)}/items/{Uri.EscapeDataString(folder.Id)}/children",
        };

        var items = new List<OneDriveItem>();
        Uri? next = new(Base(access), path);
        for (var page = 0; next is not null && page < 100; page++)
        {
            var json = await SendAsync(access, next, cancellationToken).ConfigureAwait(false);
            if (json.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
            {
                items.AddRange(value.EnumerateArray().Select(Item));
            }
            next = Text(json, "@odata.nextLink") is { Length: > 0 } link && Uri.TryCreate(link, UriKind.Absolute, out var u) ? u : null;
        }
        return items;
    }

    private static string AuthKey(Access access, bool first) =>
        string.IsNullOrEmpty(access.AuthKey) ? "" : (first ? "?" : "&") + "authkey=" + Uri.EscapeDataString(access.AuthKey);

    private Uri Base(Access access) => access.Kind == AccessKind.Redeem ? _endpoints.PersonalApi : _endpoints.LegacyApi;

    private Task<JsonElement> SendAsync(Access access, string path, CancellationToken cancellationToken) =>
        SendAsync(access, new Uri(Base(access), path), cancellationToken);

    private async Task<JsonElement> SendAsync(Access access, Uri uri, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/json");
            if (access.Kind == AccessKind.Redeem)
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Badger " + await VisitorTokenAsync(attempt > 0, cancellationToken).ConfigureAwait(false));
                request.Headers.TryAddWithoutValidation("Prefer", "autoredeem");
            }

            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                    return json.RootElement.Clone();
                }
                catch (JsonException ex)
                {
                    throw new SourceException("OneDrive sent something unexpected.", permanent: false, ex);
                }
            }

            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized when access.Kind == AccessKind.Redeem && attempt == 0:
                    continue; // the visitor token may have run out: get a new one and ask once more
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    throw new OneDriveRefusedException();
                case HttpStatusCode.NotFound or HttpStatusCode.Gone:
                    throw new SourceException("This OneDrive file no longer exists, or the link was turned off.", permanent: true);
                case HttpStatusCode.BadRequest:
                    throw new SourceException("OneDrive doesn't recognise this link. Check the whole link was copied, and that it's still shared.", permanent: true);
                case HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable when attempt < 3:
                    await Task.Delay(RetryAfter(response) ?? TimeSpan.FromSeconds(2 << attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                default:
                    throw new SourceException($"OneDrive answered {(int)response.StatusCode}.", permanent: false);
            }
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var delta = response.Headers.RetryAfter?.Delta;
        return delta is { } d && d < TimeSpan.FromMinutes(1) ? d : null;
    }

    /// <summary>The anonymous visitor token OneDrive's page gets (kept until shortly before it runs out).</summary>
    private async Task<string> VisitorTokenAsync(bool renew, CancellationToken cancellationToken)
    {
        if (!renew && Tokens.TryGetValue(_endpoints.Token, out var cached) && cached.Until > DateTime.UtcNow)
        {
            return cached.Token;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoints.Token)
        {
            Content = new StringContent($"{{\"appId\":\"{VisitorAppId}\"}}", Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("AppId", VisitorAppNumber);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string? token = null;
        var until = DateTime.UtcNow.AddMinutes(30);
        if (response.IsSuccessStatusCode)
        {
            try
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                token = Text(json.RootElement, "token");
                if (DateTime.TryParse(Text(json.RootElement, "expiryTimeUtc"), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var expires))
                {
                    until = expires.AddMinutes(-2);
                }
            }
            catch (JsonException)
            {
            }
        }

        if (string.IsNullOrEmpty(token))
        {
            throw new SourceException("OneDrive didn't let Haul in as a visitor. Microsoft may have changed how shared links work, so Haul needs an update.", permanent: false);
        }
        Tokens[_endpoints.Token] = (until, token);
        return token;
    }

    private static OneDriveItem Item(JsonElement e)
    {
        var hashes = e.TryGetProperty("file", out var file) && file.TryGetProperty("hashes", out var h) ? h : default;
        var hash = Text(hashes, "sha256Hash") is { Length: 64 } sha256 ? "sha256:" + sha256.ToLowerInvariant()
            : Text(hashes, "sha1Hash") is { Length: 40 } sha1 ? "sha1:" + sha1.ToLowerInvariant()
            : null;
        var drive = e.TryGetProperty("parentReference", out var parent) ? Text(parent, "driveId") : "";
        var url = Uri.TryCreate(Text(e, "@content.downloadUrl"), UriKind.Absolute, out var u) && u.Scheme == "https" ? u : null;
        return new OneDriveItem(Text(e, "id"), drive, Text(e, "name"),
            e.TryGetProperty("size", out var s) && s.TryGetInt64(out var size) ? size : -1,
            e.TryGetProperty("folder", out _), url, hash);
    }

    private static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private sealed class OneDriveRefusedException() : SourceException(
        "OneDrive refused access. The link may need a sign-in, may not be shared with \"Anyone with the link\", or was turned off.", permanent: true);
}
