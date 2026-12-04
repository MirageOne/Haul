using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Haul.Core.Downloads;
using Haul.Core.Links;
using Haul.Core.Settings;

namespace Haul.Core.Remote;

/// <summary>
/// Remote control: a web page and JSON API, served by Haul itself, for adding links and watching or steering
/// downloads from a phone or another computer. Every API call needs the access key (sent as
/// <c>Authorization: Bearer …</c>, so another web site can't make a browser send it); a client that gets the key
/// wrong five times is shut out for ten minutes; and only this PC, or devices on the home network, get through.
/// </summary>
public sealed class RemoteControl : IAsyncDisposable
{
    public const int DefaultPort = 8770;
    public const int MaxFailures = 5;
    public static readonly TimeSpan LockoutTime = TimeSpan.FromMinutes(10);

    private const string KeyAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // nothing that looks like something else

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<byte[]> Page = new(LoadPage);

    private readonly DownloadManager _manager;
    private readonly Func<HaulSettings> _settings;
    private readonly Action<string> _addLinks;
    private readonly Action<int> _setSpeedLimit;
    private readonly Func<DateTime> _now;
    private readonly Lock _gate = new();
    private readonly Dictionary<IPAddress, (int Failures, DateTime Until)> _failures = [];
    private readonly SemaphoreSlim _applyGate = new(1);

    private MiniHttpServer? _server;
    private (int Port, bool AllowNetwork) _running;
    private byte[] _key = [];

