using System.Collections.Concurrent;
using System.Net;
using Haul.Core.Downloads;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

public sealed class MirrorTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly byte[] _data = new byte[600_000];

    public MirrorTests() => new Random(11).NextBytes(_data);

    public void Dispose() => _dir.Dispose();

    /// <summary>Sends each request to the server for its host; records the byte ranges asked of each host.</summary>
    private sealed class Hosts(Dictionary<string, HttpMessageHandler> servers) : HttpMessageHandler
    {
        public ConcurrentQueue<(string Host, long? From, long? To)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            Requests.Enqueue((host, range?.From, range?.To));
            return servers.TryGetValue(host, out var server)
                ? new HttpMessageInvoker(server, disposeHandler: false).SendAsync(request, cancellationToken)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }
    }

    /// <summary>Serves <paramref name="inner"/> for the first <paramref name="requests"/> requests, then answers 404.</summary>
    private sealed class GoneAfter(int requests, HttpMessageHandler inner) : HttpMessageHandler
    {
        private int _left = requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Interlocked.Decrement(ref _left) >= 0
                ? new HttpMessageInvoker(inner, disposeHandler: false).SendAsync(request, cancellationToken)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
    }

    /// <summary>Answers the size check, sends 200 KB of the file, then is gone.</summary>
    private GoneAfter Breaking() => new(2, new FakeServer(_data) { CutAfterBytes = 200_000, Failures = 1000 });

    private HaulSettings NewSettings() => new()
    {
        DownloadDirectory = Path.Combine(_dir.Path, "dl"),
        ConnectionsPerDownload = 1,
        AutoRetries = 0,
    };

    private DownloadManager NewManager(HttpMessageHandler handler, HaulSettings settings) =>
        new(new HttpClient(handler), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings);

    private static async Task<DownloadItem> Finished(DownloadManager manager, DownloadItem item)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (item.Status is not (DownloadStatus.Completed or DownloadStatus.Failed) || manager.IsBusy)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Still {item.Status}");
            }
            await Task.Delay(20);
        }
        return item;
    }

    [Fact]
    public async Task A_link_thats_gone_gives_way_to_its_mirror()
    {
        var hosts = new Hosts(new() { ["two.test"] = new FakeServer(_data) });
        await using var manager = NewManager(hosts, NewSettings());

        var item = manager.Add([new DownloadRequest("https://one.test/file.bin") { Mirrors = ["https://two.test/file.bin"] }])[0];
        await Finished(manager, item);

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(_data, File.ReadAllBytes(item.FullPath));
        Assert.Equal("https://two.test/file.bin", item.Url);
        Assert.Equal(["https://one.test/file.bin"], item.Mirrors); // kept, at the back
    }

    [Fact]
    public async Task A_mirror_carries_on_where_the_failing_link_stopped()
    {
        var hosts = new Hosts(new() { ["one.test"] = Breaking(), ["two.test"] = new FakeServer(_data) });
        await using var manager = NewManager(hosts, NewSettings());

        var item = manager.Add([new DownloadRequest("https://one.test/file.bin") { Mirrors = ["https://two.test/file.bin"] }])[0];
        await Finished(manager, item);

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(_data, File.ReadAllBytes(item.FullPath));
        // Leave out the size check, which asks for byte 0 only.
        var fromMirror = hosts.Requests.Where(r => r.Host == "two.test" && r.From is not null && r.To != 0).Select(r => r.From!.Value).ToList();
        Assert.NotEmpty(fromMirror);
        Assert.True(fromMirror.Min() > 0, "the mirror was asked only for what was missing");
    }

    [Fact]
    public async Task A_mirror_with_a_different_size_starts_over()
    {
        var other = _data[..500_000];
        var hosts = new Hosts(new() { ["one.test"] = Breaking(), ["two.test"] = new FakeServer(other) });
        await using var manager = NewManager(hosts, NewSettings());

        var item = manager.Add([new DownloadRequest("https://one.test/file.bin") { Mirrors = ["https://two.test/file.bin"] }])[0];
        await Finished(manager, item);

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(other, File.ReadAllBytes(item.FullPath)); // not a mix of the two
    }

    [Fact]
    public async Task It_fails_once_every_source_was_tried_and_resume_tries_them_again()
    {
        var hosts = new Hosts([]);
        await using var manager = NewManager(hosts, NewSettings());

        var item = manager.Add([new DownloadRequest("https://one.test/f.bin")
        {
            Mirrors = ["https://two.test/f.bin", "https://three.test/f.bin"],
        }])[0];
        await Finished(manager, item);

        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.EndsWith("(Tried all 3 sources.)", item.Error);
        Assert.Equal(3, hosts.Requests.Select(r => r.Host).Distinct().Count());

        var before = hosts.Requests.Count;
        manager.Start(item);
        await Finished(manager, item);
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal(3, hosts.Requests.Skip(before).Select(r => r.Host).Distinct().Count());
    }

    [Fact]
    public async Task Mirrors_are_cleaned_up_kept_and_count_as_duplicates()
    {
        var settings = NewSettings();
        await using (var manager = NewManager(new Hosts([]), settings))
        {
            var item = manager.Add([new DownloadRequest("https://one.test/f.bin")
            {
                Mirrors = ["https://two.test/f.bin", "http://ONE.test/f.bin", "ftp://x.test/f.bin", "nonsense"],
                Start = false,
            }])[0];
            Assert.Equal(["https://two.test/f.bin"], item.Mirrors);

            Assert.Equal(1, manager.AddMirrors(item, ["https://two.test/f.bin#x", "https://three.test/f.bin"]));
            Assert.Equal(["https://two.test/f.bin", "https://three.test/f.bin"], item.Mirrors);

            Assert.Same(item, manager.FindDuplicate(new DownloadRequest("https://three.test/f.bin"))?.Item);
            manager.Save();
        }

        await using var reloaded = NewManager(new Hosts([]), settings);
        reloaded.Load();
        Assert.Equal(["https://two.test/f.bin", "https://three.test/f.bin"], Assert.Single(reloaded.Items).Mirrors);
    }
}
