using System.Net;
using Haul.Core.Downloads;
using Haul.Core.Plugins;
using Haul.Core.Plugins.FileHosts;

namespace Haul.Core.Tests;

public sealed class FileHostTests
{
    private readonly FakeSite _site = new();

    private PluginContext Context() => new(new HttpClient(_site));

    private static Task<IReadOnlyList<ResolvedLink>> Resolve(ILinkPlugin plugin, string url, PluginContext context) =>
        plugin.ResolveAsync(new Uri(url), context, CancellationToken.None);

    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    // ---- PixelDrain ----

    [Theory]
    [InlineData("https://pixeldrain.com/u/_SqVWi", false, "_SqVWi")]
    [InlineData("https://pixeldrain.com/api/file/abc123?download", false, "abc123")]
    [InlineData("https://pixeldra.in/u/abc123", false, "abc123")]
    [InlineData("https://pixeldrain.com/l/Lst123#item=2", true, "Lst123")]
    public void PixelDrain_links_are_understood(string url, bool list, string id) =>
        Assert.Equal((list, id), PixelDrainPlugin.Parse(new Uri(url)));

    [Theory]
    [InlineData("https://pixeldrain.com/")]
    [InlineData("https://pixeldrain.com/d/abc123")]
    [InlineData("https://example.com/u/abc123")]
    public void Other_PixelDrain_pages_are_left_alone(string url) => Assert.Null(PixelDrainPlugin.Parse(new Uri(url)));

    [Fact]
    public async Task A_PixelDrain_file_comes_with_its_sha256_and_downloads_from_the_API()
    {
        _site.Json("https://pixeldrain.com/api/file/abc123/info", $$"""{"success":true,"id":"abc123","name":"photo.jpg","size":1234,"hash_sha256":"{{Sha.ToUpperInvariant()}}","availability":"","can_download":true}""");
        var link = Assert.Single(await Resolve(new PixelDrainPlugin(), "https://pixeldrain.com/u/abc123", Context()));
        Assert.Equal("https://pixeldrain.com/u/abc123", link.Url.AbsoluteUri);
        Assert.Equal(("photo.jpg", 1234L, "sha256:" + Sha), (link.FileName, link.Size, link.ExpectedHash));

        var target = await new PixelDrainSource().OpenAsync(new HttpClient(_site), link.Url, CancellationToken.None);
        Assert.Equal("https://pixeldrain.com/api/file/abc123?download", target.DirectUrl.AbsoluteUri);
    }

    [Fact]
    public async Task A_PixelDrain_list_becomes_its_files()
    {
        _site.Json("https://pixeldrain.com/api/list/Lst123", """{"success":true,"title":"Holiday","files":[{"id":"aaaa11","name":"a.jpg","size":1},{"id":"bbbb22","name":"b.jpg","size":2}]}""");
        var links = await Resolve(new PixelDrainPlugin(), "https://pixeldrain.com/l/Lst123", Context());
        Assert.Equal(["https://pixeldrain.com/u/aaaa11", "https://pixeldrain.com/u/bbbb22"], links.Select(l => l.Url.AbsoluteUri));
        Assert.All(links, l => Assert.Equal("Holiday", l.Package));
    }

    [Fact]
    public async Task A_PixelDrain_captcha_or_limit_is_reported_not_solved()
    {
        _site.Json("https://pixeldrain.com/api/file/abc123/info", """{"success":true,"id":"abc123","name":"x.zip","size":5,"availability":"ip_download_limited_captcha_required"}""");
        var ex = await Assert.ThrowsAsync<SourceException>(() => new PixelDrainSource().OpenAsync(new HttpClient(_site), new Uri("https://pixeldrain.com/u/abc123"), CancellationToken.None));
        Assert.Contains("captcha", ex.Message);
        Assert.Contains("too many downloads from your connection", ex.Message);
        Assert.False(ex.Permanent);
        Assert.DoesNotContain(_site.Requests, r => r.Contains("?download"));

        _site.Add("https://pixeldrain.com/api/file/gone11/info", HttpStatusCode.NotFound, """{"success":false,"value":"not_found","message":"The entity you requested could not be found"}""", "application/json");
        var gone = await Assert.ThrowsAsync<PluginException>(() => Resolve(new PixelDrainPlugin(), "https://pixeldrain.com/u/gone11", Context()));
        Assert.Contains("doesn't exist", gone.Message);
    }

