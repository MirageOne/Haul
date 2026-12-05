using System.Net;
using Haul.Core.Plugins;

namespace Haul.Core.Tests;

/// <summary>Hugging Face and the Internet Archive.</summary>
public sealed class DataSiteTests
{
    private const string Sha = "c966da3b74697803352ca7c6f2f220e7090a557b619de9da0c6b34d89f7825c1";

    [Theory]
    [InlineData("https://huggingface.co/org/model", true)]
    [InlineData("https://huggingface.co/org/model/tree/main/onnx", true)]
    [InlineData("https://hf.co/org/model/blob/main/a.json", true)]
    [InlineData("https://huggingface.co/datasets/org/data", true)]
    [InlineData("https://huggingface.co/spaces/org/demo", true)]
    [InlineData("https://huggingface.co/org/model/resolve/main/a.bin", false)]
    [InlineData("https://huggingface.co/docs/hub/index", false)]
    [InlineData("https://huggingface.co/org", false)]
    [InlineData("https://huggingface.co/datasets", false)]
    [InlineData("https://huggingface.co/org/model/discussions", false)]
    public void Hugging_Face_links_are_recognised(string url, bool claimed) =>
        Assert.Equal(claimed, new HuggingFacePlugin().CanHandle(new Uri(url)));

    [Fact]
    public async Task A_Hugging_Face_repository_becomes_its_files_across_pages_with_folders_and_hashes()
    {
        var site = new FakeSite();
        site.Json("https://huggingface.co/api/models/org/model", """{"id":"org/model","gated":false}""");
        site.Json("https://huggingface.co/api/models/org/model/tree/main?recursive=true", $$$"""
            [{"type":"directory","path":"onnx","size":0},
             {"type":"file","path":"config.json","size":665,"oid":"60c1"},
             {"type":"file","path":"model.safetensors","size":125162496,"lfs":{"oid":"{{{Sha}}}","size":125162496}}]
            """, next: "https://huggingface.co/api/models/org/model/tree/main?recursive=true&cursor=abc");
        site.Json("https://huggingface.co/api/models/org/model/tree/main?recursive=true&cursor=abc", """
            [{"type":"file","path":"onnx/decoder model.onnx","size":10}]
            """);
        var context = new PluginContext(new HttpClient(site));

        var links = await new HuggingFacePlugin().ResolveAsync(new Uri("https://huggingface.co/org/model"), context, CancellationToken.None);
        Assert.Equal(["config.json", "model.safetensors", "decoder model.onnx"], links.Select(l => l.FileName));
        Assert.Equal([null, null, "onnx"], links.Select(l => l.Folder));
        Assert.Equal([null, "sha256:" + Sha, null], links.Select(l => l.ExpectedHash));
        Assert.Equal("https://huggingface.co/org/model/resolve/main/onnx/decoder%20model.onnx", links[2].Url.AbsoluteUri);
        Assert.All(links, l => Assert.Equal("model", l.Package));
    }

    [Fact]
    public async Task Hugging_Face_folders_files_and_datasets()
    {
        var site = new FakeSite();
        site.Json("https://huggingface.co/api/datasets/org/data", """{"id":"org/data"}""");
        site.Json("https://huggingface.co/api/datasets/org/data/tree/refs%2Fconvert%2Fparquet/plain_text?recursive=true", """
            [{"type":"file","path":"plain_text/train/0000.parquet","size":5}]
            """);
        site.Json("https://huggingface.co/api/datasets/org/data/tree/main/docs", $$$"""
            [{"type":"file","path":"docs/other.md","size":1},{"type":"file","path":"docs/big.bin","size":9,"lfs":{"oid":"{{{Sha}}}"}}]
            """);
        var context = new PluginContext(new HttpClient(site));
        var plugin = new HuggingFacePlugin();

        var folder = Assert.Single(await plugin.ResolveAsync(new Uri("https://huggingface.co/datasets/org/data/tree/refs%2Fconvert%2Fparquet/plain_text"), context, CancellationToken.None));
        Assert.Equal(("0000.parquet", "train"), (folder.FileName, folder.Folder));
        Assert.Equal("https://huggingface.co/datasets/org/data/resolve/refs%2Fconvert%2Fparquet/plain_text/train/0000.parquet", folder.Url.AbsoluteUri);

        var file = Assert.Single(await plugin.ResolveAsync(new Uri("https://huggingface.co/datasets/org/data/blob/main/docs/big.bin"), context, CancellationToken.None));
        Assert.Equal(("big.bin", 9L, "sha256:" + Sha, (string?)null), (file.FileName, file.Size, file.ExpectedHash, file.Folder));
    }

