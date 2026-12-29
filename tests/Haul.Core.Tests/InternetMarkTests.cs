using System.IO.Compression;
using Haul.Core.Archives;
using Haul.Core.Downloads;
using Haul.Core.Util;

namespace Haul.Core.Tests;

public sealed class InternetMarkTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private string NewFile(string name = "a.exe")
    {
        var path = Path.Combine(_dir.Path, name);
        File.WriteAllText(path, "content");
        return path;
    }

    [Fact]
    public async Task A_download_is_marked_with_where_it_came_from()
    {
        var item = new DownloadItem { Url = "https://example.test/setup.exe", FileName = "setup.exe", Directory = _dir.Path };

        await new SegmentedDownloader(new HttpClient(new FakeServer([1, 2, 3])), new BandwidthLimiter())
            .RunAsync(item, new DownloadOptions(), CancellationToken.None);

        Assert.Equal("[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.test/setup.exe\r\n", InternetMark.Read(item.FullPath));
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(item.FullPath));
    }

    [Fact]
    public void Secrets_in_links_are_left_out_and_the_date_stays()
    {
        var path = NewFile();
        var date = new DateTime(2020, 5, 5, 5, 5, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, date);

        InternetMark.Set(path, "https://me:pass@example.test/f.exe?token=abc#key", "https://example.test/page?id=secret");

        var mark = InternetMark.Read(path)!;
        Assert.Contains("HostUrl=https://example.test/f.exe\r\n", mark);
        Assert.Contains("ReferrerUrl=https://example.test/page\r\n", mark);
        Assert.Equal(date, File.GetLastWriteTimeUtc(path));
    }

    [Theory]
    [InlineData("http://localhost:8080/a.exe", false)]
    [InlineData("http://127.0.0.1/a.exe", false)]
    [InlineData("http://nas/a.exe", false)]
    [InlineData("http://203.0.113.5/a.exe", true)]
    [InlineData("https://example.test/a.exe", true)]
    public void Only_files_from_the_internet_are_marked(string url, bool marked)
    {
        var path = NewFile();
        InternetMark.Set(path, url);
        Assert.Equal(marked, InternetMark.Read(path) is not null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extracted_files_get_the_archives_mark(bool marked)
    {
        var zip = Path.Combine(_dir.Path, "tools.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "setup.exe", "docs/readme.txt" })
            {
                await using var entry = archive.CreateEntry(name).Open();
                entry.Write([1, 2, 3]);
            }
        }
        if (marked)
        {
            InternetMark.Set(zip, "https://example.test/tools.zip");
        }

        var result = await ArchiveExtractor.ExtractAsync([zip], []);

        foreach (var name in new[] { "setup.exe", @"docs\readme.txt" })
        {
            Assert.Equal(InternetMark.Read(zip), InternetMark.Read(Path.Combine(result.OutputPath, name)));
        }
        Assert.Equal(marked, InternetMark.Read(Path.Combine(result.OutputPath, "setup.exe")) is not null);
    }
}