    // ---- pCloud ----

    [Theory]
    [InlineData("https://u.pcloud.link/publink/show?code=XZabc123def", "XZabc123def", false, null)]
    [InlineData("https://e.pcloud.link/publink/show?code=XZabc123def&fileid=42", "XZabc123def", true, 42L)]
    [InlineData("https://my.pcloud.com/#page=publink&code=XZabc123def", "XZabc123def", false, null)]
    public void PCloud_links_are_understood(string url, string code, bool europe, long? fileId) =>
        Assert.Equal(new PCloudLink(code, europe, fileId), PCloudPlugin.Parse(new Uri(url)));

    [Fact]
    public void Other_pCloud_pages_are_left_alone()
    {
        Assert.Null(PCloudPlugin.Parse(new Uri("https://www.pcloud.com/pricing.html")));
        Assert.Null(PCloudPlugin.Parse(new Uri("https://u.pcloud.link/publink/show")));
    }

    private const string PCloudFolder = """
        {"result":0,"metadata":{"isfolder":true,"name":"Trip","contents":[
          {"isfolder":false,"name":"a.jpg","fileid":1,"size":10},
          {"isfolder":true,"name":"Day 2","contents":[{"isfolder":false,"name":"b.jpg","fileid":2,"size":20}]}]}}
        """;

    [Fact]
    public async Task A_pCloud_folder_becomes_its_files_and_each_gets_a_fresh_address_when_it_downloads()
    {
        _site.Json("https://api.pcloud.com/showpublink?code=XZabc123def", PCloudFolder);
        var links = await Resolve(new PCloudPlugin(), "https://u.pcloud.link/publink/show?code=XZabc123def", Context());
        Assert.Equal(["a.jpg", "b.jpg"], links.Select(l => l.FileName));
        Assert.Equal([null, "Day 2"], links.Select(l => l.Folder));
        Assert.All(links, l => Assert.Equal("Trip", l.Package));
        Assert.Equal("https://u.pcloud.link/publink/show?code=XZabc123def&fileid=2", links[1].Url.AbsoluteUri);
        Assert.DoesNotContain(_site.Requests, r => r.Contains("getpublinkdownload")); // only when downloading

        _site.Json("https://api.pcloud.com/getpublinkdownload?code=XZabc123def&fileid=2", """{"result":0,"path":"/cBZ/b.jpg","hosts":["c1.pcloud.com","c2.pcloud.com"],"expires":"x"}""");
        var target = await new PCloudSource().OpenAsync(new HttpClient(_site), links[1].Url, CancellationToken.None);
        Assert.Equal(("https://c1.pcloud.com/cBZ/b.jpg", "b.jpg", 20L), (target.DirectUrl.AbsoluteUri, target.FileName, target.Size));
    }

    [Fact]
    public async Task A_pCloud_code_the_US_doesnt_know_is_looked_for_in_Europe_and_errors_are_explained()
    {
        _site.Json("https://api.pcloud.com/showpublink?code=XZeu12345", """{"result":7001,"error":"Invalid link"}""");
        _site.Json("https://eapi.pcloud.com/showpublink?code=XZeu12345", """{"result":0,"metadata":{"isfolder":false,"name":"x.zip","fileid":9,"size":5}}""");
        var link = Assert.Single(await Resolve(new PCloudPlugin(), "https://u.pcloud.link/publink/show?code=XZeu12345", Context()));
        Assert.Equal(("x.zip", 5L), (link.FileName, link.Size));

        _site.Json("https://api.pcloud.com/showpublink?code=XZgone123", """{"result":7004,"error":"Link expired"}""");
        var ex = await Assert.ThrowsAsync<PluginException>(() => Resolve(new PCloudPlugin(), "https://u.pcloud.link/publink/show?code=XZgone123", Context()));
        Assert.Equal("This pCloud link has expired.", ex.Message);
    }

