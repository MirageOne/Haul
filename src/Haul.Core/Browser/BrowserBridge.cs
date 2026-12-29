using System.Net;
using System.Net.Sockets;
using System.Text;
using Haul.Core.Links;
using Haul.Core.Remote;
using Haul.Core.Settings;

namespace Haul.Core.Browser;

/// <summary>Links handed over by a browser: what to add, and whether to start it at once.</summary>
public sealed record LinkDrop(string Text, string? Package, string? Password, bool Start, string Source)
{
    /// <summary>Links already worked out: a stream the extension saw playing.</summary>
    public IReadOnlyList<Plugins.ResolvedLink>? Links { get; init; }
}

/// <summary>
/// Click'n'Load, on <c>127.0.0.1:9666</c> (this PC only), for the buttons on download sites that hand their links to
/// a download manager. Anyone could post those, so they only ever go to the link grabber, for the user to look at,
/// and are limited to a few a minute. Requests for any other host name are refused, so a web page can't reach it by
/// pointing its own name at this PC. (The Haul extension doesn't come through here: it uses native messaging.)
/// </summary>
public sealed class BrowserBridge : IAsyncDisposable
{
    public const int Port = 9666;
    public const int MaxClickNLoadPerMinute = 10;

    private readonly Action<LinkDrop> _addLinks;
    private readonly Func<DateTime> _now;
    private readonly int _port;
    private readonly Lock _gate = new();
    private readonly Queue<DateTime> _clickNLoad = new();
    private MiniHttpServer? _server;

    /// <param name="addLinks">Adds links (any thread).</param>
    public BrowserBridge(Action<LinkDrop> addLinks, int port = Port, Func<DateTime>? now = null)
    {
        _addLinks = addLinks;
        _port = port;
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>The port it listens on, or null when off.</summary>
    public int? ListeningPort => _server?.Port;

    /// <summary>Starts or stops it. Returns why it couldn't start, or null.</summary>
    public async Task<string?> ApplyAsync(bool enabled)
    {
        if (enabled == _server is not null)
        {
            return null;
        }

        if (!enabled)
        {
            await _server!.DisposeAsync().ConfigureAwait(false);
            _server = null;
            return null;
        }

        var server = new MiniHttpServer(new IPEndPoint(IPAddress.Loopback, _port), HandleAsync, IPAddress.IsLoopback);
        try
        {
            server.Start();
        }
        catch (SocketException ex)
        {
            await server.DisposeAsync().ConfigureAwait(false);
            return ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? $"Port {_port} is in use by another program (JDownloader, maybe). Close it to use Click'n'Load with Haul."
                : ex.Message;
        }
        _server = server;
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync().ConfigureAwait(false);
            _server = null;
        }
    }

    private bool IsOwnHost(string? host)
    {
        var port = ListeningPort ?? _port;
        return host is not null && (host.Equals($"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase)
            || host.Equals($"localhost:{port}", StringComparison.OrdinalIgnoreCase)
            || host.Equals($"[::1]:{port}", StringComparison.OrdinalIgnoreCase));
    }

    private Task<HttpResponseData> HandleAsync(HttpRequestData request)
    {
        if (!IsOwnHost(request.Header("Host")))
        {
            return Task.FromResult(HttpResponseData.Text(421, "Wrong host."));
        }

        return Task.FromResult((request.Method, request.Path) switch
        {
            // Click'n'Load, as download sites expect it.
            ("GET", "/jdcheck.js") => new HttpResponseData(200, "text/javascript", Encoding.ASCII.GetBytes("jdownloader=true;\r\nvar version='Haul';\r\n")),
            ("GET", "/flash" or "/flash/") => HttpResponseData.Text(200, "JDownloader"),
            ("POST", "/flash/add") => ClickNLoadPost(request, crypted: false),
            ("POST", "/flash/addcrypted2") => ClickNLoadPost(request, crypted: true),
            _ => HttpResponseData.Text(404, "Not found."),
        });
    }

    private HttpResponseData ClickNLoadPost(HttpRequestData request, bool crypted)
    {
        lock (_gate)
        {
            var now = _now();
            while (_clickNLoad.Count > 0 && _clickNLoad.Peek() < now.AddMinutes(-1))
            {
                _clickNLoad.Dequeue();
            }
            if (_clickNLoad.Count >= MaxClickNLoadPerMinute)
            {
                return HttpResponseData.Text(429, "failed\r\n");
            }
            _clickNLoad.Enqueue(now);
        }

        var form = ClickNLoad.ParseForm(Encoding.UTF8.GetString(request.Body));
        var text = crypted
            ? ClickNLoad.Decrypt(form.GetValueOrDefault("crypted"), form.GetValueOrDefault("jk"))
            : form.GetValueOrDefault("urls");
        if (string.IsNullOrWhiteSpace(text) || LinkExtractor.Extract(text).Count == 0)
        {
            return HttpResponseData.Text(400, "failed\r\n");
        }

        var site = Blank(form.GetValueOrDefault("source")) ?? request.Header("Referer") ?? request.Header("Origin");
        var host = Uri.TryCreate(site, UriKind.Absolute, out var uri) ? uri.Host : null;
        var password = Blank(form.GetValueOrDefault("passwords")?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault());
        _addLinks(new LinkDrop(text, Blank(form.GetValueOrDefault("package")), password, Start: false,
            host is null ? "Click'n'Load" : $"Click'n'Load from {host}"));
        return HttpResponseData.Text(200, "success\r\n");
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
