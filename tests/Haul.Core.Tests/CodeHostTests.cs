using System.Net;
using System.Text;
using Haul.Core.Plugins;
using Haul.Core.Plugins.CodeHosts;

namespace Haul.Core.Tests;

public sealed class CodeHostTests
{
    // ---- GitLab ----

    [Theory]
    [InlineData("https://gitlab.com/group/project")]
    [InlineData("https://gitlab.com/group/sub/project/-/releases")]
    [InlineData("https://gitlab.gnome.org/GNOME/gimp/-/releases/GIMP_3_0_0")]
    [InlineData("https://salsa.debian.org/team/pkg/-/blob/main/README.md")]
    [InlineData("https://invent.kde.org/a/b/-/tree/master/docs")]
    public void GitLab_links_are_claimed(string url) => Assert.True(new GitLabPlugin().CanHandle(new Uri(url)));

    [Theory]
    [InlineData("https://gitlab.com/")]
    [InlineData("https://gitlab.com/group")]
    [InlineData("https://gitlab.com/explore/projects")]
    [InlineData("https://gitlab.com/users/sign_in")]
    [InlineData("https://gitlab.com/group/project/-/issues/4")]
    [InlineData("https://gitlab.com/group/project/-/raw/main/a.txt")]
    [InlineData("https://gitlab.com/group/project/-/releases/v1/downloads/app.zip")]
    [InlineData("https://gitlab.example.com/group/project")]
    public void Other_GitLab_links_are_left_alone(string url) => Assert.False(new GitLabPlugin().CanHandle(new Uri(url)));

    [Fact]
    public async Task A_GitLab_release_becomes_its_files_or_else_its_source()
    {
        var site = new FakeSite();
        site.Json("https://gitlab.com/api/v4/projects/group%2Fsub%2Ftool/releases/permalink/latest", """
            {"tag_name":"v2.0","assets":{"sources":[{"format":"zip","url":"https://gitlab.com/group/sub/tool/-/archive/v2.0/tool-v2.0.zip"}],
             "links":[{"name":"tool-setup.exe","url":"https://gitlab.com/api/v4/x","direct_asset_url":"https://gitlab.com/group/sub/tool/-/releases/v2.0/downloads/tool-setup.exe"},
                      {"name":"notes.txt","url":"https://example.com/notes.txt"}]}}
            """);
        site.Json("https://gitlab.com/api/v4/projects/group%2Fsub%2Ftool/releases/v1.0%2Bold", """
            {"tag_name":"v1.0+old","assets":{"links":[],"sources":[{"format":"tar.gz","url":"https://gitlab.com/t.tar.gz"},{"format":"zip","url":"https://gitlab.com/group/sub/tool/-/archive/v1.0+old/tool-v1.0+old.zip"}]}}
            """);
        var context = new PluginContext(new HttpClient(site));
        var plugin = new GitLabPlugin();

        var latest = await plugin.ResolveAsync(new Uri("https://gitlab.com/group/sub/tool/-/releases"), context, CancellationToken.None);
        Assert.Equal(["tool-setup.exe", "notes.txt"], latest.Select(l => l.FileName));
        Assert.Equal("https://gitlab.com/group/sub/tool/-/releases/v2.0/downloads/tool-setup.exe", latest[0].Url.AbsoluteUri);
        Assert.All(latest, l => Assert.Equal("tool v2.0", l.Package));

        var old = Assert.Single(await plugin.ResolveAsync(new Uri("https://gitlab.com/group/sub/tool/-/releases/v1.0%2Bold"), context, CancellationToken.None));
        Assert.Equal("tool-v1.0+old.zip", old.FileName);

        var none = await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://gitlab.com/group/sub/tool/-/releases/v9"), context, CancellationToken.None));
        Assert.Contains("no release with this tag", none.Message);
    }

