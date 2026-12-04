using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Haul.Core.Remote;

public sealed record HttpRequestData(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body, IPAddress Client)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

public sealed record HttpResponseData(int Status, string ContentType, byte[] Body)
{
    public static HttpResponseData Text(int status, string text) => new(status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));

    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// A deliberately small HTTP/1.1 server: one request per connection, strict limits on size and time, and only
/// clients the filter lets in. Enough for a remote-control page and its JSON API without needing administrator
/// rights to listen on the network (which HttpListener does).
/// </summary>
public sealed class MiniHttpServer : IAsyncDisposable
{
    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxBodyBytes = 1024 * 1024;
    private const int MaxConnections = 32;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    private readonly TcpListener _listener;
    private readonly Func<HttpRequestData, Task<HttpResponseData>> _handler;
    private readonly Func<IPAddress, bool> _allow;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(MaxConnections);
    private Task? _loop;

    public MiniHttpServer(IPEndPoint endPoint, Func<HttpRequestData, Task<HttpResponseData>> handler, Func<IPAddress, bool> allow)
    {
        _listener = new TcpListener(endPoint);
        if (endPoint.AddressFamily == AddressFamily.InterNetworkV6 && endPoint.Address.Equals(IPAddress.IPv6Any))
        {
            _listener.Server.DualMode = true; // IPv4 clients too
        }
        _handler = handler;
        _allow = allow;
    }

