using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Haul.Core.Archives;
using Haul.Core.Downloads;
using Haul.Core.Plugins;
using Haul.Core.Settings;
using Haul.Core.Util;
using Haul.Core.Video;

namespace Haul.Core.Tests;

public sealed class FileKindTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly HaulSettings _settings;

    public FileKindTests() => _settings = new HaulSettings { DownloadDirectory = _dir.Path, SubfolderPerType = true };

    public void Dispose() => _dir.Dispose();

    private DownloadManager Manager(HttpMessageHandler? server = null) =>
        new(new HttpClient(server ?? new FakeSite()), new DownloadStore(Path.Combine(_dir.Path, "list.json")), () => _settings);

    [Theory]
    [InlineData("film.MKV", "Videos")]
    [InlineData("film.srt", "Videos")]
    [InlineData("a.part01.rar", "Archives")]
    [InlineData("a.r00", "Archives")]
    [InlineData("a.7z.001", "Archives")]
    [InlineData("setup.exe", "Programs")]
    [InlineData("a.sha256", null)]
    [InlineData("noextension", null)]
    public void Each_type_has_its_folder(string name, string? folder) => Assert.Equal(folder, FileKinds.FolderFor(name));

    [Fact]
    public async Task Downloads_are_sorted_unless_their_folder_was_chosen()
    {
        await using var manager = Manager();
        string FolderOf(DownloadRequest request) =>
            Path.GetRelativePath(_dir.Path, Assert.Single(manager.Add([request with { Start = false }])).Directory);

        Assert.Equal("Music", FolderOf(new DownloadRequest("https://a.test/song.mp3") { Package = "Album" }));
        Assert.Equal(".", FolderOf(new DownloadRequest("https://a.test/data.xyz")));
        Assert.Equal("Mine", FolderOf(new DownloadRequest("https://a.test/song2.mp3") { Directory = Path.Combine(_dir.Path, "Mine") }));
        Assert.Equal("Shared", FolderOf(new DownloadRequest("https://a.test/song3.mp3") { Subfolder = "Shared" }));
        _settings.SubfolderPerPackage = true;
        Assert.Equal(Path.Combine("Music", "Album"), FolderOf(new DownloadRequest("https://a.test/song4.mp3") { Package = "Album" }));
    }

    [Fact]
    public async Task A_checksum_file_still_checks_the_files_sorted_away_from_it()
    {
        byte[] data = [1, 2, 3];
        var sums = $"{Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()}  a.zip\n";
        await using var manager = Manager(new ByName(new() { ["a.zip"] = data, ["a.sha256"] = System.Text.Encoding.ASCII.GetBytes(sums) }));

        var zip = manager.Add([new DownloadRequest("https://a.test/a.zip")])[0];
        await Wait.Until(() => zip.IsFinished);
        manager.Add([new DownloadRequest("https://a.test/a.sha256")]);
        await Wait.Until(() => zip.Verification == VerifyState.Passed);

        Assert.Equal(Path.Combine(_dir.Path, "Archives"), zip.Directory);
    }

    [Theory]
    [InlineData(@"C:\D\Videos\Film", @"C:\D\Film")]
    [InlineData(@"C:\D\Archives", @"C:\D")]
    [InlineData(@"C:\D\Film", @"C:\D\Film")]
    [InlineData(@"C:\D", @"C:\D")]
    [InlineData(@"E:\Videos", @"E:\Videos")]
    public void The_type_folder_can_be_left_out(string directory, string expected) => Assert.Equal(expected, FileKinds.Unsorted(directory, @"C:\D"));
}

internal static class Wait
{
    public static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++)
        {
            await Task.Delay(25);
        }
        Assert.True(condition(), "Timed out.");
    }
}

/// <summary>Serves files by their name, on any site; others are 404.</summary>
internal sealed class ByName(Dictionary<string, byte[]> files) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        files.TryGetValue(Path.GetFileName(request.RequestUri!.AbsolutePath), out var data)
            ? new HttpMessageInvoker(new FakeServer(data)).SendAsync(request, cancellationToken)
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
}