    [Fact]
    public async Task GitLab_files_folders_and_projects_become_raw_files_and_zips()
    {
        var site = new FakeSite();
        site.Json("https://gitlab.com/api/v4/projects/group%2Ftool", """{"default_branch":"develop"}""");
        var context = new PluginContext(new HttpClient(site));
        var plugin = new GitLabPlugin();

        var file = Assert.Single(await plugin.ResolveAsync(new Uri("https://gitlab.com/group/tool/-/blob/main/docs/My%20Guide.pdf"), context, CancellationToken.None));
        Assert.Equal(("My Guide.pdf", "https://gitlab.com/group/tool/-/raw/main/docs/My%20Guide.pdf"), (file.FileName, file.Url.AbsoluteUri));

        var folder = Assert.Single(await plugin.ResolveAsync(new Uri("https://gitlab.com/group/tool/-/tree/main/docs/api"), context, CancellationToken.None));
        Assert.Equal(("tool-main-docs-api.zip", "https://gitlab.com/group/tool/-/archive/main/tool-main.zip?path=docs%2Fapi"), (folder.FileName, folder.Url.AbsoluteUri));

        var project = Assert.Single(await plugin.ResolveAsync(new Uri("https://gitlab.com/group/tool.git"), context, CancellationToken.None));
        Assert.Equal(("tool-develop.zip", "https://gitlab.com/group/tool/-/archive/develop/tool-develop.zip"), (project.FileName, project.Url.AbsoluteUri));

        var missing = await Assert.ThrowsAsync<PluginException>(() => plugin.ResolveAsync(new Uri("https://gitlab.com/group/nothing"), context, CancellationToken.None));
        Assert.Contains("no project", missing.Message);
    }

    // ---- Gitea, Forgejo, Codeberg ----

    [Theory]
    [InlineData("https://codeberg.org/owner/repo", true)]
    [InlineData("https://codeberg.org/owner/repo/releases/tag/v1", true)]
    [InlineData("https://gitea.com/owner/repo/src/branch/main/a.txt", true)]
    [InlineData("https://codeberg.org/owner/repo/releases/download/v1/a.zip", false)]
    [InlineData("https://codeberg.org/owner/repo/issues", false)]
    [InlineData("https://codeberg.org/explore/repos", false)]
    [InlineData("https://codeberg.org/owner", false)]
    [InlineData("https://git.example.com/owner/repo", false)]
    public void Gitea_links_are_recognised(string url, bool claimed) => Assert.Equal(claimed, new GiteaPlugin().CanHandle(new Uri(url)));

    [Fact]
    public async Task A_Codeberg_release_becomes_its_files_with_sizes()
    {
        var site = new FakeSite();
        site.Json("https://codeberg.org/api/v1/repos/me/app/releases/latest", """
            {"tag_name":"app-3.1","assets":[{"name":"app.exe","size":123456,"browser_download_url":"https://codeberg.org/me/app/releases/download/app-3.1/app.exe"}]}
            """);
        site.Json("https://codeberg.org/api/v1/repos/me/app/releases/tags/v0.1", """{"tag_name":"v0.1","assets":[]}""");
        var context = new PluginContext(new HttpClient(site));

        var file = Assert.Single(await new GiteaPlugin().ResolveAsync(new Uri("https://codeberg.org/me/app/releases"), context, CancellationToken.None));
        Assert.Equal(("app.exe", 123456L, "app-3.1"), (file.FileName, file.Size, file.Package));

        var source = Assert.Single(await new GiteaPlugin().ResolveAsync(new Uri("https://codeberg.org/me/app/releases/tag/v0.1"), context, CancellationToken.None));
        Assert.Equal(("app-v0.1.zip", "https://codeberg.org/me/app/archive/v0.1.zip", "app v0.1"), (source.FileName, source.Url.AbsoluteUri, source.Package));
    }

    [Fact]
    public async Task Gitea_files_become_raw_links_and_folders_are_explained()
    {
        var site = new FakeSite();
        site.Json("https://gitea.com/api/v1/repos/me/app/contents/docs/guide.pdf?ref=v2", """{"type":"file","size":4096}""");
        site.Json("https://gitea.com/api/v1/repos/me/app/contents/docs?ref=main", """[{"type":"file","name":"guide.pdf"}]""");
        site.Json("https://gitea.com/api/v1/repos/me/app", """{"default_branch":"trunk"}""");
        var context = new PluginContext(new HttpClient(site));
        var plugin = new GiteaPlugin();

        var file = Assert.Single(await plugin.ResolveAsync(new Uri("https://gitea.com/me/app/src/tag/v2/docs/guide.pdf"), context, CancellationToken.None));
        Assert.Equal(("guide.pdf", 4096L, "https://gitea.com/me/app/raw/tag/v2/docs/guide.pdf"), (file.FileName, file.Size, file.Url.AbsoluteUri));

        var folder = await Assert.ThrowsAsync<PluginException>(() => plugin.ResolveAsync(new Uri("https://gitea.com/me/app/src/branch/main/docs"), context, CancellationToken.None));
        Assert.StartsWith("Gitea can't download one folder", folder.Message);

        var repo = Assert.Single(await plugin.ResolveAsync(new Uri("https://gitea.com/me/app"), context, CancellationToken.None));
        Assert.Equal("https://gitea.com/me/app/archive/trunk.zip", repo.Url.AbsoluteUri);
    }

