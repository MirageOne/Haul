using System.Net;
using System.Net.Http.Headers;

namespace Haul.Core.Tests;

/// <summary>An in-memory HTTP server for one file, with range support and fault injection.</summary>
internal sealed class FakeServer : HttpMessageHandler
{
    private int _failuresLeft;

    public FakeServer(byte[] content, bool ranges = true)
    {
        Content = content;
        Ranges = ranges;
    }

    public byte[] Content { get; set; }

    public string? ETag { get; set; }

    public DateTimeOffset? LastModified { get; set; }

    /// <summary>Called with the number of each request before it's answered.</summary>
    public Action<int>? OnRequest { get; set; }

    public bool Ranges { get; set; }

    /// <summary>Send only this many bytes, then cut the connection, this many times.</summary>
    public int CutAfterBytes { get; set; } = -1;

    public int Failures { set => _failuresLeft = value; }

    public HttpStatusCode? ForcedStatus { get; set; }

    public string? ContentDisposition { get; set; }

    public int Requests;

    public int MaxParallel;

    /// <summary>Answer 429 when this many responses are already open (0 = no limit).</summary>
    public int ConnectionLimit { get; set; }

    internal int Open;

    private int _parallel;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var number = Interlocked.Increment(ref Requests);
        OnRequest?.Invoke(number);
        await Task.Yield();

        if (ForcedStatus is { } status)
        {
            return new HttpResponseMessage(status) { RequestMessage = request };
        }

        long from = 0, to = Content.Length - 1;
        var partial = false;
        if (Ranges && request.Headers.Range?.Ranges.FirstOrDefault() is { } range)
        {
            from = range.From ?? 0;
            to = Math.Min(range.To ?? to, Content.Length - 1);
            partial = true;
            if (from >= Content.Length)
            {
                return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { RequestMessage = request };
            }
        }

        var slice = Content.AsMemory((int)from, (int)(to - from + 1)).ToArray();
        var cut = CutAfterBytes >= 0 && Interlocked.Decrement(ref _failuresLeft) >= 0;
        Interlocked.Increment(ref Open);
        var body = new TrackingStream(this, slice, cut ? CutAfterBytes : -1);

        var response = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StreamContent(body),
        };
        response.Content.Headers.ContentLength = slice.Length;
        response.Content.Headers.LastModified = LastModified;
        response.Headers.ETag = ETag is null ? null : EntityTagHeaderValue.Parse(ETag);
        if (partial)
        {
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, Content.Length);
        }

        if (ContentDisposition is not null)
        {
            response.Content.Headers.ContentDisposition = ContentDispositionHeaderValue.Parse(ContentDisposition);
        }

        return response;
    }

    private sealed class TrackingStream(FakeServer server, byte[] data, int cutAfter) : Stream
    {
        private int _position;
        private bool _counted;
        private bool _closed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => ReadCore(buffer.AsSpan(offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_counted)
            {
                _counted = true;
                var now = Interlocked.Increment(ref server._parallel);
                int seen;
                while ((seen = server.MaxParallel) < now && Interlocked.CompareExchange(ref server.MaxParallel, now, seen) != seen)
                {
                }
            }

            await Task.Delay(1, cancellationToken);
            return ReadCore(buffer.Span);
        }

        private int ReadCore(Span<byte> buffer)
        {
            if (cutAfter >= 0 && _position >= cutAfter)
            {
                throw new IOException("Connection reset (simulated).");
            }

            var limit = cutAfter >= 0 ? cutAfter : data.Length;
            var n = Math.Min(Math.Min(buffer.Length, 64 * 1024), Math.Max(0, Math.Min(limit, data.Length) - _position));
            data.AsSpan(_position, n).CopyTo(buffer);
            _position += n;
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (!_closed)
            {
                _closed = true;
                Interlocked.Decrement(ref server.Open);
            }
            if (_counted)
            {
                Interlocked.Decrement(ref server._parallel);
                _counted = false;
            }
            base.Dispose(disposing);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
