using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Haul.Core.Downloads;
using Haul.Core.Remote;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

/// <summary>The remote-control page and API, over real HTTP on this PC.</summary>
public sealed class RemoteTests : IAsyncLifetime
{
    private const string Key = "ABCD-EFGH-JKLM-NPQR";

    private readonly TempDir _dir = new();
    private readonly ConcurrentQueue<string> _links = new();
    private readonly HaulSettings _settings;
    private readonly DownloadManager _manager;
    private readonly RemoteControl _remote;
    private DateTime _now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private HttpClient _http = null!;

    public RemoteTests()
    {
        _settings = new HaulSettings { DownloadDirectory = Path.Combine(_dir.Path, "dl"), AutoRetries = 0 };
        _manager = new DownloadManager(new HttpClient(new FakeServer(new byte[1 << 20])),
            new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => _settings);
        _remote = new RemoteControl(_manager, () => _settings, _links.Enqueue, kbps => _settings.SpeedLimitKBps = kbps, () => _now);
    }

    public async Task InitializeAsync()
    {
        Assert.Null(await _remote.ApplyAsync(true, 0, allowNetwork: false, Key));
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_remote.Port}/") };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "abcdefghjklmnpqr"); // case and dashes don't matter
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _remote.DisposeAsync();
        await _manager.DisposeAsync();
        _dir.Dispose();
    }

    private static HttpClient Anonymous(HttpClient http) => new() { BaseAddress = http.BaseAddress };

    [Fact]
    public async Task The_page_is_served_with_a_strict_policy()
    {
        using var http = Anonymous(_http);
        var response = await http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<title>Haul</title>", await response.Content.ReadAsStringAsync());
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/secret.txt")).StatusCode);
    }

    [Fact]
    public async Task The_api_needs_the_key_and_locks_out_guessers()
    {
        using var http = Anonymous(_http);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/state")).StatusCode);

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "WRONG-KEY");
        for (var i = 0; i < RemoteControl.MaxFailures; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/state")).StatusCode);
        }

        // Locked out now, even with the right key, until the time is up.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _http.GetAsync("api/state")).StatusCode);
        _now += RemoteControl.LockoutTime + TimeSpan.FromSeconds(1);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("api/state")).StatusCode);
    }

    [Fact]
    public async Task A_new_key_applies_at_once()
    {
        await _remote.ApplyAsync(true, _remote.Port!.Value, false, "ZZZZ-ZZZZ-ZZZZ-ZZZZ");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("api/state")).StatusCode);
    }

    [Fact]
    public async Task State_lists_downloads_and_they_can_be_steered()
    {
        var item = _manager.Add([new DownloadRequest("https://a.test/movie.mkv") { Package = "Films", Start = false }])[0];

        using var state = JsonDocument.Parse(await _http.GetStringAsync("api/state"));
        var row = state.RootElement.GetProperty("downloads")[0];
        Assert.Equal("movie.mkv", row.GetProperty("name").GetString());
        Assert.Equal("Films", row.GetProperty("package").GetString());
        Assert.Equal("Paused", row.GetProperty("status").GetString());
        Assert.Equal(item.Id, row.GetProperty("id").GetGuid());

        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync($"api/downloads/{item.Id}/start", null)).StatusCode);
        await Until(() => item.Status == DownloadStatus.Completed, "the download");

        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync($"api/downloads/{item.Id}/remove", null)).StatusCode);
        await Until(() => _manager.Items.Count == 0, "the removal");
        Assert.True(File.Exists(item.FullPath), "the file stays");

        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync($"api/downloads/{Guid.NewGuid()}/start", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync("api/downloads/not-a-guid/start", null)).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _http.GetAsync("api/links")).StatusCode);
    }

    [Fact]
    public async Task Links_and_the_speed_limit_can_be_sent()
    {
        var response = await _http.PostAsJsonAsync("api/links", new { text = "look: https://a.test/x.zip and https://b.test/y.zip" });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(2, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("links").GetInt32());
        Assert.Contains("https://b.test/y.zip", Assert.Single(_links));

        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsJsonAsync("api/links", new { text = "no links here" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync("api/links", new StringContent("{not json"))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsJsonAsync("api/speed-limit", new { kBps = 512 })).StatusCode);
        Assert.Equal(512, _settings.SpeedLimitKBps);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsJsonAsync("api/speed-limit", new { kBps = -1 })).StatusCode);
    }

    private async Task<string> Raw(byte[] request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _remote.Port!.Value);
        var stream = client.GetStream();
        try
        {
            await stream.WriteAsync(request);
        }
        catch (IOException)
        {
            // It may answer and close before taking it all.
        }
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15))) ?? "";
    }

    [Fact]
    public async Task Broken_and_oversized_requests_are_refused_and_it_keeps_working()
    {
        Assert.StartsWith("HTTP/1.1 400", await Raw("NONSENSE\r\n\r\n"u8.ToArray()));
        Assert.StartsWith("HTTP/1.1 431", await Raw(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nX: " + new string('a', 20_000) + "\r\n\r\n")));
        Assert.StartsWith("HTTP/1.1 413", await Raw(Encoding.ASCII.GetBytes($"POST /api/links HTTP/1.1\r\nContent-Length: {MiniHttpServer.MaxBodyBytes + 1}\r\n\r\n")));
        Assert.StartsWith("HTTP/1.1 411", await Raw("POST /api/links HTTP/1.1\r\nTransfer-Encoding: gzip\r\n\r\n"u8.ToArray()));
        Assert.StartsWith("HTTP/1.1 400", await Raw("POST /api/links HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\n"u8.ToArray()));
        Assert.StartsWith("HTTP/1.1 413", await Raw("POST /api/links HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n100001\r\n"u8.ToArray()));

        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("api/state")).StatusCode);
    }

    [Fact]
    public async Task It_can_be_turned_off_and_reports_a_taken_port()
    {
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var taken = ((IPEndPoint)blocker.LocalEndpoint).Port;

        var error = await _remote.ApplyAsync(true, taken, false, Key);
        Assert.Contains("already in use", error);
        Assert.Null(_remote.Port);

        await _remote.ApplyAsync(false, taken, false, Key);
        Assert.Null(_remote.Port);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.20.1.1", true)]
    [InlineData("100.101.102.103", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("::ffff:192.168.0.9", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("2001:4860:4860::8888", false)]
    [InlineData("::ffff:1.1.1.1", false)]
    public void Only_home_network_addresses_get_in(string address, bool allowed) =>
        Assert.Equal(allowed, RemoteControl.IsHomeNetwork(IPAddress.Parse(address)));

    [Fact]
    public void New_keys_are_readable_and_different()
    {
        var a = RemoteControl.NewKey();
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$", a);
        Assert.NotEqual(a, RemoteControl.NewKey());
        Assert.DoesNotContain('O', a);
        Assert.Equal("ABCDEFGH", RemoteControl.NormalizeKey(" abcd-efgh "));
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what);
            }
            await Task.Delay(20);
        }
    }
}