    // ---- Bitbucket ----

    [Fact]
    public async Task A_Bitbucket_downloads_page_becomes_its_files_across_pages()
    {
        var site = new FakeSite();
        site.Json("https://api.bitbucket.org/2.0/repositories/team/tool/downloads?pagelen=100", """
            {"values":[{"name":"tool 1.0.zip","size":100}],"next":"https://api.bitbucket.org/2.0/repositories/team/tool/downloads?pagelen=100&page=2"}
            """);
        site.Json("https://api.bitbucket.org/2.0/repositories/team/tool/downloads?pagelen=100&page=2", """{"values":[{"name":"tool-0.9.zip","size":90}]}""");
        site.Add("https://api.bitbucket.org/2.0/repositories/free/tool/downloads?pagelen=100", HttpStatusCode.PaymentRequired, "A workspace on a Free plan…", "text/html");
        var context = new PluginContext(new HttpClient(site));
        var plugin = new BitbucketPlugin();

        var links = await plugin.ResolveAsync(new Uri("https://bitbucket.org/team/tool/downloads/"), context, CancellationToken.None);
        Assert.Equal(["tool 1.0.zip", "tool-0.9.zip"], links.Select(l => l.FileName));
        Assert.Equal("https://bitbucket.org/team/tool/downloads/tool%201.0.zip", links[0].Url.AbsoluteUri);
        Assert.Equal([100L, 90L], links.Select(l => l.Size));

        var free = await Assert.ThrowsAsync<PluginException>(() => plugin.ResolveAsync(new Uri("https://bitbucket.org/free/tool/downloads"), context, CancellationToken.None));
        Assert.Contains("no Downloads page", free.Message);
    }

    [Fact]
    public async Task Bitbucket_files_folders_and_repositories()
    {
        var site = new FakeSite();
        site.Json("https://api.bitbucket.org/2.0/repositories/team/tool", """{"mainbranch":{"name":"master","type":"branch"}}""");
        site.Json("https://api.bitbucket.org/2.0/repositories/team/tool/src/master/README.md?format=meta", """{"type":"commit_file","size":37086}""");
        site.Json("https://api.bitbucket.org/2.0/repositories/team/tool/src/master/lib?format=meta", """{"type":"commit_directory"}""");
        var context = new PluginContext(new HttpClient(site));
        var plugin = new BitbucketPlugin();

        Assert.False(plugin.CanHandle(new Uri("https://bitbucket.org/team/tool/downloads/tool.zip")));
        Assert.False(plugin.CanHandle(new Uri("https://bitbucket.org/account/signin")));

        var repo = Assert.Single(await plugin.ResolveAsync(new Uri("https://bitbucket.org/team/tool"), context, CancellationToken.None));
        Assert.Equal(("tool-master.zip", "https://bitbucket.org/team/tool/get/master.zip"), (repo.FileName, repo.Url.AbsoluteUri));

        var file = Assert.Single(await plugin.ResolveAsync(new Uri("https://bitbucket.org/team/tool/src/master/README.md"), context, CancellationToken.None));
        Assert.Equal(("README.md", 37086L, "https://bitbucket.org/team/tool/raw/master/README.md"), (file.FileName, file.Size, file.Url.AbsoluteUri));

        await Assert.ThrowsAsync<PluginException>(() => plugin.ResolveAsync(new Uri("https://bitbucket.org/team/tool/src/master/lib"), context, CancellationToken.None));
    }

    // ---- SourceForge ----

    [Fact]
    public async Task A_SourceForge_project_becomes_its_latest_windows_download()
    {
        var site = new FakeSite();
        site.Json("https://sourceforge.net/projects/tool/best_release.json", """
            {"release":{"filename":"/Tool/2.0/tool-2.0-linux.tar.xz","bytes":10,"sha256sum":"aa"},
             "platform_releases":{"windows":{"filename":"/Tool/2.0/Tool Setup.exe","bytes":2048,"md5sum":"B2E0F51400C29EC4AFDFF8DE3F316249",
               "sha256sum":"53b527b3e5e1e7107abdbfce78bf16ca325b42e78e0b94c17dea1880cbef2e74"}}}
            """);
        var context = new PluginContext(new HttpClient(site));

        foreach (var url in new[] { "https://sourceforge.net/projects/tool/", "https://sourceforge.net/projects/tool/files/latest/download" })
        {
            var link = Assert.Single(await new SourceForgePlugin().ResolveAsync(new Uri(url), context, CancellationToken.None));
            Assert.Equal("https://downloads.sourceforge.net/project/tool/Tool/2.0/Tool%20Setup.exe", link.Url.AbsoluteUri);
            Assert.Equal(("Tool Setup.exe", 2048L, "sha256:53b527b3e5e1e7107abdbfce78bf16ca325b42e78e0b94c17dea1880cbef2e74"), (link.FileName, link.Size, link.ExpectedHash));
        }

        var missing = await Assert.ThrowsAsync<PluginException>(() =>
            new SourceForgePlugin().ResolveAsync(new Uri("https://sourceforge.net/projects/nothing/"), context, CancellationToken.None));
        Assert.Contains("no project", missing.Message);
    }