public sealed class NewAddressTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly byte[] _data = RandomNumberGenerator.GetBytes(300_000);
    private readonly HaulSettings _settings;

    public NewAddressTests() => _settings = new HaulSettings { DownloadDirectory = _dir.Path, AutoRetries = 0 };

    public void Dispose() => _dir.Dispose();

    /// <summary>A download that has its first 100,000 bytes and whose link is gone.</summary>
    private async Task<(DownloadManager Manager, DownloadItem Item)> ExpiredAsync(Dictionary<string, byte[]> files)
    {
        var store = new DownloadStore(Path.Combine(_dir.Path, "list.json"));
        var item = new DownloadItem
        {
            Url = "https://a.test/expired", FileName = "file.zip", Directory = _dir.Path, TotalBytes = _data.Length, SupportsRanges = true,
            Status = DownloadStatus.Failed,
            Segments = [new DownloadSegment { Start = 0, End = _data.Length - 1, Downloaded = 100_000 }],
        };
        await File.WriteAllBytesAsync(item.PartPath, [.. _data[..100_000], .. new byte[_data.Length - 100_000]]);
        store.Save([item]);
        var manager = new DownloadManager(new HttpClient(new ByName(files)), store, () => _settings);
        manager.Load();
        return (manager, manager.Items.Single());
    }

    [Fact]
    public async Task A_new_address_carries_on_from_what_is_there()
    {
        var (manager, item) = await ExpiredAsync(new() { ["fresh"] = _data });
        await using var _ = manager;

        Assert.Null(await manager.ChangeAddressAsync(item, new Uri("https://a.test/fresh")));
        await Wait.Until(() => item.IsFinished);

        Assert.Equal(_data, await File.ReadAllBytesAsync(item.FullPath));
        Assert.Equal("https://a.test/fresh", item.Url);
    }

    [Theory]
    [InlineData("other", "different file")]
    [InlineData("missing", "404")]
    public async Task A_wrong_address_is_refused_and_nothing_is_lost(string name, string reason)
    {
        var (manager, item) = await ExpiredAsync(new() { ["other"] = new byte[500] });
        await using var _ = manager;

        Assert.Contains(reason, await manager.ChangeAddressAsync(item, new Uri("https://a.test/" + name)));

        Assert.Equal(("https://a.test/expired", 100_000L, DownloadStatus.Failed), (item.Url, item.ReceivedBytes, item.Status));
    }

    [Theory]
    [InlineData("https://a.test/fresh", false)]
    [InlineData("https://b.test/fresh", true)] // another site dates its copy differently
    public async Task Another_date_is_another_version_only_on_the_same_site(string address, bool accepted)
    {
        var store = new DownloadStore(Path.Combine(_dir.Path, "list.json"));
        var item = new DownloadItem
        {
            Url = "https://a.test/expired", FileName = "file.zip", Directory = _dir.Path, TotalBytes = _data.Length, SupportsRanges = true,
            Status = DownloadStatus.Failed, Version = new FileVersion(null, new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), "a.test"),
            Segments = [new DownloadSegment { Start = 0, End = _data.Length - 1, Downloaded = 100_000 }],
        };
        await File.WriteAllBytesAsync(item.PartPath, [.. _data[..100_000], .. new byte[_data.Length - 100_000]]);
        store.Save([item]);
        var server = new FakeServer(_data) { LastModified = new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        await using var manager = new DownloadManager(new HttpClient(server), store, () => _settings);
        manager.Load();
        item = manager.Items.Single();

        Assert.Equal(accepted, await manager.ChangeAddressAsync(item, new Uri(address)) is null);
        Assert.True(item.ReceivedBytes >= 100_000);
        if (accepted)
        {
            await Wait.Until(() => item.IsFinished);
            Assert.Equal(_data, await File.ReadAllBytesAsync(item.FullPath));
        }
    }

    [Fact]
    public async Task A_browser_download_of_a_failed_file_revives_it()
    {
        var (manager, item) = await ExpiredAsync(new() { ["fresh"] = _data });
        await using var _ = manager;
        var request = new DownloadRequest("https://a.test/fresh") { FileName = "file.zip", Size = _data.Length, SupportsRanges = true };

        Assert.Null(manager.Revive(request with { Size = 5 }));
        Assert.Null(manager.Revive(request with { FileName = "other.zip" }));
        Assert.Same(item, manager.Revive(request));
        await Wait.Until(() => item.IsFinished);

        Assert.Equal(_data, await File.ReadAllBytesAsync(item.FullPath));
        Assert.Single(manager.Items);
    }
}