    /// <summary>The port it listens on (useful when started on port 0).</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Starts listening; throws <see cref="SocketException"/> if the port is taken.</summary>
    public void Start()
    {
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            var address = Normalize((client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None);
            if (!_allow(address) || !_slots.Wait(0))
            {
                client.Dispose(); // not from here, or too many at once
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await ServeAsync(client, address).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A broken connection ends just that connection.
                }
                finally
                {
                    client.Dispose();
                    _slots.Release();
                }
            });
        }
    }

    /// <summary>IPv4 clients of a dual-mode socket show up as ::ffff:a.b.c.d.</summary>
    public static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private async Task ServeAsync(TcpClient client, IPAddress address)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(ReadTimeout);
        var stream = client.GetStream();

        HttpResponseData response;
        var request = await ReadAsync(stream, address, timeout.Token).ConfigureAwait(false);
        if (request.Error is { } error)
        {
            response = error;
        }
        else
        {
            try
            {
                response = await _handler(request.Request!).ConfigureAwait(false);
            }
            catch (Exception)
            {
                response = HttpResponseData.Text(500, "Something went wrong.");
            }
        }

        await WriteAsync(stream, response, request.Request?.Method == "HEAD", _stop.Token).ConfigureAwait(false);
    }

    private static async Task<(HttpRequestData? Request, HttpResponseData? Error)> ReadAsync(NetworkStream stream, IPAddress address, CancellationToken ct)
    {
        // The head, up to the blank line.
        var buffer = new byte[MaxHeaderBytes];
        var length = 0;
        var headEnd = -1;
        while (headEnd < 0)
        {
            if (length == buffer.Length)
            {
                return (null, HttpResponseData.Text(431, "Request header too large."));
            }
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return (null, HttpResponseData.Text(400, "Incomplete request."));
            }
            length += read;
            headEnd = IndexOf(buffer.AsSpan(0, length), "\r\n\r\n"u8);
        }

        var head = Encoding.ASCII.GetString(buffer, 0, headEnd).Split("\r\n");
        var start = head[0].Split(' ');
        if (start.Length != 3 || !start[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || !start[1].StartsWith('/'))
        {
            return (null, HttpResponseData.Text(400, "Bad request."));
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in head.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return (null, HttpResponseData.Text(400, "Bad header."));
            }
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var leftover = buffer.AsMemory(headEnd + 4, length - (headEnd + 4));
        byte[] body;
        if (headers.TryGetValue("Transfer-Encoding", out var encoding))
        {
            if (!encoding.Equals("chunked", StringComparison.OrdinalIgnoreCase) || headers.ContainsKey("Content-Length"))
            {
                return (null, HttpResponseData.Text(411, "Send a Content-Length."));
            }
            var chunked = await ReadChunkedAsync(new PrefixedReader(leftover, stream), ct).ConfigureAwait(false);
            if (chunked.Error is { } bad)
            {
                return (null, bad);
            }
            body = chunked.Body!;
        }
        else
        {
            var read = await ReadLengthAsync(headers, leftover, stream, ct).ConfigureAwait(false);
            if (read.Error is { } bad)
            {
                return (null, bad);
            }
            body = read.Body!;
        }

        var path = start[1];
        var query = path.IndexOf('?');
        if (query >= 0)
        {
            path = path[..query];
        }
        return (new HttpRequestData(start[0].ToUpperInvariant(), Uri.UnescapeDataString(path), headers, body, address), null);
    }

    private static async Task<(byte[]? Body, HttpResponseData? Error)> ReadLengthAsync(Dictionary<string, string> headers,
        ReadOnlyMemory<byte> leftover, NetworkStream stream, CancellationToken ct)
    {
        var bodyLength = 0;
        if (headers.TryGetValue("Content-Length", out var cl) && (!int.TryParse(cl, out bodyLength) || bodyLength < 0))
        {
            return (null, HttpResponseData.Text(400, "Bad Content-Length."));
        }
        if (bodyLength > MaxBodyBytes)
        {
            return (null, HttpResponseData.Text(413, "Too large."));
        }

        var body = new byte[bodyLength];
        var already = Math.Min(leftover.Length, bodyLength);
        leftover[..already].CopyTo(body);
        if (already < bodyLength)
        {
            await stream.ReadExactlyAsync(body.AsMemory(already), ct).ConfigureAwait(false);
        }
        return (body, null);
    }

    /// <summary>A chunked body: hex size lines, each followed by that many bytes, up to a zero-size chunk.</summary>
    private static async Task<(byte[]? Body, HttpResponseData? Error)> ReadChunkedAsync(PrefixedReader reader, CancellationToken ct)
    {
        using var body = new MemoryStream();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            var semicolon = line.IndexOf(';');
            if (semicolon >= 0)
            {
                line = line[..semicolon];
            }
            if (!int.TryParse(line.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var size) || size < 0)
            {
                return (null, HttpResponseData.Text(400, "Bad chunk."));
            }
            if (size == 0)
            {
                while ((await reader.ReadLineAsync(ct).ConfigureAwait(false)).Length > 0)
                {
                    // trailers, ignored
                }
                return (body.ToArray(), null);
            }
            if (body.Length + size > MaxBodyBytes)
            {
                return (null, HttpResponseData.Text(413, "Too large."));
            }

            var chunk = new byte[size];
            await reader.ReadExactlyAsync(chunk, ct).ConfigureAwait(false);
            body.Write(chunk);
            if ((await reader.ReadLineAsync(ct).ConfigureAwait(false)).Length != 0)
            {
                return (null, HttpResponseData.Text(400, "Bad chunk."));
            }
        }
    }

    /// <summary>Reads what came in with the head first, then the stream.</summary>
    private sealed class PrefixedReader(ReadOnlyMemory<byte> prefix, Stream stream)
    {
        private ReadOnlyMemory<byte> _prefix = prefix;

        public async Task<int> ReadAsync(Memory<byte> into, CancellationToken ct)
        {
            if (_prefix.Length > 0)
            {
                var n = Math.Min(_prefix.Length, into.Length);
                _prefix[..n].CopyTo(into);
                _prefix = _prefix[n..];
                return n;
            }
            return await stream.ReadAsync(into, ct).ConfigureAwait(false);
        }

        public async Task ReadExactlyAsync(Memory<byte> into, CancellationToken ct)
        {
            while (into.Length > 0)
            {
                var n = await ReadAsync(into, ct).ConfigureAwait(false);
                if (n == 0)
                {
                    throw new EndOfStreamException();
                }
                into = into[n..];
            }
        }

        /// <summary>A CRLF-ended line, at most 1 KB.</summary>
        public async Task<string> ReadLineAsync(CancellationToken ct)
        {
            var line = new StringBuilder();
            var one = new byte[1];
            while (true)
            {
                await ReadExactlyAsync(one, ct).ConfigureAwait(false);
                if (one[0] == '\n')
                {
                    return line.ToString().TrimEnd('\r');
                }
                if (line.Length >= 1024)
                {
                    throw new InvalidDataException("Line too long.");
                }
                line.Append((char)one[0]);
            }
        }
    }

    private static int IndexOf(ReadOnlySpan<byte> data, ReadOnlySpan<byte> value) => data.IndexOf(value);

    private static async Task WriteAsync(NetworkStream stream, HttpResponseData response, bool headOnly, CancellationToken ct)
    {
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(Reason(response.Status)).Append("\r\n");
        head.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
        head.Append("Content-Length: ").Append(response.Body.Length).Append("\r\n");
        head.Append("Connection: close\r\n");
        head.Append("Cache-Control: no-store\r\n");
        head.Append("X-Content-Type-Options: nosniff\r\n");
        head.Append("X-Frame-Options: DENY\r\n");
        head.Append("Referrer-Policy: no-referrer\r\n");
        foreach (var (name, value) in response.Headers)
        {
            head.Append(name).Append(": ").Append(value).Append("\r\n");
        }
        head.Append("\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), ct).ConfigureAwait(false);
        if (!headOnly)
        {
            await stream.WriteAsync(response.Body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        202 => "Accepted",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        405 => "Method Not Allowed",
        411 => "Length Required",
        403 => "Forbidden",
        409 => "Conflict",
        413 => "Payload Too Large",
        421 => "Misdirected Request",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        _ => "Error",
    };
}