    [Fact]
    public async Task SourceForge_folders_and_files_come_with_sizes_and_md5s_from_the_feed()
    {
        var site = new FakeSite();
        site.Add("https://sourceforge.net/projects/tool/rss?path=%2FTool&limit=100", HttpStatusCode.OK, Feed(
            ("/Tool/2.0/setup.exe", 2048, "da11fa79b4cba4824467b434c8eabb93"),
            ("/Tool/2.0/extras/plugins.zip", 512, null),
            ("/Tool/1.0/setup.exe", 1024, "9f018e5feb96d7f2fe1d1f4a8e8b2a5b"),
            ("/Toolbox/other.zip", 1, null)), "application/rss+xml");
        site.Add("https://sourceforge.net/projects/tool/rss?path=%2FTool%2F2.0&limit=100", HttpStatusCode.OK, Feed(
            ("/Tool/2.0/setup.exe", 2048, "da11fa79b4cba4824467b434c8eabb93"),
            ("/Tool/2.0/extras/plugins.zip", 512, null)), "application/rss+xml");
        var context = new PluginContext(new HttpClient(site));
        var plugin = new SourceForgePlugin();

        var folder = await plugin.ResolveAsync(new Uri("https://sourceforge.net/projects/tool/files/Tool/"), context, CancellationToken.None);
        Assert.Equal(["setup.exe", "plugins.zip", "setup.exe"], folder.Select(l => l.FileName));
        Assert.Equal(["2.0", "2.0/extras", "1.0"], folder.Select(l => l.Folder));
        Assert.All(folder, l => Assert.Equal("Tool", l.Package));
        Assert.Equal("md5:da11fa79b4cba4824467b434c8eabb93", folder[0].ExpectedHash);

        foreach (var url in new[] { "https://sourceforge.net/projects/tool/files/Tool/2.0/setup.exe/download", "https://sourceforge.net/projects/tool/files/Tool/2.0/setup.exe" })
        {
            var file = Assert.Single(await plugin.ResolveAsync(new Uri(url), context, CancellationToken.None));
            Assert.Equal(("setup.exe", 2048L, "https://downloads.sourceforge.net/project/tool/Tool/2.0/setup.exe"), (file.FileName, file.Size, file.Url.AbsoluteUri));
        }

        var nothing = await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://sourceforge.net/projects/tool/files/Tool/2.0/nothing.exe"), context, CancellationToken.None));
        Assert.Contains("nothing at this address", nothing.Message);
    }

    private static string Feed(params (string Path, long Size, string? Md5)[] files)
    {
        var items = string.Concat(files.Select(f => $"""
            <item><title><![CDATA[{f.Path}]]></title><link>https://sourceforge.net/projects/tool/files{f.Path}/download</link>
            <media:content url="x" filesize="{f.Size}">{(f.Md5 is null ? "" : $"<media:hash algo=\"md5\">{f.Md5}</media:hash>")}</media:content></item>
            """));
        return $"""<?xml version="1.0" encoding="utf-8"?><rss xmlns:media="http://video.search.yahoo.com/mrss/" version="2.0"><channel><title>Tool</title>{items}</channel></rss>""";
    }

    /// <summary>Answers set addresses; everything else is 404.</summary>
    private sealed class FakeSite : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body, string Type)> _answers = [];

        public void Json(string url, string json) => Add(url, HttpStatusCode.OK, json, "application/json");

        public void Add(string url, HttpStatusCode status, string body, string type) => _answers[new Uri(url).AbsoluteUri] = (status, body, type);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_answers.TryGetValue(request.RequestUri!.AbsoluteUri, out var answer)
                ? new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, answer.Type) }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"404 Not Found"}""") });
    }
}
