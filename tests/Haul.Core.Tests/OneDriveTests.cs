using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Haul.Core.Downloads;
using Haul.Core.Plugins;
using Haul.Core.Plugins.OneDrive;

namespace Haul.Core.Tests;

public sealed class OneDriveTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("https://1drv.ms/u/c/abc123/EaBcDeF", true)]
    [InlineData("https://1drv.ms/u/s!AbCdEfGh", true)]
    [InlineData("https://1drv.ms/", false)]
    [InlineData("https://onedrive.live.com/?cid=ABC&resid=ABC!101&authkey=K", true)]
    [InlineData("https://onedrive.live.com/redir?resid=ABC!101&authkey=K", true)]
    [InlineData("https://onedrive.live.com/?redeem=aHR0cHM6Ly8xZHJ2Lm1z", true)]
    [InlineData("https://onedrive.live.com/about/en-us/", false)]
    [InlineData("https://example.com/?resid=ABC!101", false)]
    public void Personal_links_are_recognised(string url, bool expected) =>
        Assert.Equal(expected, OneDriveClient.IsShareLink(new Uri(url)));

    [Theory]
    [InlineData("https://contoso.sharepoint.com/:x:/s/Team/EaBc?e=xyz", true, false)]
    [InlineData("https://contoso-my.sharepoint.com/:u:/g/personal/ann_contoso_com/EaBc?e=xyz", true, false)]
    [InlineData("https://contoso.sharepoint.com/:f:/s/Team/EaBc?e=xyz", true, true)]
    [InlineData("https://contoso.sharepoint.com/sites/Team/Shared%20Documents/a.pdf", false, false)]
    [InlineData("https://contoso.sharepoint.com.evil.test/:x:/s/Team/EaBc", false, false)]
    public void SharePoint_links_are_recognised(string url, bool expected, bool folder)
    {
        Assert.Equal(expected, OneDrivePlugin.IsSharePointLink(new Uri(url), out var isFolder));
        Assert.Equal(folder, isFolder);
    }

    [Theory]
    [InlineData("https://c.sharepoint.com/:u:/g/x/E?e=abc", "https://c.sharepoint.com/:u:/g/x/E?e=abc&download=1")]
    [InlineData("https://c.sharepoint.com/:u:/g/x/E", "https://c.sharepoint.com/:u:/g/x/E?download=1")]
    [InlineData("https://c.sharepoint.com/:u:/g/x/E?download=0&e=abc#frag", "https://c.sharepoint.com/:u:/g/x/E?e=abc&download=1")]
    public void SharePoint_links_get_download_1(string url, string expected) =>
        Assert.Equal(expected, OneDrivePlugin.SharePointDownload(new Uri(url)).AbsoluteUri);

    [Fact]
    public async Task A_moved_accounts_link_downloads_with_the_visitor_token()
    {
        var ms = new FakeMicrosoft();
        var data = RandomNumberGenerator.GetBytes(900_000);
        ms.Redirects["/u/c/abc/EaNew"] = "https://onedrive.live.com/?redeem=REDEEM1";
        ms.Personal["shares/u!REDEEM1/driveitem"] = ms.FileJson("ITEM1", "Report.pdf", data);
        var link = new Uri("https://1drv.ms/u/c/abc/EaNew");
        var http = new HttpClient(ms);

        var resolved = (await new OneDrivePlugin(ms.Endpoints).ResolveAsync(link, new PluginContext(http), CancellationToken.None)).Single();
        Assert.Equal(("Report.pdf", 900_000L, link), (resolved.FileName, resolved.Size, resolved.Url));
        Assert.Equal("sha1:" + Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant(), resolved.ExpectedHash);

        var item = new DownloadItem { Url = link.AbsoluteUri, FileName = "Report.pdf", Directory = _dir.Path, ExpectedHash = resolved.ExpectedHash };
        await new SegmentedDownloader(http, new BandwidthLimiter(), [new OneDriveSource(ms.Endpoints)])
            .RunAsync(item, new DownloadOptions { MaxConnections = 3, MinSegmentSize = 64 * 1024 }, CancellationToken.None);
        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath));
        Assert.Equal(VerifyState.Passed, item.Verification);

        // Asked as OneDrive's page asks; one token served every request.
        Assert.Equal(1, ms.TokenRequests);
        Assert.Contains("5cbed6ac-a083-4e14-b191-b4ba07653de2", ms.TokenBody);
        Assert.All(ms.PersonalAuth, a => Assert.Equal("Badger TOKEN1|autoredeem", a));
    }

    [Fact]
    public async Task A_folder_becomes_its_files_across_pages_and_subfolders()
    {
        var ms = new FakeMicrosoft();
        var notes = RandomNumberGenerator.GetBytes(5_000);
        var beach = RandomNumberGenerator.GetBytes(200_000);
        ms.Redirects["/f/c/abc/EaFolder"] = "https://onedrive.live.com/?redeem=REDEEM2";
        ms.Personal["shares/u!REDEEM2/driveitem"] = ms.FolderJson("ROOT", "Trip");
        ms.Personal["shares/u!REDEEM2/driveitem/children"] = Page([ms.FileJson("N1", "notes.txt", notes)], ms.PersonalUrl("page2"));
        ms.Personal["page2"] = Page([ms.FolderJson("SUB", "Day 1"), ms.FolderJson("LOCKED", "Private")]);
        ms.Personal["drives/DRIVE1/items/SUB/children"] = Page([ms.FileJson("B1", "beach.jpg", beach)]);
        var link = new Uri("https://1drv.ms/f/c/abc/EaFolder");
        var http = new HttpClient(ms);

        var links = await new OneDrivePlugin(ms.Endpoints).ResolveAsync(link, new PluginContext(http), CancellationToken.None);
        Assert.Equal(2, links.Count);
        var first = links.Single(l => l.FileName == "notes.txt");
        var second = links.Single(l => l.FileName == "beach.jpg");
        Assert.Equal(("Trip", null), (first.Package, first.Folder));
        Assert.Equal(("Trip", "Day 1", 200_000L), (second.Package, second.Folder, second.Size));
        Assert.Equal("haul-item=B1", second.Url.Fragment.TrimStart('#'));

        var item = new DownloadItem { Url = second.Url.AbsoluteUri, FileName = "beach.jpg", Directory = _dir.Path };
        await new SegmentedDownloader(http, new BandwidthLimiter(), [new OneDriveSource(ms.Endpoints)])
            .RunAsync(item, new DownloadOptions(), CancellationToken.None);
        Assert.Equal(beach, await File.ReadAllBytesAsync(item.FullPath));
    }

    [Fact]
    public async Task Classic_links_work_anonymously_and_refused_ones_fall_back_to_the_visitor_way()
    {
        var ms = new FakeMicrosoft();
        var data = RandomNumberGenerator.GetBytes(1000);
        ms.Legacy["drives/CID/items/CID!101?authkey=KEY"] = ms.FileJson("CID!101", "old.zip", data);
        var http = new HttpClient(ms);
        var plugin = new OneDrivePlugin(ms.Endpoints);

        var classic = new Uri("https://onedrive.live.com/?cid=CID&resid=CID!101&authkey=KEY");
        Assert.Equal("old.zip", (await plugin.ResolveAsync(classic, new PluginContext(http), CancellationToken.None)).Single().FileName);
        Assert.Equal(0, ms.TokenRequests);

        // The classic API turns this one away (its account was moved): the visitor way gets it.
        var moved = new Uri("https://onedrive.live.com/?cid=CID&resid=CID!202&authkey=KEY");
        ms.Legacy["drives/CID/items/CID!202?authkey=KEY"] = null;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(moved.AbsoluteUri)).TrimEnd('=').Replace('/', '_').Replace('+', '-');
        ms.Personal[$"shares/u!{encoded}/driveitem"] = ms.FileJson("X202", "moved.zip", data);
        Assert.Equal("moved.zip", (await plugin.ResolveAsync(moved, new PluginContext(http), CancellationToken.None)).Single().FileName);
        Assert.Equal(1, ms.TokenRequests);
    }

    [Fact]
    public async Task An_expired_visitor_token_is_renewed_and_errors_are_plain()
    {
        var ms = new FakeMicrosoft { RejectFirstToken = true };
        ms.Personal["shares/u!REDEEM3/driveitem"] = ms.FileJson("I3", "a.bin", new byte[10]);
        var http = new HttpClient(ms);
        var plugin = new OneDrivePlugin(ms.Endpoints);

        var link = new Uri("https://onedrive.live.com/?redeem=REDEEM3");
        Assert.Equal("a.bin", (await plugin.ResolveAsync(link, new PluginContext(http), CancellationToken.None)).Single().FileName);
        Assert.Equal(2, ms.TokenRequests);

        var gone = await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://onedrive.live.com/?redeem=MISSING"), new PluginContext(http), CancellationToken.None));
        Assert.Contains("no longer exists", gone.Message);

        // What Microsoft answers for a link it can't place ("Invalid hostname for this tenancy").
        ms.Personal["shares/u!BADLINK/driveitem"] = new JsonObject { ["__status"] = 400 };
        var bad = await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://onedrive.live.com/?redeem=BADLINK"), new PluginContext(http), CancellationToken.None));
        Assert.Contains("doesn't recognise", bad.Message);

        var broken = new FakeMicrosoft { TokenFails = true };
        var noToken = await Assert.ThrowsAsync<PluginException>(() =>
            new OneDrivePlugin(broken.Endpoints).ResolveAsync(new Uri("https://onedrive.live.com/?redeem=R"), new PluginContext(new HttpClient(broken)), CancellationToken.None));
        Assert.Contains("needs an update", noToken.Message);
    }

    [Fact]
    public async Task SharePoint_links_download_the_file_and_say_when_they_need_a_sign_in()
    {
        var ms = new FakeMicrosoft();
        var http = new HttpClient(ms);
        var plugin = new OneDrivePlugin(ms.Endpoints);

        var link = new Uri("https://contoso.sharepoint.com/:b:/s/Team/EaFile?e=abc");
        var resolved = (await plugin.ResolveAsync(link, new PluginContext(http), CancellationToken.None)).Single();
        Assert.Equal("https://contoso.sharepoint.com/:b:/s/Team/EaFile?e=abc&download=1", resolved.Url.AbsoluteUri);
        Assert.Equal(("Plan.pdf", 4096L), (resolved.FileName, resolved.Size));

        var locked = await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://contoso.sharepoint.com/:b:/s/Team/EaLocked?e=abc"), new PluginContext(http), CancellationToken.None));
        Assert.Contains("sign-in", locked.Message);

        var folder = await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://contoso.sharepoint.com/:f:/s/Team/EaDir?e=abc"), new PluginContext(http), CancellationToken.None));
        Assert.Contains("folders", folder.Message);
    }

    private static JsonObject Page(JsonObject[] items, string? next = null)
    {
        var page = new JsonObject { ["value"] = new JsonArray([.. items]) };
        if (next is not null)
        {
            page["@odata.nextLink"] = next;
        }
        return page;
    }

    /// <summary>1drv.ms, the visitor token service, both OneDrive APIs, a download server and SharePoint, in memory.</summary>
    private sealed class FakeMicrosoft : HttpMessageHandler
    {
        private readonly string _id = Guid.NewGuid().ToString("N")[..8];
        private readonly ConcurrentDictionary<string, byte[]> _files = new();
        private int _tokens;

        public FakeMicrosoft() => Endpoints = new OneDriveEndpoints(
            new Uri($"https://token-{_id}.test/v1.0/token"), new Uri($"https://legacy-{_id}.test/v1.0/"), new Uri($"https://personal-{_id}.test/_api/v2.0/"));

        public OneDriveEndpoints Endpoints { get; }

        public Dictionary<string, string> Redirects { get; } = [];

        public Dictionary<string, JsonObject?> Personal { get; } = [];

        public Dictionary<string, JsonObject?> Legacy { get; } = [];

        public int TokenRequests => _tokens;

        public string TokenBody { get; private set; } = "";

        public ConcurrentBag<string> PersonalAuth { get; } = [];

        public bool RejectFirstToken { get; init; }

        public bool TokenFails { get; init; }

        public string PersonalUrl(string path) => new Uri(Endpoints.PersonalApi, path).AbsoluteUri;

        public JsonObject FileJson(string id, string name, byte[] data)
        {
            _files[id] = data;
            return new JsonObject
            {
                ["id"] = id,
                ["name"] = name,
                ["size"] = data.Length,
                ["file"] = new JsonObject { ["hashes"] = new JsonObject { ["sha1Hash"] = Convert.ToHexString(SHA1.HashData(data)) } },
                ["parentReference"] = new JsonObject { ["driveId"] = "DRIVE1" },
                ["@content.downloadUrl"] = $"https://dl-{_id}.test/{id}?tempauth=abc",
            };
        }

        public JsonObject FolderJson(string id, string name) => new()
        {
            ["id"] = id,
            ["name"] = name,
            ["folder"] = new JsonObject { ["childCount"] = 1 },
            ["parentReference"] = new JsonObject { ["driveId"] = "DRIVE1" },
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var host = uri.Host;
            if (host == "1drv.ms")
            {
                // HttpClient would have followed the redirect: the answer's request is the final address.
                return Redirects.TryGetValue(uri.AbsolutePath, out var to)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = new HttpRequestMessage(HttpMethod.Get, to), Content = new StringContent("<html/>") }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (host == Endpoints.Token.Host)
            {
                var count = Interlocked.Increment(ref _tokens);
                TokenBody = await request.Content!.ReadAsStringAsync(cancellationToken) + " AppId=" + string.Join(",", request.Headers.GetValues("AppId"));
                return TokenFails
                    ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                    : Json(new JsonObject { ["token"] = $"TOKEN{count}", ["expiryTimeUtc"] = DateTime.UtcNow.AddHours(1).ToString("o") });
            }
            if (host == Endpoints.PersonalApi.Host)
            {
                var auth = request.Headers.Authorization?.ToString() ?? string.Join("", request.Headers.TryGetValues("Authorization", out var a) ? a : []);
                var prefer = request.Headers.TryGetValues("Prefer", out var p) ? string.Join("", p) : "";
                PersonalAuth.Add($"{auth}|{prefer}");
                if (RejectFirstToken && auth == "Badger TOKEN1")
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }
                return Answer(Personal, Endpoints.PersonalApi.MakeRelativeUri(uri).OriginalString);
            }
            if (host == Endpoints.LegacyApi.Host)
            {
                return Answer(Legacy, Uri.UnescapeDataString(Endpoints.LegacyApi.MakeRelativeUri(uri).OriginalString));
            }
            if (host == $"dl-{_id}.test")
            {
                var data = _files[uri.AbsolutePath.Trim('/')];
                return await new HttpMessageInvoker(new FakeServer(data)).SendAsync(request, cancellationToken);
            }
            if (host == "contoso.sharepoint.com")
            {
                if (uri.AbsolutePath.Contains("EaLocked"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://login.microsoftonline.com/common/oauth2"),
                        Content = new StringContent("<html>Sign in</html>", Encoding.UTF8, "text/html"),
                    };
                }
                var response = await new HttpMessageInvoker(new FakeServer(new byte[4096]) { ContentDisposition = "attachment; filename=\"Plan.pdf\"" })
                    .SendAsync(request, cancellationToken);
                return response;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Answer(Dictionary<string, JsonObject?> routes, string path) =>
            routes.TryGetValue(path, out var json)
                ? json is null ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    : json["__status"] is { } status ? new HttpResponseMessage((HttpStatusCode)(int)status) : Json(json)
                : new HttpResponseMessage(HttpStatusCode.NotFound);

        private static HttpResponseMessage Json(JsonObject json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}
