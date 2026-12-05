using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Haul.Core.Downloads;
using Haul.Core.Plugins;
using Haul.Core.Plugins.MediaFire;

namespace Haul.Core.Tests;

public sealed class MediaFireTests : IDisposable
{
    private static readonly Uri Site = new("https://www.mediafire.com/");

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("https://www.mediafire.com/file/abc123def456/setup.exe/file", false, "abc123def456")]
    [InlineData("https://mediafire.com/file_premium/abc123def456/setup.exe", false, "abc123def456")]
    [InlineData("https://www.mediafire.com/download/abc123def456", false, "abc123def456")]
    [InlineData("https://www.mediafire.com/?abc123def456", false, "abc123def456")]
    [InlineData("https://www.mediafire.com/folder/fold3rk3y123/My_Stuff", true, "fold3rk3y123")]
    public void Links_are_understood(string url, bool folder, string key) =>
        Assert.Equal((folder, key), MediaFirePlugin.Parse(new Uri(url)));

    [Theory]
    [InlineData("https://www.mediafire.com/")]
    [InlineData("https://www.mediafire.com/upgrade/")]
    [InlineData("https://example.com/file/abc123def456/x")]
    [InlineData("https://www.mediafire.com/file/ab-<>/x")]
    public void Other_links_are_left_alone(string url) =>
        Assert.Null(MediaFirePlugin.Parse(new Uri(url)));

    [Theory]
    [InlineData("scrambled")]
    [InlineData("href")]
    [InlineData("elsewhere")]
    public async Task A_file_downloads_from_its_pages_link_and_is_checked(string style)
    {
        var mf = new FakeMediaFire();
        var data = mf.AddFile("abc123def456", "setup.exe", 600_000, style);
        var http = new HttpClient(mf);
        var link = new Uri("https://www.mediafire.com/file/abc123def456/setup.exe/file");

        var resolved = (await new MediaFirePlugin(Site).ResolveAsync(link, new PluginContext(http), CancellationToken.None)).Single();
        Assert.Equal(("setup.exe", 600_000L), (resolved.FileName, resolved.Size));
        Assert.Equal("https://www.mediafire.com/file/abc123def456", resolved.Url.AbsoluteUri);
        Assert.Equal("sha256:" + Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), resolved.ExpectedHash);

        var item = new DownloadItem { Url = resolved.Url.AbsoluteUri, FileName = "setup.exe", Directory = _dir.Path, ExpectedHash = resolved.ExpectedHash };
        await new SegmentedDownloader(http, new BandwidthLimiter(), [new MediaFireSource(Site)])
            .RunAsync(item, new DownloadOptions { MaxConnections = 3, MinSegmentSize = 64 * 1024 }, CancellationToken.None);
        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath));
        Assert.Equal(VerifyState.Passed, item.Verification);
    }

    [Fact]
    public async Task A_folder_becomes_its_files_across_chunks_and_subfolders()
    {
        var mf = new FakeMediaFire();
        mf.AddFile("file000000a1", "a.txt", 10, "href");
        mf.AddFile("file000000b2", "b.txt", 20, "href");
        mf.AddFile("file000000c3", "c.jpg", 30, "href");
        mf.Folders["fold3rk3y123"] = ("Trip", [["file000000a1"], ["file000000b2"]], [("sub000000001", "Day 1")]);
        mf.Folders["sub000000001"] = ("Day 1", [["file000000c3"]], []);

        var links = await new MediaFirePlugin(Site).ResolveAsync(new Uri("https://www.mediafire.com/folder/fold3rk3y123/Trip"),
            new PluginContext(new HttpClient(mf)), CancellationToken.None);
        Assert.Equal(["a.txt", "b.txt", "c.jpg"], links.Select(l => l.FileName));
        Assert.All(links, l => Assert.Equal("Trip", l.Package));
        Assert.Equal([null, null, "Day 1"], links.Select(l => l.Folder));
        Assert.Equal(2, mf.Chunks["fold3rk3y123"]);
    }

    [Fact]
    public async Task Missing_files_and_robot_checks_get_plain_messages()
    {
        var mf = new FakeMediaFire();
        var http = new HttpClient(mf);
        var plugin = new MediaFirePlugin(Site);

        var unknown = await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://www.mediafire.com/file/nosuchfile12"), new PluginContext(http), CancellationToken.None));
        Assert.Contains("doesn't exist", unknown.Message);

        mf.AddFile("removed00001", "gone.zip", 10, "missing");
        var gone = await Assert.ThrowsAsync<SourceException>(() =>
            new MediaFireClient(http, Site).DownloadUrlAsync("removed00001", CancellationToken.None));
        Assert.True(gone.Permanent);

        mf.AddFile("robot0000001", "x.zip", 10, "robot");
        var robot = await Assert.ThrowsAsync<SourceException>(() =>
            new MediaFireClient(http, Site).DownloadUrlAsync("robot0000001", CancellationToken.None));
        Assert.Contains("robot", robot.Message);
        Assert.False(robot.Permanent);
    }

    /// <summary>MediaFire's API, its file pages (showing the link in each way it does) and a download server.</summary>
    private sealed class FakeMediaFire : HttpMessageHandler
    {
        private readonly Dictionary<string, (string Name, byte[] Data, string Style)> _files = [];

        public Dictionary<string, (string Name, string[][] FileChunks, (string Key, string Name)[] Subfolders)> Folders { get; } = [];

        public Dictionary<string, int> Chunks { get; } = [];

        public byte[] AddFile(string key, string name, int size, string style)
        {
            var data = RandomNumberGenerator.GetBytes(size);
            _files[key] = (name, data, style);
            return data;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            if (uri.Host == "download1234.mediafire.com")
            {
                var key = uri.AbsolutePath.Split('/')[2];
                return await new HttpMessageInvoker(new FakeServer(_files[key].Data)).SendAsync(request, cancellationToken);
            }

            switch (uri.AbsolutePath)
            {
                case "/api/1.5/file/get_info.php":
                    return _files.TryGetValue(query["quick_key"]!, out var f)
                        ? Api(new JsonObject { ["file_info"] = FileJson(query["quick_key"]!, f.Name, f.Data) })
                        : ApiError(110, "Unknown or Invalid QuickKey");
                case "/api/1.5/folder/get_info.php":
                    return Folders.TryGetValue(query["folder_key"]!, out var info)
                        ? Api(new JsonObject { ["folder_info"] = new JsonObject { ["folderkey"] = query["folder_key"], ["name"] = info.Name } })
                        : ApiError(112, "Unknown or invalid FolderKey");
                case "/api/1.5/folder/get_content.php":
                {
                    var folder = Folders[query["folder_key"]!];
                    var chunk = int.Parse(query["chunk"]!);
                    var type = query["content_type"]!;
                    JsonArray list;
                    bool more;
                    if (type == "files")
                    {
                        Chunks[query["folder_key"]!] = chunk;
                        list = [.. folder.FileChunks[chunk - 1].Select(k => (JsonNode)FileJson(k, _files[k].Name, _files[k].Data))];
                        more = chunk < folder.FileChunks.Length;
                    }
                    else
                    {
                        list = [.. folder.Subfolders.Select(s => (JsonNode)new JsonObject { ["folderkey"] = s.Key, ["name"] = s.Name })];
                        more = false;
                    }
                    return Api(new JsonObject { ["folder_content"] = new JsonObject { [type] = list, ["more_chunks"] = more ? "yes" : "no" } });
                }
            }

            if (uri.AbsolutePath.StartsWith("/file/", StringComparison.Ordinal))
            {
                var key = uri.AbsolutePath.Split('/')[2];
                var (name, _, style) = _files[key];
                var url = $"https://download1234.mediafire.com/tok3n/{key}/{name}";
                var html = style switch
                {
                    "scrambled" => $"""<a class="input popsok" aria-label="Download file" href="javascript:void(0)" data-scrambled-url="{Convert.ToBase64String(Encoding.UTF8.GetBytes(url)).TrimEnd('=')}" id="downloadButton">Download</a>""",
                    "href" => $"""<a class="input" href="{url}?a=1&amp;b=2" id="downloadButton" rel="nofollow">Download (586KB)</a>""",
                    "elsewhere" => $"""<script>window.location.href = '{url}';</script>""",
                    "missing" => "<h1>Something appears to be missing</h1>",
                    _ => "<title>Just a moment...</title><div class=\"cf-turnstile\">captcha</div>",
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"<html><body>{html}</body></html>", Encoding.UTF8, "text/html") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static JsonObject FileJson(string key, string name, byte[] data) => new()
        {
            ["quickkey"] = key,
            ["filename"] = name,
            ["size"] = data.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["hash"] = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
        };

        private static HttpResponseMessage Api(JsonObject response)
        {
            response["result"] = "Success";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject { ["response"] = response }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
        }

        private static HttpResponseMessage ApiError(int code, string message) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(new JsonObject { ["response"] = new JsonObject { ["result"] = "Error", ["error"] = code, ["message"] = message } }.ToJsonString(),
                Encoding.UTF8, "application/json"),
        };
    }
}
