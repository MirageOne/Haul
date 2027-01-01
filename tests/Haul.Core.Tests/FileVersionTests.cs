using System.Net;
using Haul.Core.Downloads;

namespace Haul.Core.Tests;

/// <summary>A file replaced on the server never ends up joined with pieces of the old one.</summary>
public sealed class FileVersionTests : IDisposable
{
    private static readonly DateTimeOffset Old = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset New = Old.AddDays(1);
    private static readonly DownloadOptions Fast = new() { MaxConnections = 4, MinSegmentSize = 64 * 1024, RetriesPerConnection = 1 };

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static byte[] Bytes(int seed, int size = 2_000_000)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private DownloadItem NewItem() => new() { Url = "https://example.test/file.bin", FileName = "file.bin", Directory = _dir.Path };

    /// <summary>Downloads part of the file, then saves and reloads the item as a restart would.</summary>
    private async Task<DownloadItem> PartlyDownloadedAsync(FakeServer server)
    {
        // Stopped once something has arrived, however long that takes on a slow computer.
        var limiter = new BandwidthLimiter { BytesPerSecond = 1_000_000 };
        var item = NewItem();
        using var cts = new CancellationTokenSource();
        var run = new SegmentedDownloader(new HttpClient(server), limiter).RunAsync(item, Fast, cts.Token);
        await Wait.Until(() => item.ReceivedBytes > 0 || run.IsCompleted);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.InRange(item.ReceivedBytes, 1, server.Content.Length - 1);

        var store = new DownloadStore(Path.Combine(_dir.Path, "list.json"));
        store.Save([item]);
        return store.Load().Single();
    }

    private static Task RunAsync(FakeServer server, DownloadItem item, int connections = 4) =>
        new SegmentedDownloader(new HttpClient(server), new BandwidthLimiter()).RunAsync(item, Fast with { MaxConnections = connections }, CancellationToken.None);

    [Theory]
    [InlineData("\"a\"", "\"b\"", false)]
    [InlineData(null, null, true)]
    [InlineData("\"a\"", "\"b\"", true)]
    public async Task Resuming_a_file_replaced_by_one_of_the_same_size_starts_over(string? tag, string? newTag, bool dated)
    {
        var server = new FakeServer(Bytes(1)) { ETag = tag, LastModified = dated ? Old : null };
        var item = await PartlyDownloadedAsync(server);

        server.Content = Bytes(2);
        server.ETag = newTag;
        server.LastModified = dated ? New : null;
        await RunAsync(server, item);

        Assert.Equal(server.Content, await File.ReadAllBytesAsync(item.FullPath));
    }

    [Theory]
    [InlineData("\"a\"", "\"a\"", true)]
    [InlineData("\"a\"", "\"b\"", true)] // servers behind one site that tag the same file differently
    [InlineData("\"a\"", "\"a\"", false)]
    [InlineData(null, null, false)]
    public async Task Resuming_the_same_file_keeps_what_arrived(string? tag, string? newTag, bool dated)
    {
        var server = new FakeServer(Bytes(1)) { ETag = tag, LastModified = dated ? Old : null };
        var item = await PartlyDownloadedAsync(server);
        var received = item.ReceivedBytes;

        server.ETag = newTag;
        var before = server.Requests;
        long atStart = -1;
        server.OnRequest = n =>
        {
            if (n == before + 2) // after the probe, when it has decided what to keep
            {
                atStart = item.ReceivedBytes;
            }
        };
        await RunAsync(server, item);

        Assert.True(atStart >= received, $"started from {atStart}, had {received}");
        Assert.Equal(server.Content, await File.ReadAllBytesAsync(item.FullPath));
    }

    [Fact]
    public async Task A_failed_attempt_to_resume_does_not_forget_the_version()
    {
        var server = new FakeServer(Bytes(1)) { ETag = "\"a\"" };
        var item = await PartlyDownloadedAsync(server);

        server.ForcedStatus = HttpStatusCode.BadGateway;
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => RunAsync(server, item));

        server.ForcedStatus = null;
        server.Content = Bytes(2);
        server.ETag = "\"b\"";
        await RunAsync(server, item);

        Assert.Equal(server.Content, await File.ReadAllBytesAsync(item.FullPath));
    }

    [Theory]
    [InlineData(2_000_000)]
    [InlineData(1_500_000)]
    public async Task A_file_replaced_during_the_download_starts_over(int newSize)
    {
        var server = new FakeServer(Bytes(1)) { ETag = "\"a\"" };
        server.OnRequest = n =>
        {
            if (n == 4) // the probe and two pieces were of the old one
            {
                server.Content = Bytes(2, newSize);
                server.ETag = "\"b\"";
            }
        };
        var item = NewItem();

        await RunAsync(server, item);

        Assert.Equal(server.Content, await File.ReadAllBytesAsync(item.FullPath));
        Assert.Equal(newSize, item.TotalBytes);
    }

    [Fact]
    public async Task A_server_that_names_a_new_version_every_time_still_works()
    {
        var server = new FakeServer(Bytes(1));
        server.OnRequest = n => server.ETag = $"\"{n}\"";
        var item = NewItem();

        await RunAsync(server, item).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(server.Content, await File.ReadAllBytesAsync(item.FullPath));
    }

    [Fact]
    public void Dates_that_say_nothing_and_tags_of_other_sites_are_ignored()
    {
        static FileVersion? From(DateTimeOffset modified)
        {
            var response = new HttpResponseMessage { Content = new ByteArrayContent([1]) };
            response.Content.Headers.LastModified = modified;
            return FileVersion.From(response);
        }

        Assert.Null(From(DateTimeOffset.UtcNow));
        Assert.Null(From(DateTimeOffset.UnixEpoch));
        Assert.NotNull(From(Old));
        Assert.False(new FileVersion("\"a\"", null, "one.test").DiffersFrom(new FileVersion("\"b\"", null, "two.test")));
        Assert.True(new FileVersion("\"a\"", null, "one.test").DiffersFrom(new FileVersion("\"b\"", null, "ONE.test")));
        Assert.True(new FileVersion(null, New, "one.test").DiffersFrom(new FileVersion(null, Old, "two.test")));
    }

    [Fact]
    public void The_list_keeps_a_browser_windows_session()
    {
        var item = NewItem();
        item.Cookies = [new SessionCookie("a", "b", "example.test")];
        item.Referrer = "https://example.test/page";
        var path = Path.Combine(_dir.Path, "list.json");
        var store = new DownloadStore(path);

        store.Save([item]);
        var back = store.Load().Single();

        Assert.Equal("b", Assert.Single(back.Cookies!).Value);
        Assert.Equal("https://example.test/page", back.Referrer);
    }
}
