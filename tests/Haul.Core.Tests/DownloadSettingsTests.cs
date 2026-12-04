using System.Diagnostics;
using System.Net;
using Haul.Core.Downloads;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

/// <summary>Settings of a download's own: connections, speed limit, extraction.</summary>
public sealed class DownloadSettingsTests : IDisposable
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Archives");
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private HaulSettings NewSettings() => new()
    {
        DownloadDirectory = Path.Combine(_dir.Path, "dl"),
        ConnectionsPerDownload = 8,
        AutoRetries = 0,
    };

    private DownloadManager NewManager(HttpMessageHandler handler, HaulSettings settings) =>
        new(new HttpClient(handler), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings);

    private static async Task Until(Func<bool> condition, string what, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what);
            }
            await Task.Delay(20);
        }
    }

    private static byte[] Data(int length)
    {
        var data = new byte[length];
        new Random(length).NextBytes(data);
        return data;
    }

    [Fact]
    public async Task Its_own_connection_count_is_used()
    {
        var server = new FakeServer(Data(6 << 20));
        await using var manager = NewManager(server, NewSettings());

        var item = manager.Add([new DownloadRequest("https://a.test/big.bin") { Start = false }])[0];
        manager.SetDownloadSettings([item], connections: 1, speedLimitKBps: null, extract: null);
        manager.Start(item);
        await Until(() => item.Status == DownloadStatus.Completed, "the download");

        Assert.Equal(1, server.MaxParallel);
        Assert.Equal(server.Content, File.ReadAllBytes(item.FullPath));
    }

    [Fact]
    public async Task Its_own_speed_limit_holds_it_back_and_can_be_lifted()
    {
        var data = Data(300_000);
        var settings = NewSettings();
        settings.ConnectionsPerDownload = 1;
        await using var manager = NewManager(new FakeServer(data), settings);

        var item = manager.Add([new DownloadRequest("https://a.test/slow.bin") { Start = false }])[0];
        manager.SetDownloadSettings([item], null, speedLimitKBps: 100, null);
        Assert.Equal(100, item.SpeedLimitKBps);

        var clock = Stopwatch.StartNew();
        manager.Start(item);
        await Until(() => item.ReceivedBytes > 100_000, "some progress");
        Assert.NotEqual(DownloadStatus.Completed, item.Status);
        Assert.True(clock.Elapsed > TimeSpan.FromSeconds(0.6), "100 KB/s takes most of a second for 100 KB");

        manager.SetDownloadSettings([item], null, speedLimitKBps: null, null); // lifted while it runs
        await Until(() => item.Status == DownloadStatus.Completed, "the rest", seconds: 10);
        Assert.Null(item.SpeedLimitKBps);
        Assert.Equal(data, File.ReadAllBytes(item.FullPath));
    }

    [Fact]
    public async Task Changing_connections_while_it_runs_restarts_it_without_losing_progress()
    {
        var data = Data(3 << 20);
        var settings = NewSettings();
        settings.SpeedLimitKBps = 1024; // slow enough to change it midway
        await using var manager = NewManager(new FakeServer(data), settings);
        manager.ApplySettings();

        var item = manager.Add([new DownloadRequest("https://a.test/file.bin")])[0];
        await Until(() => item.ReceivedBytes > 300_000, "progress");

        manager.SetDownloadSettings([item], connections: 2, null, null);
        await Until(() => item.Status is DownloadStatus.Queued or DownloadStatus.Connecting or DownloadStatus.Downloading
            && item.ActiveConnections <= 2, "the restart");
        var kept = item.ReceivedBytes;
        Assert.True(kept > 300_000, "what it had stays");

        settings.SpeedLimitKBps = 0;
        manager.ApplySettings();
        await Until(() => item.Status == DownloadStatus.Completed, "the download");
        Assert.Equal(data, File.ReadAllBytes(item.FullPath));
        Assert.Equal(2, item.MaxConnections);

        // A pause afterwards is still a pause.
        var other = manager.Add([new DownloadRequest("https://a.test/other.bin")])[0];
        manager.Pause(other);
        await Task.Delay(300);
        Assert.Equal(DownloadStatus.Paused, other.Status);
    }

    private DownloadManager FixtureManager(HaulSettings settings) => NewManager(new RouteHandler(request =>
    {
        var path = Path.Combine(Fixtures, Path.GetFileName(request.RequestUri!.AbsolutePath));
        return File.Exists(path)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(path)) }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }), settings);

    [Fact]
    public async Task Extraction_can_be_chosen_per_download()
    {
        var settings = NewSettings();
        settings.ExtractArchives = false;
        await using var manager = FixtureManager(settings);

        // Turned on for this one, before it finishes.
        var zip = manager.Add([new DownloadRequest("https://files.test/plain.zip") { Start = false }])[0];
        manager.SetDownloadSettings([zip], null, null, extract: true);
        manager.Start(zip);
        await Until(() => zip.Extraction == ExtractState.Extracted, "extraction");

        // Off by setting: finished and left alone, then extracted once turned on.
        var other = manager.Add([new DownloadRequest("https://files.test/plain.7z")])[0];
        await Until(() => other.Status == DownloadStatus.Completed, "the download");
        await Task.Delay(200);
        Assert.Equal(ExtractState.None, other.Extraction);
        manager.SetDownloadSettings([other], null, null, extract: true);
        await Until(() => other.Extraction == ExtractState.Extracted, "extraction on request");

        // Turned off for one while the setting is on.
        settings.ExtractArchives = true;
        var skipped = manager.Add([new DownloadRequest("https://files.test/onefile.zip") { Start = false }])[0];
        manager.SetDownloadSettings([skipped], null, null, extract: false);
        manager.Start(skipped);
        await Until(() => skipped.Status == DownloadStatus.Completed, "the download");
        await Task.Delay(200);
        Assert.Equal(ExtractState.None, skipped.Extraction);
    }

    [Fact]
    public async Task Settings_survive_a_restart()
    {
        var settings = NewSettings();
        await using (var manager = NewManager(new FakeServer(Data(10)), settings))
        {
            var item = manager.Add([new DownloadRequest("https://a.test/x.zip") { Start = false }])[0];
            manager.SetDownloadSettings([item], connections: 99, speedLimitKBps: 250, extract: false);
            Assert.Equal(32, item.MaxConnections); // clamped
            manager.Save();
        }

        await using var reloaded = NewManager(new FakeServer(Data(10)), settings);
        reloaded.Load();
        var saved = Assert.Single(reloaded.Items);
        Assert.Equal(32, saved.MaxConnections);
        Assert.Equal(250, saved.SpeedLimitKBps);
        Assert.False(saved.Extract);
    }
}
