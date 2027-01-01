using System.Net;
using System.Security.Cryptography;
using Haul.Core.Downloads;

namespace Haul.Core.Tests;

public sealed class DownloaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "haul-tests-" + Guid.NewGuid().ToString("N"));

    public DownloaderTests() => Directory.CreateDirectory(_dir);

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

    private static byte[] RandomBytes(int size)
    {
        var data = new byte[size];
        new Random(42).NextBytes(data);
        return data;
    }

    private DownloadItem NewItem(string name = "file.bin") => new()
    {
        Url = "https://example.test/files/" + name,
        FileName = name,
        Directory = _dir,
    };

    private static readonly DownloadOptions FastOptions = new()
    {
        MaxConnections = 6,
        MinSegmentSize = 64 * 1024,
        RetriesPerConnection = 3,
    };

    [Fact]
    public async Task Downloads_with_several_connections_and_produces_identical_file()
    {
        var data = RandomBytes(3_000_000);
        var server = new FakeServer(data);
        var downloader = new SegmentedDownloader(new HttpClient(server), new BandwidthLimiter());
        var item = NewItem();

        await downloader.RunAsync(item, FastOptions, CancellationToken.None);

        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath));
        Assert.False(File.Exists(item.PartPath));
        Assert.True(server.MaxParallel > 1, $"expected parallel connections, saw {server.MaxParallel}");
        Assert.Equal(data.Length, item.ReceivedBytes);
    }

    [Fact]
    public async Task Works_with_a_server_that_does_not_support_ranges()
    {
        var data = RandomBytes(500_000);
        var server = new FakeServer(data, ranges: false);
        var downloader = new SegmentedDownloader(new HttpClient(server), new BandwidthLimiter());
        var item = NewItem();

        await downloader.RunAsync(item, FastOptions, CancellationToken.None);

        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath));
        Assert.False(item.SupportsRanges);
    }

    [Fact]
    public async Task Recovers_from_dropped_connections()
    {
        var data = RandomBytes(1_000_000);
        var server = new FakeServer(data) { CutAfterBytes = 50_000, Failures = 3 };
        var downloader = new SegmentedDownloader(new HttpClient(server), new BandwidthLimiter());
        var item = NewItem();

        await downloader.RunAsync(item, FastOptions with { MaxConnections = 2 }, CancellationToken.None);

        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath));
    }

    [Fact]
    public async Task Resumes_after_a_pause_without_starting_over()
    {
        var data = RandomBytes(2_000_000);
        var server = new FakeServer(data);
        var limiter = new BandwidthLimiter { BytesPerSecond = 1_000_000 };
        var downloader = new SegmentedDownloader(new HttpClient(server), limiter);
        var item = NewItem();

        // Paused once something has arrived, however long that takes on a slow computer.
        using var cts = new CancellationTokenSource();
        var run = downloader.RunAsync(item, FastOptions, cts.Token);
        await Wait.Until(() => item.ReceivedBytes > 0 || run.IsCompleted);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        var before = item.ReceivedBytes;
        Assert.InRange(before, 1, data.Length - 1);
        Assert.True(File.Exists(item.PartPath));

        // Round-trip through the store, as a restart would.
        var store = new DownloadStore(Path.Combine(_dir, "list.json"));
        store.Save([item]);
        var restored = store.Load().Single();
        Assert.Equal(before, restored.ReceivedBytes);

        limiter.BytesPerSecond = 0;
        var requestsBefore = server.Requests;
        await downloader.RunAsync(restored, FastOptions, CancellationToken.None);

        Assert.Equal(data, await File.ReadAllBytesAsync(restored.FullPath));
        Assert.True(server.Requests > requestsBefore);
    }

    [Fact]
    public async Task Falls_back_to_fewer_connections_when_the_server_limits_them()
    {
        var data = RandomBytes(4_000_000);
        var server = new FakeServer(data) { ConnectionLimit = 2 };
        var downloader = new SegmentedDownloader(new HttpClient(server), new BandwidthLimiter());
        var item = NewItem();

        await downloader.RunAsync(item, FastOptions with { MaxConnections = 8 }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath));
    }

    [Fact]
    public async Task Not_found_is_a_permanent_failure()
    {
        var server = new FakeServer([1, 2, 3]) { ForcedStatus = HttpStatusCode.NotFound };
        var downloader = new SegmentedDownloader(new HttpClient(server), new BandwidthLimiter());

        var ex = await Assert.ThrowsAsync<PermanentDownloadException>(() => downloader.RunAsync(NewItem(), FastOptions, CancellationToken.None));
        Assert.Contains("no longer available", ex.Message);
    }

    [Fact]
    public async Task Never_overwrites_an_existing_file()
    {
        var data = RandomBytes(10_000);
        var downloader = new SegmentedDownloader(new HttpClient(new FakeServer(data)), new BandwidthLimiter());
        var item = NewItem("same.bin");
        await File.WriteAllTextAsync(item.FullPath, "keep me");

        await downloader.RunAsync(item, FastOptions, CancellationToken.None);

        Assert.Equal("same (2).bin", item.FileName);
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(_dir, "same.bin")));
    }

    [Fact]
    public async Task Checksum_mismatch_fails_and_match_passes()
    {
        var data = RandomBytes(100_000);
        var downloader = new SegmentedDownloader(new HttpClient(new FakeServer(data)), new BandwidthLimiter());

        var good = NewItem("good.bin");
        good.ExpectedHash = "sha256:" + Convert.ToHexString(SHA256.HashData(data));
        await downloader.RunAsync(good, FastOptions, CancellationToken.None);
        Assert.True(File.Exists(good.FullPath));

        var bad = NewItem("bad.bin");
        bad.ExpectedHash = "sha256:" + new string('0', 64);
        await Assert.ThrowsAsync<PermanentDownloadException>(() => downloader.RunAsync(bad, FastOptions, CancellationToken.None));
    }

    [Fact]
    public async Task Manager_runs_queue_and_respects_concurrency()
    {
        var data = RandomBytes(300_000);
        var server = new FakeServer(data);
        var settings = new Settings.HaulSettings { DownloadDirectory = _dir, MaxConcurrentDownloads = 2, ConnectionsPerDownload = 2 };
        var store = new DownloadStore(Path.Combine(_dir, "downloads.json"));
        await using var manager = new DownloadManager(new HttpClient(server), store, () => settings);

        var done = 0;
        var allDone = new TaskCompletionSource();
        manager.Completed += (_, _) =>
        {
            if (Interlocked.Increment(ref done) == 5)
            {
                allDone.TrySetResult();
            }
        };

        manager.Add(Enumerable.Range(1, 5).Select(i => new DownloadRequest($"https://example.test/f{i}.bin")));
        await allDone.Task.WaitAsync(TimeSpan.FromSeconds(30));

        foreach (var item in manager.Items)
        {
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath));
        }
    }
}
