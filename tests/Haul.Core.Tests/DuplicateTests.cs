using Haul.Core.Downloads;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

public sealed class DuplicateTests : IAsyncDisposable
{
    private readonly TempDir _dir = new();
    private readonly HaulSettings _settings;
    private readonly DownloadManager _manager;

    public DuplicateTests()
    {
        _settings = new HaulSettings { DownloadDirectory = _dir.Path };
        _manager = new DownloadManager(new HttpClient(new FakeServer(new byte[10])),
            new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => _settings);
    }

    public async ValueTask DisposeAsync()
    {
        await _manager.DisposeAsync();
        _dir.Dispose();
    }

    private DownloadItem AddPaused(string url, string? name = null, long size = -1) =>
        _manager.Add([new DownloadRequest(url) { FileName = name, Size = size, Start = false }])[0];

    private Duplicate? Find(string url, string? name = null, long size = -1, string? resolved = null, string? directory = null) =>
        _manager.FindDuplicate(new DownloadRequest(url) { FileName = name, Size = size, ResolvedUrl = resolved, Directory = directory });

    [Theory]
    [InlineData("https://example.test/files/movie.mkv")]
    [InlineData("http://example.test/files/movie.mkv")]
    [InlineData("https://EXAMPLE.test:443/files/movie.mkv#t=10")]
    public void The_same_link_is_a_duplicate(string url)
    {
        var item = AddPaused("https://example.test/files/movie.mkv");

        var duplicate = Find(url);

        Assert.NotNull(duplicate);
        Assert.Equal(DuplicateKind.InList, duplicate.Kind);
        Assert.Same(item, duplicate.Item);
        Assert.Equal("Already in your list", duplicate.Describe());
    }

    [Theory]
    [InlineData("https://example.test/files/Movie.mkv")] // paths are case-sensitive on most servers
    [InlineData("https://example.test/files/movie.mkv?part=2")]
    [InlineData("https://example.test:8443/files/movie.mkv")]
    [InlineData("https://other.test/files/movie.mkv")]
    public void Other_links_are_new(string url)
    {
        AddPaused("https://example.test/files/movie.mkv");
        Assert.Null(Find(url));
    }

    [Fact]
    public void A_finished_download_counts_as_downloaded()
    {
        var item = AddPaused("https://example.test/a.zip");
        item.Status = DownloadStatus.Completed;

        var duplicate = Find("https://example.test/a.zip");

        Assert.Equal(DuplicateKind.Downloaded, duplicate?.Kind);
        Assert.Equal("Already downloaded", duplicate?.Describe());
    }

    [Fact]
    public async Task A_removed_download_is_no_longer_a_duplicate()
    {
        var item = AddPaused("https://example.test/a.zip");
        await _manager.RemoveAsync([item], deleteFiles: false);
        Assert.Null(Find("https://example.test/a.zip"));
    }

    [Fact]
    public void Links_that_redirect_to_the_same_place_match()
    {
        var item = AddPaused("https://short.test/x");
        item.ResolvedUrl = "https://cdn.test/a.zip";

        Assert.Same(item, Find("https://cdn.test/a.zip")?.Item);
        Assert.Same(item, Find("https://other.test/y", resolved: "https://cdn.test/a.zip")?.Item);
        Assert.Same(item, Find("https://other.test/z", resolved: "https://short.test/x")?.Item);
    }

    [Fact]
    public void A_mirror_matches_by_name_and_size()
    {
        var item = AddPaused("https://one.test/setup.exe", size: 5_000);

        Assert.Same(item, Find("https://two.test/dl/setup.exe", size: 5_000)?.Item);
        Assert.Same(item, Find("https://two.test/dl?id=7", name: "SETUP.exe", size: 5_000)?.Item);
        Assert.Null(Find("https://two.test/dl/setup.exe", size: 6_000)); // another version
        Assert.Null(Find("https://two.test/dl/setup.exe")); // size unknown: a name alone isn't enough
    }

    [Fact]
    public void A_file_already_in_the_folder_matches_by_name_and_size()
    {
        File.WriteAllBytes(Path.Combine(_dir.Path, "song.mp3"), new byte[1234]);

        var duplicate = Find("https://example.test/song.mp3", size: 1234);
        Assert.Equal(DuplicateKind.OnDisk, duplicate?.Kind);
        Assert.Equal(Path.Combine(_dir.Path, "song.mp3"), duplicate?.Path);
        Assert.Equal("Already in the folder", duplicate?.Describe());

        Assert.Null(Find("https://example.test/song.mp3", size: 999)); // different file, same name
        Assert.Null(Find("https://example.test/song.mp3")); // size unknown
        Assert.Null(Find("https://example.test/song.mp3", size: 1234, directory: Path.Combine(_dir.Path, "elsewhere")));
    }

    [Fact]
    public void The_folder_check_follows_package_subfolders()
    {
        _settings.SubfolderPerPackage = true;
        var folder = Directory.CreateDirectory(Path.Combine(_dir.Path, "Holiday")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "a.jpg"), new byte[10]);

        var request = new DownloadRequest("https://example.test/a.jpg") { Size = 10, Package = "Holiday" };
        Assert.Equal(DuplicateKind.OnDisk, _manager.FindDuplicate(request)?.Kind);
        Assert.Null(_manager.FindDuplicate(request with { Package = "" }));
    }
}
