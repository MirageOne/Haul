using System.Net;
using Haul.Core.Downloads;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

/// <summary>The "is anything still going on" signal used to keep the PC awake and to act when downloads finish.</summary>
public sealed class BusyTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private DownloadManager NewManager(FakeServer server, int retries = 0) =>
        new(new HttpClient(server), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")),
            () => new HaulSettings { DownloadDirectory = _dir.Path, ConnectionsPerDownload = 2, AutoRetries = retries });

    [Fact]
    public async Task Busy_while_downloading_then_idle_once()
    {
        await using var manager = NewManager(new FakeServer(new byte[200_000]));
        var changes = new List<bool>();
        var idle = new TaskCompletionSource();
        manager.BusyChanged += (_, busy) =>
        {
            lock (changes)
            {
                changes.Add(busy);
            }
            if (!busy)
            {
                idle.TrySetResult();
            }
        };

        Assert.False(manager.IsBusy);
        manager.Add(Enumerable.Range(1, 4).Select(i => new DownloadRequest($"https://example.test/{i}.bin")));
        await idle.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(manager.IsBusy);
        Assert.All(manager.Items, i => Assert.Equal(DownloadStatus.Completed, i.Status));
        lock (changes)
        {
            Assert.Equal([true, false], changes);
        }
    }

    [Fact]
    public async Task Paused_downloads_do_not_count()
    {
        await using var manager = NewManager(new FakeServer(new byte[1000]));
        manager.Add([new DownloadRequest("https://example.test/later.bin") { Start = false }]);
        Assert.False(manager.IsBusy);
    }

    [Fact]
    public async Task A_retry_that_is_coming_counts_as_busy()
    {
        var server = new FakeServer(new byte[1000]) { ForcedStatus = HttpStatusCode.InternalServerError };
        await using var manager = NewManager(server, retries: 2);

        var item = manager.Add([new DownloadRequest("https://example.test/flaky.bin")])[0];
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (item.Status != DownloadStatus.Failed && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.True(manager.IsBusy, "the retry is still to come");

        var idle = new TaskCompletionSource();
        manager.BusyChanged += (_, busy) =>
        {
            if (!busy)
            {
                idle.TrySetResult();
            }
        };
        await manager.RemoveAsync([item], deleteFiles: false);
        await idle.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(manager.IsBusy);
    }
}
