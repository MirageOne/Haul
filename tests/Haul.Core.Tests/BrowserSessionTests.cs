using System.Net;
using System.Text.Json;
using Haul.Core.Downloads;
using Haul.Core.Plugins;
using Haul.Core.Plugins.FileHosts;

namespace Haul.Core.Tests;

/// <summary>Downloads handed over from Haul's browser window, with that window's cookies.</summary>
public sealed class BrowserSessionTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly HttpListener _listener = new();
    private readonly int _port;
    private readonly List<(string Host, string? Cookie, string? Referrer)> _seen = [];
    private readonly byte[] _file = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray();

    public BrowserSessionTests()
    {
        // A free port, then a real server on it: the session's own client does the cookie handling, as in Haul.
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        _listener.Prefixes.Add($"http://localhost:{_port}/");
        _listener.Start();
        _ = ServeAsync();
    }

    public void Dispose()
    {
        _listener.Close();
        _dir.Dispose();
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception)
            {
                return;
            }
            _ = Task.Run(() => Answer(context));
        }
    }

    private void Answer(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        lock (_seen)
        {
            _seen.Add((request.Url!.Host, request.Headers["Cookie"], request.Headers["Referer"]));
        }
        try
        {
            if (request.Url!.AbsolutePath == "/hop")
            {
                // Off to the other host, as a site's Download button sends you to its file server.
                response.Redirect($"http://localhost:{_port}/file.bin");
                return;
            }
            if (request.Headers["Cookie"]?.Contains("pass=ok") != true)
            {
                response.StatusCode = 403;
                response.ContentType = "text/html";
                return;
            }
            long from = 0, to = _file.Length - 1;
            if (request.Headers["Range"] is { } range && range.StartsWith("bytes=", StringComparison.Ordinal))
            {
                var parts = range[6..].Split('-');
                from = long.Parse(parts[0]);
                if (parts[1].Length > 0)
                {
                    to = Math.Min(long.Parse(parts[1]), to);
                }
                response.StatusCode = 206;
                response.Headers["Content-Range"] = $"bytes {from}-{to}/{_file.Length}";
            }
            response.Headers["Accept-Ranges"] = "bytes";
            response.ContentType = "application/octet-stream";
            response.ContentLength64 = to - from + 1;
            response.OutputStream.Write(_file, (int)from, (int)(to - from + 1));
        }
        catch (Exception)
        {
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (Exception)
            {
            }
        }
    }

    [Fact]
    public async Task Cookies_go_only_to_their_own_site_and_follow_redirects_there()
    {
        // Each host gets only its own cookies, redirect included; the page goes along as the referrer.
        using var http = BrowserSession.CreateClient(
            [new SessionCookie("pass", "ok", "localhost"), new SessionCookie("page", "1", "127.0.0.1")],
            "https://example.com/abc/page");

        using var response = await http.GetAsync($"http://127.0.0.1:{_port}/hop");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(_file, await response.Content.ReadAsByteArrayAsync());
        lock (_seen)
        {
            Assert.Contains(_seen, s => s.Host == "127.0.0.1" && s.Cookie == "page=1");
            Assert.Contains(_seen, s => s.Host == "localhost" && s.Cookie == "pass=ok");
            Assert.DoesNotContain(_seen, s => s.Host == "localhost" && s.Cookie?.Contains("page=1") == true);
            Assert.All(_seen, s => Assert.Equal("https://example.com/abc/page", s.Referrer));
        }
    }

    [Fact]
    public async Task Expired_cookies_are_left_out()
    {
        using var http = BrowserSession.CreateClient(
            [new SessionCookie("pass", "ok", "localhost", Expires: DateTimeOffset.Now.AddMinutes(-1))], null);

        using var response = await http.GetAsync($"http://localhost:{_port}/file.bin");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_download_with_a_session_uses_it_and_resumes_with_it()
    {
        var item = new DownloadItem
        {
            Url = $"http://127.0.0.1:{_port}/hop",
            FileName = "file.bin",
            Directory = _dir.Path,
            Cookies = [new SessionCookie("pass", "ok", "localhost")],
            Referrer = $"http://127.0.0.1:{_port}/page",
        };
        // Without the session the shared client gets 403: only the session's cookies open it.
        var downloader = new SegmentedDownloader(new HttpClient(new FakeServer([1, 2, 3]) { ForcedStatus = HttpStatusCode.Forbidden }), new BandwidthLimiter());

        await downloader.RunAsync(item, new DownloadOptions { MaxConnections = 3, MinSegmentSize = 64 * 1024, RetriesPerConnection = 2 }, CancellationToken.None);

        Assert.Equal(_file, await File.ReadAllBytesAsync(item.FullPath));
    }

    [Fact]
    public void The_session_is_saved_encrypted_and_comes_back()
    {
        var item = new DownloadItem
        {
            Url = "https://files.example.com/f.zip",
            FileName = "f.zip",
            Directory = _dir.Path,
            Cookies = [new SessionCookie("cf_session", "secret-value-123", ".example.com", "/", true, DateTimeOffset.UtcNow.AddDays(1))],
            Referrer = "https://example.com/abc",
        };

        var json = JsonSerializer.Serialize(item);
        var back = JsonSerializer.Deserialize<DownloadItem>(json)!;

        Assert.DoesNotContain("secret-value-123", json);
        Assert.Equal("secret-value-123", Assert.Single(back.Cookies!).Value);
        Assert.Equal(".example.com", back.Cookies![0].Domain);
        Assert.Equal("https://example.com/abc", back.Referrer);
        Assert.True(back.HasSession);
        Assert.False(JsonSerializer.Deserialize<DownloadItem>(JsonSerializer.Serialize(new DownloadItem { Url = "https://a/", FileName = "a", Directory = _dir.Path }))!.HasSession);
    }

    [Fact]
    public async Task The_manager_keeps_the_session_a_request_brings()
    {
        var settings = new Settings.HaulSettings { DownloadDirectory = _dir.Path };
        await using var manager = new DownloadManager(new HttpClient(new FakeSite()), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings);

        var item = Assert.Single(manager.Add([new DownloadRequest("https://files.example.com/f.zip")
        {
            Start = false,
            Cookies = [new SessionCookie("a", "b", "files.example.com")],
            Referrer = "https://example.com/abc",
        }]));

        Assert.Equal("b", Assert.Single(item.Cookies!).Value);
        Assert.Equal("https://example.com/abc", item.Referrer);
    }

    [Theory]
    [InlineData("https://datanodes.to/abc123def456/file.zip", "abc123def456")]
    [InlineData("https://www.datanodes.to/abc123def456", "abc123def456")]
    [InlineData("https://datanodes.to/download", null)]
    [InlineData("https://datanodes.to/pages/api", null)]
    [InlineData("https://example.com/abc123def456", null)]
    public void Datanodes_links_are_recognized(string link, string? code)
    {
        Assert.Equal(code, DatanodesPlugin.Parse(new Uri(link)));
    }

    [Fact]
    public async Task Datanodes_links_go_to_the_browser_window()
    {
        var plugin = new DatanodesPlugin();

        var error = await Assert.ThrowsAsync<PluginException>(() =>
            plugin.ResolveAsync(new Uri("https://datanodes.to/abc123def456/file.zip"), new PluginContext(new HttpClient(new FakeSite())), CancellationToken.None));

        Assert.True(error.OpenInBrowser);
        Assert.Contains("Haul's browser", error.Message);
    }
}