    // ---- Yandex Disk ----

    [Theory]
    [InlineData("https://disk.yandex.ru/d/AbC123xyz", "d", "AbC123xyz", "")]
    [InlineData("https://yadi.sk/i/AbC123xyz", "i", "AbC123xyz", "")]
    [InlineData("https://disk.yandex.com/d/AbC123xyz/Day%202/b.jpg", "d", "AbC123xyz", "/Day 2/b.jpg")]
    public void Yandex_links_are_understood(string url, string kind, string key, string path)
    {
        var link = YandexDiskPlugin.Parse(new Uri(url))!;
        Assert.Equal((kind, key, path), (link.Kind, link.Key, link.Path));
        Assert.Equal(new Uri(url).AbsoluteUri, link.ToUri().AbsoluteUri);
    }

    [Fact]
    public void Other_Yandex_pages_are_left_alone()
    {
        Assert.Null(YandexDiskPlugin.Parse(new Uri("https://disk.yandex.ru/client/disk")));
        Assert.Null(YandexDiskPlugin.Parse(new Uri("https://yandex.ru/d/AbC123xyz")));
    }

    private static string YandexUrl(string endpoint, string key, string? path, bool page = true) =>
        $"https://cloud-api.yandex.net/v1/disk/public/{endpoint}?public_key={Uri.EscapeDataString(key)}"
        + (path is null ? "" : $"&path={Uri.EscapeDataString(path)}") + (page ? "&limit=200&offset=0" : "");

    [Fact]
    public async Task A_Yandex_folder_becomes_its_files_with_their_checksums()
    {
        const string key = "https://disk.yandex.ru/d/AbC123xyz";
        _site.Json(YandexUrl("resources", key, null), """
            {"name":"Trip","type":"dir","path":"/","_embedded":{"total":2,"items":[
              {"name":"Day 2","type":"dir","path":"/Day 2"},
              {"name":"a.jpg","type":"file","path":"/a.jpg","size":10,"md5":"0123456789ABCDEF0123456789abcdef"}]}}
            """);
        _site.Json(YandexUrl("resources", key, "/Day 2"), $$$"""
            {"name":"Day 2","type":"dir","path":"/Day 2","_embedded":{"total":1,"items":[
              {"name":"b.jpg","type":"file","path":"/Day 2/b.jpg","size":20,"md5":"0123456789abcdef0123456789abcdef","sha256":"{{{Sha}}}"}]}}
            """);
        var links = await Resolve(new YandexDiskPlugin(), key, Context());
        Assert.Equal(["a.jpg", "b.jpg"], links.Select(l => l.FileName));
        Assert.Equal(["md5:0123456789abcdef0123456789abcdef", "sha256:" + Sha], links.Select(l => l.ExpectedHash));
        Assert.Equal([null, "Day 2"], links.Select(l => l.Folder));
        Assert.Equal("https://disk.yandex.ru/d/AbC123xyz/Day%202/b.jpg", links[1].Url.AbsoluteUri);

        _site.Json(YandexUrl("resources", key, "/Day 2/b.jpg"), """{"name":"b.jpg","type":"file","size":20}""");
        _site.Json(YandexUrl("resources/download", key, "/Day 2/b.jpg", page: false), """{"href":"https://downloader.disk.yandex.ru/disk/abc?filename=b.jpg","method":"GET","templated":false}""");
        var target = await new YandexDiskSource().OpenAsync(new HttpClient(_site), links[1].Url, CancellationToken.None);
        Assert.Equal(("https://downloader.disk.yandex.ru/disk/abc?filename=b.jpg", "b.jpg", 20L), (target.DirectUrl.AbsoluteUri, target.FileName, target.Size));
    }