public sealed class StreamTests
{
    [Fact]
    public void Streams_are_found_in_tags_and_scripts()
    {
        var links = new StreamsPlugin().Extract(new Uri("https://a.test/watch/1"), """
            <title>My film</title><video><source src="/v/master.m3u8?x=1&amp;y=2" type="application/x-mpegURL"></video>
            <script>var c = {"file":"https:\/\/cdn.test\/b\/manifest.mpd","again":"https://a.test/v/master.m3u8?x=1&y=2"}</script>
            """)!;

        Assert.Equal(["https://a.test/v/master.m3u8?x=1&y=2", "https://cdn.test/b/manifest.mpd"], links.Select(l => l.Url.AbsoluteUri));
        Assert.All(links, l => Assert.Equal((YtDlp.Handler, "https://a.test/watch/1", "My film"), (l.Handler, l.Referrer, l.Package)));
        Assert.Equal(["My film (1).mp4", "My film (2).mp4"], links.Select(l => l.FileName));
        Assert.Null(new StreamsPlugin().Extract(new Uri("https://a.test/"), "<p>About m3u8 files</p>"));
    }

    [Fact]
    public async Task A_page_gives_its_streams_and_its_files()
    {
        var site = new FakeSite();
        site.Add("https://a.test/p", HttpStatusCode.OK, "<title>P</title><a href='x.zip'>x</a><source src='v.m3u8'>", "text/html");
        site.Add("https://a.test/q", HttpStatusCode.OK, "<title>P</title><source src='v.m3u8'>", "text/html");
        var host = new PluginHost(new HttpClient(site), _ => true);

        Assert.Equal(["https://a.test/v.m3u8", "https://a.test/x.zip"], (await host.ResolveAsync(new Uri("https://a.test/p"), default)).Links.Select(l => l.Url.AbsoluteUri));
        Assert.Equal("Video streams on a page", (await host.ResolveAsync(new Uri("https://a.test/q"), default)).PluginName);
    }
}

public sealed class RemoteZipTests
{
    private static byte[] Zip(int files = 3)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var big = zip.CreateEntry("app/data.bin", CompressionLevel.NoCompression).Open())
            {
                big.Write(RandomNumberGenerator.GetBytes(3_000_000));
            }
            for (var i = 0; i < files; i++)
            {
                using var entry = zip.CreateEntry($"app/docs/{i}.txt").Open();
                entry.Write(new byte[100]);
            }
            zip.CreateEntry("app/empty/");
        }
        return stream.ToArray();
    }

    private static Task<IReadOnlyList<ZipItem>> ListAsync(HttpMessageHandler server) =>
        RemoteZip.ListAsync(new HttpClient(server), new Uri("https://a.test/a.zip"), CancellationToken.None);

    [Fact]
    public async Task Only_the_table_of_contents_is_fetched()
    {
        var server = new FakeServer(Zip());

        var items = await ListAsync(server);

        Assert.Equal(["app/data.bin", "app/docs/0.txt", "app/docs/1.txt", "app/docs/2.txt"], items.Select(i => i.Path));
        Assert.Equal(3_000_000, items[0].Size);
        Assert.InRange(server.Requests, 2, 4); // the probe, and a block or two of twelve
        var app = Assert.Single(ZipFolder.Build(items).Folders).Value;
        Assert.Equal((3_000_300, 1, 3), (app.Size, app.Files.Count, app.Folders["docs"].Files.Count));
    }

    [Fact]
    public async Task A_long_table_of_contents_across_blocks_is_read() => Assert.Equal(8001, (await ListAsync(new FakeServer(Zip(8000)))).Count);

    [Fact]
    public async Task What_cant_be_listed_says_why()
    {
        Assert.Contains("from its start", (await Assert.ThrowsAsync<ZipPreviewException>(() => ListAsync(new FakeServer(Zip(), ranges: false)))).Message);
        Assert.Contains("isn't a ZIP", (await Assert.ThrowsAsync<ZipPreviewException>(() => ListAsync(new FakeServer(new byte[5000])))).Message);
        Assert.Contains("didn't let", (await Assert.ThrowsAsync<ZipPreviewException>(() => ListAsync(new ByName([])))).Message);
    }
}