    [Fact]
    public async Task Gated_and_missing_Hugging_Face_repositories_get_plain_messages()
    {
        var site = new FakeSite();
        site.Json("https://huggingface.co/api/models/org/gated", """{"id":"org/gated","gated":"manual"}""");
        site.Add("https://huggingface.co/org/gated/resolve/main/.gitattributes", HttpStatusCode.Unauthorized, "", "text/plain");
        site.Add("https://huggingface.co/api/models/org/nothing", HttpStatusCode.Unauthorized, """{"error":"Invalid username or password."}""", "application/json");
        var context = new PluginContext(new HttpClient(site));
        var plugin = new HuggingFacePlugin();

        var gated = await Assert.ThrowsAsync<PluginException>(() => plugin.ResolveAsync(new Uri("https://huggingface.co/org/gated"), context, CancellationToken.None));
        Assert.Contains("gated", gated.Message);
        Assert.Contains("Accounts", gated.Message);

        var missing = await Assert.ThrowsAsync<PluginException>(() => plugin.ResolveAsync(new Uri("https://huggingface.co/org/nothing"), context, CancellationToken.None));
        Assert.Contains("no repository", missing.Message);
    }

    // ---- Internet Archive ----

    private const string Item = """
        {"metadata":{"identifier":"film1939","title":["Golden Gate Film","Other title"]},
         "files":[
          {"name":"film.avi","source":"original","size":"33821944","md5":"581f9089df1ad7e5ae0aa11c50b990dd","sha1":"07D85821734A47E9D469129A1D9F368913EC02B3"},
          {"name":"film.mp4","source":"derivative","size":"500","original":"film.avi"},
          {"name":"film1939_meta.xml","source":"metadata","size":"900"},
          {"name":"extras/My Notes.txt","source":"original","size":"12","md5":"d41d8cd98f00b204e9800998ecf8427e"},
          {"name":"extras/scans/page1.jpg","source":"original","size":"7"},
          {"name":"lent.epub","source":"original","size":"7","private":"true"}]}
        """;

    [Theory]
    [InlineData("https://archive.org/details/film1939", true)]
    [InlineData("https://archive.org/download/film1939/film.avi", true)]
    [InlineData("https://www.archive.org/details/film1939/extras", true)]
    [InlineData("https://archive.org/details/@someone", false)]
    [InlineData("https://archive.org/search?query=x", false)]
    [InlineData("https://web.archive.org/web/2020/https://example.com/", false)]
    public void Internet_Archive_links_are_recognised(string url, bool claimed) =>
        Assert.Equal(claimed, new InternetArchivePlugin().CanHandle(new Uri(url)));

    [Fact]
    public async Task An_Internet_Archive_item_becomes_its_original_files()
    {
        var site = new FakeSite();
        site.Json("https://archive.org/metadata/film1939", Item);
        var context = new PluginContext(new HttpClient(site));
        var plugin = new InternetArchivePlugin();

        var links = await plugin.ResolveAsync(new Uri("https://archive.org/details/film1939"), context, CancellationToken.None);
        Assert.Equal(["film.avi", "My Notes.txt", "page1.jpg"], links.Select(l => l.FileName));
        Assert.Equal([null, "extras", "extras/scans"], links.Select(l => l.Folder));
        Assert.Equal(["sha1:07d85821734a47e9d469129a1d9f368913ec02b3", "md5:d41d8cd98f00b204e9800998ecf8427e", null], links.Select(l => l.ExpectedHash));
        Assert.Equal([33821944L, 12L, 7L], links.Select(l => l.Size));
        Assert.Equal("https://archive.org/download/film1939/extras/My%20Notes.txt", links[1].Url.AbsoluteUri);
        Assert.All(links, l => Assert.Equal("Golden Gate Film", l.Package));

        var folder = await plugin.ResolveAsync(new Uri("https://archive.org/details/film1939/extras"), context, CancellationToken.None);
        Assert.Equal([null, "scans"], folder.Select(l => l.Folder));

        // A file link gets the file, even one the Archive made.
        var mp4 = Assert.Single(await plugin.ResolveAsync(new Uri("https://archive.org/download/film1939/film.mp4"), context, CancellationToken.None));
        Assert.Equal(500, mp4.Size);
    }

    [Fact]
    public async Task Missing_and_lent_Internet_Archive_items_get_plain_messages()
    {
        var site = new FakeSite();
        site.Json("https://archive.org/metadata/film1939", Item);
        site.Json("https://archive.org/metadata/nothing", "{}");
        site.Json("https://archive.org/metadata/gone", """{"is_dark":true}""");
        var context = new PluginContext(new HttpClient(site));
        var plugin = new InternetArchivePlugin();

        Assert.Contains("no item", (await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://archive.org/details/nothing"), context, CancellationToken.None))).Message);
        Assert.Contains("taken down", (await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://archive.org/details/gone"), context, CancellationToken.None))).Message);
        Assert.Contains("lends", (await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://archive.org/download/film1939/lent.epub"), context, CancellationToken.None))).Message);
        Assert.Contains("nothing at this address", (await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://archive.org/details/film1939/nope"), context, CancellationToken.None))).Message);
    }
}