    [Fact]
    public async Task A_missing_Yandex_link_says_so()
    {
        var ex = await Assert.ThrowsAsync<PluginException>(() => Resolve(new YandexDiskPlugin(), "https://yadi.sk/d/Gone12345", Context()));
        Assert.Contains("doesn't exist", ex.Message);
    }

    // ---- GoFile ----

    [Theory]
    [InlineData("https://gofile.io/d/AbC123", "AbC123")]
    [InlineData("https://gofile.io/d/0f8fad5b-d9cb-469f-a165-70867728950e", "0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("https://gofile.io/", null)]
    [InlineData("https://gofile.io/d/AbC123/extra", null)]
    public void GoFile_links_are_understood(string url, string? code) => Assert.Equal(code, GoFilePlugin.Parse(new Uri(url)));

    [Fact]
    public async Task A_GoFile_folder_becomes_its_files_across_pages_and_subfolders()
    {
        _site.Json("https://api.gofile.io/contents/AbC123?page=1&pageSize=1000", """
            {"status":"ok","data":{"id":"root","type":"folder","name":"Shared","children":{
              "f1":{"id":"f1","type":"file","name":"a.zip","size":10,"md5":"0123456789abcdef0123456789abcdef","link":"https://store-1.gofile.io/download/web/f1/a.zip"},
              "d1":{"id":"d1","type":"folder","name":"Deep"}}},
             "metadata":{"page":1,"hasNextPage":true}}
            """);
        _site.Json("https://api.gofile.io/contents/AbC123?page=2&pageSize=1000", """
            {"status":"ok","data":{"id":"root","type":"folder","name":"Shared","children":{
              "f2":{"id":"f2","type":"file","name":"b.zip","size":20,"link":"https://store-2.gofile.io/download/web/f2/b.zip"}}},
             "metadata":{"page":2,"hasNextPage":false}}
            """);
        _site.Json("https://api.gofile.io/contents/d1?page=1&pageSize=1000", """
            {"status":"ok","data":{"id":"d1","type":"folder","name":"Deep","children":{
              "f3":{"id":"f3","type":"file","name":"c.zip","size":30,"link":"https://store-1.gofile.io/download/web/f3/c.zip"}}}}
            """);
        var links = await Resolve(new GoFilePlugin(), "https://gofile.io/d/AbC123", Context());
        Assert.Equal(["a.zip", "b.zip", "c.zip"], links.Select(l => l.FileName));
        Assert.Equal([null, null, "Deep"], links.Select(l => l.Folder));
        Assert.Equal("md5:0123456789abcdef0123456789abcdef", links[0].ExpectedHash);
        Assert.Equal("https://store-2.gofile.io/download/web/f2/b.zip", links[1].Url.AbsoluteUri);
        Assert.All(links, l => Assert.Equal("Shared", l.Package));
    }

    [Theory]
    [InlineData("error-notPremium", "premium accounts only")]
    [InlineData("error-token", "API token")]
    [InlineData("error-passwordRequired", "password")]
    public async Task GoFile_says_what_it_needs(string status, string expected)
    {
        _site.Add("https://api.gofile.io/contents/AbC123?page=1&pageSize=1000", HttpStatusCode.Unauthorized, $$$"""{"status":"{{{status}}}","data":{}}""", "application/json");
        var ex = await Assert.ThrowsAsync<PluginException>(() => Resolve(new GoFilePlugin(), "https://gofile.io/d/AbC123", Context()));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void The_file_hosts_are_built_in()
    {
        var ids = BuiltInPlugins.Link().Select(p => p.Id).ToList();
        Assert.Subset(ids.ToHashSet(), new HashSet<string> { "pixeldrain", "gofile", "pcloud", "yandex-disk" });
        Assert.Contains(DownloadSources.BuiltIn, s => s is PixelDrainSource);
        Assert.Contains(DownloadSources.BuiltIn, s => s is PCloudSource);
        Assert.Contains(DownloadSources.BuiltIn, s => s is YandexDiskSource);
    }
}
