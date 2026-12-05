using System.Net;
using System.Text;
using Haul.Core.Links;
using Haul.Core.Plugins;

namespace Haul.Core.Tests;

public sealed class MetalinkTests
{
    private const string Meta4 = """
        <?xml version="1.0" encoding="UTF-8"?>
        <metalink xmlns="urn:ietf:params:xml:ns:metalink">
          <published>2024-01-01T00:00:00Z</published>
          <file name="app-2.0.iso">
            <size>14471447</size>
            <hash type="md5">D41D8CD98F00B204E9800998ECF8427E</hash>
            <hash type="sha-256">f0ad929cd259957e160ea442eb80986b5f01a0cfa1bd8b8b3e1e1b1d7dc2c6e1</hash>
            <url location="de" priority="2">https://mirror-b.example.de/app-2.0.iso</url>
            <url location="us" priority="1">https://mirror-a.example.com/app-2.0.iso</url>
            <url>http://slow.example.net/app-2.0.iso</url>
            <url priority="1">ftp://ftp.example.org/app-2.0.iso</url>
            <metaurl mediatype="torrent">https://example.com/app-2.0.iso.torrent</metaurl>
          </file>
          <file name="docs/../../readme.txt">
            <url>https://mirror-a.example.com/readme.txt</url>
          </file>
        </metalink>
        """;

    [Fact]
    public void A_meta4_file_lists_each_mirror_best_first_with_size_and_strongest_hash()
    {
        var links = Metalink.Parse(Meta4, "app-2.0.iso");

        var iso = links.Where(l => l.FileName == "app-2.0.iso").ToList();
        Assert.Equal(
            ["https://mirror-a.example.com/app-2.0.iso", "https://mirror-b.example.de/app-2.0.iso", "http://slow.example.net/app-2.0.iso"],
            iso.Select(l => l.Url.AbsoluteUri));
        Assert.All(iso, l =>
        {
            Assert.Equal(14471447, l.Size);
            Assert.Equal("sha256:f0ad929cd259957e160ea442eb80986b5f01a0cfa1bd8b8b3e1e1b1d7dc2c6e1", l.ExpectedHash);
            Assert.Equal("app-2.0.iso", l.Package);
            Assert.Null(l.Folder);
        });

        // ".." can't climb out of the download folder.
        var readme = Assert.Single(links, l => l.FileName == "readme.txt");
        Assert.Equal("docs", readme.Folder);
        Assert.Equal(-1, readme.Size);
        Assert.Null(readme.ExpectedHash);
    }

    [Fact]
    public void A_version_3_metalink_ranks_by_preference()
    {
        const string v3 = """
            <?xml version="1.0" encoding="utf-8"?>
            <metalink version="3.0" xmlns="http://www.metalinker.org/">
              <files>
                <file name="tool.zip">
                  <size>1024</size>
                  <verification>
                    <hash type="md5">d41d8cd98f00b204e9800998ecf8427e</hash>
                    <hash type="sha1">da39a3ee5e6b4b0d3255bfef95601890afd80709</hash>
                  </verification>
                  <resources>
                    <url type="http" preference="10">http://low.example.com/tool.zip</url>
                    <url type="https" preference="100">https://high.example.com/tool.zip</url>
                    <url type="bittorrent" preference="100">https://example.com/tool.zip.torrent.bad</url>
                  </resources>
                </file>
              </files>
            </metalink>
            """;

        var links = Metalink.Parse(v3, null);
        Assert.Equal(["https://high.example.com/tool.zip", "https://example.com/tool.zip.torrent.bad", "http://low.example.com/tool.zip"],
            links.Select(l => l.Url.AbsoluteUri));
        Assert.All(links, l => Assert.Equal(("tool.zip", 1024L, "sha1:da39a3ee5e6b4b0d3255bfef95601890afd80709"), (l.FileName, l.Size, l.ExpectedHash)));
    }

    [Theory]
    [InlineData("<html><body>Not found</body></html>")]
    [InlineData("<metalink xmlns=\"urn:example:other\"/>")]
    [InlineData("not xml at all")]
    [InlineData("<!DOCTYPE m [<!ENTITY x SYSTEM \"file:///c:/windows/win.ini\">]><metalink xmlns=\"urn:ietf:params:xml:ns:metalink\">&x;</metalink>")]
    public void Other_documents_are_refused(string text) =>
        Assert.Throws<FormatException>(() => Metalink.Parse(text, null));

    [Fact]
    public void A_dropped_meta4_file_becomes_a_job_of_ready_links()
    {
        var job = Assert.Single(LinkFiles.Parse("app-2.0.iso.meta4", "\uFEFF" + Meta4));
        Assert.Equal("app-2.0.iso", job.Package);
        Assert.Equal(4, job.Links!.Count);
        Assert.True(LinkFiles.IsLinkFile(@"C:\x\a.metalink"));
        Assert.Throws<InvalidDataException>(() => LinkFiles.Parse("a.meta4", "<html/>"));
    }

    [Fact]
    public async Task A_link_to_a_meta4_file_resolves_to_its_mirrors()
    {
        var http = new HttpClient(new MetalinkSite(Meta4));
        var plugin = new MetalinkPlugin();
        var uri = new Uri("https://example.com/releases/app-2.0.iso.meta4");

        Assert.True(plugin.CanHandle(uri));
        Assert.False(plugin.CanHandle(new Uri("https://example.com/app-2.0.iso")));
        var links = await plugin.ResolveAsync(uri, new PluginContext(http), CancellationToken.None);
        Assert.Equal(4, links.Count);
        Assert.Equal("app-2.0.iso", links[0].Package);

        var missing = await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://example.com/gone.meta4"), new PluginContext(http), CancellationToken.None));
        Assert.Contains("404", missing.Message);
    }

    private sealed class MetalinkSite(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri!.AbsolutePath == "/releases/app-2.0.iso.meta4"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(body)]) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