    /// <param name="addLinks">Hands pasted text to the link grabber, to be checked and started (any thread).</param>
    /// <param name="setSpeedLimit">Changes the overall speed limit in KB/s, 0 for none (any thread).</param>
    public RemoteControl(DownloadManager manager, Func<HaulSettings> settings, Action<string> addLinks, Action<int> setSpeedLimit,
        Func<DateTime>? now = null)
    {
        _manager = manager;
        _settings = settings;
        _addLinks = addLinks;
        _setSpeedLimit = setSpeedLimit;
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>The port it's listening on, or null when off.</summary>
    public int? Port => _server?.Port;

    /// <summary>
    /// Turns it on, off, or moves it to another port. Returns why it couldn't start (the port is taken), or null.
    /// </summary>
    public async Task<string?> ApplyAsync(bool enabled, int port, bool allowNetwork, string key)
    {
        await _applyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                _key = Encoding.UTF8.GetBytes(NormalizeKey(key));
            }

            if (enabled && _server is not null && _running == (port, allowNetwork))
            {
                return null; // already so (a new key applies at once)
            }

            if (_server is not null)
            {
                await _server.DisposeAsync().ConfigureAwait(false);
                _server = null;
            }

            if (!enabled || NormalizeKey(key).Length < 12)
            {
                return null;
            }

            var endPoint = allowNetwork ? new IPEndPoint(IPAddress.IPv6Any, port) : new IPEndPoint(IPAddress.Loopback, port);
            var server = new MiniHttpServer(endPoint, HandleAsync, address => allowNetwork ? IsHomeNetwork(address) : IPAddress.IsLoopback(address));
            try
            {
                server.Start();
            }
            catch (SocketException ex) when (allowNetwork && ex.SocketErrorCode == SocketError.AddressFamilyNotSupported)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                server = new MiniHttpServer(new IPEndPoint(IPAddress.Any, port), HandleAsync, IsHomeNetwork); // no IPv6
                server.Start();
            }
            catch (SocketException ex)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                return ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? $"Port {port} is already in use by another program. Choose another port."
                    : ex.Message;
            }

            _server = server;
            _running = (port, allowNetwork);
            return null;
        }
        finally
        {
            _applyGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync().ConfigureAwait(false);
            _server = null;
        }
    }

    /// <summary>A new access key, like <c>K7QD-M2XP-9HTR-4WNA</c> (80 bits).</summary>
    public static string NewKey()
    {
        var chars = RandomNumberGenerator.GetItems<char>(KeyAlphabet, 16);
        return string.Join('-', Enumerable.Range(0, 4).Select(i => new string(chars, i * 4, 4)));
    }

    /// <summary>How the key is compared: case and dashes or spaces don't matter.</summary>
    public static string NormalizeKey(string? key) =>
        new((key ?? "").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    /// <summary>This PC, or a private (home or office) network address.</summary>
    public static bool IsHomeNetwork(IPAddress address)
    {
        address = MiniHttpServer.Normalize(address);
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127); // shared address space (e.g. VPNs like Tailscale)
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return address.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC; // fe80::/10, fc00::/7
        }
        return false;
    }

    /// <summary>The addresses other devices on the network can reach this PC at.</summary>
    public static IReadOnlyList<string> LocalAddresses()
    {
        try
        {
            return [.. System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                    && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && IsHomeNetwork(a) && !(a.GetAddressBytes() is [169, 254, ..]))
                .Select(a => a.ToString())
                .Distinct()];
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            return [];
        }
    }

    // ---- requests

    private Task<HttpResponseData> HandleAsync(HttpRequestData request) => Task.FromResult(Handle(request));

    private HttpResponseData Handle(HttpRequestData request)
    {
        if (request.Path is "/" or "/index.html")
        {
            return request.Method is "GET" or "HEAD"
                ? new HttpResponseData(200, "text/html; charset=utf-8", Page.Value)
                {
                    Headers = new Dictionary<string, string>
                    {
                        ["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
                    },
                }
                : HttpResponseData.Text(405, "Use GET.");
        }

        if (!request.Path.StartsWith("/api/", StringComparison.Ordinal))
        {
            return HttpResponseData.Text(404, "Not found.");
        }

        if (Authorize(request) is { } refused)
        {
            return refused;
        }

        var parts = request.Path["/api/".Length..].Split('/');
        try
        {
            return (request.Method, parts) switch
            {
                ("GET", ["state"]) => Ok(State()),
                ("POST", ["links"]) => AddLinks(request),
                ("POST", ["start-all"]) => Do(_manager.StartAll),
                ("POST", ["pause-all"]) => Do(_manager.PauseAll),
                ("POST", ["speed-limit"]) => SpeedLimit(request),
                ("POST", ["downloads", var id, var action]) => Steer(id, action),
                (_, ["state" or "links" or "start-all" or "pause-all" or "speed-limit"]) => HttpResponseData.Text(405, "Wrong method."),
                _ => HttpResponseData.Text(404, "Not found."),
            };
        }
        catch (JsonException)
        {
            return HttpResponseData.Text(400, "That isn't valid JSON.");
        }
    }

    private HttpResponseData? Authorize(HttpRequestData request)
    {
        var now = _now();
        lock (_gate)
        {
            if (_failures.TryGetValue(request.Client, out var record) && record.Until > now)
            {
                return HttpResponseData.Text(429, "Too many wrong keys. Try again in a few minutes.");
            }

            var header = request.Header("Authorization");
            if (header is null || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return HttpResponseData.Text(401, "The access key is missing.");
            }

            var given = Encoding.UTF8.GetBytes(NormalizeKey(header["Bearer ".Length..]));
            if (_key.Length > 0 && CryptographicOperations.FixedTimeEquals(given, _key))
            {
                _failures.Remove(request.Client);
                return null;
            }

            var failures = (record.Until != default && record.Until <= now ? 0 : record.Failures) + 1;
            _failures[request.Client] = (failures, failures >= MaxFailures ? now + LockoutTime : default);
            return HttpResponseData.Text(401, "That access key is wrong.");
        }
    }

    private static HttpResponseData Ok(object value) =>
        new(200, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(value, Json));

    private static HttpResponseData Do(Action action)
    {
        action();
        return new HttpResponseData(204, "text/plain", []);
    }

    private static int Rank(DownloadStatus status) => status switch
    {
        DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Verifying or DownloadStatus.Extracting => 0,
        DownloadStatus.Queued => 1,
        DownloadStatus.Paused => 2,
        DownloadStatus.Failed => 3,
        _ => 4,
    };

    private object State()
    {
        var items = _manager.Items;
        return new
        {
            speed = _manager.TotalBytesPerSecond,
            speedLimitKBps = _settings().SpeedLimitKBps,
            held = _manager.IsHeld,
            downloads = items
                .OrderBy(i => Rank(i.Status))
                .ThenByDescending(i => i.Status == DownloadStatus.Completed ? i.CompletedAt : null)
                .Take(500)
                .Select(i => new
                {
                    id = i.Id,
                    name = i.FileName,
                    package = i.Package,
                    status = i.Status.ToString(),
                    received = i.ReceivedBytes,
                    total = i.TotalBytes,
                    speed = i.BytesPerSecond,
                    error = i.Status == DownloadStatus.Failed ? i.Error : null,
                    extraction = i.Extraction == ExtractState.None ? null : i.Extraction.ToString(),
                }),
            total = items.Count,
        };
    }

    private sealed record LinksBody(string? Text);

    private HttpResponseData AddLinks(HttpRequestData request)
    {
        var text = JsonSerializer.Deserialize<LinksBody>(request.Body, Json)?.Text ?? "";
        var count = LinkExtractor.Extract(text).Count;
        if (count == 0)
        {
            return HttpResponseData.Text(400, "No links found in that text.");
        }

        _addLinks(text);
        return new HttpResponseData(202, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(new { links = count }, Json));
    }

    private sealed record SpeedBody(int KBps);

    private HttpResponseData SpeedLimit(HttpRequestData request)
    {
        var body = JsonSerializer.Deserialize<SpeedBody>(request.Body, Json);
        if (body is null || body.KBps < 0)
        {
            return HttpResponseData.Text(400, "Give kBps: 0 or more.");
        }
        _setSpeedLimit(body.KBps);
        return new HttpResponseData(204, "text/plain", []);
    }

    private HttpResponseData Steer(string id, string action)
    {
        var item = Guid.TryParse(id, out var guid) ? _manager.Items.FirstOrDefault(i => i.Id == guid) : null;
        if (item is null)
        {
            return HttpResponseData.Text(404, "No such download.");
        }

        switch (action)
        {
            case "start":
                _manager.Start(item);
                break;
            case "pause":
                _manager.Pause(item);
                break;
            case "remove":
                _ = _manager.RemoveAsync([item], deleteFiles: false); // the files stay
                break;
            default:
                return HttpResponseData.Text(404, "Unknown action.");
        }
        return new HttpResponseData(204, "text/plain", []);
    }

    private static byte[] LoadPage()
    {
        var assembly = typeof(RemoteControl).Assembly;
        var name = assembly.GetManifestResourceNames().First(n => n.EndsWith("remote.html", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
