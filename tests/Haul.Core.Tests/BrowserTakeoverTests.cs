using System.Net;
using System.Text.Json;
using Haul.Core.Browser;
using Haul.Core.Downloads;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

public sealed class BrowserTakeoverTests : IAsyncDisposable
{
    private readonly TempDir _dir = new();
    private readonly HaulSettings _settings;
    private readonly FakeServer _server = new(new byte[1000]);
    private readonly DownloadManager _manager;
    private readonly List<string> _taken = [];
    private readonly BrowserTakeover _takeover;

    public BrowserTakeoverTests()
    {
        _settings = new HaulSettings { DownloadDirectory = _dir.Path };
        var http = new HttpClient(_server);
        _manager = new DownloadManager(http, new DownloadStore(Path.Combine(_dir.Path, "list.json")), () => _settings);
        _takeover = new BrowserTakeover(http, _manager);
        _takeover.Taken += (name, browser) => _taken.Add($"{name} from {browser}");
    }

    public async ValueTask DisposeAsync()
    {
        await _manager.DisposeAsync();
        _dir.Dispose();
    }

    private async Task<JsonElement> SendAsync(object message)
    {
        var requests = new BrowserRequests(() => _settings, _ => { }, "1", _takeover.TakeAsync);
        return JsonDocument.Parse(await requests.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(message), CancellationToken.None)).RootElement;
    }

    [Fact]
    public async Task A_download_Haul_can_get_is_taken_once()
    {
        var message = new { type = "download", url = "https://a.test/get?id=1", finalUrl = "https://a.test/report.pdf", fileName = "report.pdf", size = 1000, browser = "Firefox" };

        Assert.True((await SendAsync(message)).GetProperty("ok").GetBoolean());

        var item = Assert.Single(_manager.Items);
        Assert.Equal(("https://a.test/get?id=1", "report.pdf"), (item.Url, item.FileName)); // the lasting address
        Assert.Equal(["report.pdf from Firefox"], _taken);
    }

    [Theory]
    [InlineData(999, HttpStatusCode.OK)]
    [InlineData(1000, HttpStatusCode.Forbidden)]
    public async Task A_download_Haul_cant_get_stays_in_the_browser(long size, HttpStatusCode status)
    {
        _server.ForcedStatus = status == HttpStatusCode.OK ? null : status;

        var answer = await SendAsync(new { type = "download", url = "https://a.test/f.zip", size });

        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("The site gives this file only to the browser.", answer.GetProperty("error").GetString());
        Assert.Empty(_manager.Items);
    }

    [Fact]
    public async Task A_sign_in_page_instead_of_the_file_is_noticed()
    {
        var site = new FakeSite();
        site.Add("https://a.test/f.zip", HttpStatusCode.OK, "<title>Sign in</title>", "text/html");
        var takeover = new BrowserTakeover(new HttpClient(site), _manager);
        BrowserDownload Offer(string mime) => new(new Uri("https://a.test/f.zip"), null, null, "f.zip", -1, mime, [], "Edge");

        Assert.NotNull(await takeover.TakeAsync(Offer("application/zip"), default));
        Assert.Empty(_manager.Items);
        Assert.Null(await takeover.TakeAsync(Offer("text/html"), default)); // a page is what was asked for
    }

    [Fact]
    public async Task Cookies_open_what_needs_a_sign_in()
    {
        // A real server on this PC, as the session's client makes real connections.
        using var listener = new HttpListener();
        var port = Random.Shared.Next(20000, 60000);
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                var context = await listener.GetContextAsync();
                context.Response.StatusCode = context.Request.Cookies["pass"]?.Value == "ok" ? 200 : 403;
                context.Response.ContentLength64 = context.Response.StatusCode == 200 ? 1000 : 0;
                if (context.Response.StatusCode == 200)
                {
                    try { await context.Response.OutputStream.WriteAsync(new byte[1000]); } catch (HttpListenerException) { }
                }
                try { context.Response.Close(); } catch (Exception) { }
            }
        });
        _server.ForcedStatus = HttpStatusCode.Forbidden;
        var url = $"http://localhost:{port}/f.zip";

        Assert.False((await SendAsync(new { type = "download", url })).GetProperty("ok").GetBoolean());
        Assert.True((await SendAsync(new { type = "download", url, cookies = new[] { new { name = "pass", value = "ok", domain = "localhost", path = "/", secure = false, expirationDate = 4e9 } } })).GetProperty("ok").GetBoolean());

        var item = Assert.Single(_manager.Items);
        Assert.Equal("ok", Assert.Single(item.Cookies!).Value);
        await Wait.Until(() => item.IsFinished);
        listener.Stop();
    }

    [Fact]
    public async Task Streams_go_to_the_link_grabber_and_anything_else_is_refused()
    {
        LinkDrop? drop = null;
        var requests = new BrowserRequests(() => _settings, d => drop = d, "1");
        async Task<bool> Ok(object message) => JsonDocument.Parse(await requests.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(message), default)).RootElement.GetProperty("ok").GetBoolean();

        Assert.False(await Ok(new { type = "stream", url = "file:///c:/x.m3u8" }));
        Assert.False(await Ok(new { type = "stream", url = "https://a.test/x.exe" }));
        Assert.True(await Ok(new { type = "stream", url = "https://a.test/x.m3u8", title = "Film", referrer = "https://a.test/watch" }));

        var link = Assert.Single(drop!.Links!);
        Assert.Equal(("Film.mp4", "https://a.test/watch"), (link.FileName, link.Referrer));
    }
}
