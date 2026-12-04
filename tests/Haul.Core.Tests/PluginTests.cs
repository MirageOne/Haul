using System.Net;
using System.Text;
using Haul.Core.Accounts;
using Haul.Core.Plugins;

namespace Haul.Core.Tests;

/// <summary>Answers requests from a function, recording what was asked.</summary>
internal sealed class RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        var response = route(request);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }

    public static HttpResponseMessage Text(string body, string mediaType) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
}

public sealed class PluginTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "haul-plugin-tests-" + Guid.NewGuid().ToString("N"));

    public PluginTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private const string ReleaseJson = """
        {
          "tag_name": "v2.1.0",
          "assets": [
            { "name": "tool-win-x64.zip", "size": 1048576,
              "browser_download_url": "https://github.com/acme/tool/releases/download/v2.1.0/tool-win-x64.zip",
              "digest": "sha256:abc123" },
            { "name": "tool.tar.gz", "size": 2048,
              "browser_download_url": "https://github.com/acme/tool/releases/download/v2.1.0/tool.tar.gz",
              "digest": null }
          ]
        }
        """;

    [Theory]
    [InlineData("https://github.com/acme/tool/releases/latest", true)]
    [InlineData("https://github.com/acme/tool/releases/tag/v2.1.0", true)]
    [InlineData("https://github.com/acme/tool/releases", true)]
    [InlineData("https://github.com/acme/tool", true)]
    [InlineData("https://github.com/acme/tool.git", true)]
    [InlineData("https://github.com/acme/tool/blob/main/docs/a.pdf", true)]
    [InlineData("https://github.com/acme/tool/tree/dev", true)]
    [InlineData("https://github.com/acme/tool/releases/download/v1/x.zip", false)]
    [InlineData("https://github.com/acme/tool/issues/4", false)]
    [InlineData("https://github.com/settings/profile", false)]
    [InlineData("https://github.com/acme", false)]
    [InlineData("https://gitlab.com/acme/tool", false)]
    public void GitHub_recognizes_its_links(string url, bool expected) =>
        Assert.Equal(expected, new GitHubPlugin().CanHandle(new Uri(url)));

    [Fact]
    public async Task GitHub_release_becomes_its_files_with_checksums()
    {
        var handler = new RouteHandler(r => r.RequestUri!.AbsolutePath == "/repos/acme/tool/releases/tags/v2.1.0"
            ? RouteHandler.Text(ReleaseJson, "application/json")
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        var links = await new GitHubPlugin().ResolveAsync(new Uri("https://github.com/acme/tool/releases/tag/v2.1.0"),
            new PluginContext(new HttpClient(handler)), CancellationToken.None);

        Assert.Equal(2, links.Count);
        Assert.Equal("tool-win-x64.zip", links[0].FileName);
        Assert.Equal(1048576, links[0].Size);
        Assert.Equal("sha256:abc123", links[0].ExpectedHash);
        Assert.Equal("tool v2.1.0", links[0].Package);
        Assert.Null(links[1].ExpectedHash);
        Assert.Contains(handler.Requests, r => r.Headers.Accept.ToString().Contains("vnd.github"));
    }

    [Fact]
    public async Task GitHub_release_without_files_offers_the_source_code()
    {
        var handler = new RouteHandler(_ => RouteHandler.Text("""{ "tag_name": "v1.0", "assets": [] }""", "application/json"));
        var links = await new GitHubPlugin().ResolveAsync(new Uri("https://github.com/acme/tool/releases/latest"),
            new PluginContext(new HttpClient(handler)), CancellationToken.None);

        var link = Assert.Single(links);
        Assert.Equal("https://github.com/acme/tool/archive/refs/tags/v1.0.zip", link.Url.AbsoluteUri);
        Assert.Equal("tool-v1.0.zip", link.FileName);
    }

    [Fact]
    public async Task GitHub_repository_becomes_a_zip_of_its_default_branch()
    {
        var handler = new RouteHandler(_ => RouteHandler.Text("""{ "default_branch": "trunk" }""", "application/json"));
        var links = await new GitHubPlugin().ResolveAsync(new Uri("https://github.com/acme/tool"),
            new PluginContext(new HttpClient(handler)), CancellationToken.None);

        Assert.Equal("https://github.com/acme/tool/archive/refs/heads/trunk.zip", Assert.Single(links).Url.AbsoluteUri);
    }

    [Fact]
    public async Task GitHub_file_view_becomes_the_raw_file()
    {
        var links = await new GitHubPlugin().ResolveAsync(new Uri("https://github.com/acme/tool/blob/main/docs/My%20Guide.pdf"),
            new PluginContext(new HttpClient(new RouteHandler(_ => throw new InvalidOperationException("no request expected")))),
            CancellationToken.None);

        var link = Assert.Single(links);
        Assert.Equal("https://github.com/acme/tool/raw/main/docs/My%20Guide.pdf", link.Url.AbsoluteUri);
        Assert.Equal("My Guide.pdf", link.FileName);
    }

    [Fact]
    public async Task GitHub_missing_release_gives_a_clear_message()
    {
        var handler = new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var ex = await Assert.ThrowsAsync<PluginException>(() => new GitHubPlugin().ResolveAsync(
            new Uri("https://github.com/acme/tool/releases/latest"), new PluginContext(new HttpClient(handler)), CancellationToken.None));
        Assert.Contains("private", ex.Message);
    }

    [Theory]
    [InlineData("https://www.dropbox.com/scl/fi/abc/report.pdf?rlkey=xyz&dl=0", "https://www.dropbox.com/scl/fi/abc/report.pdf?rlkey=xyz&dl=1")]
    [InlineData("https://dropbox.com/s/abc/file.zip", "https://www.dropbox.com/s/abc/file.zip?dl=1")]
    [InlineData("https://drive.google.com/file/d/1AbC_dEf/view?usp=sharing", "https://drive.usercontent.google.com/download?id=1AbC_dEf&export=download&confirm=t")]
    [InlineData("https://drive.google.com/open?id=XYZ", "https://drive.usercontent.google.com/download?id=XYZ&export=download&confirm=t")]
    public void Cloud_share_links_become_direct(string share, string direct) =>
        Assert.Equal(direct, CloudSharePlugin.Transform(new Uri(share))!.AbsoluteUri);

    [Theory]
    [InlineData("https://www.dropbox.com/scl/fi/abc/report.pdf?rlkey=xyz&dl=1")]
    [InlineData("https://www.dropbox.com/home")]
    [InlineData("https://example.com/file.zip")]
    public void Other_links_are_left_alone(string url) =>
        Assert.Null(CloudSharePlugin.Transform(new Uri(url)));

    [Fact]
    public async Task Google_Drive_folders_are_explained()
    {
        var plugin = new CloudSharePlugin();
        var folder = new Uri("https://drive.google.com/drive/folders/abc");
        Assert.True(plugin.CanHandle(folder));
        await Assert.ThrowsAsync<PluginException>(() => plugin.ResolveAsync(folder, new PluginContext(new HttpClient()), CancellationToken.None));
    }

    [Fact]
    public void Folder_listing_becomes_its_files()
    {
        const string html = """
            <html><head><title>Index of /pub/isos</title></head><body><h1>Index of /pub/isos</h1>
            <a href="?C=N;O=D">Name</a> <a href="/pub/">Parent Directory</a>
            <a href="old/">old/</a>
            <a href="disk%201.iso">disk 1.iso</a>
            <a href="disk2.iso">disk2.iso</a>
            <a href="SHA256SUMS">SHA256SUMS</a>
            <a href="https://elsewhere.example/x.iso">mirror</a>
            </body></html>
            """;

        var links = new DirectoryListingPlugin().Extract(new Uri("https://mirror.example/pub/isos"), html)!;

        Assert.Equal(
            ["https://mirror.example/pub/isos/disk%201.iso", "https://mirror.example/pub/isos/disk2.iso", "https://mirror.example/pub/isos/SHA256SUMS"],
            links.Select(l => l.Url.AbsoluteUri));
        Assert.All(links, l => Assert.Equal("isos", l.Package));
    }

    [Fact]
    public void Ordinary_pages_are_not_folder_listings() =>
        Assert.Null(new DirectoryListingPlugin().Extract(new Uri("https://example.com/"), "<title>Welcome</title><a href=\"a.zip\">a</a>"));

    [Fact]
    public void Page_links_keeps_only_files()
    {
        const string html = """
            <title>Downloads &amp; Docs</title>
            <a href="/about">About</a>
            <a href='files/setup.exe'>Setup</a>
            <a href="https://cdn.example.com/video.mp4#t=3">Video</a>
            <a href="files/setup.exe">Again</a>
            <a href="mailto:me@example.com">Mail</a>
            """;

        var links = new PageLinksPlugin().Extract(new Uri("https://example.com/download/"), html)!;

        Assert.Equal(["https://example.com/download/files/setup.exe", "https://cdn.example.com/video.mp4"], links.Select(l => l.Url.AbsoluteUri));
        Assert.Equal("Downloads & Docs", links[0].Package);
    }

    [Fact]
    public async Task Host_uses_page_plugins_for_web_pages_and_skips_disabled_plugins()
    {
        var handler = new RouteHandler(r => r.RequestUri!.AbsolutePath == "/page"
            ? RouteHandler.Text("<title>T</title><a href=\"/a.zip\">a</a>", "text/html")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[10]) });
        var disabled = new HashSet<string>();
        var host = new PluginHost(new HttpClient(handler), id => !disabled.Contains(id));

        var page = await host.ResolveAsync(new Uri("https://example.com/page"), CancellationToken.None);
        Assert.Equal(ResolutionKind.Expanded, page.Kind);
        Assert.Equal("https://example.com/a.zip", Assert.Single(page.Links).Url.AbsoluteUri);

        var file = await host.ResolveAsync(new Uri("https://example.com/file.bin"), CancellationToken.None);
        Assert.Equal(ResolutionKind.Direct, file.Kind);

        disabled.Add("page-links");
        var off = await host.ResolveAsync(new Uri("https://example.com/page"), CancellationToken.None);
        Assert.Equal(ResolutionKind.Direct, off.Kind);
    }

    [Fact]
    public void Accounts_match_their_site_and_subdomains_over_https_only()
    {
        var store = new AccountStore(Path.Combine(_dir, "accounts.json"));
        store.Add("https://www.GitHub.com/", AccountKind.Token, null, "ghp_secret");

        Assert.Equal("github.com", store.Accounts.Single().Host);
        Assert.Equal("Bearer ghp_secret", store.AuthorizationFor(new Uri("https://api.github.com/repos/a/b"))!.ToString());
        Assert.Null(store.AuthorizationFor(new Uri("http://github.com/")));
        Assert.Null(store.AuthorizationFor(new Uri("https://notgithub.com/")));
        Assert.Null(store.AuthorizationFor(new Uri("https://github.com.evil.example/")));

        // The secret is not stored readably, and survives a reload.
        Assert.DoesNotContain("ghp_secret", File.ReadAllText(Path.Combine(_dir, "accounts.json")));
        var reloaded = new AccountStore(Path.Combine(_dir, "accounts.json"));
        Assert.Equal("Bearer ghp_secret", reloaded.AuthorizationFor(new Uri("https://github.com/x"))!.ToString());
    }

    [Fact]
    public async Task Account_handler_signs_requests_for_the_right_site()
    {
        var store = new AccountStore(Path.Combine(_dir, "accounts.json"));
        store.Add("files.example.com", AccountKind.Password, "ann", "pw");
        var inner = new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var http = new HttpClient(new AccountHandler(store) { InnerHandler = inner });

        await http.GetAsync("https://files.example.com/a.zip");
        await http.GetAsync("https://other.example.com/a.zip");

        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("ann:pw")), inner.Requests[0].Headers.Authorization?.ToString());
        Assert.Null(inner.Requests[1].Headers.Authorization);
    }

    [Theory]
    [InlineData("", AccountKind.Token, null, "t")]
    [InlineData("github.com", AccountKind.Token, null, "")]
    [InlineData("example.com", AccountKind.Password, "", "pw")]
    public void Incomplete_accounts_are_rejected(string host, AccountKind kind, string? user, string secret) =>
        Assert.Throws<ArgumentException>(() => new AccountStore(Path.Combine(_dir, "a.json")).Add(host, kind, user, secret));
}
