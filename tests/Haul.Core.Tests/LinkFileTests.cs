using Haul.Core.Links;
using Haul.Core.Util;

namespace Haul.Core.Tests;

public sealed class LinkFileTests
{
    [Theory]
    [InlineData(@"C:\in\links.txt", true)]
    [InlineData("job.CRAWLJOB", true)]
    [InlineData("site.url", true)]
    [InlineData("page.htm", true)]
    [InlineData("movie.mkv", false)]
    [InlineData("links", false)]
    public void Recognises_link_lists(string path, bool expected) => Assert.Equal(expected, LinkFiles.IsLinkFile(path));

    [Fact]
    public void A_text_file_is_its_text()
    {
        var job = Assert.Single(LinkFiles.Parse("links.txt", "https://a.test/1.zip\nhttps://a.test/2.zip\n"));
        Assert.Equal(["https://a.test/1.zip", "https://a.test/2.zip"], LinkExtractor.Extract(job.Text).Select(u => u.AbsoluteUri));
        Assert.Null(job.Package);
        Assert.Empty(LinkFiles.Parse("empty.txt", "  \n"));
    }

    [Fact]
    public void An_internet_shortcut_is_its_url()
    {
        var job = Assert.Single(LinkFiles.Parse("file.url", "[InternetShortcut]\r\nIDList=\r\nURL=https://a.test/file.zip\r\n"));
        Assert.Equal("https://a.test/file.zip", job.Text);
    }

    [Fact]
    public void Reads_crawljobs_in_key_value_form()
    {
        var jobs = LinkFiles.Parse("in.crawljob", """
            # first
            text=https://a.test/1.rar
            text=https://a.test/2.rar
            packageName=Holiday photos
            extractPasswords=["s3cret","other"]
            downloadFolder=D:\Photos
            autoStart=TRUE

            text=https://b.test/x.zip
            downloadFolder=relative\folder
            autoStart=FALSE
            """);

        Assert.Equal(2, jobs.Count);
        Assert.Equal("https://a.test/1.rar\nhttps://a.test/2.rar", jobs[0].Text);
        Assert.Equal("Holiday photos", jobs[0].Package);
        Assert.Equal("s3cret", jobs[0].Password);
        Assert.Equal(@"D:\Photos", jobs[0].Directory);
        Assert.True(jobs[0].AutoStart);

        Assert.Null(jobs[1].Directory); // only full paths count
        Assert.False(jobs[1].AutoStart);
        Assert.Null(jobs[1].Password);
    }

    [Fact]
    public void Reads_crawljobs_in_json_form()
    {
        var jobs = LinkFiles.Parse("in.crawljob", """
            [
              { "text": "https://a.test/1.zip", "packageName": "One", "extractPasswords": ["pw"], "autoStart": true },
              { "text": "https://a.test/2.zip", "autoStart": "FALSE", "downloadFolder": "C:\\Downloads\\Two" },
              { "packageName": "no links" }
            ]
            """);

        Assert.Equal(2, jobs.Count);
        Assert.Equal(new LinkJob("https://a.test/1.zip", "One", "pw", null, true), jobs[0]);
        Assert.Equal(new LinkJob("https://a.test/2.zip", null, null, @"C:\Downloads\Two", false), jobs[1]);
        Assert.Empty(LinkFiles.Parse("broken.crawljob", "[ { \"text\": "));
    }

    [Fact]
    public void A_plain_password_value_is_taken_as_is()
    {
        var job = Assert.Single(LinkFiles.Parse("a.crawljob", "text=https://a.test/x.rar\nextractPasswords=plain"));
        Assert.Equal("plain", job.Password);
    }

    [Fact]
    public void Refuses_files_too_big_to_be_link_lists()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "huge.txt");
        using (var stream = File.Create(path))
        {
            stream.SetLength(LinkFiles.MaxSize + 1);
        }
        Assert.Throws<IOException>(() => LinkFiles.Read(path));
    }

    [Theory]
    [InlineData(@"""C:\My files\links.txt""", new[] { @"C:\My files\links.txt" })]
    [InlineData(@"https://a.test/x  ""Password: secret""", new[] { "https://a.test/x", "Password: secret" })]
    [InlineData(@"say \""hi\""", new[] { "say", "\"hi\"" })]
    [InlineData(@"""""", new[] { "" })]
    [InlineData("   ", new string[0])]
    public void Splits_command_lines(string commandLine, string[] expected) => Assert.Equal(expected, CommandLine.Split(commandLine));
}
