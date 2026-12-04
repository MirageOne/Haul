using System.Net.Http.Headers;
using Haul.Core.Links;
using Haul.Core.Util;

namespace Haul.Core.Tests;

public sealed class LinkTests
{
    [Fact]
    public void Extracts_links_from_prose_and_html_without_trailing_punctuation()
    {
        var text = """
            Get it here: https://example.com/a.zip. Mirror (https://mirror.example.org/b.zip)
            <a href="https://cdn.example.net/c.iso?x=1&amp;y=2">ISO</a>
            duplicate https://example.com/a.zip and ftp://ignored.example/x
            wiki https://en.wikipedia.org/wiki/Foo_(bar)
            """;

        var links = LinkExtractor.Extract(text).Select(u => u.AbsoluteUri).ToList();

        Assert.Equal(
        [
            "https://example.com/a.zip",
            "https://mirror.example.org/b.zip",
            "https://cdn.example.net/c.iso?x=1&y=2",
            "https://en.wikipedia.org/wiki/Foo_(bar)",
        ], links);
    }

    [Theory]
    [InlineData("Movie.part1.rar", "Movie")]
    [InlineData("Movie.part02.rar", "Movie")]
    [InlineData("backup.z01", "backup")]
    [InlineData("disk.007", "disk")]
    [InlineData("source-1.2.tar.gz", "source-1.2")]
    [InlineData("setup.exe", "setup")]
    public void Suggests_package_names(string file, string package) =>
        Assert.Equal(package, LinkExtractor.SuggestPackage(file));

    [Theory]
    [InlineData("a<b>c?.txt", "a_b_c_.txt")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("  name. ", "name")]
    [InlineData("", "download")]
    public void Sanitizes_file_names(string input, string expected) =>
        Assert.Equal(expected, FileNames.Sanitize(input));

    [Fact]
    public void Reads_file_name_from_content_disposition()
    {
        var header = ContentDispositionHeaderValue.Parse("attachment; filename=\"../../evil.exe\"; filename*=UTF-8''r%C3%A9sum%C3%A9.pdf");
        Assert.Equal("résumé.pdf", FileNames.FromContentDisposition(header));
    }

    [Fact]
    public async Task Probe_reports_name_size_and_range_support()
    {
        var server = new FakeServer(new byte[12345]) { ContentDisposition = "attachment; filename=\"report.pdf\"" };
        var result = await LinkProbe.ProbeAsync(new HttpClient(server), new Uri("https://example.test/dl?id=5"), CancellationToken.None);

        Assert.Equal("report.pdf", result.FileName);
        Assert.Equal(12345, result.Size);
        Assert.True(result.SupportsRanges);
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(5L * 1024 * 1024 * 1024, "5 GB")]
    public void Formats_bytes(long bytes, string text) => Assert.Equal(text, FileNames.FormatBytes(bytes));
}
