using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Haul.Core.Links;
using Haul.Core.Remote;
using Haul.Core.Settings;

namespace Haul.Core.Browser;

/// <summary>Links handed over by a browser: what to add, and whether to start it at once.</summary>
public sealed record LinkDrop(string Text, string? Package, string? Password, bool Start, string Source);

/// <summary>
/// Where browsers hand links to Haul, on <c>127.0.0.1:9666</c> (this PC only):
/// <list type="bullet">
/// <item>The Haul browser extension, once paired: Haul asks the user to allow it and gives it a token, which then
/// works only from that extension's origin. Only an extension origin can ask (a web page can't send one).</item>
/// <item>Click'n'Load buttons on download sites. Anyone could post those, so they only ever go to the link grabber,
/// for the user to look at, and are limited to a few a minute.</item>
/// </list>
/// Requests for any other host name are refused, so a web page can't reach it by pointing its own name at this PC.
/// </summary>
public sealed class BrowserBridge : IAsyncDisposable
{
    public const int Port = 9666;
    public const int MaxClickNLoadPerMinute = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] ExtensionSchemes = ["chrome-extension://", "moz-extension://", "extension://", "safari-web-extension://"];

    private readonly Func<HaulSettings> _settings;
    private readonly Action<LinkDrop> _addLinks;
    private readonly Func<string, string, Task<bool?>> _approve;
    private readonly Action<PairedBrowser> _paired;
    private readonly string _version;
    private readonly Func<DateTime> _now;
    private readonly int _port;
    private readonly Lock _gate = new();
    private readonly Queue<DateTime> _clickNLoad = new();
    private readonly Dictionary<string, DateTime> _refused = [];
    private MiniHttpServer? _server;
    private int _asking;

    /// <param name="addLinks">Adds links (any thread).</param>
    /// <param name="approve">Asks the user whether to let a browser in: its origin and name. True to allow, null if it
    /// couldn't ask (another dialog is open).</param>
    /// <param name="paired">Saves a newly allowed browser.</param>
    public BrowserBridge(Func<HaulSettings> settings, Action<LinkDrop> addLinks, Func<string, string, Task<bool?>> approve,
        Action<PairedBrowser> paired, string version, int port = Port, Func<DateTime>? now = null)
    {
        _settings = settings;
        _addLinks = addLinks;
        _approve = approve;
        _paired = paired;
        _version = version;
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
                ? $"Port {_port} is in use by another program (JDownloader, maybe). Close it to use the browser extension and Click'n'Load with Haul."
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

    public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// The extension a request comes from: its Origin, or (for browsers that leave Origin out of extension requests)
    /// its X-Haul-Extension header, which a web page can't send here because Haul never answers the preflight
    /// that would allow it. Null for anything else, including every web page.
    /// </summary>
    public static string? ExtensionOf(HttpRequestData request)
    {
        var origin = request.Header("Origin");
        if (IsExtensionOrigin(origin))
        {
            return origin!.TrimEnd('/');
        }
        var named = request.Header("X-Haul-Extension");
        return (origin is null or "null") && IsExtensionOrigin(named) ? named!.TrimEnd('/') : null;
    }

    public static bool IsExtensionOrigin(string? origin) =>
        origin is not null && ExtensionSchemes.Any(s => origin.StartsWith(s, StringComparison.OrdinalIgnoreCase) && origin.Length > s.Length);

    private bool IsOwnHost(string? host)
    {
        var port = ListeningPort ?? _port;
        return host is not null && (host.Equals($"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase)
            || host.Equals($"localhost:{port}", StringComparison.OrdinalIgnoreCase)
            || host.Equals($"[::1]:{port}", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<HttpResponseData> HandleAsync(HttpRequestData request)
    {
        if (!IsOwnHost(request.Header("Host")))
        {
            return HttpResponseData.Text(421, "Wrong host.");
        }

        try
        {
            return (request.Method, request.Path) switch
            {
                ("GET" or "POST", "/haul/ping") => Ping(request),
                ("POST", "/haul/pair") => await PairAsync(request).ConfigureAwait(false),
                ("POST", "/haul/links") => ExtensionLinks(request),

                // Click'n'Load, as download sites expect it.
                ("GET", "/jdcheck.js") => new HttpResponseData(200, "text/javascript", Encoding.ASCII.GetBytes("jdownloader=true;\r\nvar version='Haul';\r\n")),
                ("GET", "/flash" or "/flash/") => HttpResponseData.Text(200, "JDownloader"),
                ("POST", "/flash/add") => ClickNLoadPost(request, crypted: false),
                ("POST", "/flash/addcrypted2") => ClickNLoadPost(request, crypted: true),
                _ => HttpResponseData.Text(404, "Not found."),
            };
        }
        catch (JsonException)
        {
            return HttpResponseData.Text(400, "That isn't valid JSON.");
        }
    }

    private PairedBrowser? Authorize(HttpRequestData request)
    {
        var origin = ExtensionOf(request);
        var header = request.Header("Authorization");
        if (origin is null || header is null || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hash = Encoding.ASCII.GetBytes(HashToken(header["Bearer ".Length..].Trim()));
        return _settings().PairedBrowsers.FirstOrDefault(p =>
            string.Equals(p.Origin, origin, StringComparison.OrdinalIgnoreCase)
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(p.TokenHash), hash));
    }

    private HttpResponseData Ping(HttpRequestData request) => Ok(new { app = "Haul", version = _version, paired = Authorize(request) is not null });

    private sealed record PairBody(string? Name);

    private async Task<HttpResponseData> PairAsync(HttpRequestData request)
    {
        var origin = ExtensionOf(request);
        if (origin is null)
        {
            return HttpResponseData.Text(403, "Only a browser extension can connect.");
        }

        var name = (JsonSerializer.Deserialize<PairBody>(request.Body, Json)?.Name ?? "").Trim();
        name = name.Length == 0 ? "A browser" : name[..Math.Min(name.Length, 60)];
        lock (_gate)
        {
            if (_refused.TryGetValue(origin!, out var until) && until > _now())
            {
                return HttpResponseData.Text(403, "Haul said no. Try again in a minute.");
            }
        }
        if (Interlocked.Exchange(ref _asking, 1) == 1)
        {
            return HttpResponseData.Text(409, "Haul is already asking about another browser.");
        }

        try
        {
            var answer = await _approve(origin!, name).ConfigureAwait(false);
            if (answer is null)
            {
                return HttpResponseData.Text(409, "Haul couldn't ask: close any open dialog in Haul and try again.");
            }
            if (answer == false)
            {
                lock (_gate)
                {
                    _refused[origin!] = _now().AddMinutes(1);
                }
                return HttpResponseData.Text(403, "Haul said no.");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _asking, 0);
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _paired(new PairedBrowser { Origin = origin!, Name = name, TokenHash = HashToken(token), PairedAt = DateTimeOffset.Now });
        return Ok(new { token });
    }

    private sealed record LinksBody(string[]? Urls, string? Text, string? Package, string? Password, bool Start);

    private HttpResponseData ExtensionLinks(HttpRequestData request)
    {
        if (Authorize(request) is not { } browser)
        {
            return HttpResponseData.Text(401, "This browser isn't connected to Haul. Connect it from the extension.");
        }

        var body = JsonSerializer.Deserialize<LinksBody>(request.Body, Json);
        var text = string.Join('\n', (body?.Urls ?? []).Append(body?.Text ?? ""));
        var count = LinkExtractor.Extract(text).Count;
        if (count == 0)
        {
            return HttpResponseData.Text(400, "No links found.");
        }

        _addLinks(new LinkDrop(text, Blank(body!.Package), Blank(body.Password), body.Start, browser.Name));
        return new HttpResponseData(202, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(new { links = count }, Json));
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

    private static HttpResponseData Ok(object value) =>
        new(200, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(value, Json));
}
